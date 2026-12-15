using System;
using System.Collections.Generic;
using System.Windows.Forms;
using DeskLite;
using DeskLite.Contracts;

namespace DeskLite.Modules.WifiGuard
{
    public class WifiGuardModule : IDeskLiteModule
    {
        public string Id { get { return "wifi-guard"; } }
        public bool IsBusyPreventingClose { get { return false; } }

        private IModuleHost _host;
        private AppSettings _s;
        private WifiGuardManager _wifi;

        public void Initialize(IModuleHost host)
        {
            _host = host;
            _s = host.Settings;
            _wifi = new WifiGuardManager(_s);
            _wifi.StateChanged += () =>
            {
                _host.PushModuleState(Id, GetState());
                _host.RequestTrayRefresh();
            };
            _host.RegisterSharedData("wifi.active", () => _wifi != null && (_wifi.IsAntiFreezeActive || _s.WifiGuardEnabled));
        }

        public object GetState()
        {
            return new Dictionary<string, object>
            {
                { "enabled", _s.WifiGuardEnabled },
                { "active", _wifi.IsAntiFreezeActive },
                { "status", _wifi.StatusText ?? "Проверка..." }
            };
        }

        public List<QuickTileInfo> GetQuickTiles()
        {
            bool on = _wifi.IsAntiFreezeActive || _s.WifiGuardEnabled;
            return new List<QuickTileInfo>
            {
                new QuickTileInfo
                {
                    Id = "wifi",
                    ModuleId = Id,
                    Title = "Wi-Fi Анти-фриз",
                    StateText = _wifi.IsAntiFreezeActive ? "АКТИВЕН" : (_s.WifiGuardEnabled ? "ВКЛЮЧЁН" : "ВЫКЛ"),
                    MetaText = _wifi.StatusText ?? "Блокировка сканирования Wi-Fi",
                    StyleClass = on ? "active" : "",
                    IconSvg = "<path d=\"M5 12.55a11 11 0 0 1 14.08 0\"/><path d=\"M1.42 9a16 16 0 0 1 21.16 0\"/><path d=\"M8.53 16.11a6 6 0 0 1 6.95 0\"/><line x1=\"12\" y1=\"20\" x2=\"12.01\" y2=\"20\"/>",
                    ActionCmd = "toggle"
                }
            };
        }

        public string GetSidebarDotClass() { return (_wifi.IsAntiFreezeActive || _s.WifiGuardEnabled) ? "on" : "off"; }
        public List<HotkeyDisplayInfo> GetHotkeysSummary() { return new List<HotkeyDisplayInfo>(); }

        public void OnCommand(string cmd, Dictionary<string, object> data)
        {
            if (cmd == "toggle" || cmd == "quickToggle")
            {
                _s.WifiGuardEnabled = !_s.WifiGuardEnabled;
                _s.Save();
                _wifi.OnSettingsChanged();
                _host.PushModuleState(Id, GetState());
                _host.RequestTrayRefresh();
            }
        }

        public IEnumerable<ToolStripItem> BuildTrayItems()
        {
            string txt = _wifi.IsAntiFreezeActive ? "Wi-Fi Анти-фриз (активен)"
                : (_s.WifiGuardEnabled ? "Wi-Fi Анти-фриз (ожидание)" : "Wi-Fi Анти-фриз (выключен)");
            var item = new ToolStripMenuItem(txt) { Checked = _s.WifiGuardEnabled };
            item.Click += (s, e) => OnCommand("toggle", null);
            return new ToolStripItem[] { item };
        }

        public void OnTelemetryTick(TelemetrySnapshot stats) { }
        public void OnFastTick() { }
        public void OnSystemEvent(string ev)
        {
            if (ev == "suspend" || ev == "shutdown") _wifi.OnSuspendOrShutdown();
            else if (ev == "resume") _wifi.OnResume();
            else if (ev == "settingsChanged") _wifi.OnSettingsChanged();
        }
        public bool HandleCliArgs(string[] args) { return false; }
        public void Dispose() { if (_wifi != null) _wifi.Dispose(); }
    }
}
