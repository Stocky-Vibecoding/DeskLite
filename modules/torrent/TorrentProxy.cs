using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace DeskLite.Modules.Torrent
{
    /// <summary>
    /// Isolated no-TUN sing-box mixed HTTP/SOCKS5 micro-proxy ONLY for Torrent tracker announces (or full proxy mode).
    /// - Zero TUN driver, zero Windows route modifications, zero impact on game ping.
    /// - Reuses DeskLite/vpn/sing-box.exe via NTFS hardlink (torrent-proxy.exe) so VpnManager never kills it.
    /// - Uses only user's own VPN nodes (nodes_cache.json / config.json) if configured,
    ///   and degrades gracefully to direct P2P mode when VPN is not configured.
    /// </summary>
    internal sealed class TorrentProxy : IDisposable
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CreateHardLink(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

        private readonly string _dataDir;
        private readonly string _workDir;
        private readonly object _lock = new object();
        private readonly JavaScriptSerializer _json = new JavaScriptSerializer { MaxJsonLength = 32 * 1024 * 1024 };
        private Process _proc;
        private int _port;
        private int _apiPort;
        private string _activeNodeTag = "";
        private string _unavailableReason = "";

        public string ProxyUrl { get { return _port > 0 ? ("http://127.0.0.1:" + _port) : ""; } }
        public string ActiveNodeTag { get { return _activeNodeTag; } }
        public string UnavailableReason { get { return _unavailableReason; } }
        public bool IsRunning
        {
            get
            {
                lock (_lock)
                {
                    return _proc != null && !_proc.HasExited && _port > 0 && IsPortOpen(_port);
                }
            }
        }

        public TorrentProxy(string deskLiteDataDir, string torrentWorkDir)
        {
            _dataDir = deskLiteDataDir;
            _workDir = torrentWorkDir;
        }

        public bool EnsureStarted()
        {
            lock (_lock)
            {
                if (_proc != null && !_proc.HasExited && _port > 0 && IsPortOpen(_port))
                    return true;

                StopLocked();
                _activeNodeTag = "";
                _unavailableReason = "";

                string vpnDir = Path.Combine(_dataDir, "vpn");
                string singBoxSrc = Path.Combine(vpnDir, "sing-box.exe");
                if (!File.Exists(singBoxSrc))
                {
                    _unavailableReason = "sing-box не установлен (модуль VPN не загружен)";
                    return false;
                }

                var nodes = LoadNodes(vpnDir);
                if (nodes.Count == 0)
                {
                    _unavailableReason = "VPN подписка не добавлена (работаем напрямую)";
                    return false;
                }

                string proxyDir = Path.Combine(_workDir, "proxy");
                Directory.CreateDirectory(proxyDir);
                string proxyExe = EnsureProxyExe(singBoxSrc, Path.Combine(proxyDir, "torrent-proxy.exe"));
                if (string.IsNullOrEmpty(proxyExe) || !File.Exists(proxyExe))
                {
                    _unavailableReason = "не удалось подготовить torrent-proxy.exe";
                    return false;
                }

                KillStaleTorrentProxies();

                int port = PickFreeLoopbackPort();
                int apiPort = PickFreeLoopbackPort();
                if (port <= 0 || apiPort <= 0 || apiPort == port)
                {
                    _unavailableReason = "нет свободных локальных портов";
                    return false;
                }

                string cfgPath = Path.Combine(proxyDir, "torrent_proxy_config.json");
                File.WriteAllText(cfgPath, BuildConfigJson(nodes, port, apiPort), new UTF8Encoding(false));

                try
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = proxyExe,
                        Arguments = "run -c \"" + cfgPath + "\"",
                        WorkingDirectory = proxyDir,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        WindowStyle = ProcessWindowStyle.Hidden
                    };
                    _proc = Process.Start(psi);
                    if (_proc == null)
                    {
                        _unavailableReason = "не удалось запустить sing-box";
                        return false;
                    }
                }
                catch
                {
                    StopLocked();
                    _unavailableReason = "ошибка запуска sing-box";
                    return false;
                }

                bool ready = false;
                for (int i = 0; i < 30; i++)
                {
                    if (_proc.HasExited)
                    {
                        StopLocked();
                        _unavailableReason = "sing-box завершился при старте";
                        return false;
                    }
                    if (IsPortOpen(port) && IsPortOpen(apiPort))
                    {
                        ready = true;
                        break;
                    }
                    Thread.Sleep(120);
                }

                if (!ready)
                {
                    StopLocked();
                    _unavailableReason = "таймаут инициализации прокси";
                    return false;
                }

                _port = port;
                _apiPort = apiPort;

                string liveTag = WarmupAndVerifyLiveNode(apiPort);
                if (string.IsNullOrEmpty(liveTag))
                {
                    StopLocked();
                    _unavailableReason = "нет живых серверов VPN (работаем напрямую)";
                    return false;
                }

                _activeNodeTag = liveTag;
                return true;
            }
        }

        private string WarmupAndVerifyLiveNode(int apiPort)
        {
            try
            {
                string url = "http://127.0.0.1:" + apiPort + "/group/auto/delay?url=https%3A%2F%2Fwww.gstatic.com%2Fgenerate_204&timeout=2400";
                var req = (HttpWebRequest)WebRequest.Create(url);
                req.Method = "GET";
                req.Proxy = null;
                req.Timeout = 3200;
                req.ReadWriteTimeout = 3200;
                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                {
                    string body = sr.ReadToEnd();
                    var delays = _json.Deserialize<Dictionary<string, object>>(body);
                    if (delays != null)
                    {
                        string bestTag = "";
                        int bestMs = int.MaxValue;
                        foreach (var kv in delays)
                        {
                            int ms;
                            if (int.TryParse(Convert.ToString(kv.Value), out ms) && ms > 0 && ms < bestMs)
                            {
                                bestMs = ms;
                                bestTag = kv.Key;
                            }
                        }
                        if (!string.IsNullOrEmpty(bestTag))
                            return bestTag;
                    }
                }
            }
            catch { }
            return "";
        }

        public void Stop()
        {
            lock (_lock) { StopLocked(); }
        }

        private void StopLocked()
        {
            _port = 0;
            _apiPort = 0;
            _activeNodeTag = "";
            if (_proc != null)
            {
                try { if (!_proc.HasExited) _proc.Kill(); } catch { }
                try { _proc.WaitForExit(800); } catch { }
                try { _proc.Dispose(); } catch { }
                _proc = null;
            }
        }

        public static void KillStaleTorrentProxies()
        {
            try
            {
                var procs = Process.GetProcessesByName("torrent-proxy");
                for (int i = 0; i < procs.Length; i++)
                {
                    using (var p = procs[i])
                    {
                        try { if (!p.HasExited) p.Kill(); } catch { }
                    }
                }
            }
            catch { }
        }

        private static string EnsureProxyExe(string src, string dst)
        {
            try
            {
                if (File.Exists(dst))
                {
                    var fiSrc = new FileInfo(src);
                    var fiDst = new FileInfo(dst);
                    if (fiSrc.Length == fiDst.Length) return dst;
                    KillStaleTorrentProxies();
                    try { File.Delete(dst); } catch { }
                }
                if (CreateHardLink(dst, src, IntPtr.Zero) && File.Exists(dst))
                    return dst;
                File.Copy(src, dst, true);
                return dst;
            }
            catch
            {
                return File.Exists(dst) ? dst : "";
            }
        }

        private List<Dictionary<string, object>> LoadNodes(string vpnDir)
        {
            var preferred = new List<Dictionary<string, object>>();
            var fallback = new List<Dictionary<string, object>>();
            var seenTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            string[] files =
            {
                Path.Combine(vpnDir, "nodes_cache.json"),
                Path.Combine(vpnDir, "config.json")
            };

            foreach (var f in files)
            {
                if (!File.Exists(f)) continue;
                try
                {
                    string raw = File.ReadAllText(f, Encoding.UTF8);
                    object parsed = _json.DeserializeObject(raw);
                    object[] arr = null;
                    if (parsed is object[]) arr = (object[])parsed;
                    else if (parsed is Dictionary<string, object>)
                    {
                        var d = (Dictionary<string, object>)parsed;
                        if (d.ContainsKey("outbounds")) arr = d["outbounds"] as object[];
                    }
                    if (arr == null) continue;

                    foreach (var item in arr)
                    {
                        var ob = item as Dictionary<string, object>;
                        if (ob == null) continue;
                        string type = GetStr(ob, "type").ToLowerInvariant();
                        if (type != "vless" && type != "hysteria2" && type != "trojan" && type != "vmess" && type != "shadowsocks")
                            continue;
                        string tag = GetStr(ob, "tag");
                        string server = GetStr(ob, "server");
                        if (string.IsNullOrEmpty(tag) || string.IsNullOrEmpty(server)) continue;
                        if (!seenTags.Add(tag)) continue;

                        bool isRuOrBridge =
                            tag.IndexOf("Россия", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            tag.IndexOf("Москва", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            tag.IndexOf("Санкт-", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            tag.IndexOf("Екатеринбург", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            tag.IndexOf("Хабаровск", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            tag.IndexOf("Мост", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            tag.IndexOf("LTE", StringComparison.OrdinalIgnoreCase) >= 0;

                        if (!isRuOrBridge) preferred.Add(ob);
                        else fallback.Add(ob);
                    }
                    if (preferred.Count >= 12) break;
                }
                catch { }
            }

            var chosen = preferred.Count > 0 ? preferred : fallback;
            chosen.Sort((a, b) => NodeRank(a).CompareTo(NodeRank(b)));
            if (chosen.Count > 24) chosen = chosen.GetRange(0, 24);
            return chosen;
        }

        private static int NodeRank(Dictionary<string, object> ob)
        {
            string tag = GetStr(ob, "tag").ToLowerInvariant();
            string type = GetStr(ob, "type").ToLowerInvariant();
            int score = 20;
            // Dedicated Torrent-friendly nodes get top priority
            if (tag.Contains("torrent") || tag.Contains("торрент")) score -= 10;
            if (tag.Contains("reality") || type == "hysteria2") score -= 4;
            if (tag.Contains("нидерланд") || tag.Contains("герман") || tag.Contains("финлянд") ||
                tag.Contains("польш") || tag.Contains("швец") || tag.Contains("латв") ||
                tag.Contains("эстон") || tag.Contains("норвег"))
                score -= 3;
            return score;
        }

        private string BuildConfigJson(List<Dictionary<string, object>> nodes, int port, int apiPort)
        {
            var tags = new List<string>(nodes.Count);
            foreach (var n in nodes) tags.Add(GetStr(n, "tag"));

            var outbounds = new List<object>
            {
                new Dictionary<string, object>
                {
                    { "type", "urltest" },
                    { "tag", "auto" },
                    { "outbounds", tags },
                    { "url", "https://www.gstatic.com/generate_204" },
                    { "interval", "2m" },
                    { "tolerance", 60 },
                    { "idle_timeout", "30m" }
                },
                new Dictionary<string, object>
                {
                    { "type", "direct" },
                    { "tag", "direct" }
                }
            };
            foreach (var n in nodes) outbounds.Add(n);

            var cfg = new Dictionary<string, object>
            {
                { "log", new Dictionary<string, object> { { "level", "error" } } },
                { "experimental", new Dictionary<string, object>
                    {
                        { "clash_api", new Dictionary<string, object> { { "external_controller", "127.0.0.1:" + apiPort } } }
                    }
                },
                { "dns", new Dictionary<string, object>
                    {
                        { "servers", new object[]
                            {
                                new Dictionary<string, object> { { "tag", "dns_direct" }, { "type", "udp" }, { "server", "77.88.8.8" } }
                            }
                        },
                        { "strategy", "ipv4_only" },
                        { "final", "dns_direct" }
                    }
                },
                { "inbounds", new object[]
                    {
                        new Dictionary<string, object>
                        {
                            { "type", "mixed" },
                            { "tag", "mixed-in" },
                            { "listen", "127.0.0.1" },
                            { "listen_port", port }
                        }
                    }
                },
                { "outbounds", outbounds },
                { "route", new Dictionary<string, object>
                    {
                        { "default_domain_resolver", "dns_direct" },
                        { "rules", new object[]
                            {
                                new Dictionary<string, object> { { "ip_is_private", true }, { "outbound", "direct" } }
                            }
                        },
                        { "final", "auto" }
                    }
                }
            };
            return _json.Serialize(cfg);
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

        private static string GetStr(Dictionary<string, object> d, string k)
        {
            object v;
            return (d != null && d.TryGetValue(k, out v) && v != null) ? Convert.ToString(v) : "";
        }

        public void Dispose()
        {
            Stop();
        }
    }
}
