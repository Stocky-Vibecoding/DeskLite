using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace DeskLite
{
    // Optional Zapret (winws.exe + WinDivert64.sys) DPI bypass manager inside the VPN module.
    // - 100% opt-in (OFF by default, downloads official bol-van/zapret-win-bundle binaries on demand into AppData\Local\DeskLite\zapret\)
    // - Zero kernel driver loaded until the user explicitly clicks Install/Enable
    // - Automatically stops winws.exe + WinDivert service when turned OFF, when Smart VPN turns ON, or on DeskLite exit
    // - Supports 4 proven Russia presets (Discord TCP + WebRTC UDP voice + YouTube)
    public class ZapretManager : IDisposable
    {
        private const string BUNDLE_RAW_BASE = "https://raw.githubusercontent.com/bol-van/zapret-win-bundle/master/zapret-winws/";

        private readonly object _lock = new object();
        private Process _proc;
        private Thread _watchThread;
        private volatile bool _stop;
        private volatile bool _shuttingDown;
        private volatile bool _isRunning;
        private volatile bool _isBusy;
        private volatile int _preset; // 0=Universal, 1=ALT1 (multidisorder), 2=ALT2 (fakedsplit+autottl), 3=Discord-only
        private volatile string _statusText = "Выключен (драйвер не загружен)";
        private volatile string _lastError = "";

        public event Action StateChanged;

        public bool IsRunning { get { return _isRunning; } }
        public bool IsBusy { get { return _isBusy; } }
        public bool IsInstalled { get { return CheckInstalled(); } }
        public int Preset { get { return _preset; } set { _preset = Math.Max(0, Math.Min(3, value)); } }
        public string StatusText { get { return _statusText; } }
        public string LastError { get { return _lastError; } }

        public static string ZapretDir
        {
            get
            {
                string d = Path.Combine(AppSettings.DataDir, "zapret");
                Directory.CreateDirectory(d);
                return d;
            }
        }

        private static string WinwsExe { get { return Path.Combine(ZapretDir, "winws.exe"); } }
        private static string CygwinDll { get { return Path.Combine(ZapretDir, "cygwin1.dll"); } }
        private static string WinDivertDll { get { return Path.Combine(ZapretDir, "WinDivert.dll"); } }
        private static string WinDivertSys { get { return Path.Combine(ZapretDir, "WinDivert64.sys"); } }
        private static string QuicBin { get { return Path.Combine(ZapretDir, "quic_initial_www_google_com.bin"); } }
        private static string HostlistGeneral { get { return Path.Combine(ZapretDir, "list-general.txt"); } }
        private static string HostlistDiscord { get { return Path.Combine(ZapretDir, "list-discord.txt"); } }

        public ZapretManager()
        {
            _statusText = CheckInstalled()
                ? "Готов (выключен • драйвер не загружен)"
                : "Не установлен (скачивается по кнопке, ~3.3 МБ)";

            _watchThread = new Thread(WatchLoop) { IsBackground = true, Name = "DeskLite-ZapretWatch" };
            _watchThread.Start();
        }

        public static bool CheckInstalled()
        {
            try
            {
                return File.Exists(WinwsExe) &&
                       File.Exists(CygwinDll) &&
                       File.Exists(WinDivertDll) &&
                       File.Exists(WinDivertSys) &&
                       File.Exists(QuicBin);
            }
            catch { return false; }
        }

        public void ToggleAsync(Action beforeStartStopVpn = null)
        {
            if (_isBusy) return;
            if (_isRunning) StopAsync();
            else StartAsync(beforeStartStopVpn);
        }

        public void StartAsync(Action beforeStartStopVpn = null)
        {
            lock (_lock)
            {
                if (_isBusy) return;
                _isBusy = true;
                _lastError = "";
                _statusText = CheckInstalled() ? "Запуск Zapret..." : "Скачивание Zapret (bol-van)...";
            }
            Notify();

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    if (!CheckInstalled())
                        DownloadBundleBlocking();

                    EnsureHostlists();

                    // Stop Smart VPN if running so TUN and WinDivert never conflict
                    if (beforeStartStopVpn != null)
                    {
                        try { beforeStartStopVpn(); } catch { }
                        Thread.Sleep(350);
                    }

                    StopProcessOnly(false);

                    string args = BuildWinwsArgs(_preset);
                    var psi = new ProcessStartInfo
                    {
                        FileName = WinwsExe,
                        Arguments = args,
                        WorkingDirectory = ZapretDir,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        WindowStyle = ProcessWindowStyle.Hidden,
                        RedirectStandardError = true,
                        RedirectStandardOutput = true
                    };

                    var p = Process.Start(psi);
                    if (p == null) throw new Exception("Не удалось запустить winws.exe");

                    var errBuf = new StringBuilder();
                    p.ErrorDataReceived += (s, e) =>
                    {
                        if (!string.IsNullOrEmpty(e.Data) && errBuf.Length < 600)
                            errBuf.AppendLine(e.Data);
                    };
                    p.BeginErrorReadLine();
                    p.BeginOutputReadLine();

                    Thread.Sleep(650);
                    if (p.HasExited)
                    {
                        string detail = errBuf.ToString().Trim();
                        if (string.IsNullOrEmpty(detail))
                            detail = "winws.exe завершился сразу (код " + p.ExitCode + " — проверьте Defender/права администратора)";
                        try { p.Dispose(); } catch { }
                        throw new Exception(detail);
                    }

                    lock (_lock) { _proc = p; }
                    _isRunning = true;
                    _statusText = "Активен • " + GetPresetShortName(_preset) + " (без VPN)";
                }
                catch (Exception ex)
                {
                    _isRunning = false;
                    _lastError = ex.Message;
                    _statusText = "Ошибка Zapret: " + ex.Message;
                }
                finally
                {
                    _isBusy = false;
                    Notify();
                }
            });
        }

        public void StopAsync()
        {
            lock (_lock)
            {
                if (_isBusy) return;
                _isBusy = true;
                _statusText = "Остановка Zapret и выгрузка WinDivert...";
            }
            Notify();

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    StopProcessOnly(true);
                    _isRunning = false;
                    _lastError = "";
                    _statusText = CheckInstalled() ? "Выключен (драйвер выгружен)" : "Не установлен";
                }
                catch (Exception ex)
                {
                    _lastError = ex.Message;
                }
                finally
                {
                    _isBusy = false;
                    Notify();
                }
            });
        }

        public void StopImmediate()
        {
            _isRunning = false;
            StopProcessOnly(true);
            _statusText = CheckInstalled() ? "Выключен (драйвер выгружен)" : "Не установлен";
            Notify();
        }

        public void StopForShutdown()
        {
            _shuttingDown = true;
            _stop = true;
            _isRunning = false;
            // Never spawn sc.exe during Windows shutdown (fails with 0xc0000142);
            // killing winws.exe is instant and OS unloads WinDivert64.sys cleanly.
            StopProcessOnly(false);
        }

        public void ApplyPresetChange()
        {
            if (_isRunning && !_isBusy)
                StartAsync(null);
            else
                Notify();
        }

        public void UninstallAsync()
        {
            lock (_lock)
            {
                if (_isBusy) return;
                _isBusy = true;
                _statusText = "Удаление Zapret и WinDivert...";
            }
            Notify();

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    StopProcessOnly(true);
                    RunHidden("sc.exe", "delete WinDivert", 2500);
                    RunHidden("sc.exe", "delete WinDivert14", 2500);
                    Thread.Sleep(300);
                    if (Directory.Exists(ZapretDir))
                    {
                        foreach (var f in Directory.GetFiles(ZapretDir))
                        {
                            try { File.Delete(f); } catch { }
                        }
                    }
                    _isRunning = false;
                    _lastError = "";
                    _statusText = "Удалён (0 драйверов в системе)";
                }
                catch (Exception ex)
                {
                    _lastError = ex.Message;
                    _statusText = "Ошибка удаления: " + ex.Message;
                }
                finally
                {
                    _isBusy = false;
                    Notify();
                }
            });
        }

        private void DownloadBundleBlocking()
        {
            Directory.CreateDirectory(ZapretDir);
            var files = new[]
            {
                new KeyValuePair<string, string>("winws.exe", WinwsExe),
                new KeyValuePair<string, string>("cygwin1.dll", CygwinDll),
                new KeyValuePair<string, string>("WinDivert.dll", WinDivertDll),
                new KeyValuePair<string, string>("WinDivert64.sys", WinDivertSys),
                new KeyValuePair<string, string>("files/quic_initial_www_google_com.bin", QuicBin)
            };

            // Use local DeskLite VPN proxy if open (faster / resilient against GitHub throttling)
            IWebProxy proxy = IsPortOpen(10808) ? new WebProxy("http://127.0.0.1:10808") : null;

            int done = 0;
            foreach (var kv in files)
            {
                _statusText = "Скачивание Zapret (" + (++done) + "/" + files.Length + "): " + Path.GetFileName(kv.Value) + "...";
                Notify();

                string url = BUNDLE_RAW_BASE + kv.Key;
                string tmp = kv.Value + ".dl";
                try
                {
                    var req = (HttpWebRequest)WebRequest.Create(url);
                    req.Method = "GET";
                    req.Timeout = 25000;
                    req.ReadWriteTimeout = 45000;
                    req.UserAgent = "DeskLite-Zapret/2.2";
                    if (proxy != null) req.Proxy = proxy;

                    using (var resp = (HttpWebResponse)req.GetResponse())
                    using (var s = resp.GetResponseStream())
                    using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                        s.CopyTo(fs);

                    if (File.Exists(kv.Value)) File.Delete(kv.Value);
                    File.Move(tmp, kv.Value);
                }
                catch (Exception ex)
                {
                    try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                    throw new Exception("Не удалось скачать " + Path.GetFileName(kv.Value) + ": " + ex.Message);
                }
            }
        }

        private static void EnsureHostlists()
        {
            string discordDomains =
                "discord.com\n" +
                "discord.gg\n" +
                "discordapp.com\n" +
                "discordapp.net\n" +
                "discord.media\n" +
                "discordcdn.com\n" +
                "discordstatus.com\n" +
                "dis.gd\n" +
                "discord.co\n" +
                "discord.new\n" +
                "discord.gift\n" +
                "discord.gifts\n" +
                "discord.app\n" +
                "gateway.discord.gg\n" +
                "cdn.discordapp.com\n" +
                "media.discordapp.net\n" +
                "images-ext-1.discordapp.net\n" +
                "images-ext-2.discordapp.net\n";

            string generalDomains =
                discordDomains +
                "youtube.com\n" +
                "youtu.be\n" +
                "googlevideo.com\n" +
                "ytimg.com\n" +
                "ggpht.com\n" +
                "yt3.ggpht.com\n" +
                "youtube-nocookie.com\n" +
                "youtubei.googleapis.com\n" +
                "googleusercontent.com\n" +
                "cloudflare-ech.com\n" +
                "workers.dev\n" +
                "pages.dev\n";

            File.WriteAllText(HostlistDiscord, discordDomains, new UTF8Encoding(false));
            File.WriteAllText(HostlistGeneral, generalDomains, new UTF8Encoding(false));
        }

        private static string BuildWinwsArgs(int preset)
        {
            string qbin = "\"" + QuicBin + "\"";
            string hlGen = "\"" + HostlistGeneral + "\"";
            string hlDsc = "\"" + HostlistDiscord + "\"";

            // Preset 3: Discord ONLY (chat + media + WebRTC UDP voice) — zero touch on YouTube or other apps
            if (preset == 3)
            {
                return
                    "--wf-tcp=443,2053,2083,2087,2096,8443 --wf-udp=443,19294-19344,50000-50100 " +
                    "--filter-udp=19294-19344,50000-50100 --filter-l7=discord,stun --dpi-desync=fake --dpi-desync-repeats=6 --new " +
                    "--filter-udp=443 --hostlist=" + hlDsc + " --dpi-desync=fake --dpi-desync-repeats=6 --dpi-desync-fake-quic=" + qbin + " --new " +
                    "--filter-tcp=443,2053,2083,2087,2096,8443 --hostlist=" + hlDsc + " --dpi-desync=fake,multidisorder --dpi-desync-split-pos=1,midsld --dpi-desync-repeats=6 --dpi-desync-fooling=badseq,md5sig --dpi-desync-fake-tls-mod=rnd,dupsid,sni=www.google.com";
            }

            // Preset 1: ALT 1 — multidisorder + badseq,md5sig (best for Rostelecom / MTS / Megafon)
            if (preset == 1)
            {
                return
                    "--wf-tcp=80,443,2053,2083,2087,2096,8443 --wf-udp=443,19294-19344,50000-50100 " +
                    "--filter-udp=19294-19344,50000-50100 --filter-l7=discord,stun --dpi-desync=fake --dpi-desync-repeats=6 --new " +
                    "--filter-udp=443 --hostlist=" + hlGen + " --dpi-desync=fake --dpi-desync-repeats=6 --dpi-desync-fake-quic=" + qbin + " --new " +
                    "--filter-tcp=80,443,2053,2083,2087,2096,8443 --hostlist=" + hlGen + " --dpi-desync=fake,multidisorder --dpi-desync-split-pos=1,midsld --dpi-desync-repeats=8 --dpi-desync-fooling=badseq,md5sig --dpi-desync-fake-tls-mod=rnd,dupsid,sni=www.google.com";
            }

            // Preset 2: ALT 2 — fakedsplit + autottl=2 (best when badseq/md5sig is filtered by ISP)
            if (preset == 2)
            {
                return
                    "--wf-tcp=80,443,2053,2083,2087,2096,8443 --wf-udp=443,19294-19344,50000-50100 " +
                    "--filter-udp=19294-19344,50000-50100 --filter-l7=discord,stun --dpi-desync=fake --dpi-desync-repeats=6 --new " +
                    "--filter-udp=443 --hostlist=" + hlGen + " --dpi-desync=fake --dpi-desync-repeats=6 --dpi-desync-fake-quic=" + qbin + " --new " +
                    "--filter-tcp=80,443,2053,2083,2087,2096,8443 --hostlist=" + hlGen + " --dpi-desync=fake,fakedsplit --dpi-desync-split-pos=midsld --dpi-desync-autottl=2 --dpi-desync-repeats=6 --dpi-desync-fooling=badseq --dpi-desync-fake-tls-mod=rnd,dupsid,sni=www.google.com";
            }

            // Preset 0 (default): Universal multisplit + fake TLS/UDP
            return
                "--wf-tcp=80,443,2053,2083,2087,2096,8443 --wf-udp=443,19294-19344,50000-50100 " +
                "--filter-udp=19294-19344,50000-50100 --filter-l7=discord,stun --dpi-desync=fake --dpi-desync-repeats=6 --new " +
                "--filter-udp=443 --hostlist=" + hlGen + " --dpi-desync=fake --dpi-desync-repeats=6 --dpi-desync-fake-quic=" + qbin + " --new " +
                "--filter-tcp=80,443,2053,2083,2087,2096,8443 --hostlist=" + hlGen + " --dpi-desync=fake,multisplit --dpi-desync-split-pos=1,midsld --dpi-desync-repeats=6 --dpi-desync-fooling=badseq --dpi-desync-fake-tls-mod=rnd,dupsid,sni=www.google.com";
        }

        public static string GetPresetShortName(int preset)
        {
            switch (preset)
            {
                case 1: return "ALT 1 (Multidisorder)";
                case 2: return "ALT 2 (Fakedsplit TTL)";
                case 3: return "Только Discord";
                default: return "Универсальный";
            }
        }

        private void StopProcessOnly(bool stopDriverService)
        {
            Process p;
            lock (_lock) { p = _proc; _proc = null; }
            if (p != null)
            {
                try { if (!p.HasExited) p.Kill(); } catch { }
                try { p.WaitForExit(1500); } catch { }
                try { p.Dispose(); } catch { }
            }

            try
            {
                foreach (var old in Process.GetProcessesByName("winws"))
                {
                    try
                    {
                        string path = old.MainModule != null ? old.MainModule.FileName : "";
                        if (!string.IsNullOrEmpty(path) && path.IndexOf("DeskLite", StringComparison.OrdinalIgnoreCase) >= 0)
                            old.Kill();
                    }
                    catch { }
                }
            }
            catch { }

            if (stopDriverService)
            {
                // Unload WinDivert kernel driver cleanly so anti-cheats never see a lingering driver
                RunHidden("sc.exe", "stop WinDivert", 2500);
                RunHidden("sc.exe", "stop WinDivert14", 2500);
            }
        }

        private void WatchLoop()
        {
            while (!_stop)
            {
                try
                {
                    if (_isRunning && !_isBusy)
                    {
                        bool exited;
                        lock (_lock) { exited = (_proc == null || _proc.HasExited); }
                        if (exited)
                        {
                            _isRunning = false;
                            _statusText = "Zapret остановлен";
                            Notify();
                        }
                    }
                }
                catch { }
                Thread.Sleep(2500);
            }
        }

        private static bool IsPortOpen(int port)
        {
            try
            {
                using (var tc = new TcpClient())
                {
                    var ar = tc.BeginConnect("127.0.0.1", port, null, null);
                    if (ar.AsyncWaitHandle.WaitOne(180))
                    {
                        tc.EndConnect(ar);
                        return true;
                    }
                }
            }
            catch { }
            return false;
        }

        private static void RunHidden(string exe, string args, int timeoutMs)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = exe,
                    Arguments = args,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };
                using (var p = Process.Start(psi))
                {
                    if (p != null) p.WaitForExit(timeoutMs);
                }
            }
            catch { }
        }

        private void Notify()
        {
            var cb = StateChanged;
            if (cb != null) { try { cb(); } catch { } }
        }

        public void Dispose()
        {
            _stop = true;
            StopProcessOnly(!_shuttingDown && !Environment.HasShutdownStarted);
            try { if (_watchThread != null) _watchThread.Join(600); } catch { }
        }
    }
}
