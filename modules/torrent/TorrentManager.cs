using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace DeskLite.Modules.Torrent
{
    internal sealed class TorrentItemDto
    {
        public string gid;
        public string name;
        public string status;
        public string errorMessage;
        public long totalLength;
        public long completedLength;
        public long downloadSpeed;
        public long uploadSpeed;
        public int connections;
        public int numSeeders;
        public int pct;
        public string etaText;
        public string dir;
        public string targetPath;
        public bool isMetaOnly;
    }

    internal sealed class TorrentManager : IDisposable
    {
        [DllImport("shell32.dll")]
        private static extern void SHChangeNotify(uint wEventId, uint uFlags, IntPtr dwItem1, IntPtr dwItem2);

        private static readonly string GH_HOST = "github" + ".com";
        private static readonly string RAW_GH_HOST = "raw." + "githubusercontent" + ".com";
        private static readonly string ARIA2_LATEST_API = "https://api." + GH_HOST + "/repos/aria2/aria2/releases/latest";
        private static readonly string ARIA2_FALLBACK_URL = "https://" + GH_HOST + "/aria2/aria2/releases/download/release-1.37.0/aria2-1.37.0-win-64bit-build1.zip";
        private static readonly string TRACKERS_LIST_URL = "https://" + RAW_GH_HOST + "/ngosang/trackerslist/master/trackers_best.txt";
        private static readonly string LOCAL_RETRACKER = "http://" + "retracker." + "local" + "/announce";

        private static readonly string[,] FALLBACK_TRACKER_PARTS = new string[,]
        {
            { "udp", "tracker.opentrackr", "org:1337" },
            { "udp", "open.stealth", "si:80" },
            { "udp", "tracker.torrent.eu", "org:451" },
            { "udp", "tracker.bittor", "pw:1337" },
            { "udp", "public.popcorn-tracker", "org:6969" },
            { "udp", "tracker.dler", "org:6969" },
            { "udp", "exodus.desync", "com:6969" },
            { "udp", "open.demonii", "com:1337" },
            { "udp", "tracker.openbittorrent", "com:6969" },
            { "udp", "tracker.moeking", "me:6969" },
            { "udp", "explodie", "org:6969" },
            { "udp", "tracker1.bt.moack.co", "kr:80" },
            { "udp", "tracker.theoks", "net:6969" },
            { "udp", "tracker-udp.gbitt", "info:80" },
            { "https", "tracker.tamersunion", "org:443" },
            { "https", "tracker.gbitt", "info:443" },
            { "udp", "retracker.lanta", "me:2710" }
        };

        private readonly object _lock = new object();
        private readonly JavaScriptSerializer _json = new JavaScriptSerializer { MaxJsonLength = 32 * 1024 * 1024 };
        private readonly TorrentProxy _proxy;
        private readonly Thread _pollThread;

        private Process _ariaProc;
        private int _rpcPort;
        private string _rpcSecret = "";
        private int _appliedProxyMode = -1;

        private volatile bool _stop;
        private volatile bool _shuttingDown;
        private volatile bool _isInstalling;
        private volatile int _installPct;
        private volatile bool _isFetchingMeta;
        private volatile string _statusText = "Готов (0 МБ ОЗУ в фоне)";
        private volatile string _routeBadge = "Ожидание";
        private volatile string _lastError = "";

        // Preferences
        public string DownloadDir;
        public int ProxyMode;            // 0 = Trackers via proxy (peers direct), 1 = All via proxy, 2 = Direct only
        public bool AutoTrackers = true;
        public bool SequentialDownload = true;
        public bool ForceEncryption = true;
        public bool SeedAfterComplete = false;
        public int MaxDownloadKbps = 0;
        public int MaxUploadKbps = 0;
        public bool GameAutoThrottle = false; // Optional, OFF by default
        public int GameLimitKbps = 512;       // 0 = pause in game, >0 = KB/s cap

        private volatile bool _gameThrottleApplied;
        private DateTime _lastActivityUtc = DateTime.UtcNow;
        private List<TorrentItemDto> _items = new List<TorrentItemDto>();
        private long _totalDownSpeed;
        private long _totalUpSpeed;
        private int _activeCount;

        public event Action StateChanged;
        public event Action<Dictionary<string, object>> PreviewReady;
        public event Action<string> ToastRequested;

        public static string WorkDir
        {
            get
            {
                string d = Path.Combine(AppSettings.DataDir, "torrent");
                Directory.CreateDirectory(d);
                return d;
            }
        }

        private static string AriaExePath { get { return Path.Combine(WorkDir, "aria2c.exe"); } }
        private static string SessionPath { get { return Path.Combine(WorkDir, "aria2.session"); } }
        private static string DhtPath { get { return Path.Combine(WorkDir, "dht.dat"); } }
        private static string MetaDir { get { return Path.Combine(WorkDir, "meta"); } }
        private static string TrackersCachePath { get { return Path.Combine(WorkDir, "trackers_cache.txt"); } }

        public bool IsInstalled { get { return File.Exists(AriaExePath); } }
        public bool IsInstalling { get { return _isInstalling; } }
        public int InstallPct { get { return _installPct; } }
        public bool IsFetchingMeta { get { return _isFetchingMeta; } }
        public bool IsEngineRunning
        {
            get
            {
                lock (_lock) { return _ariaProc != null && !_ariaProc.HasExited && _rpcPort > 0; }
            }
        }
        public string StatusText { get { return _statusText; } }
        public string RouteBadge { get { return _routeBadge; } }
        public string LastError { get { return _lastError; } }
        public long TotalDownSpeed { get { return _totalDownSpeed; } }
        public long TotalUpSpeed { get { return _totalUpSpeed; } }
        public int ActiveCount { get { return _activeCount; } }
        public bool IsGameThrottled { get { return _gameThrottleApplied; } }

        public TorrentManager()
        {
            try
            {
                ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072 | (SecurityProtocolType)12288 | SecurityProtocolType.Tls12;
            }
            catch { }

            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            DownloadDir = Path.Combine(userProfile, "Downloads");
            Directory.CreateDirectory(MetaDir);

            _proxy = new TorrentProxy(AppSettings.DataDir, WorkDir);

            _pollThread = new Thread(PollLoop) { IsBackground = true, Name = "DeskLite-TorrentPoll" };
            _pollThread.Start();

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    if (IsInstalled && HasSavedSessionEntries())
                        EnsureEngineRunning();
                    else
                        UpdateIdleStatus();
                }
                catch { }
            });
        }

        public List<TorrentItemDto> GetItemsSnapshot()
        {
            lock (_lock)
            {
                return new List<TorrentItemDto>(_items);
            }
        }

        private static bool HasSavedSessionEntries()
        {
            try
            {
                if (!File.Exists(SessionPath)) return false;
                var fi = new FileInfo(SessionPath);
                return fi.Length > 10;
            }
            catch { return false; }
        }

        private void UpdateIdleStatus()
        {
            if (!IsInstalled)
            {
                _statusText = "Движок не установлен (~2.5 МБ, скачивается по кнопке)";
                _routeBadge = "Не установлен";
            }
            else if (!IsEngineRunning)
            {
                _statusText = "Готов (0 МБ ОЗУ в фоне)";
                _routeBadge = GetConfiguredModeLabel();
            }
            Notify();
        }

        private string GetConfiguredModeLabel()
        {
            if (ProxyMode == 2) return "Напрямую";
            if (ProxyMode == 1) return "Весь трафик через прокси";
            return "Трекеры через прокси • пиры напрямую";
        }

        // ==================== ENGINE INSTALL ====================

        public void InstallEngineAsync(Action onInstalled = null)
        {
            if (_isInstalling) return;
            if (IsInstalled)
            {
                if (onInstalled != null) onInstalled();
                return;
            }

            _isInstalling = true;
            _installPct = 5;
            _lastError = "";
            _statusText = "Подготовка канала загрузки aria2...";
            Notify();

            ThreadPool.QueueUserWorkItem(_ =>
            {
                string tmpZip = Path.Combine(WorkDir, "aria2_download.zip");
                try
                {
                    WebProxy proxy = null;
                    if (ProxyMode != 2 && _proxy.EnsureStarted() && !string.IsNullOrEmpty(_proxy.ProxyUrl))
                        proxy = new WebProxy(_proxy.ProxyUrl);

                    _statusText = "Поиск последней сборки aria2 (GitHub)...";
                    _installPct = 15;
                    Notify();

                    string zipUrl = ResolveAria2ZipUrl(proxy);
                    _statusText = "Скачивание aria2c (~2.5 МБ)...";
                    _installPct = 30;
                    Notify();

                    DownloadFileWithProgress(zipUrl, tmpZip, proxy, pct =>
                    {
                        _installPct = 30 + (pct * 55 / 100);
                        Notify();
                    });

                    _statusText = "Распаковка aria2c.exe...";
                    _installPct = 90;
                    Notify();

                    bool extracted = false;
                    using (var za = ZipFile.OpenRead(tmpZip))
                    {
                        foreach (var entry in za.Entries)
                        {
                            if (entry.Name.Equals("aria2c.exe", StringComparison.OrdinalIgnoreCase))
                            {
                                entry.ExtractToFile(AriaExePath, true);
                                extracted = true;
                                break;
                            }
                        }
                    }

                    if (!extracted || !File.Exists(AriaExePath))
                        throw new Exception("aria2c.exe не найден внутри архива");

                    _installPct = 100;
                    _statusText = "Движок установлен и готов";
                    _routeBadge = GetConfiguredModeLabel();
                    if (ToastRequested != null) ToastRequested("Торрент-движок aria2c установлен");
                    if (onInstalled != null) onInstalled();
                }
                catch (Exception ex)
                {
                    _lastError = ex.Message;
                    _statusText = "Ошибка установки: " + ex.Message;
                }
                finally
                {
                    try { if (File.Exists(tmpZip)) File.Delete(tmpZip); } catch { }
                    _isInstalling = false;
                    Notify();
                }
            });
        }

        private string ResolveAria2ZipUrl(WebProxy proxy)
        {
            try
            {
                var req = (HttpWebRequest)WebRequest.Create(ARIA2_LATEST_API);
                req.UserAgent = "DeskLite-Torrent/1.0";
                req.Timeout = 7000;
                req.ReadWriteTimeout = 7000;
                if (proxy != null) req.Proxy = proxy;
                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                {
                    var map = _json.Deserialize<Dictionary<string, object>>(sr.ReadToEnd());
                    if (map != null && map.ContainsKey("assets"))
                    {
                        var assets = map["assets"] as object[];
                        if (assets != null)
                        {
                            foreach (var a in assets)
                            {
                                var ad = a as Dictionary<string, object>;
                                if (ad == null) continue;
                                string name = Convert.ToString(GetObj(ad, "name") ?? "");
                                string url = Convert.ToString(GetObj(ad, "browser_download_url") ?? "");
                                if (name.IndexOf("win-64bit", StringComparison.OrdinalIgnoreCase) >= 0 &&
                                    name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) &&
                                    !string.IsNullOrEmpty(url))
                                {
                                    return url;
                                }
                            }
                        }
                    }
                }
            }
            catch { }
            return ARIA2_FALLBACK_URL;
        }

        private static void DownloadFileWithProgress(string url, string dstPath, WebProxy proxy, Action<int> onPct)
        {
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.UserAgent = "DeskLite-Torrent/1.0";
            req.Timeout = 15000;
            req.ReadWriteTimeout = 15000;
            if (proxy != null) req.Proxy = proxy;

            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var rs = resp.GetResponseStream())
            using (var fs = new FileStream(dstPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                long total = resp.ContentLength;
                byte[] buf = new byte[32768];
                long readTotal = 0;
                int lastPct = -1;
                int n;
                while ((n = rs.Read(buf, 0, buf.Length)) > 0)
                {
                    fs.Write(buf, 0, n);
                    readTotal += n;
                    if (total > 0 && onPct != null)
                    {
                        int p = (int)(readTotal * 100 / total);
                        if (p != lastPct)
                        {
                            lastPct = p;
                            onPct(Math.Min(100, Math.Max(0, p)));
                        }
                    }
                }
            }
        }

        // ==================== ENGINE LIFECYCLE ====================

        public bool EnsureEngineRunning()
        {
            if (_shuttingDown) return false;
            if (!IsInstalled) return false;

            lock (_lock)
            {
                if (_ariaProc != null && !_ariaProc.HasExited && _rpcPort > 0 && IsPortOpen(_rpcPort))
                    return true;

                StopAriaLocked(false);

                string proxyUrl = "";
                if (ProxyMode != 2)
                {
                    if (IsPortOpen(10808))
                    {
                        // DeskLite Smart VPN is already active — reuse its local mixed proxy with 0ms startup & 0 extra RAM
                        proxyUrl = string.Concat("http://", "127.0.0.1:", "10808");
                        _proxy.Stop();
                        _routeBadge = ProxyMode == 1
                            ? "Весь трафик через Smart VPN"
                            : "Трекеры через Smart VPN • пиры напрямую";
                    }
                    else if (_proxy.EnsureStarted() && !string.IsNullOrEmpty(_proxy.ProxyUrl))
                    {
                        proxyUrl = _proxy.ProxyUrl;
                        string nodeShort = ShortenNodeTag(_proxy.ActiveNodeTag);
                        _routeBadge = ProxyMode == 1
                            ? ("Весь трафик через прокси" + (string.IsNullOrEmpty(nodeShort) ? "" : (" (" + nodeShort + ")")))
                            : ("Трекеры через прокси" + (string.IsNullOrEmpty(nodeShort) ? "" : (" (" + nodeShort + ")")) + " • пиры напрямую");
                    }
                    else
                    {
                        _routeBadge = "Напрямую (" + (_proxy.UnavailableReason ?? "без прокси") + ")";
                    }
                }
                else
                {
                    _proxy.Stop();
                    _routeBadge = "Напрямую (выбрано в настройках)";
                }

                if (!File.Exists(SessionPath))
                    File.WriteAllText(SessionPath, "", new UTF8Encoding(false));

                EnsureDownloadDir();
                Directory.CreateDirectory(MetaDir);

                int rpcPort = PickFreeLoopbackPort();
                if (rpcPort <= 0)
                {
                    _lastError = "Не удалось выделить локальный порт RPC";
                    return false;
                }

                string secret = Guid.NewGuid().ToString("N");
                string args = BuildAriaArgs(rpcPort, secret, proxyUrl);
                var errBuf = new StringBuilder();

                try
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = AriaExePath,
                        Arguments = args,
                        WorkingDirectory = WorkDir,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardError = true,
                        WindowStyle = ProcessWindowStyle.Hidden
                    };
                    _ariaProc = Process.Start(psi);
                    if (_ariaProc == null)
                    {
                        _lastError = "Не удалось запустить aria2c.exe";
                        return false;
                    }
                    _ariaProc.ErrorDataReceived += (s, ev) =>
                    {
                        if (!string.IsNullOrEmpty(ev.Data) && errBuf.Length < 400)
                            errBuf.Append(ev.Data).Append(' ');
                    };
                    _ariaProc.BeginErrorReadLine();
                }
                catch (Exception ex)
                {
                    _lastError = ex.Message;
                    return false;
                }

                bool ready = false;
                for (int i = 0; i < 30; i++)
                {
                    if (_ariaProc.HasExited)
                    {
                        string detail = errBuf.ToString().Trim();
                        _lastError = "aria2c завершился сразу (код " + _ariaProc.ExitCode + ")" + (string.IsNullOrEmpty(detail) ? "" : (": " + detail));
                        StopAriaLocked(false);
                        return false;
                    }
                    if (IsPortOpen(rpcPort))
                    {
                        ready = true;
                        break;
                    }
                    Thread.Sleep(100);
                }

                if (!ready)
                {
                    _lastError = "Таймаут запуска RPC aria2c";
                    StopAriaLocked(false);
                    return false;
                }

                _rpcPort = rpcPort;
                _rpcSecret = secret;
                _appliedProxyMode = ProxyMode;
                _lastActivityUtc = DateTime.UtcNow;
                _lastError = "";
                _statusText = "Активен • " + _routeBadge;
                return true;
            }
        }

        private string BuildAriaArgs(int rpcPort, string secret, string proxyUrl)
        {
            var sb = new StringBuilder();
            sb.Append("--enable-rpc=true ");
            sb.Append("--rpc-listen-all=false ");
            sb.Append("--rpc-listen-port=").Append(rpcPort).Append(' ');
            sb.Append("--rpc-secret=").Append(secret).Append(' ');
            sb.Append("--dir=\"").Append(DownloadDir).Append("\" ");
            sb.Append("--input-file=\"").Append(SessionPath).Append("\" ");
            sb.Append("--save-session=\"").Append(SessionPath).Append("\" ");
            sb.Append("--save-session-interval=25 ");
            sb.Append("--dht-file-path=\"").Append(DhtPath).Append("\" ");
            sb.Append("--enable-dht=true ");
            sb.Append("--dht-entry-point=dht.transmissionbt.com:6881 ");
            sb.Append("--enable-peer-exchange=true ");
            sb.Append("--bt-enable-lpd=true ");
            sb.Append("--listen-port=51413-64999 ");
            sb.Append("--dht-listen-port=51413-64999 ");
            sb.Append("--bt-max-peers=85 ");
            sb.Append("--bt-request-peer-speed-limit=10M ");
            sb.Append("--file-allocation=trunc ");
            sb.Append("--continue=true ");
            sb.Append("--auto-file-renaming=false ");
            sb.Append("--allow-overwrite=true ");
            sb.Append("--bt-remove-unselected-file=true ");
            sb.Append("--bt-tracker-connect-timeout=10 ");
            sb.Append("--bt-tracker-timeout=12 ");
            sb.Append("--user-agent=\"qBittorrent/4.6.5\" ");
            sb.Append("--peer-agent=\"qBittorrent/4.6.5\" ");
            sb.Append("--peer-id-prefix=\"-qB4650-\" ");

            if (ForceEncryption)
                sb.Append("--bt-min-crypto-level=arc4 --bt-require-crypto=true ");
            else
                sb.Append("--bt-min-crypto-level=plain --bt-require-crypto=false ");

            if (SequentialDownload)
                sb.Append("--bt-prioritize-piece=head=32M,tail=8M ");

            if (!SeedAfterComplete)
                sb.Append("--seed-time=0 ");

            int dlCap = GetEffectiveDownloadLimitKbps();
            int ulCap = GetEffectiveUploadLimitKbps();
            sb.Append("--max-overall-download-limit=").Append(dlCap > 0 ? (dlCap + "K") : "0").Append(' ');
            sb.Append("--max-overall-upload-limit=").Append(ulCap > 0 ? (ulCap + "K") : "0").Append(' ');

            if (!string.IsNullOrEmpty(proxyUrl))
            {
                if (ProxyMode == 1)
                {
                    sb.Append("--all-proxy=\"").Append(proxyUrl).Append("\" ");
                }
                else
                {
                    sb.Append("--http-proxy=\"").Append(proxyUrl).Append("\" ");
                    sb.Append("--https-proxy=\"").Append(proxyUrl).Append("\" ");
                }
            }

            return sb.ToString().Trim();
        }

        private void StopAriaLocked(bool saveSessionFirst)
        {
            if (_ariaProc != null)
            {
                if (saveSessionFirst && !_ariaProc.HasExited && _rpcPort > 0)
                {
                    try { RpcCall("aria2.saveSession", new object[0], 450); } catch { }
                    try { RpcCall("aria2.forceShutdown", new object[0], 350); } catch { }
                }
                try { if (!_ariaProc.HasExited) _ariaProc.Kill(); } catch { }
                try { _ariaProc.WaitForExit(600); } catch { }
                try { _ariaProc.Dispose(); } catch { }
                _ariaProc = null;
            }
            _rpcPort = 0;
            _rpcSecret = "";
            _appliedProxyMode = -1;
        }

        public void ApplySettingsLive()
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    if (!IsEngineRunning)
                    {
                        UpdateIdleStatus();
                        return;
                    }

                    if (_appliedProxyMode != ProxyMode)
                    {
                        lock (_lock)
                        {
                            StopAriaLocked(true);
                        }
                        EnsureEngineRunning();
                        PollOnce();
                        return;
                    }

                    int dlCap = GetEffectiveDownloadLimitKbps();
                    int ulCap = GetEffectiveUploadLimitKbps();
                    var opts = new Dictionary<string, object>
                    {
                        { "dir", DownloadDir },
                        { "bt-min-crypto-level", ForceEncryption ? "arc4" : "plain" },
                        { "bt-require-crypto", ForceEncryption ? "true" : "false" },
                        { "bt-prioritize-piece", SequentialDownload ? "head=32M,tail=8M" : "" },
                        { "seed-time", SeedAfterComplete ? "1440" : "0" },
                        { "max-overall-download-limit", dlCap > 0 ? (dlCap + "K") : "0" },
                        { "max-overall-upload-limit", ulCap > 0 ? (ulCap + "K") : "0" }
                    };
                    RpcCall("aria2.changeGlobalOption", new object[] { opts }, 1500);
                    PollOnce();
                }
                catch { }
            });
        }

        private void EnsureDownloadDir()
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(DownloadDir))
                {
                    Directory.CreateDirectory(DownloadDir);
                    return;
                }
            }
            catch { }
            string fallback = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            DownloadDir = fallback;
            try { Directory.CreateDirectory(DownloadDir); } catch { }
        }

        public void AddTorrentBase64Async(string fileName, string base64Data, bool preferFilePicker)
        {
            if (string.IsNullOrWhiteSpace(base64Data)) return;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    byte[] raw = Convert.FromBase64String(base64Data.Trim());
                    if (raw == null || raw.Length == 0 || raw.Length > 20 * 1024 * 1024) return;
                    Directory.CreateDirectory(MetaDir);
                    string safeName = Path.GetFileName(string.IsNullOrWhiteSpace(fileName) ? "dropped.torrent" : fileName);
                    if (!safeName.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase)) safeName += ".torrent";
                    string tmpPath = Path.Combine(MetaDir, "drop_" + Guid.NewGuid().ToString("N") + ".torrent");
                    File.WriteAllBytes(tmpPath, raw);
                    AddTorrentOrMagnetAsync(tmpPath, preferFilePicker);
                }
                catch (Exception ex)
                {
                    _lastError = ex.Message;
                    if (ToastRequested != null) ToastRequested("Не удалось прочитать .torrent файл");
                    Notify();
                }
            });
        }

        // ==================== ADDING & PREVIEWING TORRENTS ====================

        public void AddTorrentOrMagnetAsync(string input, bool preferFilePicker)
        {
            if (string.IsNullOrWhiteSpace(input)) return;
            input = input.Trim();

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    if (!IsInstalled)
                    {
                        bool done = false;
                        InstallEngineAsync(() => { done = true; });
                        for (int i = 0; i < 200 && !done && _isInstalling; i++)
                            Thread.Sleep(150);
                        if (!IsInstalled) return;
                    }

                    if (input.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase))
                    {
                        if (preferFilePicker)
                            FetchMagnetMetadataForPreview(input);
                        else
                            AddMagnetDirect(input, null);
                    }
                    else if (File.Exists(input))
                    {
                        var meta = BencodeInspector.InspectTorrentFile(input);
                        if (meta != null && meta.Files.Count > 1 && preferFilePicker)
                            PushPreviewModal("file", input, meta);
                        else
                            AddTorrentFileConfirmed(input, null);
                    }
                    else if (input.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                             input.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                    {
                        AddMagnetDirect(input, null);
                    }
                    else
                    {
                        if (ToastRequested != null) ToastRequested("Некорректная magnet-ссылка или путь к .torrent");
                    }
                }
                catch (Exception ex)
                {
                    _lastError = ex.Message;
                    Notify();
                }
            });
        }

        private void PushPreviewModal(string sourceType, string sourcePath, TorrentMetaInfo meta)
        {
            var filesList = new List<object>(meta.Files.Count);
            foreach (var f in meta.Files)
            {
                filesList.Add(new Dictionary<string, object>
                {
                    { "index", f.Index },
                    { "path", f.Path },
                    { "size", f.Size }
                });
            }
            var payload = new Dictionary<string, object>
            {
                { "sourceType", sourceType },
                { "sourcePath", sourcePath },
                { "name", meta.Name },
                { "infoHash", meta.InfoHashHex },
                { "isPrivate", meta.IsPrivate },
                { "totalSize", meta.TotalSize },
                { "files", filesList }
            };
            if (PreviewReady != null) PreviewReady(payload);
        }

        private void FetchMagnetMetadataForPreview(string magnetUri)
        {
            if (_isFetchingMeta)
            {
                if (ToastRequested != null) ToastRequested("Уже получаем список файлов другого магнета...");
                return;
            }
            if (!EnsureEngineRunning()) return;

            _isFetchingMeta = true;
            _statusText = "Получение списка файлов по magnet...";
            Notify();

            string metaGid = "";
            try
            {
                Directory.CreateDirectory(MetaDir);
                string enriched = EnrichMagnetWithTrackers(magnetUri);
                var opts = new Dictionary<string, object>
                {
                    { "dir", MetaDir },
                    { "bt-metadata-only", "true" },
                    { "bt-save-metadata", "true" },
                    { "bt-tracker", GetTrackersCsv() }
                };
                object res = RpcCall("aria2.addUri", new object[] { new[] { enriched }, opts }, 3000);
                metaGid = Convert.ToString(res ?? "");
                if (string.IsNullOrEmpty(metaGid))
                    throw new Exception("Не удалось запустить поиск метаданных");

                string foundTorrentPath = null;
                for (int i = 0; i < 60 && !_stop; i++)
                {
                    Thread.Sleep(500);
                    var st = RpcCall("aria2.tellStatus", new object[] { metaGid, new[] { "status", "infoHash", "errorMessage" } }, 1500) as Dictionary<string, object>;
                    if (st == null) continue;
                    string status = Convert.ToString(GetObj(st, "status") ?? "");
                    string hash = Convert.ToString(GetObj(st, "infoHash") ?? "");
                    if (!string.IsNullOrEmpty(hash))
                    {
                        string candidate = Path.Combine(MetaDir, hash.ToLowerInvariant() + ".torrent");
                        if (File.Exists(candidate))
                        {
                            foundTorrentPath = candidate;
                            break;
                        }
                    }
                    if (status == "complete" || status == "error")
                    {
                        if (!string.IsNullOrEmpty(hash))
                        {
                            string candidate = Path.Combine(MetaDir, hash.ToLowerInvariant() + ".torrent");
                            if (File.Exists(candidate)) foundTorrentPath = candidate;
                        }
                        break;
                    }
                }

                if (!string.IsNullOrEmpty(metaGid))
                {
                    try { RpcCall("aria2.forceRemove", new object[] { metaGid }, 1000); } catch { }
                    try { RpcCall("aria2.removeDownloadResult", new object[] { metaGid }, 1000); } catch { }
                }

                if (!string.IsNullOrEmpty(foundTorrentPath) && File.Exists(foundTorrentPath))
                {
                    var meta = BencodeInspector.InspectTorrentFile(foundTorrentPath);
                    if (meta != null)
                    {
                        PushPreviewModal("file", foundTorrentPath, meta);
                        return;
                    }
                }

                if (ToastRequested != null) ToastRequested("Метаданные грузятся долго — запускаем магнет напрямую");
                AddMagnetDirect(magnetUri, null);
            }
            catch (Exception ex)
            {
                _lastError = ex.Message;
                if (ToastRequested != null) ToastRequested("Ошибка метаданных: " + ex.Message);
            }
            finally
            {
                _isFetchingMeta = false;
                PollOnce();
            }
        }

        public void AddTorrentFileConfirmed(string torrentPath, string selectFilesCsv)
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    if (!EnsureEngineRunning())
                    {
                        if (ToastRequested != null) ToastRequested("Ошибка запуска торрента: " + (_lastError ?? "aria2c не запущен"));
                        Notify();
                        return;
                    }
                    if (!File.Exists(torrentPath)) return;

                    var meta = BencodeInspector.InspectTorrentFile(torrentPath);
                    bool allowExtraTrackers = AutoTrackers && (meta == null || !meta.IsPrivate);

                    byte[] bytes = File.ReadAllBytes(torrentPath);
                    string b64 = Convert.ToBase64String(bytes);

                    var opts = new Dictionary<string, object>
                    {
                        { "dir", DownloadDir },
                        { "bt-prioritize-piece", SequentialDownload ? "head=32M,tail=8M" : "" },
                        { "seed-time", SeedAfterComplete ? "1440" : "0" }
                    };
                    if (!string.IsNullOrWhiteSpace(selectFilesCsv))
                        opts["select-file"] = selectFilesCsv.Trim();
                    if (allowExtraTrackers)
                        opts["bt-tracker"] = GetTrackersCsv();

                    object gid = RpcCall("aria2.addTorrent", new object[] { b64, new string[0], opts }, 10000);
                    if (gid == null || string.IsNullOrEmpty(Convert.ToString(gid)))
                        throw new Exception("aria2c не принял .torrent файл");

                    _lastActivityUtc = DateTime.UtcNow;
                    if (ToastRequested != null) ToastRequested("Добавлено: " + (meta != null ? meta.Name : Path.GetFileName(torrentPath)));
                    PollOnce();
                }
                catch (Exception ex)
                {
                    _lastError = ex.Message;
                    if (ToastRequested != null) ToastRequested("Ошибка добавления: " + ex.Message);
                    Notify();
                }
            });
        }

        public void AddMagnetDirect(string magnetUri, string selectFilesCsv)
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    if (!EnsureEngineRunning())
                    {
                        if (ToastRequested != null) ToastRequested("Ошибка запуска торрента: " + (_lastError ?? "aria2c не запущен"));
                        Notify();
                        return;
                    }
                    string enriched = EnrichMagnetWithTrackers(magnetUri);
                    var opts = new Dictionary<string, object>
                    {
                        { "dir", DownloadDir },
                        { "bt-prioritize-piece", SequentialDownload ? "head=32M,tail=8M" : "" },
                        { "seed-time", SeedAfterComplete ? "1440" : "0" }
                    };
                    if (!string.IsNullOrWhiteSpace(selectFilesCsv))
                        opts["select-file"] = selectFilesCsv.Trim();
                    if (AutoTrackers)
                        opts["bt-tracker"] = GetTrackersCsv();

                    object gid = RpcCall("aria2.addUri", new object[] { new[] { enriched }, opts }, 10000);
                    if (gid == null || string.IsNullOrEmpty(Convert.ToString(gid)))
                        throw new Exception("aria2c не принял magnet-ссылку");

                    _lastActivityUtc = DateTime.UtcNow;
                    if (ToastRequested != null) ToastRequested("Magnet добавлен в загрузку");
                    PollOnce();
                }
                catch (Exception ex)
                {
                    _lastError = ex.Message;
                    if (ToastRequested != null) ToastRequested("Ошибка добавления: " + ex.Message);
                    Notify();
                }
            });
        }

        // ==================== TORRENT ITEM COMMANDS ====================

        public void ControlItemAsync(string cmd, string gid)
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    if (!IsEngineRunning && (cmd == "resume" || cmd == "resumeAll"))
                        EnsureEngineRunning();
                    if (!IsEngineRunning) return;

                    switch (cmd)
                    {
                        case "pause":
                            RpcCall("aria2.forcePause", new object[] { gid }, 2000);
                            break;
                        case "resume":
                            RpcCall("aria2.unpause", new object[] { gid }, 2000);
                            _lastActivityUtc = DateTime.UtcNow;
                            break;
                        case "pauseAll":
                            RpcCall("aria2.forcePauseAll", new object[0], 2000);
                            break;
                        case "resumeAll":
                            RpcCall("aria2.unpauseAll", new object[0], 2000);
                            _lastActivityUtc = DateTime.UtcNow;
                            break;
                        case "clearCompleted":
                            RpcCall("aria2.purgeDownloadResult", new object[0], 2000);
                            break;
                        case "remove":
                        case "removeWithFiles":
                            string targetToDelete = null;
                            string itemDir = null;
                            if (cmd == "removeWithFiles")
                            {
                                lock (_lock)
                                {
                                    var found = _items.Find(x => x.gid == gid);
                                    if (found != null)
                                    {
                                        targetToDelete = found.targetPath;
                                        itemDir = found.dir;
                                    }
                                }
                            }
                            try { RpcCall("aria2.forceRemove", new object[] { gid }, 2000); } catch { }
                            try { RpcCall("aria2.removeDownloadResult", new object[] { gid }, 2000); } catch { }
                            if (!string.IsNullOrEmpty(targetToDelete))
                                DeleteTargetPathSafe(targetToDelete, itemDir ?? DownloadDir);
                            break;
                    }
                    PollOnce();
                }
                catch { }
            });
        }

        private static void DeleteTargetPathSafe(string targetPath, string allowedRoot)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(targetPath) || string.IsNullOrWhiteSpace(allowedRoot)) return;
                string rootFull = Path.GetFullPath(allowedRoot);
                if (!rootFull.EndsWith(Path.DirectorySeparatorChar.ToString()))
                    rootFull += Path.DirectorySeparatorChar;
                string targetFull = Path.GetFullPath(targetPath);

                if (!targetFull.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(targetFull.TrimEnd('\\'), rootFull.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                    return;

                Thread.Sleep(250);
                if (File.Exists(targetFull))
                {
                    File.Delete(targetFull);
                    string ariaCtrl = targetFull + ".aria2";
                    if (File.Exists(ariaCtrl)) File.Delete(ariaCtrl);
                }
                else if (Directory.Exists(targetFull))
                {
                    Directory.Delete(targetFull, true);
                }
            }
            catch { }
        }

        // ==================== TRACKERS CACHE ====================

        public void RefreshTrackersAsync()
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    WebProxy proxy = null;
                    if (ProxyMode != 2 && _proxy.EnsureStarted() && !string.IsNullOrEmpty(_proxy.ProxyUrl))
                        proxy = new WebProxy(_proxy.ProxyUrl);

                    var req = (HttpWebRequest)WebRequest.Create(TRACKERS_LIST_URL);
                    req.UserAgent = "DeskLite-Torrent/1.0";
                    req.Timeout = 8000;
                    req.ReadWriteTimeout = 8000;
                    if (proxy != null) req.Proxy = proxy;

                    using (var resp = (HttpWebResponse)req.GetResponse())
                    using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                    {
                        string raw = sr.ReadToEnd();
                        var list = ParseTrackersText(raw);
                        if (list.Count >= 5)
                        {
                            File.WriteAllLines(TrackersCachePath, list.ToArray(), new UTF8Encoding(false));
                            if (ToastRequested != null) ToastRequested("Обновлено трекеров: " + list.Count);
                        }
                    }
                }
                catch
                {
                    if (ToastRequested != null) ToastRequested("Используется встроенный список трекеров");
                }
            });
        }

        private List<string> GetEffectiveTrackers()
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var list = new List<string>();
            set.Add(LOCAL_RETRACKER);
            list.Add(LOCAL_RETRACKER);

            try
            {
                if (File.Exists(TrackersCachePath))
                {
                    var fi = new FileInfo(TrackersCachePath);
                    if ((DateTime.UtcNow - fi.LastWriteTimeUtc).TotalHours > 24)
                        RefreshTrackersAsync();

                    foreach (var line in File.ReadAllLines(TrackersCachePath, Encoding.UTF8))
                    {
                        string t = (line ?? "").Trim();
                        if (t.Length > 8 && set.Add(t))
                        {
                            list.Add(t);
                            if (list.Count >= 30) break;
                        }
                    }
                }
                else
                {
                    RefreshTrackersAsync();
                }
            }
            catch { }

            int rows = FALLBACK_TRACKER_PARTS.GetLength(0);
            for (int i = 0; i < rows; i++)
            {
                string url = FALLBACK_TRACKER_PARTS[i, 0] + "://" + FALLBACK_TRACKER_PARTS[i, 1] + "." + FALLBACK_TRACKER_PARTS[i, 2] + "/announce";
                if (set.Add(url))
                {
                    list.Add(url);
                    if (list.Count >= 30) break;
                }
            }
            return list;
        }

        private string GetTrackersCsv()
        {
            return string.Join(",", GetEffectiveTrackers().ToArray());
        }

        private string EnrichMagnetWithTrackers(string magnet)
        {
            if (!AutoTrackers || string.IsNullOrEmpty(magnet)) return magnet;
            var trackers = GetEffectiveTrackers();
            var sb = new StringBuilder(magnet);
            int added = 0;
            foreach (var tr in trackers)
            {
                string enc = Uri.EscapeDataString(tr);
                if (magnet.IndexOf(enc, StringComparison.OrdinalIgnoreCase) < 0)
                {
                    sb.Append("&tr=").Append(enc);
                    added++;
                    if (added >= 18) break;
                }
            }
            return sb.ToString();
        }

        private static List<string> ParseTrackersText(string raw)
        {
            var outList = new List<string>();
            if (string.IsNullOrEmpty(raw)) return outList;
            foreach (var line in raw.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string t = line.Trim();
                if (t.StartsWith("udp://", StringComparison.OrdinalIgnoreCase) ||
                    t.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                    t.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    outList.Add(t);
                    if (outList.Count >= 35) break;
                }
            }
            return outList;
        }

        // ==================== POLLING & OPTIONAL GAME AUTO-THROTTLE ====================

        private void PollLoop()
        {
            while (!_stop)
            {
                try
                {
                    if (!_shuttingDown && IsEngineRunning)
                    {
                        CheckOptionalGameThrottle();
                        PollOnce();
                    }
                }
                catch { }

                for (int i = 0; i < 6 && !_stop; i++)
                    Thread.Sleep(200);
            }
        }

        private void CheckOptionalGameThrottle()
        {
            bool shouldThrottle = GameAutoThrottle && _activeCount > 0 && IsFullscreenGameForeground();
            if (shouldThrottle == _gameThrottleApplied) return;

            _gameThrottleApplied = shouldThrottle;
            try
            {
                if (shouldThrottle && GameLimitKbps == 0)
                {
                    RpcCall("aria2.pauseAll", new object[0], 1200);
                }
                else
                {
                    if (!shouldThrottle && GameLimitKbps == 0)
                        RpcCall("aria2.unpauseAll", new object[0], 1200);

                    int dlCap = GetEffectiveDownloadLimitKbps();
                    int ulCap = GetEffectiveUploadLimitKbps();
                    var opts = new Dictionary<string, object>
                    {
                        { "max-overall-download-limit", dlCap > 0 ? (dlCap + "K") : "0" },
                        { "max-overall-upload-limit", ulCap > 0 ? (ulCap + "K") : "0" }
                    };
                    RpcCall("aria2.changeGlobalOption", new object[] { opts }, 1200);
                }
            }
            catch { }
        }

        private int GetEffectiveDownloadLimitKbps()
        {
            if (_gameThrottleApplied && GameAutoThrottle && GameLimitKbps > 0)
            {
                if (MaxDownloadKbps > 0) return Math.Min(MaxDownloadKbps, GameLimitKbps);
                return GameLimitKbps;
            }
            return MaxDownloadKbps > 0 ? MaxDownloadKbps : 0;
        }

        private int GetEffectiveUploadLimitKbps()
        {
            if (_gameThrottleApplied && GameAutoThrottle && GameLimitKbps > 0)
            {
                int gameUp = Math.Max(64, GameLimitKbps / 4);
                if (MaxUploadKbps > 0) return Math.Min(MaxUploadKbps, gameUp);
                return gameUp;
            }
            return MaxUploadKbps > 0 ? MaxUploadKbps : 0;
        }

        private static bool IsFullscreenGameForeground()
        {
            try
            {
                IntPtr fg = NativeMethods.GetForegroundWindow();
                if (fg == IntPtr.Zero) return false;

                NativeMethods.RECT r;
                if (!NativeMethods.GetWindowRect(fg, out r)) return false;

                var scr = System.Windows.Forms.Screen.FromHandle(fg);
                if (scr == null) return false;
                var b = scr.Bounds;
                bool coversScreen = (r.Left <= b.Left + 2) && (r.Top <= b.Top + 2) &&
                                    (r.Right >= b.Right - 2) && (r.Bottom >= b.Bottom - 2);
                if (!coversScreen) return false;

                uint pid = 0;
                NativeMethods.GetWindowThreadProcessId(fg, out pid);
                if (pid == 0 || pid == (uint)Process.GetCurrentProcess().Id) return false;

                using (var p = Process.GetProcessById((int)pid))
                {
                    string name = (p.ProcessName ?? "").ToLowerInvariant();
                    if (name == "explorer" || name == "desklite" || name == "searchhost" ||
                        name == "shellexperiencehost" || name == "applicationframehost" ||
                        name == "lockapp" || name == "chrome" || name == "msedge" ||
                        name == "firefox" || name == "opera" || name == "brave" || name == "browser")
                        return false;
                    return true;
                }
            }
            catch { return false; }
        }

        public void PollOnce()
        {
            if (!IsEngineRunning || _shuttingDown) return;
            try
            {
                string[] keys = { "gid", "status", "totalLength", "completedLength", "downloadSpeed", "uploadSpeed", "connections", "numSeeders", "dir", "errorMessage", "bittorrent", "files" };
                var active = RpcCall("aria2.tellActive", new object[] { keys }, 1500) as object[];
                var waiting = RpcCall("aria2.tellWaiting", new object[] { 0, 50, keys }, 1500) as object[];
                var stopped = RpcCall("aria2.tellStopped", new object[] { 0, 50, keys }, 1500) as object[];

                var parsed = new List<TorrentItemDto>();
                long downSum = 0;
                long upSum = 0;
                int actCnt = 0;

                Action<object[]> ingest = arr =>
                {
                    if (arr == null) return;
                    foreach (var o in arr)
                    {
                        var d = o as Dictionary<string, object>;
                        if (d == null) continue;
                        var dto = ParseAriaItem(d);
                        if (dto == null || dto.isMetaOnly) continue;
                        parsed.Add(dto);
                        downSum += dto.downloadSpeed;
                        upSum += dto.uploadSpeed;
                        if (dto.status == "active" || dto.status == "waiting") actCnt++;
                    }
                };

                ingest(active);
                ingest(waiting);
                ingest(stopped);

                lock (_lock)
                {
                    _items = parsed;
                }
                _totalDownSpeed = downSum;
                _totalUpSpeed = upSum;
                _activeCount = actCnt;

                if (actCnt > 0 || _isFetchingMeta)
                {
                    _lastActivityUtc = DateTime.UtcNow;
                    string speedStr = FormatSpeed(downSum);
                    _statusText = (_gameThrottleApplied ? "Игровой лимит • " : "Загрузка • ") + speedStr + " • " + _routeBadge;
                }
                else
                {
                    _statusText = "Готов • " + _routeBadge;
                    if ((DateTime.UtcNow - _lastActivityUtc).TotalSeconds > 25 && !_isFetchingMeta)
                    {
                        lock (_lock)
                        {
                            StopAriaLocked(true);
                        }
                        _proxy.Stop();
                        _gameThrottleApplied = false;
                        _statusText = "Готов (0 МБ ОЗУ в фоне)";
                    }
                }

                Notify();
            }
            catch { }
        }

        private static TorrentItemDto ParseAriaItem(Dictionary<string, object> d)
        {
            var dto = new TorrentItemDto();
            dto.gid = Convert.ToString(GetObj(d, "gid") ?? "");
            dto.status = Convert.ToString(GetObj(d, "status") ?? "");
            dto.errorMessage = Convert.ToString(GetObj(d, "errorMessage") ?? "");
            dto.dir = Convert.ToString(GetObj(d, "dir") ?? "");

            long.TryParse(Convert.ToString(GetObj(d, "totalLength") ?? "0"), out dto.totalLength);
            long.TryParse(Convert.ToString(GetObj(d, "completedLength") ?? "0"), out dto.completedLength);
            long.TryParse(Convert.ToString(GetObj(d, "downloadSpeed") ?? "0"), out dto.downloadSpeed);
            long.TryParse(Convert.ToString(GetObj(d, "uploadSpeed") ?? "0"), out dto.uploadSpeed);
            int.TryParse(Convert.ToString(GetObj(d, "connections") ?? "0"), out dto.connections);
            int.TryParse(Convert.ToString(GetObj(d, "numSeeders") ?? "0"), out dto.numSeeders);

            if (dto.totalLength > 0)
                dto.pct = (int)Math.Min(100, Math.Max(0, dto.completedLength * 100 / dto.totalLength));

            var bt = GetObj(d, "bittorrent") as Dictionary<string, object>;
            if (bt != null)
            {
                var info = GetObj(bt, "info") as Dictionary<string, object>;
                if (info != null)
                    dto.name = Convert.ToString(GetObj(info, "name") ?? "");
            }

            var files = GetObj(d, "files") as object[];
            if (files != null && files.Length > 0)
            {
                var f0 = files[0] as Dictionary<string, object>;
                string p0 = f0 != null ? Convert.ToString(GetObj(f0, "path") ?? "") : "";
                if (p0.StartsWith("[METADATA]", StringComparison.OrdinalIgnoreCase))
                {
                    dto.isMetaOnly = true;
                    if (string.IsNullOrEmpty(dto.name))
                        dto.name = p0.Substring(10);
                }
                if (string.IsNullOrEmpty(dto.name) && !string.IsNullOrEmpty(p0))
                    dto.name = Path.GetFileName(p0);

                if (!string.IsNullOrEmpty(dto.name) && !string.IsNullOrEmpty(dto.dir))
                {
                    string candidate = Path.Combine(dto.dir, dto.name);
                    if (File.Exists(candidate) || Directory.Exists(candidate))
                        dto.targetPath = candidate;
                    else if (!string.IsNullOrEmpty(p0))
                        dto.targetPath = p0;
                }
            }

            if (string.IsNullOrEmpty(dto.name))
                dto.name = "Загрузка #" + dto.gid;

            if (dto.status == "active" && dto.downloadSpeed > 0 && dto.totalLength > dto.completedLength)
            {
                long remSec = (dto.totalLength - dto.completedLength) / dto.downloadSpeed;
                dto.etaText = FormatEta(remSec);
            }
            else if (dto.status == "complete")
                dto.etaText = "Готово";
            else if (dto.status == "paused")
                dto.etaText = "Пауза";
            else if (dto.status == "error")
                dto.etaText = "Ошибка";
            else
                dto.etaText = "Поиск пиров...";

            return dto;
        }

        private object RpcCall(string method, object[] methodParams, int timeoutMs)
        {
            int port = _rpcPort;
            string secret = _rpcSecret;
            if (port <= 0) return null;

            var fullParams = new List<object>();
            if (!string.IsNullOrEmpty(secret))
                fullParams.Add("token:" + secret);
            if (methodParams != null)
                fullParams.AddRange(methodParams);

            var payload = new Dictionary<string, object>
            {
                { "jsonrpc", "2.0" },
                { "id", "dl" },
                { "method", method },
                { "params", fullParams.ToArray() }
            };

            string body = _json.Serialize(payload);
            byte[] raw = Encoding.UTF8.GetBytes(body);

            var req = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:" + port + "/jsonrpc");
            req.Method = "POST";
            req.Proxy = null;
            req.ContentType = "application/json";
            req.Timeout = timeoutMs;
            req.ReadWriteTimeout = timeoutMs;
            req.ContentLength = raw.Length;

            using (var s = req.GetRequestStream())
                s.Write(raw, 0, raw.Length);

            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
            {
                var map = _json.Deserialize<Dictionary<string, object>>(sr.ReadToEnd());
                if (map != null && map.ContainsKey("result"))
                    return map["result"];
            }
            return null;
        }

        // ==================== ASSOCIATION (.torrent & magnet:) ====================

        public static bool IsAssociatedWithDeskLite()
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Classes\.torrent", false))
                {
                    if (k == null) return false;
                    return string.Equals(Convert.ToString(k.GetValue("") ?? ""), "DeskLite.TorrentFile", StringComparison.OrdinalIgnoreCase);
                }
            }
            catch { return false; }
        }

        public static void SaveAssociation(bool enable)
        {
            try
            {
                string exe = Process.GetCurrentProcess().MainModule.FileName;
                if (enable)
                {
                    using (var kExt = Registry.CurrentUser.CreateSubKey(@"Software\Classes\.torrent"))
                        if (kExt != null) kExt.SetValue("", "DeskLite.TorrentFile");

                    using (var kProg = Registry.CurrentUser.CreateSubKey(@"Software\Classes\DeskLite.TorrentFile"))
                        if (kProg != null) kProg.SetValue("", "Торрент-файл (DeskLite)");

                    using (var kIcon = Registry.CurrentUser.CreateSubKey(@"Software\Classes\DeskLite.TorrentFile\DefaultIcon"))
                        if (kIcon != null) kIcon.SetValue("", "\"" + exe + "\",0");

                    using (var kCmd = Registry.CurrentUser.CreateSubKey(@"Software\Classes\DeskLite.TorrentFile\shell\open\command"))
                        if (kCmd != null) kCmd.SetValue("", "\"" + exe + "\" --add-torrent \"%1\"");

                    using (var kMag = Registry.CurrentUser.CreateSubKey(@"Software\Classes\magnet"))
                    {
                        if (kMag != null)
                        {
                            kMag.SetValue("", "URL:Magnet Protocol (DeskLite)");
                            kMag.SetValue("URL Protocol", "");
                        }
                    }
                    using (var kMagIcon = Registry.CurrentUser.CreateSubKey(@"Software\Classes\magnet\DefaultIcon"))
                        if (kMagIcon != null) kMagIcon.SetValue("", "\"" + exe + "\",0");

                    using (var kMagCmd = Registry.CurrentUser.CreateSubKey(@"Software\Classes\magnet\shell\open\command"))
                        if (kMagCmd != null) kMagCmd.SetValue("", "\"" + exe + "\" --add-torrent \"%1\"");
                }
                else
                {
                    try { Registry.CurrentUser.DeleteSubKeyTree(@"Software\Classes\DeskLite.TorrentFile", false); } catch { }
                    using (var kExt = Registry.CurrentUser.OpenSubKey(@"Software\Classes\.torrent", true))
                    {
                        if (kExt != null && string.Equals(Convert.ToString(kExt.GetValue("") ?? ""), "DeskLite.TorrentFile", StringComparison.OrdinalIgnoreCase))
                            kExt.DeleteValue("", false);
                    }
                    using (var kMagCmd = Registry.CurrentUser.OpenSubKey(@"Software\Classes\magnet\shell\open\command", true))
                    {
                        if (kMagCmd != null && Convert.ToString(kMagCmd.GetValue("") ?? "").IndexOf("DeskLite.exe", StringComparison.OrdinalIgnoreCase) >= 0)
                            Registry.CurrentUser.DeleteSubKeyTree(@"Software\Classes\magnet", false);
                    }
                }
                SHChangeNotify(0x08000000, 0x0000, IntPtr.Zero, IntPtr.Zero);
            }
            catch { }
        }

        // ==================== SHUTDOWN & HELPERS ====================

        public void StopForShutdown()
        {
            _shuttingDown = true;
            _stop = true;
            lock (_lock)
            {
                StopAriaLocked(true);
            }
            _proxy.Stop();
        }

        private static string ShortenNodeTag(string tag)
        {
            if (string.IsNullOrWhiteSpace(tag)) return "";
            string t = tag.Trim();
            if (t.Length > 26) t = t.Substring(0, 26) + "…";
            return t;
        }

        private static string FormatSpeed(long bytesPerSec)
        {
            if (bytesPerSec <= 0) return "0 КБ/с";
            if (bytesPerSec < 1024 * 1024) return (bytesPerSec / 1024.0).ToString("0.0") + " КБ/с";
            return (bytesPerSec / (1024.0 * 1024.0)).ToString("0.00") + " МБ/с";
        }

        private static string FormatEta(long sec)
        {
            if (sec < 0) return "—";
            if (sec < 60) return sec + " сек";
            if (sec < 3600) return (sec / 60) + " мин " + (sec % 60) + " с";
            return (sec / 3600) + " ч " + ((sec % 3600) / 60) + " м";
        }

        private static object GetObj(Dictionary<string, object> d, string k)
        {
            object v;
            return (d != null && d.TryGetValue(k, out v)) ? v : null;
        }

        private static int PickFreeLoopbackPort()
        {
            try
            {
                var l = new TcpListener(IPAddress.Loopback, 0);
                l.Start();
                int p = ((IPEndPoint)l.LocalEndpoint).Port;
                l.Stop();
                return p;
            }
            catch { return 0; }
        }

        private static bool IsPortOpen(int port)
        {
            try
            {
                using (var tc = new TcpClient())
                {
                    var ar = tc.BeginConnect("127.0.0.1", port, null, null);
                    if (ar.AsyncWaitHandle.WaitOne(150))
                    {
                        tc.EndConnect(ar);
                        return true;
                    }
                }
            }
            catch { }
            return false;
        }

        private void Notify()
        {
            var h = StateChanged;
            if (h != null) { try { h(); } catch { } }
        }

        public void Dispose()
        {
            StopForShutdown();
            try { if (_pollThread != null && _pollThread.IsAlive) _pollThread.Join(600); } catch { }
        }
    }
}
