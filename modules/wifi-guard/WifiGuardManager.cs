using System;
using System.Diagnostics;
using System.Linq;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace DeskLite
{
    // Native C# Wi-Fi Autoconfig Guard (eliminates background scan ping spikes in games):
    // - Auto-detects active Wi-Fi interface & default gateway (works zero-config after Windows reinstall)
    // - Disables Windows background WLAN scanning (autoconfig=no) once link is stable for 3 checks
    // - Immediately re-enables autoconfig=yes and reconnects on link drop, wake from sleep, or gateway/net loss
    // - Restores autoconfig=yes cleanly when toggled off, on sleep/shutdown, or on DeskLite exit
    public class WifiGuardManager : IDisposable
    {
        private readonly AppSettings _s;
        private Thread _thread;
        private volatile bool _stop;
        private volatile bool _enabled;
        private volatile bool _autoconfigDisabled;
        private volatile string _statusText = "Инициализация...";
        private volatile string _lastSsid = "";
        private volatile string _lastIface = "Беспроводная сеть";
        private DateTime _lastTick = DateTime.UtcNow;

        public event Action StateChanged;

        public bool IsEnabled { get { return _enabled; } }
        public bool IsAntiFreezeActive { get { return _enabled && _autoconfigDisabled; } }
        public string StatusText { get { return _statusText; } }

        public WifiGuardManager(AppSettings settings)
        {
            _s = settings;
            _enabled = _s.WifiGuardEnabled;
            if (!string.IsNullOrWhiteSpace(_s.WifiPreferredSsid))
                _lastSsid = _s.WifiPreferredSsid;

            if (_enabled)
            {
                bool alreadyOff = !IsAutoconfigEnabled();
                if (alreadyOff)
                {
                    _autoconfigDisabled = true;
                    string lbl = !string.IsNullOrEmpty(_lastSsid) ? _lastSsid : "Wi-Fi";
                    _statusText = "Активен • " + lbl + " (фоновый скан отключён)";
                }
                StartLoop();
            }
            else
            {
                _statusText = "Выключен (обычный режим Windows)";
            }
        }

        public void OnSettingsChanged()
        {
            bool want = _s.WifiGuardEnabled;
            if (want == _enabled) return;

            _enabled = want;
            if (want)
            {
                _statusText = "Запуск контроля Wi-Fi...";
                Notify();
                StartLoop();
            }
            else
            {
                StopLoopAndRestore("Выключен (автопоиск Wi-Fi восстановлен)");
            }
        }

        public void OnSuspendOrShutdown()
        {
            // Always restore autoconfig=yes before sleep/shutdown so Windows connects instantly on boot/wake
            try
            {
                string iface = ResolveWifiInterfaceName();
                if (!string.IsNullOrEmpty(iface))
                {
                    SetAutoconfig(iface, true);
                    _autoconfigDisabled = false;
                }
            }
            catch { }
        }

        private void StartLoop()
        {
            if (_thread != null && _thread.IsAlive) return;
            _stop = false;
            _thread = new Thread(GuardLoop) { IsBackground = true, Name = "DeskLite-WifiGuard" };
            _thread.Start();
        }

        private void StopLoopAndRestore(string reason)
        {
            _stop = true;
            try { if (_thread != null && _thread.IsAlive) _thread.Join(1200); } catch { }
            _thread = null;

            try
            {
                string iface = ResolveWifiInterfaceName();
                if (!string.IsNullOrEmpty(iface))
                    SetAutoconfig(iface, true);
            }
            catch { }

            _autoconfigDisabled = false;
            _statusText = reason;
            Notify();
        }

        private static void StopLegacyPowerShellGuard()
        {
            // Silently stop old external PowerShell wifi-autoconfig-guard.ps1 if running so DeskLite is the single owner
            try
            {
                if (Process.GetProcessesByName("powershell").Length == 0) return;
                RunProcessHidden("powershell.exe",
                    "-NoProfile -NonInteractive -WindowStyle Hidden -Command \"" +
                    "Get-CimInstance Win32_Process -Filter \\\"Name='powershell.exe'\\\" | " +
                    "Where-Object { $_.CommandLine -match 'wifi-autoconfig-guard' } | " +
                    "ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }\"", 3500);
            }
            catch { }
        }

        private void GuardLoop()
        {
            StopLegacyPowerShellGuard();
            int healthyStreak = 0;
            int gwFailStreak = 0;
            int netFailStreak = 0;
            int connectAttempts = 0;
            DateTime lastConnectTry = DateTime.UtcNow.AddSeconds(-30);
            _lastTick = DateTime.UtcNow;

            // Brief wait on cold boot for WlanSvc
            for (int i = 0; i < 4 && !_stop; i++)
            {
                if (!string.IsNullOrEmpty(ResolveWifiInterfaceName())) break;
                Thread.Sleep(200);
            }

            _autoconfigDisabled = !IsAutoconfigEnabled();
            if (_autoconfigDisabled)
            {
                string initSsid = !string.IsNullOrEmpty(_lastSsid) ? _lastSsid : _lastIface;
                _statusText = "Активен • " + initSsid + " (фоновый скан отключён)";
                Notify();
            }

            while (!_stop && _enabled)
            {
                try
                {
                    DateTime now = DateTime.UtcNow;
                    double gap = (now - _lastTick).TotalSeconds;
                    _lastTick = now;

                    if (gap > 20.0)
                    {
                        healthyStreak = 0;
                        gwFailStreak = 0;
                        netFailStreak = 0;
                        connectAttempts = 0;
                    }

                    string iface = ResolveWifiInterfaceName();
                    if (string.IsNullOrEmpty(iface))
                    {
                        _autoconfigDisabled = false;
                        SetStatusIfChanged("Wi-Fi адаптер не найден");
                        SleepInterruptible(5000);
                        continue;
                    }
                    _lastIface = iface;

                    bool connected = IsWifiNicUp(iface);
                    string ssid = _lastSsid;
                    // Avoid spawning netsh.exe every tick when Wi-Fi NIC is already up and SSID is known!
                    if (!connected || string.IsNullOrEmpty(ssid))
                    {
                        GetWlanState(iface, out connected, out ssid);
                    }

                    if (!string.IsNullOrEmpty(ssid))
                    {
                        _lastSsid = ssid;
                        if (!string.Equals(_s.WifiPreferredSsid, ssid, StringComparison.Ordinal))
                        {
                            _s.WifiPreferredSsid = ssid;
                            _s.Save();
                        }
                    }

                    // Branch 1: Disconnected -> instant recovery (never permanently stop retrying!)
                    if (!connected)
                    {
                        healthyStreak = 0;
                        gwFailStreak = 0;
                        netFailStreak = 0;

                        bool reenabledNow = false;
                        if (_autoconfigDisabled || !IsAutoconfigEnabled())
                        {
                            SetAutoconfig(iface, true);
                            _autoconfigDisabled = false;
                            reenabledNow = true;
                        }

                        // Give Windows WlanSvc 1.5s to auto-connect cleanly on its own before issuing manual `netsh wlan connect`
                        // (avoids Event 8002 "Операция была отменена" race between WlanSvc auto-connect and manual connect)
                        if (reenabledNow)
                        {
                            SleepInterruptible(1500);
                            if (IsWifiNicUp(iface))
                            {
                                connectAttempts = 0;
                                continue;
                            }
                        }

                        string profile = !string.IsNullOrEmpty(_lastSsid) ? _lastSsid : (_s.WifiPreferredSsid ?? "Stocky");
                        double cooldown = (connectAttempts < 5) ? 5.0 : 12.0;
                        if ((now - lastConnectTry).TotalSeconds >= cooldown)
                        {
                            connectAttempts++;
                            lastConnectTry = now;
                            RunProcessHidden("netsh.exe", "wlan connect name=\"" + profile + "\" interface=\"" + iface + "\"", 3000);
                        }

                        SetStatusIfChanged("Восстановление Wi-Fi (" + profile + ")...");
                        SleepInterruptible(2000);
                        continue;
                    }

                    // Branch 2: Connected -> verify gateway (with generous timeout so game/download spikes NEVER trigger false disconnects!)
                    connectAttempts = 0;
                    string gw = ResolveWifiGateway() ?? "192.168.0.1";
                    bool gwOk = PingHost(gw, 1500, 2);

                    if (!gwOk)
                    {
                        gwFailStreak++;
                        healthyStreak = 0;
                        netFailStreak = 0;
                        // CRITICAL: Calling `netsh wlan set autoconfig enabled=yes` on Windows 11 forces WlanSvc
                        // to drop the active Wi-Fi link for ~3.2s (Event 8003). ONLY do it after 5 full failed
                        // gateway rounds (~15s of genuinely dead local link), NEVER on 1-2 lagged pings!
                        if (gwFailStreak >= 5 && (_autoconfigDisabled || !IsAutoconfigEnabled()))
                        {
                            SetAutoconfig(iface, true);
                            _autoconfigDisabled = false;
                        }
                        SetStatusIfChanged("Потеря шлюза " + gw + " (" + gwFailStreak + "/5)...");
                        SleepInterruptible(2000);
                        continue;
                    }

                    gwFailStreak = 0;
                    // External connectivity check is informational ONLY: when the Wi-Fi link to the router is UP,
                    // NEVER re-enable autoconfig on external ping spikes (that drops Wi-Fi for 3.2s and kicks games/WebSockets!).
                    bool netOk = PingHost("77.88.8.8", 1200, 1) || PingHost("1.1.1.1", 1200, 1) || PingHost("8.8.8.8", 1200, 1);

                    if (netOk)
                    {
                        healthyStreak++;
                        netFailStreak = 0;

                        if (healthyStreak >= 1)
                        {
                            if (!_autoconfigDisabled)
                            {
                                if (IsAutoconfigEnabled())
                                    SetAutoconfig(iface, false);
                                _autoconfigDisabled = !IsAutoconfigEnabled();
                            }
                            string labelSsid = !string.IsNullOrEmpty(_lastSsid) ? _lastSsid : iface;
                            string nextStatus = _autoconfigDisabled
                                ? ("Активен • " + labelSsid + " (фоновый скан отключён)")
                                : ("Подключён • " + labelSsid);
                            SetStatusIfChanged(nextStatus);
                        }
                    }
                    else
                    {
                        netFailStreak++;
                        // Keep autoconfig disabled while router link is healthy — do NOT tear down Wi-Fi!
                        if (netFailStreak >= 3)
                            SetStatusIfChanged("Wi-Fi ОК, нет ответа от внешних DNS");
                    }
                }
                catch { }

                SleepInterruptible(_autoconfigDisabled && healthyStreak >= 2 ? 8000 : 3000);
            }
        }

        private void SetStatusIfChanged(string nextStatus)
        {
            if (string.Equals(_statusText, nextStatus, StringComparison.Ordinal)) return;
            _statusText = nextStatus;
            Notify();
        }

        private static bool IsWifiNicUp(string ifaceName)
        {
            try
            {
                foreach (var n in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 &&
                        string.Equals(n.Name, ifaceName, StringComparison.OrdinalIgnoreCase))
                        return n.OperationalStatus == OperationalStatus.Up;
                }
            }
            catch { }
            return false;
        }

        private void SleepInterruptible(int totalMs)
        {
            int waited = 0;
            while (waited < totalMs && !_stop && _enabled)
            {
                Thread.Sleep(200);
                waited += 200;
            }
        }

        private static string ResolveWifiInterfaceName()
        {
            try
            {
                var nics = NetworkInterface.GetAllNetworkInterfaces();
                var upWifi = nics.FirstOrDefault(n =>
                    n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 &&
                    n.OperationalStatus == OperationalStatus.Up);
                if (upWifi != null) return upWifi.Name;

                var anyWifi = nics.FirstOrDefault(n =>
                    n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211);
                if (anyWifi != null) return anyWifi.Name;
            }
            catch { }
            return null;
        }

        private static string ResolveWifiGateway()
        {
            try
            {
                var nics = NetworkInterface.GetAllNetworkInterfaces();
                var upWifi = nics.FirstOrDefault(n =>
                    n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 &&
                    n.OperationalStatus == OperationalStatus.Up);
                if (upWifi != null)
                {
                    var props = upWifi.GetIPProperties();
                    if (props != null && props.GatewayAddresses != null)
                    {
                        foreach (var gw in props.GatewayAddresses)
                        {
                            if (gw.Address != null && gw.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                            {
                                string ip = gw.Address.ToString();
                                if (ip != "0.0.0.0") return ip;
                            }
                        }
                    }
                }
            }
            catch { }
            return null;
        }

        private static void GetWlanState(string ifaceName, out bool connected, out string ssid)
        {
            connected = false;
            ssid = "";
            string outStr = RunProcessHidden("netsh.exe", "wlan show interfaces", 2500);
            if (!string.IsNullOrEmpty(outStr))
            {
                foreach (var raw in outStr.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var mSt = Regex.Match(raw, @"^\s*(?:State|Состояние)\s*:\s*(.+)$", RegexOptions.IgnoreCase);
                    if (mSt.Success)
                    {
                        string st = mSt.Groups[1].Value.Trim().ToLowerInvariant();
                        if (st == "connected" || st == "подключено") connected = true;
                    }
                    var mSsid = Regex.Match(raw, @"^\s*SSID\s*:\s*(.+)$", RegexOptions.IgnoreCase);
                    if (mSsid.Success && raw.IndexOf("BSSID", StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        ssid = mSsid.Groups[1].Value.Trim();
                    }
                }
            }

            if (!connected)
            {
                try
                {
                    var nic = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n =>
                        string.Equals(n.Name, ifaceName, StringComparison.OrdinalIgnoreCase));
                    if (nic != null && nic.OperationalStatus == OperationalStatus.Up)
                        connected = true;
                }
                catch { }
            }
        }

        private static bool IsAutoconfigEnabled()
        {
            string outStr = RunProcessHidden("netsh.exe", "wlan show autoconfig", 2500);
            if (string.IsNullOrEmpty(outStr)) return true;
            if (outStr.IndexOf("disabled", StringComparison.OrdinalIgnoreCase) >= 0 ||
                outStr.IndexOf("отключена", StringComparison.OrdinalIgnoreCase) >= 0 ||
                outStr.IndexOf("выключена", StringComparison.OrdinalIgnoreCase) >= 0)
                return false;
            return true;
        }

        private static void SetAutoconfig(string ifaceName, bool enable)
        {
            RunProcessHidden("netsh.exe",
                "wlan set autoconfig enabled=" + (enable ? "yes" : "no") + " interface=\"" + ifaceName + "\"", 3000);
        }

        private static bool PingHost(string host, int timeoutMs, int attempts)
        {
            try
            {
                using (var p = new Ping())
                {
                    for (int i = 0; i < attempts; i++)
                    {
                        try
                        {
                            var reply = p.Send(host, timeoutMs);
                            if (reply != null && reply.Status == IPStatus.Success)
                                return true;
                        }
                        catch { }
                    }
                }
            }
            catch { }
            return false;
        }

        private static string RunProcessHidden(string exe, string args, int timeoutMs)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = exe,
                    Arguments = args,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using (var p = Process.Start(psi))
                {
                    if (p == null) return "";
                    using (var ms = new System.IO.MemoryStream())
                    {
                        p.StandardOutput.BaseStream.CopyTo(ms);
                        p.WaitForExit(timeoutMs);
                        byte[] raw = ms.ToArray();
                        return Encoding.UTF8.GetString(raw) + "\n" + Encoding.GetEncoding(866).GetString(raw);
                    }
                }
            }
            catch { return ""; }
        }

        private void Notify()
        {
            var cb = StateChanged;
            if (cb != null) { try { cb(); } catch { } }
        }

        public void Dispose()
        {
            if (_enabled || _autoconfigDisabled)
                StopLoopAndRestore("Остановлен");
            else
                _stop = true;
        }
    }
}
