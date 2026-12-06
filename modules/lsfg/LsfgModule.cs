using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Windows.Forms;
using DeskLite;
using DeskLite.Contracts;

namespace DeskLite.Modules.Lsfg
{
    /// <summary>
    /// Unified "Генерация кадров" module:
    ///   - Stock: Lossless Scaling (LSFG) when Steam license AppID 993090 is present (lazy-loaded -> 0 MB idle).
    ///   - Auto Free Fallback: FlyHigh Neural FG (shared %LOCALAPPDATA%\DeskLite\flyhigh\ v0.8.2 runtime) when LSFG license is absent.
    ///   - Pro Extension: seamlessly exposes hybrid FrameGen Pro (NVOFA 5.0 HW + FlyHigh tc-f16 + DX12 NeuralRefine / HUD masks / Color)
    ///     inside this same tab when DeskLite-Pro's `framegen` module (hasTab: false) is installed.
    /// </summary>
    public class LsfgModule : IDeskLiteModule
    {
        public string Id { get { return "lsfg"; } }
        public bool IsBusyPreventingClose
        {
            get
            {
                return (_flyHigh != null && _flyHigh.IsActive) ||
                       (_mgr != null && _mgr.IsScalingActive) ||
                       IsProActive();
            }
        }

        private IModuleHost _host;
        private AppSettings _s;
        private LsfgManager _mgr;
        private FlyHighFreeEngine _flyHigh;
        private List<LsfgProfile> _profiles;

        // "auto" | "lsfg" | "flyhigh" | "pro"
        private string _preferredEngine = "auto";
        private bool _autoFallbackNotified;

        public void Initialize(IModuleHost host)
        {
            _host = host;
            _s = host.Settings;
            _profiles = LsfgProfileStore.Load();
            _flyHigh = new FlyHighFreeEngine(_s, _host.GetModuleDir(Id));
            LoadModuleConfig();

            _flyHigh.StateChanged += PushUnifiedState;

            _mgr = new LsfgManager(_s);
            _mgr.InterceptHotkey = OnUnifiedHotkeyPressed;
            _mgr.StateChanged += () =>
            {
                if (!HasLsfgLicense() && _preferredEngine == "auto" && !FlyHighRuntime.IsInstalled() && !FlyHighRuntime.IsDownloading)
                {
                    // Auto-fetch shared FlyHigh v0.8.2 runtime in background when no Steam LSFG license is found
                    FlyHighRuntime.EnsureDownloadedAsync(PushUnifiedState, (ok, msg) =>
                    {
                        if (ok && !_autoFallbackNotified)
                        {
                            _autoFallbackNotified = true;
                            _host.PushToast("Лицензия LSFG не найдена — автоматически включён бесплатный FlyHigh Neural FG");
                        }
                        PushUnifiedState();
                    });
                }
                PushUnifiedState();
                _host.RequestTrayRefresh();
            };

            _host.RegisterSharedData("lsfg.forceUnscale", () =>
            {
                bool stopped = false;
                if (_mgr != null && _mgr.ForceUnscaleIfActive()) stopped = true;
                if (_flyHigh != null && _flyHigh.IsActive) { _flyHigh.Stop(); stopped = true; }
                if (IsProActive()) { InvokeProStop(); stopped = true; }
                return stopped;
            });

            _host.RegisterSharedData("flyhigh.runtimeDir", () => FlyHighRuntime.RuntimeDir);
            _host.RegisterSharedData("flyhigh.installed", () => FlyHighRuntime.IsInstalled());
            _host.RegisterSharedAction("flyhigh.ensureDownloaded", () =>
            {
                FlyHighRuntime.EnsureDownloadedAsync(PushUnifiedState, (ok, msg) => PushUnifiedState());
            });
            _host.RegisterSharedAction("lsfg.refreshProState", () =>
            {
                PushUnifiedState();
                _host.RequestTrayRefresh();
            });
        }

        private void LoadModuleConfig()
        {
            var cfg = _host.LoadModuleConfig(Id);
            if (cfg.ContainsKey("preferredEngine"))
            {
                string pe = Convert.ToString(cfg["preferredEngine"]);
                if (pe == "auto" || pe == "lsfg" || pe == "flyhigh" || pe == "pro")
                    _preferredEngine = pe;
            }
            if (cfg.ContainsKey("fhMultiplier")) try { _flyHigh.Multiplier = Convert.ToInt32(cfg["fhMultiplier"]); } catch { }
            if (cfg.ContainsKey("fhRepair")) try { _flyHigh.RepairMode = Convert.ToInt32(cfg["fhRepair"]); } catch { }
            if (cfg.ContainsKey("fhKeepStatic")) try { _flyHigh.KeepStatic = Convert.ToBoolean(cfg["fhKeepStatic"]); } catch { }
            if (cfg.ContainsKey("fhQualityK")) try { _flyHigh.QualityK = Convert.ToInt32(cfg["fhQualityK"]); } catch { }
            if (cfg.ContainsKey("fhDrawFps")) try { _flyHigh.DrawFps = Convert.ToBoolean(cfg["fhDrawFps"]); } catch { }
        }

        private void SaveModuleConfig()
        {
            _host.SaveModuleConfig(Id, new Dictionary<string, object>
            {
                { "preferredEngine", _preferredEngine },
                { "fhMultiplier", _flyHigh.Multiplier },
                { "fhRepair", _flyHigh.RepairMode },
                { "fhKeepStatic", _flyHigh.KeepStatic },
                { "fhQualityK", _flyHigh.QualityK },
                { "fhDrawFps", _flyHigh.DrawFps }
            });
        }

        private bool HasLsfgLicense()
        {
            return _mgr != null && (_mgr.EngineMode == LsfgEngineMode.NativeDll || _mgr.EngineMode == LsfgEngineMode.FallbackExe);
        }

        private bool IsProInstalled()
        {
            object v = _host.GetSharedData("framegen.pro.available");
            return v is bool && (bool)v;
        }

        private bool IsProActive()
        {
            object v = _host.GetSharedData("framegen.pro.isActive");
            return v is bool && (bool)v;
        }

        private object GetProState()
        {
            return _host.GetSharedData("framegen.pro.getState");
        }

        private void InvokeProStop()
        {
            _host.InvokeSharedAction("framegen.pro.stop");
        }

        private void InvokeProToggle()
        {
            _host.InvokeSharedAction("framegen.pro.toggle");
        }

        private void InvokeProHotkeyToggle()
        {
            _host.InvokeSharedAction("framegen.pro.hotkeyToggle");
        }

        private string ResolveEffectiveEngine()
        {
            bool proOk = IsProInstalled();
            bool lsfgOk = HasLsfgLicense();

            if (_preferredEngine == "pro" && proOk) return "pro";
            if (_preferredEngine == "flyhigh") return "flyhigh";
            if (_preferredEngine == "lsfg" && lsfgOk) return "lsfg";

            // Default auto priority: LSFG (if Steam license present) -> Free FlyHigh Neural FG
            // (Pro is explicitly selectable in the same tab once installed)
            if (lsfgOk) return "lsfg";
            return "flyhigh";
        }

        private void StopAllOtherEngines(string keepEngine)
        {
            if (keepEngine != "lsfg" && _mgr != null && (_mgr.IsScalingActive || _mgr.IsCountingDown))
                _mgr.DeactivateAsync();
            if (keepEngine != "flyhigh" && _flyHigh != null && (_flyHigh.IsActive || _flyHigh.IsCountingDown))
                _flyHigh.Stop();
            if (keepEngine != "pro" && IsProActive())
                InvokeProStop();
        }

        private bool OnUnifiedHotkeyPressed()
        {
            string eng = ResolveEffectiveEngine();
            if (eng == "flyhigh")
            {
                StopAllOtherEngines("flyhigh");
                _flyHigh.ToggleOnForeground();
                return true;
            }
            if (eng == "pro")
            {
                StopAllOtherEngines("pro");
                InvokeProHotkeyToggle();
                return true;
            }
            // Let LsfgManager handle LSFG natively
            StopAllOtherEngines("lsfg");
            return false;
        }

        private void PushUnifiedState()
        {
            _host.PushModuleState(Id, GetState());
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

            bool licOk = HasLsfgLicense();
            bool proInstalled = IsProInstalled();
            string effective = ResolveEffectiveEngine();
            bool autoFallbackActive = !licOk && effective == "flyhigh";

            return new Dictionary<string, object>
            {
                // Unified engine router state
                { "effectiveEngine", effective },
                { "preferredEngine", _preferredEngine },
                { "autoFallbackActive", autoFallbackActive },
                { "proInstalled", proInstalled },
                { "proState", proInstalled ? GetProState() : null },

                // Shared FlyHigh v0.8.2 runtime & Free engine state
                { "fhInstalled", FlyHighRuntime.IsInstalled() },
                { "fhDownloading", FlyHighRuntime.IsDownloading },
                { "fhDownloadPct", FlyHighRuntime.DownloadPercent },
                { "fhDownloadStatus", FlyHighRuntime.DownloadStatus ?? "" },
                { "fhRuntimeDir", FlyHighRuntime.RuntimeDir },
                { "fhVersion", FlyHighRuntime.RUNTIME_VERSION },
                { "fhGpuInfo", _flyHigh.GpuInfo ?? "" },
                { "fhActive", _flyHigh.IsActive },
                { "fhCountdown", _flyHigh.IsCountingDown },
                { "fhCountdownSec", _flyHigh.CountdownSec },
                { "fhStatusNote", _flyHigh.StatusNote ?? "" },
                { "fhTargetTitle", _flyHigh.TargetTitle ?? "" },
                { "fhBaseFps", _flyHigh.BaseFps },
                { "fhOutFps", _flyHigh.OutFps },
                { "fhMultiplier", _flyHigh.Multiplier },
                { "fhRepair", _flyHigh.RepairMode },
                { "fhKeepStatic", _flyHigh.KeepStatic },
                { "fhQualityK", _flyHigh.QualityK },
                { "fhDrawFps", _flyHigh.DrawFps },

                // LSFG stock settings & state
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
                { "licenseOk", licOk },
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
            string eng = ResolveEffectiveEngine();
            string stateTxt;
            string metaTxt;
            bool isOn;

            if (eng == "pro")
            {
                isOn = IsProActive();
                string summary = _host.GetSharedData("framegen.pro.quickSummary") as string;
                stateTxt = isOn ? "PRO АКТИВЕН" : "PRO ГОТОВ";
                metaTxt = !string.IsNullOrEmpty(summary) ? summary : ("FrameGen Pro • " + HotkeyUtil.FormatDisplay(HotkeyUtil.ResolveLsfgHotkey(_s)));
            }
            else if (eng == "flyhigh")
            {
                isOn = _flyHigh.IsActive;
                stateTxt = isOn ? (_flyHigh.BaseFps + "→" + _flyHigh.OutFps + " FPS") : (_flyHigh.IsCountingDown ? (_flyHigh.CountdownSec + "С...") : (FlyHighRuntime.IsInstalled() ? "FLYHIGH" : "СКАЧАТЬ"));
                metaTxt = "FlyHigh Neural ×" + _flyHigh.Multiplier + " • " + HotkeyUtil.FormatDisplay(HotkeyUtil.ResolveLsfgHotkey(_s));
            }
            else
            {
                isOn = _mgr.IsScalingActive;
                stateTxt = isOn ? "АКТИВЕН" : (_mgr.IsCountingDown ? (_mgr.CountdownSec + "С...") : (_s.LsfgEnabled ? "LSFG ГОТОВ" : "ВЫКЛ"));
                metaTxt = _mgr.GetCompactSummary();
            }

            return new List<QuickTileInfo>
            {
                new QuickTileInfo
                {
                    Id = "lsfg",
                    ModuleId = Id,
                    Title = "Генерация кадров",
                    StateText = stateTxt,
                    MetaText = metaTxt,
                    StyleClass = isOn ? "active" : "",
                    IconSvg = "<polygon points=\"13 2 3 14 12 14 11 22 21 10 12 10 13 2\"/>",
                    ActionCmd = "toggle"
                }
            };
        }

        public string GetSidebarDotClass()
        {
            return (_mgr.IsScalingActive || _flyHigh.IsActive || IsProActive()) ? "on" : "off";
        }

        public List<HotkeyDisplayInfo> GetHotkeysSummary()
        {
            string eng = ResolveEffectiveEngine();
            string engLbl = eng == "pro" ? "FrameGen Pro" : (eng == "flyhigh" ? "FlyHigh Neural FG" : "LSFG");
            return new List<HotkeyDisplayInfo>
            {
                new HotkeyDisplayInfo
                {
                    Label = "Генерация кадров (" + engLbl + ")",
                    HotkeyText = HotkeyUtil.FormatDisplay(HotkeyUtil.ResolveLsfgHotkey(_s))
                }
            };
        }

        public void OnCommand(string cmd, Dictionary<string, object> data)
        {
            switch (cmd)
            {
                case "selectEngine":
                    if (data != null && data.ContainsKey("engine"))
                    {
                        string target = Convert.ToString(data["engine"]) ?? "auto";
                        if (target == "pro" && !IsProInstalled())
                        {
                            _host.PushToast("Установите расширение FrameGen Pro для гибридного режима");
                            break;
                        }
                        if (target == "lsfg" && !HasLsfgLicense())
                        {
                            _host.PushToast("Лицензия Lossless Scaling в Steam (AppID 993090) не найдена — используется FlyHigh");
                            _preferredEngine = "flyhigh";
                        }
                        else if (target == "auto" || target == "lsfg" || target == "flyhigh" || target == "pro")
                        {
                            StopAllOtherEngines(target);
                            _preferredEngine = target;
                        }
                        SaveModuleConfig();
                        if ((target == "flyhigh" || target == "pro") && !FlyHighRuntime.IsInstalled() && !FlyHighRuntime.IsDownloading)
                        {
                            FlyHighRuntime.EnsureDownloadedAsync(PushUnifiedState, (ok, msg) =>
                            {
                                _host.PushToast(msg);
                                PushUnifiedState();
                            });
                        }
                        PushUnifiedState();
                        _host.RequestTrayRefresh();
                    }
                    break;

                case "fhDownload":
                    FlyHighRuntime.EnsureDownloadedAsync(PushUnifiedState, (ok, msg) =>
                    {
                        _host.PushToast(msg);
                        PushUnifiedState();
                    });
                    break;

                case "fhOpenDir":
                    try
                    {
                        Directory.CreateDirectory(FlyHighRuntime.RuntimeDir);
                        Process.Start("explorer.exe", FlyHighRuntime.RuntimeDir);
                    }
                    catch { }
                    break;

                case "fhSet":
                    if (data != null && data.ContainsKey("key") && data.ContainsKey("value"))
                    {
                        string k = Convert.ToString(data["key"]);
                        object v = data["value"];
                        switch (k)
                        {
                            case "fhMultiplier": _flyHigh.Multiplier = Convert.ToInt32(v); break;
                            case "fhRepair": _flyHigh.RepairMode = Convert.ToInt32(v); break;
                            case "fhKeepStatic": _flyHigh.KeepStatic = Convert.ToBoolean(v); break;
                            case "fhQualityK": _flyHigh.QualityK = Convert.ToInt32(v); break;
                            case "fhDrawFps": _flyHigh.DrawFps = Convert.ToBoolean(v); break;
                        }
                        SaveModuleConfig();
                        PushUnifiedState();
                    }
                    break;

                case "openSteam":
                    try
                    {
                        string steamUrl = string.Concat("https://", "store.steampowered.com/", "app/993090/Lossless_Scaling/");
                        Process.Start(new ProcessStartInfo { FileName = steamUrl, UseShellExecute = true });
                    }
                    catch { }
                    break;

                case "toggle":
                case "quickToggle":
                {
                    string eng = ResolveEffectiveEngine();
                    if (eng == "pro")
                    {
                        StopAllOtherEngines("pro");
                        InvokeProToggle();
                        break;
                    }
                    if (eng == "flyhigh")
                    {
                        StopAllOtherEngines("flyhigh");
                        _flyHigh.StartCountdownOrStop();
                        break;
                    }
                    if (!HasLsfgLicense())
                    {
                        _host.PushToast("Лицензия LSFG не найдена — запуск бесплатного FlyHigh Neural FG");
                        _preferredEngine = "flyhigh";
                        SaveModuleConfig();
                        _flyHigh.StartCountdownOrStop();
                        PushUnifiedState();
                        break;
                    }
                    StopAllOtherEngines("lsfg");
                    _mgr.StartCountdownOrStop();
                    break;
                }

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
                                PushUnifiedState();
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
                        PushUnifiedState();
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
                            PushUnifiedState();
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
                        PushUnifiedState();
                        _host.PushToast("Профиль сохранён: " + prof.Name);
                    }
                    break;

                case "deleteProfile":
                    if (data != null && data.ContainsKey("id") && _profiles.Count > 1)
                    {
                        string pid = Convert.ToString(data["id"]);
                        _profiles.RemoveAll(x => string.Equals(x.Id, pid, StringComparison.OrdinalIgnoreCase));
                        LsfgProfileStore.Save(_profiles);
                        PushUnifiedState();
                        _host.PushToast("Профиль удалён");
                    }
                    break;

                case "resetProfiles":
                    _profiles = LsfgProfileStore.GetDefaults();
                    LsfgProfileStore.Save(_profiles);
                    PushUnifiedState();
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
            string eng = ResolveEffectiveEngine();
            bool active = eng == "pro" ? IsProActive() : (eng == "flyhigh" ? _flyHigh.IsActive : _mgr.IsScalingActive);
            string name = eng == "pro" ? "FrameGen Pro" : (eng == "flyhigh" ? "FlyHigh Neural" : "LSFG");
            string txt = active
                ? ("Генерация кадров (" + name + "): активна (" + hk + " — стоп)")
                : ("Генерация кадров (" + name + " • " + hk + ")");
            var item = new ToolStripMenuItem(txt) { Checked = active };
            item.Click += (s, e) => OnCommand("toggle", null);
            return new ToolStripItem[] { item };
        }

        public void OnTelemetryTick(TelemetrySnapshot stats) { }
        public void OnFastTick() { }

        public void OnSystemEvent(string ev)
        {
            if (ev == "resume" || ev == "unlock") _mgr.ReinstallHotkeyHookAsync();
            else if (ev == "settingsChanged") _mgr.OnSettingsChanged();
            else if (ev == "suspend" || ev == "shutdown")
            {
                if (_flyHigh != null) _flyHigh.Stop();
            }
        }

        public bool HandleCliArgs(string[] args) { return false; }

        public void Dispose()
        {
            if (_flyHigh != null) { try { _flyHigh.Dispose(); } catch { } _flyHigh = null; }
            if (_mgr != null) { try { _mgr.Dispose(); } catch { } _mgr = null; }
        }
    }
}
