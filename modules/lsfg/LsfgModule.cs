using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Windows.Forms;
using DeskLite;
using DeskLite.Contracts;

namespace DeskLite.Modules.Lsfg
{
    public class LsfgModule : IDeskLiteModule
    {
        public string Id { get { return "lsfg"; } }
        public bool IsBusyPreventingClose { get { return false; } }

        private IModuleHost _host;
        private AppSettings _s;
        private LsfgManager _mgr;
        private List<LsfgProfile> _profiles;

        public void Initialize(IModuleHost host)
        {
            _host = host;
            _s = host.Settings;
            _profiles = LsfgProfileStore.Load();
            _mgr = new LsfgManager(_s);
            _mgr.StateChanged += () =>
            {
                _host.PushModuleState(Id, GetState());
                _host.RequestTrayRefresh();
            };
            _host.RegisterSharedData("lsfg.forceUnscale", () => _mgr != null && _mgr.ForceUnscaleIfActive());
        }

        public object GetState()
        {
            var profs = new List<object>();
            foreach (var p in _profiles)
            {
                profs.Add(new Dictionary<string, object>
                {
                    { "id", p.Id ?? "" }, { "name", p.Name ?? "Профиль" }, { "tag", p.Tag ?? "" },
                    { "frameGen", p.FrameGen }, { "mode3", p.Mode3 }, { "multiplier", p.Multiplier },
                    { "targetFps", p.TargetFps }, { "flowScale", p.FlowScale }, { "performance", p.Performance },
                    { "captureApi", p.CaptureApi }, { "queueTarget", p.QueueTarget },
                    { "maxFrameLatency", p.MaxFrameLatency }, { "scalingType", p.ScalingType }
                });
            }

            return new Dictionary<string, object>
            {
                { "LsfgEnabled", _s.LsfgEnabled },
                { "LsfgFrameGen", _s.LsfgFrameGen },
                { "Lsfg3Mode", _s.Lsfg3Mode },
                { "LsfgMultiplier", _s.LsfgMultiplier },
                { "LsfgTargetFps", _s.LsfgTargetFps },
                { "LsfgFlowScale", _s.LsfgFlowScale },
                { "LsfgPerformance", _s.LsfgPerformance },
                { "LsfgScalingType", _s.LsfgScalingType },
                { "LsfgSyncMode", _s.LsfgSyncMode },
                { "LsfgMaxFrameLatency", _s.LsfgMaxFrameLatency },
                { "LsfgCaptureApi", _s.LsfgCaptureApi },
                { "LsfgQueueTarget", _s.LsfgQueueTarget },
                { "LsfgGpuId", _s.LsfgGpuId },
                { "LsfgDisplayId", _s.LsfgDisplayId },
                { "LsfgDrawFps", _s.LsfgDrawFps },
                { "LsfgClipCursor", _s.LsfgClipCursor },
                { "LsfgHideCursor", _s.LsfgHideCursor },
                { "LsfgGsyncSupport", _s.LsfgGsyncSupport },
                { "LsfgHdrSupport", _s.LsfgHdrSupport },
                { "licenseOk", _mgr.EngineMode == LsfgEngineMode.NativeDll || _mgr.EngineMode == LsfgEngineMode.FallbackExe },
                { "mode", (int)_mgr.EngineMode },
                { "active", _mgr.IsScalingActive },
                { "tempDisabled", _mgr.RunStatus == LsfgRunStatus.TempDisabled },
                { "countdown", _mgr.IsCountingDown },
                { "countdownSec", _mgr.CountdownSec },
                { "ver", _mgr.DllVersion ?? "" },
                { "dir", _mgr.InstallDir ?? "" },
                { "hz", _mgr.DwmRefreshHz },
                { "winTitle", _mgr.ActiveWindowTitle ?? "" },
                { "note", _mgr.StatusNote ?? "" },
                { "summary", _mgr.GetCompactSummary() },
                { "hk", HotkeyUtil.FormatDisplay(HotkeyUtil.ResolveLsfgHotkey(_s)) },
                { "profiles", profs },
                { "adapters", _mgr.GetAdaptersSnapshot() },
                { "displays", _mgr.GetDisplaysSnapshot() }
            };
        }

        public List<QuickTileInfo> GetQuickTiles()
        {
            return new List<QuickTileInfo>
            {
                new QuickTileInfo
                {
                    Id = "lsfg",
                    ModuleId = Id,
                    Title = "Генерация кадров",
                    StateText = _mgr.IsScalingActive ? "АКТИВЕН" : (_mgr.IsCountingDown ? (_mgr.CountdownSec + "С...") : (_s.LsfgEnabled ? "ГОТОВ" : "ВЫКЛ")),
                    MetaText = _mgr.GetCompactSummary(),
                    StyleClass = _mgr.IsScalingActive ? "active" : "",
                    IconSvg = "<polygon points=\"13 2 3 14 12 14 11 22 21 10 12 10 13 2\"/>",
                    ActionCmd = "toggle"
                }
            };
        }

        public string GetSidebarDotClass()
        {
            if (_mgr.IsScalingActive) return "on";
            if (_mgr.IsCountingDown) return "amber";
            if (_s.LsfgEnabled && _mgr.EngineMode == LsfgEngineMode.NativeDll) return "cyan";
            return "";
        }

        public List<HotkeyDisplayInfo> GetHotkeysSummary()
        {
            return new List<HotkeyDisplayInfo>
            {
                new HotkeyDisplayInfo
                {
                    Label = "Включить / остановить LSFG",
                    HotkeyText = HotkeyUtil.FormatDisplay(HotkeyUtil.ResolveLsfgHotkey(_s))
                }
            };
        }

        public void OnCommand(string cmd, Dictionary<string, object> data)
        {
            switch (cmd)
            {
                case "openSteam":
                    try { Process.Start(new ProcessStartInfo { FileName = "https://store.steampowered.com/app/993090/Lossless_Scaling/", UseShellExecute = true }); } catch { }
                    break;
                case "toggle":
                case "quickToggle":
                    if (_mgr.EngineMode == LsfgEngineMode.LicenseMissing || _mgr.EngineMode == LsfgEngineMode.NotFound)
                    {
                        _host.PushToast("Требуется лицензионная копия Lossless Scaling в Steam (AppID 993090)");
                        _host.OpenModuleTab(Id);
                        break;
                    }
                    _mgr.StartCountdownOrStop();
                    break;
                case "reinit":
                    _mgr.RescanAndReinitAsync();
                    _host.PushToast("Перезапуск ядра Lossless.dll...");
                    break;
                case "openDir":
                    try
                    {
                        if (!string.IsNullOrEmpty(_mgr.InstallDir) && Directory.Exists(_mgr.InstallDir))
                            Process.Start("explorer.exe", _mgr.InstallDir);
                    }
                    catch { }
                    break;
                case "pickDir":
                    _host.RunOnUiThread(() =>
                    {
                        using (var dlg = new FolderBrowserDialog { Description = "Укажите папку с Lossless Scaling (где лежит Lossless.dll)" })
                        {
                            if (!string.IsNullOrEmpty(_s.LsfgInstallPath) && Directory.Exists(_s.LsfgInstallPath))
                                dlg.SelectedPath = _s.LsfgInstallPath;
                            if (dlg.ShowDialog() == DialogResult.OK)
                            {
                                _s.LsfgInstallPath = dlg.SelectedPath;
                                _s.Save();
                                _mgr.RescanAndReinitAsync();
                                _host.PushModuleState(Id, GetState());
                            }
                        }
                    });
                    break;
                case "set":
                    if (data != null && data.ContainsKey("key") && data.ContainsKey("value"))
                    {
                        ApplySetting(Convert.ToString(data["key"]), data["value"]);
                        _s.Save();
                        _mgr.OnSettingsChanged();
                        _host.PushModuleState(Id, GetState());
                        _host.RequestTrayRefresh();
                    }
                    break;
                case "applyProfile":
                    if (data != null && data.ContainsKey("id"))
                    {
                        string pid = Convert.ToString(data["id"]);
                        var prof = _profiles.Find(x => string.Equals(x.Id, pid, StringComparison.OrdinalIgnoreCase));
                        if (prof != null)
                        {
                            _s.LsfgFrameGen = prof.FrameGen; _s.Lsfg3Mode = prof.Mode3;
                            _s.LsfgMultiplier = prof.Multiplier; _s.LsfgTargetFps = prof.TargetFps;
                            _s.LsfgFlowScale = prof.FlowScale; _s.LsfgPerformance = prof.Performance;
                            _s.LsfgCaptureApi = prof.CaptureApi; _s.LsfgQueueTarget = prof.QueueTarget;
                            _s.LsfgMaxFrameLatency = prof.MaxFrameLatency; _s.LsfgScalingType = prof.ScalingType;
                            _s.Save();
                            _mgr.OnSettingsChanged();
                            _host.PushModuleState(Id, GetState());
                            _host.PushToast("Профиль применён: " + prof.Name);
                        }
                    }
                    break;
                case "saveProfile":
                    if (data != null && data.ContainsKey("profile") && data["profile"] is Dictionary<string, object>)
                    {
                        var d = (Dictionary<string, object>)data["profile"];
                        string pid = d.ContainsKey("id") ? Convert.ToString(d["id"]) : "";
                        if (string.IsNullOrWhiteSpace(pid)) pid = "p_" + DateTime.UtcNow.Ticks.ToString("x");
                        var prof = _profiles.Find(x => string.Equals(x.Id, pid, StringComparison.OrdinalIgnoreCase));
                        if (prof == null) { prof = new LsfgProfile { Id = pid }; _profiles.Add(prof); }
                        prof.Name = d.ContainsKey("name") && !string.IsNullOrWhiteSpace(Convert.ToString(d["name"])) ? Convert.ToString(d["name"]).Trim() : "Профиль";
                        prof.Tag = d.ContainsKey("tag") ? Convert.ToString(d["tag"]).Trim() : "";
                        prof.FrameGen = d.ContainsKey("frameGen") ? Convert.ToInt32(d["frameGen"]) : _s.LsfgFrameGen;
                        prof.Mode3 = d.ContainsKey("mode3") ? Convert.ToInt32(d["mode3"]) : _s.Lsfg3Mode;
                        prof.Multiplier = d.ContainsKey("multiplier") ? Convert.ToInt32(d["multiplier"]) : _s.LsfgMultiplier;
                        prof.TargetFps = d.ContainsKey("targetFps") ? Convert.ToInt32(d["targetFps"]) : _s.LsfgTargetFps;
                        prof.FlowScale = d.ContainsKey("flowScale") ? Convert.ToInt32(d["flowScale"]) : _s.LsfgFlowScale;
                        prof.Performance = d.ContainsKey("performance") ? Convert.ToBoolean(d["performance"]) : _s.LsfgPerformance;
                        prof.CaptureApi = d.ContainsKey("captureApi") ? Convert.ToInt32(d["captureApi"]) : _s.LsfgCaptureApi;
                        prof.QueueTarget = d.ContainsKey("queueTarget") ? Convert.ToInt32(d["queueTarget"]) : _s.LsfgQueueTarget;
                        prof.MaxFrameLatency = d.ContainsKey("maxFrameLatency") ? Convert.ToInt32(d["maxFrameLatency"]) : _s.LsfgMaxFrameLatency;
                        prof.ScalingType = d.ContainsKey("scalingType") ? Convert.ToInt32(d["scalingType"]) : _s.LsfgScalingType;
                        LsfgProfileStore.Save(_profiles);
                        _host.PushModuleState(Id, GetState());
                        _host.PushToast("Профиль сохранён: " + prof.Name);
                    }
                    break;
                case "deleteProfile":
                    if (data != null && data.ContainsKey("id") && _profiles.Count > 1)
                    {
                        string pid = Convert.ToString(data["id"]);
                        _profiles.RemoveAll(x => string.Equals(x.Id, pid, StringComparison.OrdinalIgnoreCase));
                        LsfgProfileStore.Save(_profiles);
                        _host.PushModuleState(Id, GetState());
                        _host.PushToast("Профиль удалён");
                    }
                    break;
                case "resetProfiles":
                    _profiles = LsfgProfileStore.GetDefaults();
                    LsfgProfileStore.Save(_profiles);
                    _host.PushModuleState(Id, GetState());
                    _host.PushToast("Профили LSFG сброшены к стандартным");
                    break;
            }
        }

        private void ApplySetting(string key, object val)
        {
            switch (key)
            {
                case "LsfgEnabled": _s.LsfgEnabled = Convert.ToBoolean(val); break;
                case "LsfgCustomHotkey": _s.LsfgCustomHotkey = Convert.ToString(val); break;
                case "LsfgFrameGen": _s.LsfgFrameGen = Convert.ToInt32(val); break;
                case "Lsfg3Mode": _s.Lsfg3Mode = Convert.ToInt32(val); break;
                case "LsfgMultiplier": _s.LsfgMultiplier = Convert.ToInt32(val); break;
                case "LsfgTargetFps": _s.LsfgTargetFps = Convert.ToInt32(val); break;
                case "LsfgFlowScale": _s.LsfgFlowScale = Convert.ToInt32(val); break;
                case "LsfgPerformance": _s.LsfgPerformance = Convert.ToBoolean(val); break;
                case "LsfgScalingType": _s.LsfgScalingType = Convert.ToInt32(val); break;
                case "LsfgSyncMode": _s.LsfgSyncMode = Convert.ToInt32(val); break;
                case "LsfgMaxFrameLatency": _s.LsfgMaxFrameLatency = Convert.ToInt32(val); break;
                case "LsfgCaptureApi": _s.LsfgCaptureApi = Convert.ToInt32(val); break;
                case "LsfgQueueTarget": _s.LsfgQueueTarget = Convert.ToInt32(val); break;
                case "LsfgGpuId": _s.LsfgGpuId = Convert.ToInt32(val); break;
                case "LsfgDisplayId": _s.LsfgDisplayId = Convert.ToInt32(val); break;
                case "LsfgDrawFps": _s.LsfgDrawFps = Convert.ToBoolean(val); break;
                case "LsfgClipCursor": _s.LsfgClipCursor = Convert.ToBoolean(val); break;
                case "LsfgHideCursor": _s.LsfgHideCursor = Convert.ToBoolean(val); break;
                case "LsfgGsyncSupport": _s.LsfgGsyncSupport = Convert.ToBoolean(val); break;
                case "LsfgHdrSupport": _s.LsfgHdrSupport = Convert.ToBoolean(val); break;
            }
        }

        public IEnumerable<ToolStripItem> BuildTrayItems()
        {
            string hk = HotkeyUtil.FormatDisplay(HotkeyUtil.ResolveLsfgHotkey(_s));
            string txt = !_s.LsfgEnabled ? "LSFG: отключён"
                : (_mgr.IsScalingActive ? "LSFG: активен (" + hk + " — стоп)"
                : (_mgr.IsCountingDown ? "LSFG: старт через " + _mgr.CountdownSec + " с..."
                : "LSFG: " + _mgr.GetCompactSummary() + " (" + hk + ")"));
            var item = new ToolStripMenuItem(txt) { Checked = _mgr.IsScalingActive };
            item.Click += (s, e) => _mgr.StartCountdownOrStop();
            return new ToolStripItem[] { item };
        }

        public void OnTelemetryTick(TelemetrySnapshot stats) { }
        public void OnFastTick() { }
        public void OnSystemEvent(string ev)
        {
            if (ev == "resume" || ev == "unlock") _mgr.ReinstallHotkeyHookAsync();
            else if (ev == "settingsChanged") _mgr.OnSettingsChanged();
        }
        public bool HandleCliArgs(string[] args) { return false; }
        public void Dispose() { if (_mgr != null) _mgr.Dispose(); }
    }
}
