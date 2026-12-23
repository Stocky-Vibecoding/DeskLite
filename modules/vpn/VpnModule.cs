using System;
using System.Collections.Generic;
using System.Windows.Forms;
using DeskLite;
using DeskLite.Contracts;

namespace DeskLite.Modules.Vpn
{
    public class VpnModule : IDeskLiteModule
    {
        public string Id { get { return "vpn"; } }
        public bool IsBusyPreventingClose { get { return false; } }

        private IModuleHost _host;
        private AppSettings _s;
        private VpnManager _vpn;
        private ZapretManager _zapret;
        private bool _zapretAutoStart;
        private volatile bool _zapretPausedByVpn;
        private volatile bool _wasVpnActive;
        private string _subFeedback = "";

        public void Initialize(IModuleHost host)
        {
            _host = host;
            _s = host.Settings;
            AssetManager.RegisterAssetDir(System.IO.Path.Combine(host.GetModuleDir(Id), "assets"));
            _vpn = new VpnManager(_s);
            _zapret = new ZapretManager();

            LoadModuleConfig();

            _vpn.StateChanged += () =>
            {
                bool vpnNow = _vpn.IsConnected || _vpn.IsConnecting;
                if (vpnNow && _zapret != null && _zapret.IsRunning)
                {
                    _zapretPausedByVpn = true;
                    _zapret.PauseForVpn();
                }
                else if (!vpnNow && _wasVpnActive && _zapretPausedByVpn && _zapret != null && !_zapret.IsRunning && !_zapret.IsBusy)
                {
                    _zapretPausedByVpn = false;
                    _zapret.StartAsync(null);
                }
                _wasVpnActive = vpnNow;
                _host.PushModuleState(Id, GetState());
                _host.RequestTrayRefresh();
            };
            _zapret.StateChanged += () =>
            {
                _host.PushModuleState(Id, GetState());
                _host.RequestTrayRefresh();
            };

            _host.RegisterSharedData("vpn.connected", () => _vpn != null && _vpn.IsConnected);
            _host.RegisterSharedData("zapret.active", () => _zapret != null && _zapret.IsRunning);
            _host.RegisterSharedData("vpn.tag", () =>
            {
                if (_vpn != null && _vpn.IsConnected)
                    return "VPN: " + (_vpn.ActivePingMs > 0 ? (_vpn.ActivePingMs + " мс") : "ON");
                if (_zapret != null && _zapret.IsRunning)
                    return "Zapret: ON";
                return "VPN: ВЫКЛ";
            });

            if (_zapretAutoStart && _zapret.IsInstalled)
            {
                if (_s.VpnAutoConnect)
                    _zapretPausedByVpn = true;
                else
                    _zapret.StartAsync(null);
            }
        }

        private void LoadModuleConfig()
        {
            try
            {
                var cfg = _host.LoadModuleConfig(Id);
                if (cfg.ContainsKey("zapretPreset"))
                    _zapret.Preset = Convert.ToInt32(cfg["zapretPreset"]);
                if (cfg.ContainsKey("zapretAutoStart"))
                    _zapretAutoStart = Convert.ToBoolean(cfg["zapretAutoStart"]);
            }
            catch { }
        }

        private void SaveModuleConfig()
        {
            try
            {
                _host.SaveModuleConfig(Id, new Dictionary<string, object>
                {
                    { "zapretPreset", _zapret != null ? _zapret.Preset : 0 },
                    { "zapretAutoStart", _zapretAutoStart }
                });
            }
            catch { }
        }

        public object GetState()
        {
            var nodes = new List<object>();
            foreach (var n in _vpn.GetNodesSnapshot())
                nodes.Add(new Dictionary<string, object> { { "tag", n.Tag }, { "ping", n.DelayMs }, { "proto", (n.Protocol ?? "").ToUpperInvariant() } });

            return new Dictionary<string, object>
            {
                { "VpnAutoConnect", _s.VpnAutoConnect },
                { "VpnRouteAllTraffic", _s.VpnRouteAllTraffic },
                { "VpnBypassGames", _s.VpnBypassGames },
                { "VpnSubscriptionUrl", _s.VpnSubscriptionUrl ?? "" },
                { "VpnSelectedServer", _s.VpnSelectedServer ?? "auto" },
                { "connected", _vpn.IsConnected },
                { "connecting", _vpn.IsConnecting },
                { "refreshing", _vpn.IsRefreshingSub },
                { "testingPing", _vpn.IsTestingPing },
                { "server", _vpn.ActiveServerTag ?? "" },
                { "ping", _vpn.ActivePingMs },
                { "statusText", _vpn.StatusText ?? "" },
                { "lastError", _vpn.LastError ?? "" },
                { "subFeedback", _subFeedback ?? "" },
                { "nodes", nodes },
                { "zapretRunning", _zapret != null && _zapret.IsRunning },
                { "zapretPausedByVpn", _zapretPausedByVpn && (_vpn.IsConnected || _vpn.IsConnecting) },
                { "zapretBusy", _zapret != null && _zapret.IsBusy },
                { "zapretInstalled", _zapret != null && _zapret.IsInstalled },
                { "zapretPreset", _zapret != null ? _zapret.Preset : 0 },
                { "zapretAutoStart", _zapretAutoStart },
                { "zapretStatus", _zapret != null ? (_zapret.StatusText ?? "") : "" },
                { "zapretError", _zapret != null ? (_zapret.LastError ?? "") : "" }
            };
        }

        public List<QuickTileInfo> GetQuickTiles()
        {
            bool vpnOn = _vpn.IsConnected;
            bool zapOn = !vpnOn && _zapret != null && _zapret.IsRunning;
            return new List<QuickTileInfo>
            {
                new QuickTileInfo
                {
                    Id = "vpn",
                    ModuleId = Id,
                    Title = zapOn ? "Zapret DPI" : "Smart VPN",
                    StateText = _vpn.IsConnecting ? "ПОДКЛ..." : (vpnOn ? "ОНЛАЙН" : (zapOn ? "ZAPRET" : "ВЫКЛ")),
                    MetaText = vpnOn
                        ? (_vpn.ActiveServerTag + (_vpn.ActivePingMs > 0 ? (" • " + _vpn.ActivePingMs + " мс") : ""))
                        : (zapOn ? (ZapretManager.GetPresetShortName(_zapret.Preset) + " • без VPN") : "Нажмите для подключения"),
                    StyleClass = (vpnOn || zapOn) ? "active" : "",
                    IconSvg = "<path d=\"M12 22s8-4 8-10V5l-8-3-8 3v7c0 6 8 10 8 10z\"/>",
                    ActionCmd = "toggle"
                }
            };
        }

        public string GetSidebarDotClass()
        {
            return (_vpn.IsConnected || _vpn.IsConnecting || (_zapret != null && _zapret.IsRunning)) ? "on" : "off";
        }

        public List<HotkeyDisplayInfo> GetHotkeysSummary() { return new List<HotkeyDisplayInfo>(); }

        public void OnCommand(string cmd, Dictionary<string, object> data)
        {
            switch (cmd)
            {
                case "toggle":
                case "quickToggle":
                    if (!_vpn.IsConnected && !_vpn.IsConnecting && _zapret != null && _zapret.IsRunning)
                    {
                        _zapretPausedByVpn = true;
                        _zapret.PauseForVpn();
                    }
                    _vpn.ToggleConnect();
                    break;
                case "zapretToggle":
                    if (_zapret != null)
                    {
                        _zapretPausedByVpn = false;
                        _zapret.ToggleAsync(() => { if (_vpn.IsConnected || _vpn.IsConnecting) _vpn.DisconnectAsync(); });
                    }
                    break;
                case "zapretUninstall":
                    if (_zapret != null)
                    {
                        _zapretAutoStart = false;
                        _zapretPausedByVpn = false;
                        SaveModuleConfig();
                        _zapret.UninstallAsync();
                    }
                    break;
                case "selectServer":
                    if (data != null && data.ContainsKey("tag"))
                        _vpn.SelectServerAsync(Convert.ToString(data["tag"]));
                    break;
                case "ping":
                    _host.PushToast("Замер пинга серверов...");
                    _vpn.RetestPingAsync();
                    break;
                case "pingOne":
                    if (data != null && data.ContainsKey("tag"))
                        _vpn.RetestSingleNodePingAsync(Convert.ToString(data["tag"]));
                    break;
                case "refreshSub":
                    if (!_vpn.IsRefreshingSub)
                    {
                        string url = (data != null && data.ContainsKey("url")) ? Convert.ToString(data["url"]) : (_s.VpnSubscriptionUrl ?? "");
                        _subFeedback = "Загрузка подписки...";
                        _host.PushModuleState(Id, GetState());
                        _vpn.RefreshSubscriptionAsync(url, (ok, text) =>
                        {
                            _subFeedback = text;
                            _host.PushModuleState(Id, GetState());
                            _host.PushToast(text);
                        });
                    }
                    break;
                case "set":
                    if (data != null && data.ContainsKey("key") && data.ContainsKey("value"))
                    {
                        string k = Convert.ToString(data["key"]);
                        bool needRoute = false;
                        if (k == "VpnAutoConnect") _s.VpnAutoConnect = Convert.ToBoolean(data["value"]);
                        else if (k == "VpnRouteAllTraffic") { _s.VpnRouteAllTraffic = Convert.ToBoolean(data["value"]); needRoute = true; }
                        else if (k == "VpnBypassGames") { _s.VpnBypassGames = Convert.ToBoolean(data["value"]); needRoute = true; }
                        else if (k == "zapretPreset" && _zapret != null)
                        {
                            _zapret.Preset = Convert.ToInt32(data["value"]);
                            SaveModuleConfig();
                            _zapret.ApplyPresetChange();
                            _host.PushModuleState(Id, GetState());
                            return;
                        }
                        else if (k == "zapretAutoStart")
                        {
                            _zapretAutoStart = Convert.ToBoolean(data["value"]);
                            SaveModuleConfig();
                            _host.PushModuleState(Id, GetState());
                            return;
                        }
                        _s.Save();
                        if (needRoute) _vpn.ApplyRoutingModeChange();
                        _host.PushModuleState(Id, GetState());
                    }
                    break;
            }
        }

        public IEnumerable<ToolStripItem> BuildTrayItems()
        {
            string txt = _vpn.IsConnecting ? "VPN: подключение..."
                : (_vpn.IsConnected ? ("VPN: " + _vpn.ActiveServerTag + (_vpn.ActivePingMs > 0 ? (" (" + _vpn.ActivePingMs + " мс)") : "")) : "VPN: отключён");
            var vpnItem = new ToolStripMenuItem(txt) { Checked = _vpn.IsConnected };
            vpnItem.Click += (s, e) => OnCommand("toggle", null);

            if (_zapret != null && (_zapret.IsInstalled || _zapret.IsRunning))
            {
                string zTxt = _zapret.IsRunning
                    ? ("Zapret DPI: " + ZapretManager.GetPresetShortName(_zapret.Preset))
                    : "Zapret DPI (без VPN): выкл";
                var zItem = new ToolStripMenuItem(zTxt) { Checked = _zapret.IsRunning };
                zItem.Click += (s, e) => OnCommand("zapretToggle", null);
                return new ToolStripItem[] { vpnItem, zItem };
            }
            return new ToolStripItem[] { vpnItem };
        }

        public void OnTelemetryTick(TelemetrySnapshot stats) { }
        public void OnFastTick() { }
        public void OnSystemEvent(string ev)
        {
            if (ev == "shutdown")
            {
                if (_zapret != null && _zapret.IsRunning) _zapret.StopForShutdown();
                if (_vpn != null) _vpn.StopForShutdown();
            }
        }
        public bool HandleCliArgs(string[] args) { return false; }
        public void Dispose()
        {
            if (_zapret != null) { try { _zapret.Dispose(); } catch { } }
            if (_vpn != null) { try { _vpn.Dispose(); } catch { } }
        }
    }
}
