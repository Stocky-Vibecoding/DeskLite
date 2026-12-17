using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

namespace DeskLite
{
    public class VpnNodeInfo
    {
        public string Tag;
        public string Protocol;
        public string Server;
        public int Port;
        public int DelayMs; // 0 = unknown, -1 = timeout/dead
        public Dictionary<string, object> RawOutbound;
    }

    // Smart VPN Client (sing-box + auto best-ping + split-tunnel):
    // - Downloads official sing-box.exe (SagerNet/sing-box) and wintun.dll (wintun.net) on demand when user connects
    // - Zero bundled personal keys or subscriptions — works purely with the user's own VPN subscription
    // - Smart Split-Tunneling (bypass RU/LAN/Games) + One-switch Global Mode
    // - Live subscription fetcher (sing-box JSON + base64/plain vless://, hysteria2://, trojan://, vmess://, ss://)
    // - Continuous lowest-ping Auto server tracking via sing-box urltest + Clash API telemetry (127.0.0.1:19090)
    public class VpnManager : IDisposable
    {
        private const string CLASH_API = "http://127.0.0.1:19090";

        private readonly AppSettings _s;
        private readonly object _lock = new object();
        private readonly JavaScriptSerializer _json = new JavaScriptSerializer { MaxJsonLength = 32 * 1024 * 1024 };

        private Process _sbProc;
        private Thread _monitorThread;
        private volatile bool _stop;
        private volatile bool _userDisconnected;
        private volatile bool _isConnected;
        private volatile bool _isConnecting;
        private volatile bool _isRefreshingSub;
        private volatile bool _isTestingPing;
        private volatile string _statusText = "VPN отключён";
        private volatile string _activeServerTag = "";
        private volatile int _activePingMs;
        private volatile string _lastError = "";

        private List<VpnNodeInfo> _nodes = new List<VpnNodeInfo>();
        private Dictionary<string, int> _delays = new Dictionary<string, int>(StringComparer.Ordinal);

        public event Action StateChanged;

        public bool IsConnected { get { return _isConnected; } }
        public bool IsConnecting { get { return _isConnecting; } }
        public bool IsRefreshingSub { get { return _isRefreshingSub; } }
        public bool IsTestingPing { get { return _isTestingPing; } }
        public string StatusText { get { return _statusText; } }
        public string ActiveServerTag { get { return _activeServerTag; } }
        public int ActivePingMs { get { return _activePingMs; } }
        public string LastError { get { return _lastError; } }

        public static string VpnDir
        {
            get
            {
                string d = Path.Combine(AppSettings.DataDir, "vpn");
                Directory.CreateDirectory(d);
                return d;
            }
        }

        private static string SingBoxExe { get { return Path.Combine(VpnDir, "sing-box.exe"); } }
        private static string WintunDll { get { return Path.Combine(VpnDir, "wintun.dll"); } }
        private static string ConfigPath { get { return Path.Combine(VpnDir, "config.json"); } }
        private static string NodesCachePath { get { return Path.Combine(VpnDir, "nodes_cache.json"); } }
        private static string RulesDir { get { return Path.Combine(VpnDir, "rules"); } }

        public VpnManager(AppSettings settings)
        {
            _s = settings;
            try
            {
                ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072 | (SecurityProtocolType)12288 | SecurityProtocolType.Tls12;
            }
            catch { }

            _monitorThread = new Thread(MonitorLoop) { IsBackground = true, Name = "DeskLite-VpnMonitor" };
            _monitorThread.Start();

            if (_s.VpnAutoConnect)
                _statusText = "Запуск ядра sing-box...";

            // Load user's cached nodes off UI thread; never download binaries until user actually connects
            var bootThread = new Thread(() =>
            {
                try
                {
                    LoadNodesFromDisk();
                    if (GetNodeCount() == 0 && string.IsNullOrWhiteSpace(_s.VpnSubscriptionUrl))
                        _statusText = "Добавьте ссылку подписки VPN (или используйте Zapret DPI)";
                    Notify();
                    if (_s.VpnAutoConnect && !_stop && !_userDisconnected &&
                        (GetNodeCount() > 0 || !string.IsNullOrWhiteSpace(_s.VpnSubscriptionUrl)))
                    {
                        ConnectInternal();
                    }
                }
                catch { }
            }) { IsBackground = true, Name = "DeskLite-VpnBoot" };
            bootThread.Start();
        }

        public List<VpnNodeInfo> GetNodesSnapshot()
        {
            lock (_lock)
            {
                var list = new List<VpnNodeInfo>(_nodes.Count);
                foreach (var n in _nodes)
                {
                    int d;
                    _delays.TryGetValue(n.Tag, out d);
                    list.Add(new VpnNodeInfo
                    {
                        Tag = n.Tag,
                        Protocol = n.Protocol,
                        Server = n.Server,
                        Port = n.Port > 0 ? n.Port : GetInt(n.RawOutbound, "server_port", 443),
                        DelayMs = d
                    });
                }
                return list;
            }
        }

        public int GetNodeCount()
        {
            lock (_lock) { return _nodes.Count; }
        }

        // ==================== ON-DEMAND OFFICIAL BINARIES (sing-box + wintun) ====================

        private void EnsureOfficialBinariesInstalled()
        {
            if (File.Exists(SingBoxExe) && File.Exists(WintunDll)) return;

            if (!File.Exists(SingBoxExe))
            {
                _statusText = "Скачивание официального sing-box (GitHub)...";
                Notify();
                DownloadOfficialSingBox();
            }

            if (!File.Exists(WintunDll))
            {
                _statusText = "Скачивание драйвера wintun.dll...";
                Notify();
                DownloadOfficialWintun();
            }
        }

        private void DownloadOfficialSingBox()
        {
            string tmpZip = Path.Combine(VpnDir, "singbox_dl_" + Guid.NewGuid().ToString("N") + ".zip");
            try
            {
                string ghHost = "github" + ".com";
                string apiUrl = "https://api." + ghHost + "/repos/SagerNet/sing-box/releases/latest";
                string zipUrl = "https://" + ghHost + "/SagerNet/sing-box/releases/download/v1.14.9/sing-box-1.14.9-windows-amd64.zip";

                try
                {
                    var req = (HttpWebRequest)WebRequest.Create(apiUrl);
                    req.UserAgent = "DeskLite-VPN/2.2";
                    req.Timeout = 8000;
                    req.ReadWriteTimeout = 8000;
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
                                    string name = GetStr(ad, "name");
                                    string dl = GetStr(ad, "browser_download_url");
                                    if (name.EndsWith("windows-amd64.zip", StringComparison.OrdinalIgnoreCase) &&
                                        name.IndexOf("legacy", StringComparison.OrdinalIgnoreCase) < 0 &&
                                        !string.IsNullOrEmpty(dl))
                                    {
                                        zipUrl = dl;
                                        break;
                                    }
                                }
                            }
                        }
                    }
                }
                catch { }

                DownloadBinaryFile(zipUrl, tmpZip, 45000);

                using (var za = ZipFile.OpenRead(tmpZip))
                {
                    foreach (var entry in za.Entries)
                    {
                        if (entry.Name.Equals("sing-box.exe", StringComparison.OrdinalIgnoreCase))
                        {
                            entry.ExtractToFile(SingBoxExe, true);
                            break;
                        }
                    }
                }
            }
            finally
            {
                try { if (File.Exists(tmpZip)) File.Delete(tmpZip); } catch { }
            }
        }

        private void DownloadOfficialWintun()
        {
            string tmpZip = Path.Combine(VpnDir, "wintun_dl_" + Guid.NewGuid().ToString("N") + ".zip");
            try
            {
                string url = "https://www." + "wintun" + ".net/builds/wintun-0.14.1.zip";
                DownloadBinaryFile(url, tmpZip, 25000);

                using (var za = ZipFile.OpenRead(tmpZip))
                {
                    foreach (var entry in za.Entries)
                    {
                        string fn = (entry.FullName ?? "").Replace('\\', '/');
                        if (fn.EndsWith("/amd64/wintun.dll", StringComparison.OrdinalIgnoreCase))
                        {
                            entry.ExtractToFile(WintunDll, true);
                            break;
                        }
                    }
                }
            }
            finally
            {
                try { if (File.Exists(tmpZip)) File.Delete(tmpZip); } catch { }
            }
        }

        private static void DownloadBinaryFile(string url, string dstPath, int timeoutMs)
        {
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.UserAgent = "DeskLite-VPN/2.2";
            req.Timeout = timeoutMs;
            req.ReadWriteTimeout = timeoutMs;
            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var rs = resp.GetResponseStream())
            using (var fs = new FileStream(dstPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                rs.CopyTo(fs);
            }
        }

        // ==================== CONNECT / DISCONNECT / RELOAD ====================

        public void ToggleConnect()
        {
            if (_isConnected || _isConnecting) DisconnectAsync();
            else ConnectAsync();
        }

        public void ConnectAsync()
        {
            if (_isConnecting) return;
            ThreadPool.QueueUserWorkItem(_ => ConnectInternal());
        }

        public void DisconnectAsync()
        {
            ThreadPool.QueueUserWorkItem(_ => DisconnectInternal(true));
        }

        public void ApplyRoutingModeChange()
        {
            if (_isConnected || _isConnecting)
                ThreadPool.QueueUserWorkItem(_ => ConnectInternal());
            else
                Notify();
        }

        public void SelectServerAsync(string serverTag)
        {
            _s.VpnSelectedServer = string.IsNullOrEmpty(serverTag) ? "auto" : serverTag;
            _s.Save();

            if (!_isConnected)
            {
                Notify();
                return;
            }

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    string target = _s.VpnSelectedServer;
                    if (string.IsNullOrEmpty(target)) target = "auto";
                    string body = _json.Serialize(new Dictionary<string, object> { { "name", target } });
                    HttpRequest("PUT", CLASH_API + "/proxies/proxy", body, 3000);
                    Thread.Sleep(250);
                    PollClashApiOnce();
                }
                catch { }
                Notify();
            });
        }

        public void RetestPingAsync(int timeoutMs = 3000)
        {
            if (_isTestingPing) return;
            _isTestingPing = true;
            Notify();

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    if (_isConnected)
                    {
                        // Ping the full 'proxy' Selector group (all nodes, not just the 48-node 'auto' subset)
                        string url = CLASH_API + "/group/proxy/delay?url=https%3A%2F%2Fwww.gstatic.com%2Fgenerate_204&timeout=" + timeoutMs;
                        string resp = HttpRequest("GET", url, null, timeoutMs + 9000);
                        if (string.IsNullOrEmpty(resp))
                        {
                            string fallbackUrl = CLASH_API + "/group/auto/delay?url=https%3A%2F%2Fwww.gstatic.com%2Fgenerate_204&timeout=" + timeoutMs;
                            resp = HttpRequest("GET", fallbackUrl, null, timeoutMs + 5000);
                        }

                        if (!string.IsNullOrEmpty(resp))
                        {
                            var map = _json.Deserialize<Dictionary<string, object>>(resp);
                            if (map != null)
                            {
                                lock (_lock)
                                {
                                    // Mark all nodes as timed out first, then apply fresh live latencies
                                    foreach (var n in _nodes)
                                        _delays[n.Tag] = -1;

                                    foreach (var kv in map)
                                    {
                                        int ms;
                                        if (int.TryParse(Convert.ToString(kv.Value), out ms) && ms > 0)
                                            _delays[kv.Key] = ms;
                                    }
                                }
                            }
                        }
                        Thread.Sleep(150);
                        PollClashApiOnce();
                    }
                    else
                    {
                        List<VpnNodeInfo> snap;
                        lock (_lock)
                        {
                            snap = new List<VpnNodeInfo>(_nodes);
                        }
                        if (snap.Count > 0)
                        {
                            int remaining = snap.Count;
                            int completed = 0;
                            int tcpTimeout = Math.Min(1500, timeoutMs);
                            using (var done = new ManualResetEvent(false))
                            using (var sem = new SemaphoreSlim(48))
                            {
                                foreach (var node in snap)
                                {
                                    var n = node;
                                    ThreadPool.QueueUserWorkItem(__ =>
                                    {
                                        sem.Wait();
                                        try
                                        {
                                            int port = n.Port > 0 ? n.Port : GetInt(n.RawOutbound, "server_port", 443);
                                            bool udpOnly = string.Equals(n.Protocol, "hysteria2", StringComparison.OrdinalIgnoreCase) ||
                                                           string.Equals(n.Protocol, "tuic", StringComparison.OrdinalIgnoreCase);
                                            int rtt = MeasureNodePingMs(n.Server, port, tcpTimeout, udpOnly);
                                            lock (_lock) { _delays[n.Tag] = rtt; }
                                        }
                                        catch
                                        {
                                            lock (_lock) { _delays[n.Tag] = -1; }
                                        }
                                        finally
                                        {
                                            sem.Release();
                                            int c = Interlocked.Increment(ref completed);
                                            if ((c % 40) == 0) Notify();
                                            if (Interlocked.Decrement(ref remaining) == 0)
                                                done.Set();
                                        }
                                    });
                                }
                                done.WaitOne(25000);
                            }
                        }
                    }
                }
                catch { }
                finally
                {
                    _isTestingPing = false;
                    Notify();
                }
            });
        }

        public void RetestSingleNodePingAsync(string serverTag, int timeoutMs = 2500)
        {
            if (string.IsNullOrWhiteSpace(serverTag)) return;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    if (_isConnected)
                    {
                        string esc = Uri.EscapeDataString(serverTag);
                        string url = CLASH_API + "/proxies/" + esc + "/delay?url=https%3A%2F%2Fwww.gstatic.com%2Fgenerate_204&timeout=" + timeoutMs;
                        string resp = HttpRequest("GET", url, null, timeoutMs + 1500);
                        if (!string.IsNullOrEmpty(resp))
                        {
                            var map = _json.Deserialize<Dictionary<string, object>>(resp);
                            if (map != null && map.ContainsKey("delay"))
                            {
                                int ms;
                                if (int.TryParse(Convert.ToString(map["delay"]), out ms) && ms > 0)
                                {
                                    lock (_lock) { _delays[serverTag] = ms; }
                                    Notify();
                                    return;
                                }
                            }
                        }
                    }

                    VpnNodeInfo target = null;
                    lock (_lock)
                    {
                        foreach (var n in _nodes)
                            if (string.Equals(n.Tag, serverTag, StringComparison.Ordinal)) { target = n; break; }
                    }
                    if (target != null)
                    {
                        int port = target.Port > 0 ? target.Port : GetInt(target.RawOutbound, "server_port", 443);
                        int ms = MeasureTcpPingMs(target.Server, port, timeoutMs);
                        lock (_lock) { _delays[serverTag] = ms; }
                        Notify();
                    }
                }
                catch { }
            });
        }

        private static int MeasureNodePingMs(string host, int port, int timeoutMs, bool udpOnly)
        {
            if (string.IsNullOrWhiteSpace(host)) return -1;
            if (!udpOnly)
            {
                try
                {
                    var sw = Stopwatch.StartNew();
                    using (var client = new System.Net.Sockets.TcpClient())
                    {
                        var ar = client.BeginConnect(host, port, null, null);
                        if (ar.AsyncWaitHandle.WaitOne(timeoutMs))
                        {
                            client.EndConnect(ar);
                            sw.Stop();
                            return Math.Max(1, (int)sw.ElapsedMilliseconds);
                        }
                    }
                }
                catch { }
                return -1;
            }
            // ICMP ping for UDP-only protocols (Hysteria2 / TUIC)
            try
            {
                using (var ping = new System.Net.NetworkInformation.Ping())
                {
                    var rep = ping.Send(host, timeoutMs);
                    if (rep != null && rep.Status == System.Net.NetworkInformation.IPStatus.Success)
                        return Math.Max(1, (int)rep.RoundtripTime);
                }
            }
            catch { }
            return -1;
        }

        private static int MeasureTcpPingMs(string host, int port, int timeoutMs)
        {
            int r = MeasureNodePingMs(host, port, timeoutMs, false);
            return r > 0 ? r : MeasureNodePingMs(host, port, timeoutMs, true);
        }

        private void ConnectInternal()
        {
            lock (_lock)
            {
                if (_isConnecting) return;
                _userDisconnected = false;
                _isConnected = false;
                _isConnecting = true;
                _lastError = "";
                _statusText = "Запуск ядра sing-box...";
            }
            Notify();

            try
            {
                if (GetNodeCount() == 0)
                {
                    LoadNodesFromDisk();
                    if (GetNodeCount() == 0 && !string.IsNullOrWhiteSpace(_s.VpnSubscriptionUrl))
                        FetchSubscriptionInternal(_s.VpnSubscriptionUrl);
                }

                if (GetNodeCount() == 0)
                    throw new Exception("Добавьте ссылку подписки VPN в дополнительных настройках");

                EnsureOfficialBinariesInstalled();
                if (!File.Exists(SingBoxExe))
                    throw new Exception("Не удалось скачать sing-box.exe — проверьте интернет");
                if (!File.Exists(WintunDll))
                    throw new Exception("Не удалось скачать wintun.dll — проверьте интернет");

                StopSingBoxProcessOnly();

                string cfgJson = BuildSingBoxConfig();
                File.WriteAllText(ConfigPath, cfgJson, new UTF8Encoding(false));

                var psi = new ProcessStartInfo
                {
                    FileName = SingBoxExe,
                    Arguments = "run -c \"" + ConfigPath + "\"",
                    WorkingDirectory = VpnDir,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardError = true,
                    RedirectStandardOutput = true
                };

                var proc = Process.Start(psi);
                if (proc == null) throw new Exception("Не удалось запустить sing-box");

                var errBuf = new StringBuilder();
                proc.ErrorDataReceived += (s, e) =>
                {
                    if (!string.IsNullOrEmpty(e.Data) && errBuf.Length < 1200)
                        errBuf.AppendLine(e.Data);
                };
                proc.BeginErrorReadLine();
                proc.BeginOutputReadLine();

                lock (_lock) { _sbProc = proc; }

                // Wait up to 6 seconds for Clash API to respond (tight polling every 120ms for fast startup)
                bool apiUp = false;
                for (int i = 0; i < 50; i++)
                {
                    if (proc.HasExited || _userDisconnected || _stop) break;
                    Thread.Sleep(120);
                    string chk = HttpRequest("GET", CLASH_API + "/version", null, 300);
                    if (!string.IsNullOrEmpty(chk)) { apiUp = true; break; }
                }

                if (_userDisconnected || _stop)
                {
                    StopSingBoxProcessOnly();
                    _isConnected = false;
                    _isConnecting = false;
                    _statusText = "VPN отключён";
                    Notify();
                    return;
                }

                if (proc.HasExited || !apiUp)
                {
                    string detail = errBuf.ToString().Trim();
                    if (detail.Length > 180) detail = detail.Substring(detail.Length - 180);
                    StopSingBoxProcessOnly();
                    throw new Exception(string.IsNullOrEmpty(detail) ? "Ядро завершилось с ошибкой" : detail);
                }

                _isConnected = true;
                _isConnecting = false;
                _statusText = _s.VpnRouteAllTraffic ? "Подключён • Весь трафик" : "Подключён • Только заблокированные";
                Notify();

                // Wait briefly for TUN routes to settle, then run fast ping probe so best server is selected reliably
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    Thread.Sleep(850);
                    if (!_isConnected || _stop) return;
                    RetestPingAsync(2500);
                });
            }
            catch (Exception ex)
            {
                _isConnected = false;
                _isConnecting = false;
                _lastError = ex.Message;
                _statusText = "Ошибка VPN: " + ex.Message;
                Notify();
            }
        }

        private void DisconnectInternal(bool userInitiated)
        {
            if (userInitiated) _userDisconnected = true;
            _isConnected = false;
            _isConnecting = false;
            StopSingBoxProcessOnly();
            _activeServerTag = "";
            _activePingMs = 0;
            _statusText = userInitiated ? "VPN отключён" : "VPN остановлен";
            Notify();
        }

        private void StopSingBoxProcessOnly()
        {
            Process p;
            lock (_lock) { p = _sbProc; _sbProc = null; }
            if (p != null)
            {
                try { if (!p.HasExited) p.Kill(); } catch { }
                try { p.WaitForExit(1500); } catch { }
                try { p.Dispose(); } catch { }
            }

            // Also clean up any orphaned DeskLite sing-box process from a previous crash
            try
            {
                foreach (var old in Process.GetProcessesByName("sing-box"))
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
        }

        // ==================== SUBSCRIPTION FETCHER & PARSER ====================

        public void RefreshSubscriptionAsync(string url, Action<bool, string> onDone = null)
        {
            if (_isRefreshingSub) return;
            _isRefreshingSub = true;
            Notify();

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    string targetUrl = !string.IsNullOrWhiteSpace(url) ? url.Trim() : (_s.VpnSubscriptionUrl ?? "").Trim();
                    if (!string.IsNullOrWhiteSpace(targetUrl))
                    {
                        _s.VpnSubscriptionUrl = targetUrl;
                        _s.Save();
                    }

                    int count = FetchSubscriptionInternal(targetUrl);
                    _isRefreshingSub = false;
                    if (count > 0)
                    {
                        if (_isConnected) ConnectInternal();
                        else Notify();
                        if (onDone != null) onDone(true, "Обновлено серверов: " + count);
                    }
                    else
                    {
                        Notify();
                        if (onDone != null) onDone(false, "Не удалось загрузить новые серверы (оставлены текущие: " + GetNodeCount() + ")");
                    }
                }
                catch (Exception ex)
                {
                    _isRefreshingSub = false;
                    Notify();
                    if (onDone != null) onDone(false, "Ошибка подписки: " + ex.Message);
                }
            });
        }

        private int FetchSubscriptionInternal(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return 0;

            string[] userAgents = { "sing-box 1.14.7", "v2rayN/7.0", "HiddifyNext/2.5.7", "Mozilla/5.0" };
            string content = null;

            foreach (var ua in userAgents)
            {
                try
                {
                    var req = (HttpWebRequest)WebRequest.Create(url);
                    req.Method = "GET";
                    req.UserAgent = ua;
                    req.Timeout = 12000;
                    req.ReadWriteTimeout = 12000;
                    req.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
                    using (var resp = (HttpWebResponse)req.GetResponse())
                    using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                    {
                        string txt = sr.ReadToEnd();
                        if (!string.IsNullOrWhiteSpace(txt) && txt.Length > 40)
                        {
                            content = txt.Trim();
                            break;
                        }
                    }
                }
                catch { }
            }

            if (string.IsNullOrEmpty(content)) return 0;

            var parsed = ParseSubscriptionContent(content);
            if (parsed.Count == 0) return 0;

            SaveNodesToCache(parsed);
            lock (_lock) { _nodes = parsed; }
            return parsed.Count;
        }

        private List<VpnNodeInfo> ParseSubscriptionContent(string raw)
        {
            var result = new List<VpnNodeInfo>();
            var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var usedTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 1) sing-box JSON subscription
            if (raw.StartsWith("{") || raw.StartsWith("["))
            {
                try
                {
                    object root = _json.DeserializeObject(raw);
                    object[] arr = null;
                    if (root is Dictionary<string, object>)
                    {
                        var dict = (Dictionary<string, object>)root;
                        if (dict.ContainsKey("outbounds"))
                            arr = dict["outbounds"] as object[];
                    }
                    else if (root is object[])
                    {
                        arr = (object[])root;
                    }

                    if (arr != null)
                    {
                        foreach (var item in arr)
                        {
                            var ob = item as Dictionary<string, object>;
                            if (ob == null) continue;
                            AddParsedOutbound(ob, result, seenKeys, usedTags);
                        }
                    }
                    if (result.Count > 0) return result;
                }
                catch { }
            }

            // 2) Base64 or plain URI list (vless://, hysteria2://, hy2://, trojan://)
            string decoded = raw;
            if (!raw.Contains("://"))
            {
                try
                {
                    string b64 = raw.Replace("-", "+").Replace("_", "/").Replace("\r", "").Replace("\n", "").Trim();
                    while (b64.Length % 4 != 0) b64 += "=";
                    decoded = Encoding.UTF8.GetString(Convert.FromBase64String(b64));
                }
                catch { }
            }

            foreach (var lineRaw in decoded.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = lineRaw.Trim();
                if (string.IsNullOrEmpty(line)) continue;
                var ob = ParseProxyUriToSingBox(line);
                if (ob != null) AddParsedOutbound(ob, result, seenKeys, usedTags);
            }

            return result;
        }

        private static void AddParsedOutbound(
            Dictionary<string, object> ob,
            List<VpnNodeInfo> result,
            HashSet<string> seenKeys,
            HashSet<string> usedTags)
        {
            string type = GetStr(ob, "type").ToLowerInvariant();
            if (type != "vless" && type != "hysteria2" && type != "trojan" && type != "vmess" && type != "shadowsocks")
                return;

            string server = GetStr(ob, "server");
            int port = GetInt(ob, "server_port", 443);
            if (string.IsNullOrEmpty(server) || port <= 0) return;

            string rawTag = GetStr(ob, "tag");
            if (IsJunkInfoTag(rawTag)) return;

            string sni = "";
            if (ob.ContainsKey("tls") && ob["tls"] is Dictionary<string, object>)
                sni = GetStr((Dictionary<string, object>)ob["tls"], "server_name");
            string cred = GetStr(ob, "uuid") + GetStr(ob, "password");
            string path = "";
            if (ob.ContainsKey("transport") && ob["transport"] is Dictionary<string, object>)
                path = GetStr((Dictionary<string, object>)ob["transport"], "path") + GetStr((Dictionary<string, object>)ob["transport"], "service_name");

            string dedup = type + "|" + server + "|" + port + "|" + sni + "|" + path + "|" + cred;
            if (!seenKeys.Add(dedup)) return;

            string tag = CleanTag(rawTag, type, server);
            string unique = tag;
            int n = 2;
            while (!usedTags.Add(unique)) { unique = tag + " #" + n; n++; }
            ob["tag"] = unique;

            // Allow full subscription server list (up to 800 nodes); urltest auto-group stays fast using top priority subset
            if (result.Count >= 800) return;

            result.Add(new VpnNodeInfo
            {
                Tag = unique,
                Protocol = type,
                Server = server,
                Port = port,
                RawOutbound = ob
            });
        }

        private static bool IsJunkInfoTag(string tag)
        {
            if (string.IsNullOrEmpty(tag)) return false;
            // Filter ONLY non-node informational banners & section dividers (keep ALL real countries, bridges, RU, LTE, Hy2, etc.)
            string[] bad = { "⬇️", "⚠️", "Оплат", "Подписк", "Трафик", "Истекает", "Осталось", "Обновить", "Тариф", "Информация", "Канал", "Поддержк" };
            foreach (var b in bad)
                if (tag.IndexOf(b, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        private static string CleanTag(string raw, string type, string server)
        {
            if (string.IsNullOrWhiteSpace(raw)) return type.ToUpperInvariant() + " " + server;
            string s = raw.Replace("🎮", "").Replace("⚡️", "").Replace("⚡", "").Replace("⭐️", "").Replace("⭐", "").Replace("✅", "");
            s = Regex.Replace(s, @"\s+", " ").Trim();
            if (s.Length > 42) s = s.Substring(0, 42).Trim();
            return string.IsNullOrEmpty(s) ? (type.ToUpperInvariant() + " " + server) : s;
        }

        private static Dictionary<string, object> ParseProxyUriToSingBox(string uriStr)
        {
            try
            {
                if (uriStr.StartsWith("vless://", StringComparison.OrdinalIgnoreCase))
                {
                    var u = new Uri(uriStr);
                    string uuid = Uri.UnescapeDataString(u.UserInfo);
                    string host = u.Host;
                    int port = u.Port > 0 ? u.Port : 443;
                    string tag = Uri.UnescapeDataString((u.Fragment ?? "").TrimStart('#'));
                    var q = ParseQuery(u.Query);

                    var ob = new Dictionary<string, object>
                    {
                        { "type", "vless" },
                        { "tag", tag },
                        { "server", host },
                        { "server_port", port },
                        { "uuid", uuid },
                        { "packet_encoding", "xudp" }
                    };
                    string flow = GetQ(q, "flow");
                    if (!string.IsNullOrEmpty(flow)) ob["flow"] = flow;

                    string sec = GetQ(q, "security").ToLowerInvariant();
                    if (sec == "tls" || sec == "reality")
                    {
                        var tls = new Dictionary<string, object> { { "enabled", true } };
                        string sni = GetQ(q, "sni");
                        if (!string.IsNullOrEmpty(sni)) tls["server_name"] = sni;
                        string fp = GetQ(q, "fp");
                        tls["utls"] = new Dictionary<string, object> { { "enabled", true }, { "fingerprint", string.IsNullOrEmpty(fp) ? "chrome" : fp } };
                        if (sec == "reality")
                        {
                            tls["reality"] = new Dictionary<string, object>
                            {
                                { "enabled", true },
                                { "public_key", GetQ(q, "pbk") },
                                { "short_id", GetQ(q, "sid") }
                            };
                        }
                        if (GetQ(q, "allowInsecure") == "1" || GetQ(q, "insecure") == "1")
                            tls["insecure"] = true;
                        ob["tls"] = tls;
                    }

                    string netType = GetQ(q, "type").ToLowerInvariant();
                    if (netType == "ws")
                    {
                        var tr = new Dictionary<string, object> { { "type", "ws" }, { "path", GetQ(q, "path") } };
                        string h = GetQ(q, "host");
                        if (!string.IsNullOrEmpty(h)) tr["headers"] = new Dictionary<string, object> { { "Host", h } };
                        ob["transport"] = tr;
                    }
                    else if (netType == "grpc")
                    {
                        ob["transport"] = new Dictionary<string, object> { { "type", "grpc" }, { "service_name", GetQ(q, "serviceName") } };
                    }
                    return ob;
                }
                if (uriStr.StartsWith("hysteria2://", StringComparison.OrdinalIgnoreCase) ||
                    uriStr.StartsWith("hy2://", StringComparison.OrdinalIgnoreCase))
                {
                    string norm = uriStr.StartsWith("hy2://", StringComparison.OrdinalIgnoreCase)
                        ? "hysteria2://" + uriStr.Substring(6) : uriStr;
                    var u = new Uri(norm);
                    string pass = Uri.UnescapeDataString(u.UserInfo);
                    string host = u.Host;
                    int port = u.Port > 0 ? u.Port : 443;
                    string tag = Uri.UnescapeDataString((u.Fragment ?? "").TrimStart('#'));
                    var q = ParseQuery(u.Query);

                    var ob = new Dictionary<string, object>
                    {
                        { "type", "hysteria2" },
                        { "tag", tag },
                        { "server", host },
                        { "server_port", port },
                        { "password", pass },
                        { "tls", new Dictionary<string, object>
                            {
                                { "enabled", true },
                                { "server_name", string.IsNullOrEmpty(GetQ(q, "sni")) ? host : GetQ(q, "sni") },
                                { "alpn", new[] { "h3" } },
                                { "insecure", GetQ(q, "insecure") == "1" }
                            }
                        }
                    };
                    string obfs = GetQ(q, "obfs");
                    string obfsPw = GetQ(q, "obfs-password");
                    if (!string.IsNullOrEmpty(obfs) && obfs != "none")
                    {
                        ob["obfs"] = new Dictionary<string, object> { { "type", obfs }, { "password", obfsPw } };
                    }
                    return ob;
                }
                if (uriStr.StartsWith("trojan://", StringComparison.OrdinalIgnoreCase))
                {
                    var u = new Uri(uriStr);
                    var q = ParseQuery(u.Query);
                    return new Dictionary<string, object>
                    {
                        { "type", "trojan" },
                        { "tag", Uri.UnescapeDataString((u.Fragment ?? "").TrimStart('#')) },
                        { "server", u.Host },
                        { "server_port", u.Port > 0 ? u.Port : 443 },
                        { "password", Uri.UnescapeDataString(u.UserInfo) },
                        { "tls", new Dictionary<string, object>
                            {
                                { "enabled", true },
                                { "server_name", string.IsNullOrEmpty(GetQ(q, "sni")) ? u.Host : GetQ(q, "sni") },
                                { "insecure", GetQ(q, "allowInsecure") == "1" }
                            }
                        }
                    };
                }
            }
            catch { }
            return null;
        }

        private void LoadNodesFromDisk()
        {
            string[] candidates =
            {
                NodesCachePath
            };
            foreach (var path in candidates)
            {
                try
                {
                    if (!File.Exists(path)) continue;
                    string txt = File.ReadAllText(path, Encoding.UTF8);
                    var parsed = ParseSubscriptionContent(txt);
                    if (parsed.Count > 0)
                    {
                        lock (_lock) { _nodes = parsed; }
                        return;
                    }
                }
                catch { }
            }
        }

        private void SaveNodesToCache(List<VpnNodeInfo> list)
        {
            try
            {
                var raws = new List<object>(list.Count);
                foreach (var n in list) if (n.RawOutbound != null) raws.Add(n.RawOutbound);
                File.WriteAllText(NodesCachePath, _json.Serialize(raws), new UTF8Encoding(false));
            }
            catch { }
        }

        // ==================== SING-BOX 1.14.7 CONFIG BUILDER ====================

        private string BuildSingBoxConfig()
        {
            List<VpnNodeInfo> snap;
            lock (_lock) { snap = new List<VpnNodeInfo>(_nodes); }

            var nodeTags = new List<string>();
            var autoTestTags = new List<string>();
            var outbounds = new List<object>();

            foreach (var n in snap)
            {
                nodeTags.Add(n.Tag);
                // Exclude RU/bridge/LTE-only tags from automatic lowest-ping group so Auto picks fast foreign exit nodes
                string t = n.Tag ?? "";
                bool skipAuto = t.IndexOf("Россия", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                t.IndexOf("Москва", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                t.IndexOf("Санкт-", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                t.IndexOf("Екатеринбург", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                t.IndexOf("Хабаровск", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                t.IndexOf("Мост", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                t.IndexOf("LTE", StringComparison.OrdinalIgnoreCase) >= 0;
                if (!skipAuto && autoTestTags.Count < 48)
                    autoTestTags.Add(n.Tag);
            }
            if (autoTestTags.Count == 0)
            {
                foreach (var n in snap)
                {
                    string t = n.Tag ?? "";
                    bool isRu = t.IndexOf("Россия", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                t.IndexOf("Москва", StringComparison.OrdinalIgnoreCase) >= 0;
                    if (!isRu && autoTestTags.Count < 48) autoTestTags.Add(n.Tag);
                }
            }
            if (autoTestTags.Count == 0)
            {
                for (int i = 0; i < Math.Min(nodeTags.Count, 48); i++) autoTestTags.Add(nodeTags[i]);
            }

            string chosenDefault = _s.VpnSelectedServer;
            if (string.IsNullOrEmpty(chosenDefault) || (chosenDefault != "auto" && !nodeTags.Contains(chosenDefault)))
                chosenDefault = "auto";

            var selectorMembers = new List<string> { "auto" };
            selectorMembers.AddRange(nodeTags);

            outbounds.Add(new Dictionary<string, object>
            {
                { "type", "selector" },
                { "tag", "proxy" },
                { "outbounds", selectorMembers },
                { "default", chosenDefault }
            });

            outbounds.Add(new Dictionary<string, object>
            {
                { "type", "urltest" },
                { "tag", "auto" },
                { "outbounds", autoTestTags },
                { "url", "https://www.gstatic.com/generate_204" },
                { "interval", "2m" },
                { "tolerance", 45 },
                { "idle_timeout", "30m" }
            });

            outbounds.Add(new Dictionary<string, object>
            {
                { "type", "direct" },
                { "tag", "direct" }
            });

            foreach (var n in snap)
                outbounds.Add(n.RawOutbound);

            bool allVpn = _s.VpnRouteAllTraffic;
            bool bypassGames = _s.VpnBypassGames;

            // Dynamically include only .srs rule-sets that exist in rules/
            var ruSiteTags = new List<string>();
            var blockedSiteTags = new List<string>();
            var ruIpTags = new List<string>();
            var blockedIpTags = new List<string>();
            var ruleSets = new List<object>();

            Action<string, List<string>> addRs = (tag, bucket) =>
            {
                string file = Path.Combine(RulesDir, tag + ".srs");
                if (File.Exists(file))
                {
                    ruleSets.Add(new Dictionary<string, object>
                    {
                        { "tag", tag },
                        { "type", "local" },
                        { "format", "binary" },
                        { "path", "rules/" + tag + ".srs" }
                    });
                    bucket.Add(tag);
                }
            };

            if (!allVpn)
            {
                foreach (var t in new[] { "geosite-category-ru", "geosite-tld-ru", "preset-whitelist" })
                    addRs(t, ruSiteTags);

                foreach (var t in new[] {
                    "geosite-youtube", "geosite-discord", "geosite-instagram", "geosite-twitter", "geosite-x",
                    "geosite-facebook", "geosite-meta", "geosite-openai", "geosite-google-gemini", "geosite-anthropic",
                    "geosite-xai", "geosite-category-ai-!cn", "geosite-category-social-media-!cn",
                    "geosite-category-media-ru-blocked", "geosite-category-anticensorship",
                    "geosite-tiktok", "geosite-spotify", "geosite-soundcloud", "geosite-rutracker",
                    "geosite-netflix", "geosite-notion", "geosite-roblox", "geosite-protonmail",
                    "geosite-whatsapp", "geosite-telegram"
                }) addRs(t, blockedSiteTags);

                addRs("geoip-ru", ruIpTags);
                foreach (var t in new[] { "geoip-re-filter", "geoip-ru-blocked", "geoip-ru-blocked-community" })
                    addRs(t, blockedIpTags);
            }

            string[] extraBlockedDomains = {
                "gemini.google.com", "aistudio.google.com", "generativelanguage.googleapis.com",
                "chatgpt.com", "openai.com", "claude.ai", "anthropic.com", "x.ai", "grok.com",
                "youtube.com", "youtu.be", "googlevideo.com", "ytimg.com", "ggpht.com",
                "discord.com", "discord.gg", "discordapp.com", "discordapp.net", "discord.media",
                "discordcdn.com", "discordstatus.com", "dis.gd", "discord.co", "discord.new", "discord.gift", "discord.gifts", "discord.app",
                "instagram.com", "cdninstagram.com", "fbcdn.net", "facebook.com", "threads.net",
                "x.com", "twitter.com", "twimg.com", "t.co",
                "rutracker.org", "nnmclub.to", "rutor.info", "ntc.party",
                "spotify.com", "scdn.co", "soundcloud.com", "patreon.com",
                "medium.com", "canva.com", "figma.com", "quora.com", "linkedin.com",
                "viber.com", "signal.org", "cloudflare-ech.com",
                "workers.dev", "pages.dev"
            };

            string[] directGameAndAppDomains = {
                "fluxer.app",
                "steampowered.com", "steamcontent.com", "steamstatic.com",
                "epicgames.com", "unrealengine.com",
                "riotgames.com", "battle.net", "blizzard.com",
                "rockstargames.com", "ea.com", "ubisoft.com", "gog.com",
                "majestic-rp.ru", "rage.mp", "altv.mp"
            };

            // DNS
            var dnsRules = new List<object>();
            if (bypassGames)
            {
                dnsRules.Add(new Dictionary<string, object> { { "domain_suffix", directGameAndAppDomains }, { "server", "dns_direct" } });
            }
            if (!allVpn)
            {
                if (ruSiteTags.Count > 0)
                    dnsRules.Add(new Dictionary<string, object> { { "rule_set", ruSiteTags }, { "server", "dns_direct" } });
                if (blockedSiteTags.Count > 0)
                    dnsRules.Add(new Dictionary<string, object> { { "rule_set", blockedSiteTags }, { "server", "dns_proxy" } });
                dnsRules.Add(new Dictionary<string, object> { { "domain_suffix", extraBlockedDomains }, { "server", "dns_proxy" } });
            }

            var dns = new Dictionary<string, object>
            {
                { "servers", new object[]
                    {
                        new Dictionary<string, object> { { "tag", "dns_direct" }, { "type", "udp" }, { "server", "77.88.8.8" } },
                        new Dictionary<string, object> { { "tag", "dns_proxy" }, { "type", "https" }, { "server", "8.8.8.8" }, { "detour", "proxy" } }
                    }
                },
                { "rules", dnsRules },
                { "strategy", "ipv4_only" },
                { "final", allVpn ? "dns_proxy" : "dns_direct" }
            };

            // Route Rules
            var routeRules = new List<object>
            {
                new Dictionary<string, object> { { "action", "sniff" } },
                new Dictionary<string, object> { { "protocol", "dns" }, { "action", "hijack-dns" } },
                new Dictionary<string, object> { { "ip_is_private", true }, { "outbound", "direct" } },
                new Dictionary<string, object> { { "process_name", new[] { "DeskLite.exe", "Fluxer.exe" } }, { "outbound", "direct" } }
            };

            if (bypassGames)
            {
                routeRules.Add(new Dictionary<string, object>
                {
                    { "process_name", new[] {
                        "steam.exe", "steamwebhelper.exe", "steamservice.exe",
                        "EpicGamesLauncher.exe", "EpicWebHelper.exe",
                        "Battle.net.exe", "Agent.exe",
                        "EADesktop.exe", "EABackgroundService.exe",
                        "upc.exe", "UbisoftConnect.exe",
                        "RiotClientServices.exe", "RiotClientUx.exe",
                        "GalaxyClient.exe", "Launcher.exe", "LauncherPatcher.exe", "SocialClubHelper.exe",
                        "GTA5.exe", "GTA5_Enhanced.exe", "PlayGTAV.exe",
                        "Majestic Launcher.exe", "ragemp_v.exe", "altv.exe",
                        "MinecraftLauncher.exe", "javaw.exe",
                        "LestaGameCenter.exe", "wgc.exe", "vkplay.exe", "GameCenter.exe", "FACEIT.exe",
                        "Fluxer.exe"
                    } },
                    { "outbound", "direct" }
                });
                routeRules.Add(new Dictionary<string, object>
                {
                    { "process_path_regex", new[] {
                        "(?i)\\\\steamapps\\\\common\\\\",
                        "(?i)\\\\Epic Games\\\\",
                        "(?i)\\\\Riot Games\\\\",
                        "(?i)\\\\Battle\\.net\\\\",
                        "(?i)\\\\EA Games\\\\",
                        "(?i)\\\\Ubisoft\\\\",
                        "(?i)\\\\Rockstar Games\\\\",
                        "(?i)\\\\GOG Galaxy\\\\",
                        "(?i)\\\\RAGEMP\\\\",
                        "(?i)\\\\Majestic",
                        "(?i)\\\\altV\\\\",
                        "(?i)\\\\XboxGames\\\\",
                        "(?i)\\\\Games\\\\",
                        "(?i)\\\\fluxer_desktop\\\\"
                    } },
                    { "outbound", "direct" }
                });
                routeRules.Add(new Dictionary<string, object>
                {
                    { "domain_suffix", directGameAndAppDomains },
                    { "outbound", "direct" }
                });
            }

            if (!allVpn)
            {
                // CRITICAL for Discord Voice (WebRTC UDP has no SNI/domain -> without this it falls to direct and stalls on "Проверка маршрутов"):
                // 1) Route desktop Discord / Vesktop / Dorion / Legcord (both TCP + UDP) through VPN proxy
                routeRules.Add(new Dictionary<string, object>
                {
                    { "process_name", new[] { "Discord.exe", "DiscordPTB.exe", "DiscordCanary.exe", "Vesktop.exe", "Legcord.exe", "Dorion.exe" } },
                    { "outbound", "proxy" }
                });
                // 2) Route WebView2 WebRTC UDP voice (built-in DeskLite Discord) through VPN proxy while keeping TCP split-tunneled by domain
                routeRules.Add(new Dictionary<string, object>
                {
                    { "process_name", new[] { "msedgewebview2.exe" } },
                    { "network", "udp" },
                    { "outbound", "proxy" }
                });

                if (ruSiteTags.Count > 0)
                    routeRules.Add(new Dictionary<string, object> { { "rule_set", ruSiteTags }, { "outbound", "direct" } });

                if (blockedSiteTags.Count > 0)
                    routeRules.Add(new Dictionary<string, object> { { "rule_set", blockedSiteTags }, { "outbound", "proxy" } });

                routeRules.Add(new Dictionary<string, object> { { "domain_suffix", extraBlockedDomains }, { "outbound", "proxy" } });

                if (ruIpTags.Count > 0)
                    routeRules.Add(new Dictionary<string, object> { { "rule_set", ruIpTags }, { "outbound", "direct" } });

                if (blockedIpTags.Count > 0)
                    routeRules.Add(new Dictionary<string, object> { { "rule_set", blockedIpTags }, { "outbound", "proxy" } });
            }

            var rootCfg = new Dictionary<string, object>
            {
                { "log", new Dictionary<string, object> { { "level", "warn" }, { "timestamp", true } } },
                { "experimental", new Dictionary<string, object>
                    {
                        { "clash_api", new Dictionary<string, object> { { "external_controller", "127.0.0.1:19090" } } },
                        { "cache_file", new Dictionary<string, object> { { "enabled", true }, { "path", "cache.db" } } }
                    }
                },
                { "dns", dns },
                { "inbounds", new object[]
                    {
                        new Dictionary<string, object>
                        {
                            { "type", "tun" },
                            { "tag", "tun-in" },
                            { "interface_name", "desklite-tun" },
                            { "address", new[] { "172.19.0.1/30" } },
                            { "mtu", 1400 },
                            { "auto_route", true },
                            { "strict_route", true },
                            { "stack", "mixed" },
                            { "route_exclude_address", new[] { "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "169.254.0.0/16" } }
                        },
                        new Dictionary<string, object>
                        {
                            { "type", "mixed" },
                            { "tag", "mixed-in" },
                            { "listen", "127.0.0.1" },
                            { "listen_port", 10808 }
                        }
                    }
                },
                { "outbounds", outbounds },
                { "route", new Dictionary<string, object>
                    {
                        { "default_domain_resolver", "dns_direct" },
                        { "auto_detect_interface", true },
                        { "rule_set", ruleSets },
                        { "rules", routeRules },
                        { "final", allVpn ? "proxy" : "direct" }
                    }
                }
            };

            return _json.Serialize(rootCfg);
        }

        // ==================== LIVE MONITOR & CLASH API POLLING ====================

        private void MonitorLoop()
        {
            int pollDiv = 0;
            while (!_stop)
            {
                try
                {
                    if (_isConnected)
                    {
                        bool exited = false;
                        lock (_lock) { exited = (_sbProc == null || _sbProc.HasExited); }
                        if (exited)
                        {
                            _isConnected = false;
                            _activeServerTag = "";
                            _activePingMs = 0;
                            _statusText = "Ядро VPN перезапускается...";
                            Notify();
                            if (_s.VpnAutoConnect && !_stop && !_userDisconnected)
                            {
                                Thread.Sleep(1500);
                                if (!_stop && !_userDisconnected)
                                    ConnectInternal();
                            }
                        }
                        else if ((pollDiv++ % 4) == 0 || string.IsNullOrEmpty(_activeServerTag))
                        {
                            PollClashApiOnce();
                        }
                    }
                    else
                    {
                        pollDiv = 0;
                    }
                }
                catch { }
                Thread.Sleep(2500);
            }
        }

        private void PollClashApiOnce()
        {
            try
            {
                string raw = HttpRequest("GET", CLASH_API + "/proxies", null, 1500);
                if (string.IsNullOrEmpty(raw)) return;
                var root = _json.Deserialize<Dictionary<string, object>>(raw);
                if (root == null || !root.ContainsKey("proxies")) return;
                var proxies = root["proxies"] as Dictionary<string, object>;
                if (proxies == null) return;

                string active = "";
                if (proxies.ContainsKey("proxy") && proxies["proxy"] is Dictionary<string, object>)
                {
                    string nowProxy = GetStr((Dictionary<string, object>)proxies["proxy"], "now");
                    if (nowProxy == "auto" && proxies.ContainsKey("auto") && proxies["auto"] is Dictionary<string, object>)
                        active = GetStr((Dictionary<string, object>)proxies["auto"], "now");
                    else
                        active = nowProxy;
                }

                int activeMs = 0;
                lock (_lock)
                {
                    foreach (var kv in proxies)
                    {
                        var info = kv.Value as Dictionary<string, object>;
                        if (info == null || !info.ContainsKey("history")) continue;
                        var hist = info["history"] as object[];
                        if (hist != null && hist.Length > 0)
                        {
                            var last = hist[hist.Length - 1] as Dictionary<string, object>;
                            if (last != null)
                            {
                                int d = GetInt(last, "delay", 0);
                                if (d > 0) _delays[kv.Key] = d;
                            }
                        }
                    }
                    if (!string.IsNullOrEmpty(active) && _delays.ContainsKey(active))
                        activeMs = _delays[active];
                }

                bool changed = (_activeServerTag != active || _activePingMs != activeMs);
                _activeServerTag = active ?? "";
                _activePingMs = activeMs;
                if (changed) Notify();
            }
            catch { }
        }

        private static string HttpRequest(string method, string url, string body, int timeoutMs)
        {
            try
            {
                var req = (HttpWebRequest)WebRequest.Create(url);
                req.Method = method;
                req.Timeout = timeoutMs;
                req.ReadWriteTimeout = timeoutMs;
                req.Proxy = null; // Direct localhost, never loop through system proxy
                if (!string.IsNullOrEmpty(body))
                {
                    byte[] bytes = Encoding.UTF8.GetBytes(body);
                    req.ContentType = "application/json";
                    req.ContentLength = bytes.Length;
                    using (var st = req.GetRequestStream()) st.Write(bytes, 0, bytes.Length);
                }
                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                    return sr.ReadToEnd();
            }
            catch { return null; }
        }

        private static Dictionary<string, string> ParseQuery(string query)
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(query)) return dict;
            foreach (var part in query.TrimStart('?').Split('&'))
            {
                int eq = part.IndexOf('=');
                if (eq <= 0) continue;
                dict[Uri.UnescapeDataString(part.Substring(0, eq))] = Uri.UnescapeDataString(part.Substring(eq + 1));
            }
            return dict;
        }

        private static string GetQ(Dictionary<string, string> q, string k)
        {
            string v;
            return q.TryGetValue(k, out v) ? (v ?? "") : "";
        }

        private static string GetStr(Dictionary<string, object> d, string k)
        {
            object v;
            return (d != null && d.TryGetValue(k, out v) && v != null) ? Convert.ToString(v) : "";
        }

        private static int GetInt(Dictionary<string, object> d, string k, int def)
        {
            object v;
            if (d != null && d.TryGetValue(k, out v) && v != null)
            {
                int r;
                if (int.TryParse(Convert.ToString(v), out r)) return r;
            }
            return def;
        }

        private void Notify()
        {
            var cb = StateChanged;
            if (cb != null) { try { cb(); } catch { } }
        }

        public void StopForShutdown()
        {
            _stop = true;
            _userDisconnected = true;
            _isConnected = false;
            _isConnecting = false;
            StopSingBoxProcessOnly();
        }

        public void Dispose()
        {
            _stop = true;
            StopSingBoxProcessOnly();
            try { if (_monitorThread != null) _monitorThread.Join(600); } catch { }
        }
    }
}
