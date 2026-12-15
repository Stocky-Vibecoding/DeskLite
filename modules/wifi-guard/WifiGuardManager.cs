using System;
using System.Linq;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace DeskLite
{
    // Native C# Wi-Fi Autoconfig Guard via wlanapi.dll (0 child netsh.exe processes):
    // - Filters out Microsoft Wi-Fi Direct / Virtual adapters and binds strictly by real NIC GUID
    // - Disables Windows background WLAN scanning (autoconfig=no) once link is stable
    // - Immediately re-enables autoconfig=yes and lets WlanSvc auto-reconnect cleanly on link drop
    // - Restores autoconfig=yes in <1ms on suspend/shutdown without spawning netsh.exe (no 0xc0000142)
    public class WifiGuardManager : IDisposable
    {
        private readonly AppSettings _s;
        private Thread _thread;
        private volatile bool _stop;
        private volatile bool _enabled;
        private volatile bool _autoconfigDisabled;
        private volatile string _statusText = "Инициализация...";
        private volatile string _lastSsid = "";
        private volatile string _lastProfile = "";
        private Guid _ifaceGuid = Guid.Empty;
        private long _pauseUntilTicks;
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
            {
                _lastSsid = _s.WifiPreferredSsid;
                _lastProfile = _s.WifiPreferredSsid;
            }

            if (_enabled)
            {
                Guid guid = ResolveRealWifiGuid();
                if (guid != Guid.Empty)
                {
                    _ifaceGuid = guid;
                    bool alreadyOff = !WlanNative.IsAutoconfigEnabled(guid);
                    if (alreadyOff)
                    {
                        _autoconfigDisabled = true;
                        string lbl = !string.IsNullOrEmpty(_lastSsid) ? _lastSsid : "Wi-Fi";
                        _statusText = "Активен • " + lbl + " (фоновый скан отключён)";
                    }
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
                Interlocked.Exchange(ref _pauseUntilTicks, 0);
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
            // Pause loop for 15s so it never flips autoconfig back off during sleep/shutdown
            Interlocked.Exchange(ref _pauseUntilTicks, DateTime.UtcNow.AddSeconds(15).Ticks);
            try
            {
                Guid guid = (_ifaceGuid != Guid.Empty) ? _ifaceGuid : ResolveRealWifiGuid();
                if (guid != Guid.Empty)
                {
                    WlanNative.SetAutoconfig(guid, true);
                    _autoconfigDisabled = false;
                }
            }
            catch { }
        }

        public void OnResume()
        {
            Interlocked.Exchange(ref _pauseUntilTicks, 0);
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
                Guid guid = (_ifaceGuid != Guid.Empty) ? _ifaceGuid : ResolveRealWifiGuid();
                if (guid != Guid.Empty)
                    WlanNative.SetAutoconfig(guid, true);
            }
            catch { }

            _autoconfigDisabled = false;
            _statusText = reason;
            Notify();
        }

        private void GuardLoop()
        {
            int healthyStreak = 0;
            int gwFailStreak = 0;
            int netFailStreak = 0;
            int connectAttempts = 0;
            DateTime lastConnectTry = DateTime.UtcNow.AddSeconds(-30);
            _lastTick = DateTime.UtcNow;

            // Brief wait on cold boot for WlanSvc
            for (int i = 0; i < 6 && !_stop; i++)
            {
                Guid g = ResolveRealWifiGuid();
                if (g != Guid.Empty)
                {
                    _ifaceGuid = g;
                    break;
                }
                Thread.Sleep(250);
            }

            if (_ifaceGuid != Guid.Empty)
            {
                _autoconfigDisabled = !WlanNative.IsAutoconfigEnabled(_ifaceGuid);
                if (_autoconfigDisabled)
                {
                    string initSsid = !string.IsNullOrEmpty(_lastSsid) ? _lastSsid : "Wi-Fi";
                    _statusText = "Активен • " + initSsid + " (фоновый скан отключён)";
                    Notify();
                }
            }

            while (!_stop && _enabled)
            {
                try
                {
                    long pauseTicks = Interlocked.Read(ref _pauseUntilTicks);
                    if (pauseTicks > 0 && DateTime.UtcNow.Ticks < pauseTicks)
                    {
                        SleepInterruptible(500);
                        continue;
                    }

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

                    Guid guid = ResolveRealWifiGuid();
                    if (guid == Guid.Empty)
                    {
                        _autoconfigDisabled = false;
                        SetStatusIfChanged("Wi-Fi адаптер не найден");
                        SleepInterruptible(5000);
                        continue;
                    }
                    _ifaceGuid = guid;

                    bool connected;
                    string ssid;
                    string profile;
                    WlanNative.QueryConnection(guid, out connected, out ssid, out profile);

                    if (!connected)
                        connected = IsWifiNicUpByGuid(guid);

                    if (!string.IsNullOrEmpty(ssid))
                    {
                        _lastSsid = ssid;
                        if (!string.Equals(_s.WifiPreferredSsid, ssid, StringComparison.Ordinal))
                        {
                            _s.WifiPreferredSsid = ssid;
                            _s.Save();
                        }
                    }
                    if (!string.IsNullOrEmpty(profile))
                        _lastProfile = profile;

                    // Branch 1: Disconnected -> instant recovery (never permanently stop retrying!)
                    if (!connected)
                    {
                        healthyStreak = 0;
                        gwFailStreak = 0;
                        netFailStreak = 0;

                        bool reenabledNow = false;
                        if (_autoconfigDisabled || !WlanNative.IsAutoconfigEnabled(guid))
                        {
                            WlanNative.SetAutoconfig(guid, true);
                            _autoconfigDisabled = false;
                            reenabledNow = true;
                        }

                        // Give Windows WlanSvc up to 4.5s to auto-connect cleanly before manual WlanConnect
                        // (prevents triple reconnect race on boot/wake)
                        if (reenabledNow)
                        {
                            bool autoOk = false;
                            for (int w = 0; w < 9 && !_stop && _enabled; w++)
                            {
                                SleepInterruptible(500);
                                if (WlanNative.IsConnected(guid) || IsWifiNicUpByGuid(guid))
                                {
                                    autoOk = true;
                                    break;
                                }
                            }
                            if (autoOk)
                            {
                                connectAttempts = 0;
                                continue;
                            }
                        }

                        string targetProfile = !string.IsNullOrEmpty(_lastProfile)
                            ? _lastProfile
                            : (!string.IsNullOrEmpty(_lastSsid) ? _lastSsid : (_s.WifiPreferredSsid ?? ""));

                        if (!string.IsNullOrEmpty(targetProfile))
                        {
                            double cooldown = (connectAttempts < 5) ? 6.0 : 12.0;
                            if ((DateTime.UtcNow - lastConnectTry).TotalSeconds >= cooldown)
                            {
                                connectAttempts++;
                                lastConnectTry = DateTime.UtcNow;
                                WlanNative.ConnectProfile(guid, targetProfile);
                            }
                        }

                        SetStatusIfChanged(string.IsNullOrEmpty(targetProfile) ? "Ожидание подключения Wi-Fi..." : ("Восстановление Wi-Fi (" + targetProfile + ")..."));
                        SleepInterruptible(2000);
                        continue;
                    }

                    // Branch 2: Connected -> verify gateway of this exact physical NIC
                    connectAttempts = 0;
                    string gw = ResolveWifiGatewayByGuid(guid) ?? "192.168.0.1";
                    bool gwOk = PingHost(gw, 1500, 2);

                    if (!gwOk)
                    {
                        gwFailStreak++;
                        healthyStreak = 0;
                        netFailStreak = 0;
                        if (gwFailStreak >= 5 && (_autoconfigDisabled || !WlanNative.IsAutoconfigEnabled(guid)))
                        {
                            WlanNative.SetAutoconfig(guid, true);
                            _autoconfigDisabled = false;
                        }
                        SetStatusIfChanged("Потеря шлюза " + gw + " (" + gwFailStreak + "/5)...");
                        SleepInterruptible(2000);
                        continue;
                    }

                    gwFailStreak = 0;
                    bool netOk = PingHost("77.88.8.8", 1200, 1) || PingHost("1.1.1.1", 1200, 1) || PingHost("8.8.8.8", 1200, 1);

                    if (netOk)
                    {
                        healthyStreak++;
                        netFailStreak = 0;

                        if (healthyStreak >= 1)
                        {
                            if (!_autoconfigDisabled)
                            {
                                if (WlanNative.IsAutoconfigEnabled(guid))
                                    WlanNative.SetAutoconfig(guid, false);
                                _autoconfigDisabled = !WlanNative.IsAutoconfigEnabled(guid);
                            }
                            string labelSsid = !string.IsNullOrEmpty(_lastSsid) ? _lastSsid : "Wi-Fi";
                            string nextStatus = _autoconfigDisabled
                                ? ("Активен • " + labelSsid + " (фоновый скан отключён)")
                                : ("Подключён • " + labelSsid);
                            SetStatusIfChanged(nextStatus);
                        }
                    }
                    else
                    {
                        netFailStreak++;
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

        private void SleepInterruptible(int totalMs)
        {
            int waited = 0;
            while (waited < totalMs && !_stop && _enabled)
            {
                Thread.Sleep(200);
                waited += 200;
            }
        }

        private Guid ResolveRealWifiGuid()
        {
            Guid fromWlan = WlanNative.FindPrimaryInterfaceGuid(_ifaceGuid);
            if (fromWlan != Guid.Empty) return fromWlan;

            try
            {
                var nics = NetworkInterface.GetAllNetworkInterfaces()
                    .Where(n => n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 && !IsVirtualWifi(n.Name, n.Description))
                    .ToList();

                var preferred = nics.FirstOrDefault(n => MatchesGuid(n.Id, _ifaceGuid))
                    ?? nics.FirstOrDefault(n => n.OperationalStatus == OperationalStatus.Up)
                    ?? nics.FirstOrDefault();

                Guid parsed;
                if (preferred != null && Guid.TryParse(preferred.Id, out parsed))
                    return parsed;
            }
            catch { }
            return Guid.Empty;
        }

        private static bool IsVirtualWifi(string name, string description)
        {
            string d = description ?? "";
            string n = name ?? "";
            if (d.IndexOf("Wi-Fi Direct", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (d.IndexOf("Virtual", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (d.IndexOf("Microsoft Hosted", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (n.IndexOf('*') >= 0) return true;
            return false;
        }

        private static bool MatchesGuid(string nicId, Guid target)
        {
            if (target == Guid.Empty || string.IsNullOrEmpty(nicId)) return false;
            Guid parsed;
            return Guid.TryParse(nicId, out parsed) && parsed == target;
        }

        private static bool IsWifiNicUpByGuid(Guid guid)
        {
            if (guid == Guid.Empty) return false;
            try
            {
                foreach (var n in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (MatchesGuid(n.Id, guid))
                        return n.OperationalStatus == OperationalStatus.Up;
                }
            }
            catch { }
            return false;
        }

        private static string ResolveWifiGatewayByGuid(Guid guid)
        {
            if (guid == Guid.Empty) return null;
            try
            {
                var nic = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n => MatchesGuid(n.Id, guid));
                if (nic != null && nic.OperationalStatus == OperationalStatus.Up)
                {
                    var props = nic.GetIPProperties();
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

        private static class WlanNative
        {
            private const uint WLAN_CLIENT_VERSION = 2;
            private const uint OPCODE_AUTOCONF_ENABLED = 1;
            private const uint OPCODE_INTERFACE_STATE = 6;
            private const uint OPCODE_CURRENT_CONNECTION = 7;
            private const int STATE_CONNECTED = 1;

            [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
            private struct WLAN_INTERFACE_INFO
            {
                public Guid InterfaceGuid;
                [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
                public string strInterfaceDescription;
                public int isState;
            }

            [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
            private struct WLAN_CONNECTION_ATTRIBUTES_HEAD
            {
                public int isState;
                public int wlanConnectionMode;
                [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
                public string strProfileName;
                public uint uSSIDLength;
                [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
                public byte[] ucSSID;
            }

            [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
            private struct WLAN_CONNECTION_PARAMETERS
            {
                public int wlanConnectionMode;
                [MarshalAs(UnmanagedType.LPWStr)]
                public string strProfile;
                public IntPtr pDot11Ssid;
                public IntPtr pDesiredBssidList;
                public int dot11BssType;
                public uint dwFlags;
            }

            [DllImport("wlanapi.dll")]
            private static extern uint WlanOpenHandle(uint dwClientVersion, IntPtr pReserved, out uint pdwNegotiatedVersion, out IntPtr phClientHandle);

            [DllImport("wlanapi.dll")]
            private static extern uint WlanCloseHandle(IntPtr hClientHandle, IntPtr pReserved);

            [DllImport("wlanapi.dll")]
            private static extern void WlanFreeMemory(IntPtr pMemory);

            [DllImport("wlanapi.dll")]
            private static extern uint WlanEnumInterfaces(IntPtr hClientHandle, IntPtr pReserved, out IntPtr ppInterfaceList);

            [DllImport("wlanapi.dll")]
            private static extern uint WlanQueryInterface(IntPtr hClientHandle, [In] ref Guid pInterfaceGuid, uint OpCode, IntPtr pReserved, out uint pdwDataSize, out IntPtr ppData, IntPtr pWlanOpcodeValueType);

            [DllImport("wlanapi.dll")]
            private static extern uint WlanSetInterface(IntPtr hClientHandle, [In] ref Guid pInterfaceGuid, uint OpCode, uint dwDataSize, [In] ref int pData, IntPtr pReserved);

            [DllImport("wlanapi.dll")]
            private static extern uint WlanConnect(IntPtr hClientHandle, [In] ref Guid pInterfaceGuid, [In] ref WLAN_CONNECTION_PARAMETERS pConnectionParameters, IntPtr pReserved);

            public static Guid FindPrimaryInterfaceGuid(Guid preferredGuid)
            {
                IntPtr handle = IntPtr.Zero;
                IntPtr pList = IntPtr.Zero;
                try
                {
                    uint negVer;
                    if (WlanOpenHandle(WLAN_CLIENT_VERSION, IntPtr.Zero, out negVer, out handle) != 0)
                        return Guid.Empty;

                    if (WlanEnumInterfaces(handle, IntPtr.Zero, out pList) != 0 || pList == IntPtr.Zero)
                        return Guid.Empty;

                    int count = Marshal.ReadInt32(pList);
                    int itemSize = Marshal.SizeOf(typeof(WLAN_INTERFACE_INFO));
                    long basePtr = pList.ToInt64() + 8;

                    Guid connectedGuid = Guid.Empty;
                    Guid firstRealGuid = Guid.Empty;

                    for (int i = 0; i < count; i++)
                    {
                        var info = (WLAN_INTERFACE_INFO)Marshal.PtrToStructure(
                            new IntPtr(basePtr + (long)i * itemSize), typeof(WLAN_INTERFACE_INFO));

                        if (IsVirtualWifi("", info.strInterfaceDescription))
                            continue;

                        if (preferredGuid != Guid.Empty && info.InterfaceGuid == preferredGuid)
                            return info.InterfaceGuid;

                        if (info.isState == STATE_CONNECTED && connectedGuid == Guid.Empty)
                            connectedGuid = info.InterfaceGuid;

                        if (firstRealGuid == Guid.Empty)
                            firstRealGuid = info.InterfaceGuid;
                    }

                    return (connectedGuid != Guid.Empty) ? connectedGuid : firstRealGuid;
                }
                catch { return Guid.Empty; }
                finally
                {
                    if (pList != IntPtr.Zero) WlanFreeMemory(pList);
                    if (handle != IntPtr.Zero) WlanCloseHandle(handle, IntPtr.Zero);
                }
            }

            public static bool IsAutoconfigEnabled(Guid guid)
            {
                if (guid == Guid.Empty) return true;
                IntPtr handle = IntPtr.Zero;
                IntPtr pData = IntPtr.Zero;
                try
                {
                    uint negVer;
                    if (WlanOpenHandle(WLAN_CLIENT_VERSION, IntPtr.Zero, out negVer, out handle) != 0)
                        return true;

                    uint dataSize;
                    if (WlanQueryInterface(handle, ref guid, OPCODE_AUTOCONF_ENABLED, IntPtr.Zero, out dataSize, out pData, IntPtr.Zero) != 0 || pData == IntPtr.Zero)
                        return true;

                    return Marshal.ReadInt32(pData) != 0;
                }
                catch { return true; }
                finally
                {
                    if (pData != IntPtr.Zero) WlanFreeMemory(pData);
                    if (handle != IntPtr.Zero) WlanCloseHandle(handle, IntPtr.Zero);
                }
            }

            public static bool SetAutoconfig(Guid guid, bool enable)
            {
                if (guid == Guid.Empty) return false;
                IntPtr handle = IntPtr.Zero;
                try
                {
                    uint negVer;
                    if (WlanOpenHandle(WLAN_CLIENT_VERSION, IntPtr.Zero, out negVer, out handle) != 0)
                        return false;

                    int val = enable ? 1 : 0;
                    return WlanSetInterface(handle, ref guid, OPCODE_AUTOCONF_ENABLED, 4, ref val, IntPtr.Zero) == 0;
                }
                catch { return false; }
                finally
                {
                    if (handle != IntPtr.Zero) WlanCloseHandle(handle, IntPtr.Zero);
                }
            }

            public static bool IsConnected(Guid guid)
            {
                if (guid == Guid.Empty) return false;
                IntPtr handle = IntPtr.Zero;
                IntPtr pData = IntPtr.Zero;
                try
                {
                    uint negVer;
                    if (WlanOpenHandle(WLAN_CLIENT_VERSION, IntPtr.Zero, out negVer, out handle) != 0)
                        return false;

                    uint dataSize;
                    if (WlanQueryInterface(handle, ref guid, OPCODE_INTERFACE_STATE, IntPtr.Zero, out dataSize, out pData, IntPtr.Zero) != 0 || pData == IntPtr.Zero)
                        return false;

                    return Marshal.ReadInt32(pData) == STATE_CONNECTED;
                }
                catch { return false; }
                finally
                {
                    if (pData != IntPtr.Zero) WlanFreeMemory(pData);
                    if (handle != IntPtr.Zero) WlanCloseHandle(handle, IntPtr.Zero);
                }
            }

            public static void QueryConnection(Guid guid, out bool connected, out string ssid, out string profile)
            {
                connected = false;
                ssid = "";
                profile = "";
                if (guid == Guid.Empty) return;

                IntPtr handle = IntPtr.Zero;
                IntPtr pData = IntPtr.Zero;
                try
                {
                    uint negVer;
                    if (WlanOpenHandle(WLAN_CLIENT_VERSION, IntPtr.Zero, out negVer, out handle) != 0)
                        return;

                    uint dataSize;
                    if (WlanQueryInterface(handle, ref guid, OPCODE_CURRENT_CONNECTION, IntPtr.Zero, out dataSize, out pData, IntPtr.Zero) != 0 || pData == IntPtr.Zero)
                        return;

                    int headSize = Marshal.SizeOf(typeof(WLAN_CONNECTION_ATTRIBUTES_HEAD));
                    if (dataSize < headSize) return;

                    var head = (WLAN_CONNECTION_ATTRIBUTES_HEAD)Marshal.PtrToStructure(pData, typeof(WLAN_CONNECTION_ATTRIBUTES_HEAD));
                    connected = (head.isState == STATE_CONNECTED);
                    if (!string.IsNullOrEmpty(head.strProfileName))
                        profile = head.strProfileName.Trim();

                    if (head.ucSSID != null && head.uSSIDLength > 0 && head.uSSIDLength <= 32)
                        ssid = Encoding.UTF8.GetString(head.ucSSID, 0, (int)head.uSSIDLength).Trim();
                    else
                        ssid = profile;
                }
                catch { }
                finally
                {
                    if (pData != IntPtr.Zero) WlanFreeMemory(pData);
                    if (handle != IntPtr.Zero) WlanCloseHandle(handle, IntPtr.Zero);
                }
            }

            public static bool ConnectProfile(Guid guid, string profileName)
            {
                if (guid == Guid.Empty || string.IsNullOrEmpty(profileName)) return false;
                IntPtr handle = IntPtr.Zero;
                try
                {
                    uint negVer;
                    if (WlanOpenHandle(WLAN_CLIENT_VERSION, IntPtr.Zero, out negVer, out handle) != 0)
                        return false;

                    var cp = new WLAN_CONNECTION_PARAMETERS
                    {
                        wlanConnectionMode = 0,
                        strProfile = profileName,
                        pDot11Ssid = IntPtr.Zero,
                        pDesiredBssidList = IntPtr.Zero,
                        dot11BssType = 1,
                        dwFlags = 0
                    };
                    return WlanConnect(handle, ref guid, ref cp, IntPtr.Zero) == 0;
                }
                catch { return false; }
                finally
                {
                    if (handle != IntPtr.Zero) WlanCloseHandle(handle, IntPtr.Zero);
                }
            }
        }
    }
}
