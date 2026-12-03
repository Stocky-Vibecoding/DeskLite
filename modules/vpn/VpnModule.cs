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
        private string _subFeedback = "";

        public void Initialize(IModuleHost host)
        {
            _host = host;
            _s = host.Settings;
            AssetManager.RegisterAssetDir(System.IO.Path.Combine(host.GetModuleDir(Id), "assets"));
            _vpn = new VpnManager(_s);
            _vpn.StateChanged += () =>
            {
                _host.PushModuleState(Id, GetState());
                _host.RequestTrayRefresh();
            };
            _host.RegisterSharedData("vpn.connected", () => _vpn != null && _vpn.IsConnected);
            _host.RegisterSharedData("vpn.tag", () =>
            {
                if (_vpn == null || !_vpn.IsConnected) return "VPN: ВЫКЛ";
                return "VPN: " + (_vpn.ActivePingMs > 0 ? (_vpn.ActivePingMs + " мс") : "ON");
            });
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
                { "nodes", nodes }
            };
        }

        public List<QuickTileInfo> GetQuickTiles()
        {
            return new List<QuickTileInfo>
            {
                new QuickTileInfo
                {
                    Id = "vpn",
                    ModuleId = Id,
                    Title = "Smart VPN",
                    StateText = _vpn.IsConnecting ? "ПОДКЛ..." : (_vpn.IsConnected ? "ОНЛАЙН" : "ВЫКЛ"),
                    MetaText = _vpn.IsConnected ? (_vpn.ActiveServerTag + (_vpn.ActivePingMs > 0 ? (" • " + _vpn.ActivePingMs + " мс") : "")) : "Нажмите для подключения",
                    StyleClass = _vpn.IsConnected ? "active" : "",
                    IconSvg = "<path d=\"M12 22s8-4 8-10V5l-8-3-8 3v7c0 6 8 10 8 10z\"/>",
                    ActionCmd = "toggle"
                }
            };
        }

        public string GetSidebarDotClass()
        {
            if (_vpn.IsConnected) return "on";
            if (_vpn.IsConnecting) return "amber";
            return "";
        }

        public List<HotkeyDisplayInfo> GetHotkeysSummary() { return new List<HotkeyDisplayInfo>(); }

        public void OnCommand(string cmd, Dictionary<string, object> data)
        {
            switch (cmd)
            {
                case "toggle":
                case "quickToggle":
                    _vpn.ToggleConnect();
                    break;
                case "selectServer":
                    if (data != null && data.ContainsKey("tag"))
                        _vpn.SelectServerAsync(Convert.ToString(data["tag"]));
                    break;
                case "ping":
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
            var item = new ToolStripMenuItem(txt) { Checked = _vpn.IsConnected };
            item.Click += (s, e) => _vpn.ToggleConnect();
            return new ToolStripItem[] { item };
        }

        public void OnTelemetryTick(TelemetrySnapshot stats) { }
        public void OnFastTick() { }
        public void OnSystemEvent(string ev) { }
        public bool HandleCliArgs(string[] args) { return false; }
        public void Dispose() { if (_vpn != null) _vpn.Dispose(); }
    }
}
