using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Windows.Forms;
using DeskLite;
using DeskLite.Contracts;

namespace DeskLite.Modules.Android14
{
    public class AndroidModule : IDeskLiteModule
    {
        public string Id { get { return "android14"; } }
        public bool IsBusyPreventingClose { get { return _mgr != null && (_mgr.IsInstallingEnv || _mgr.IsBusyApk); } }

        private IModuleHost _host;
        private AppSettings _s;
        private AndroidManager _mgr;

        public void Initialize(IModuleHost host)
        {
            _host = host;
            _s = host.Settings;
            _mgr = new AndroidManager(_s);

            // Load module-specific toggles (default: all smart features ON)
            var cfg = _host.LoadModuleConfig(Id);
            if (cfg.ContainsKey("nativeWindowMode"))
                try { _mgr.NativeWindowMode = Convert.ToBoolean(cfg["nativeWindowMode"]); } catch { }
            if (cfg.ContainsKey("autoResources"))
                try { _mgr.AutoResources = Convert.ToBoolean(cfg["autoResources"]); } catch { }
            if (cfg.ContainsKey("autoSleepEnabled"))
                try { _mgr.AutoSleepEnabled = Convert.ToBoolean(cfg["autoSleepEnabled"]); } catch { }

            _mgr.StateChanged += () =>
            {
                _host.PushModuleState(Id, GetState());
                _host.RequestTrayRefresh();
            };
            _mgr.ToastRequested += msg => _host.PushToast(msg);
            _mgr.SetupDirRequested += apk => PromptInstallDirAndSetup(apk);
        }

        private static string NormalizePickedAndroidDir(string picked)
        {
            if (string.IsNullOrWhiteSpace(picked)) return picked;
            picked = picked.Trim();
            try
            {
                string root = Path.GetPathRoot(picked);
                bool isDriveRoot = string.Equals(picked.TrimEnd('\\'), (root ?? "").TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
                bool looksLikeAndroidEnv =
                    File.Exists(Path.Combine(picked, "emulator", "emulator.exe")) ||
                    File.Exists(Path.Combine(picked, "platform-tools", "adb.exe")) ||
                    Directory.Exists(Path.Combine(picked, "avd")) ||
                    Directory.Exists(Path.Combine(picked, "system-images"));
                bool isEmpty = !Directory.Exists(picked) ||
                               (Directory.GetFiles(picked).Length == 0 && Directory.GetDirectories(picked).Length == 0);

                if (isDriveRoot || (!looksLikeAndroidEnv && !isEmpty))
                {
                    string leaf = Path.GetFileName(picked.TrimEnd('\\'));
                    if (!string.Equals(leaf, "DeskLiteAndroid", StringComparison.OrdinalIgnoreCase))
                        return Path.Combine(picked, "DeskLiteAndroid");
                }
            }
            catch { }
            return picked;
        }

        private void PromptInstallDirAndSetup(string autoInstallApkAfter = null)
        {
            if (_mgr.IsInstallingEnv) return;
            _host.RunOnUiThread(() =>
            {
                if (_mgr.IsInstallingEnv) return;
                using (var dlg = new FolderBrowserDialog
                {
                    Description = "Выберите папку для установки Android 14 (~15–20 ГБ, рекомендуется быстрый SSD). При выборе корня диска или непустой папки внутри создастся DeskLiteAndroid.",
                    ShowNewFolderButton = true
                })
                {
                    string cur = _mgr.RootDir;
                    if (Directory.Exists(cur))
                    {
                        dlg.SelectedPath = cur;
                    }
                    else
                    {
                        try
                        {
                            string parent = Path.GetDirectoryName(cur);
                            if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent))
                                dlg.SelectedPath = parent;
                        }
                        catch { }
                    }

                    if (dlg.ShowDialog() != DialogResult.OK || string.IsNullOrWhiteSpace(dlg.SelectedPath))
                    {
                        _host.PushToast("Установка Android 14 отменена");
                        return;
                    }

                    string target = NormalizePickedAndroidDir(dlg.SelectedPath);
                    _s.AndroidRootDir = target;
                    _s.Save();
                    _mgr.OnSettingsChanged();
                    _host.PushModuleState(Id, GetState());

                    if (_mgr.IsEnvInstalled)
                    {
                        _host.PushToast("Среда Android 14 найдена в " + target);
                        if (!string.IsNullOrEmpty(autoInstallApkAfter) && File.Exists(autoInstallApkAfter))
                            _mgr.InstallApkAsync(autoInstallApkAfter);
                        return;
                    }

                    _mgr.StartSetupAsync(autoInstallApkAfter);
                }
            });
        }

        private void SaveModPrefs()
        {
            _host.SaveModuleConfig(Id, new Dictionary<string, object>
            {
                { "nativeWindowMode", _mgr.NativeWindowMode },
                { "autoResources", _mgr.AutoResources },
                { "autoSleepEnabled", _mgr.AutoSleepEnabled }
            });
        }

        public object GetState()
        {
            var apps = new List<object>();
            foreach (var a in _mgr.GetAppsSnapshot())
            {
                apps.Add(new Dictionary<string, object>
                {
                    { "pkg", a.Package },
                    { "label", a.Label },
                    { "icon", ApkIconExtractor.LoadIcoAsDataUri(a.IconPath) }
                });
            }

            return new Dictionary<string, object>
            {
                { "AndroidRamMb", _s.AndroidRamMb },
                { "AndroidCpuCores", _s.AndroidCpuCores },
                { "AndroidScreenPreset", _s.AndroidScreenPreset },
                { "AndroidGpuMode", _s.AndroidGpuMode },
                { "AndroidQuickBoot", _s.AndroidQuickBoot },
                { "AndroidAssocApk", _s.AndroidAssocApk },
                { "AndroidAutoShortcut", _s.AndroidAutoShortcut },
                { "nativeWindowMode", _mgr.NativeWindowMode },
                { "autoResources", _mgr.AutoResources },
                { "autoResourcesLabel", _mgr.GetAutoResourcesLabel() },
                { "autoSleepEnabled", _mgr.AutoSleepEnabled },
                { "autoSleepRemainSec", _mgr.AutoSleepRemainSec },
                { "scrcpyReady", _mgr.IsScrcpyInstalled },
                { "installed", _mgr.IsEnvInstalled },
                { "installing", _mgr.IsInstallingEnv },
                { "starting", _mgr.IsStarting },
                { "running", _mgr.IsRunning },
                { "booted", _mgr.IsBooted },
                { "busyApk", _mgr.IsBusyApk },
                { "whpx", _mgr.IsWhpxReady },
                { "hasLocalImg", AndroidManager.HasLocalApkStartImage() },
                { "assocOk", AndroidManager.IsApkAssociatedWithDeskLite() },
                { "pct", _mgr.ProgressPct },
                { "status", _mgr.StatusText ?? "" },
                { "lastError", _mgr.LastError ?? "" },
                { "rootDir", _mgr.RootDir },
                { "apps", apps }
            };
        }

        public List<QuickTileInfo> GetQuickTiles()
        {
            return new List<QuickTileInfo>
            {
                new QuickTileInfo
                {
                    Id = "android14",
                    ModuleId = Id,
                    Title = "Android 14",
                    StateText = _mgr.IsInstallingEnv ? (_mgr.ProgressPct + "%") : (_mgr.IsRunning ? "РАБОТАЕТ" : (_mgr.IsEnvInstalled ? "ГОТОВ" : "УСТАНОВИТЬ")),
                    MetaText = _mgr.IsRunning
                        ? (_mgr.AutoSleepRemainSec > 0 ? ("Сон через " + _mgr.AutoSleepRemainSec + " с") : "Android 14 активен")
                        : (_mgr.IsEnvInstalled ? "Нативные окна • 0 МБ в фоне" : "Нажмите для установки"),
                    StyleClass = _mgr.IsRunning ? "active" : "",
                    IconSvg = "<rect x=\"5\" y=\"2\" width=\"14\" height=\"20\" rx=\"2.5\"/><line x1=\"12\" y1=\"18\" x2=\"12.01\" y2=\"18\"/>",
                    ActionCmd = "quickToggle"
                }
            };
        }

        public string GetSidebarDotClass()
        {
            return (_mgr.IsRunning || _mgr.IsStarting) ? "on" : "off";
        }

        public List<HotkeyDisplayInfo> GetHotkeysSummary() { return new List<HotkeyDisplayInfo>(); }

        public void OnCommand(string cmd, Dictionary<string, object> data)
        {
            switch (cmd)
            {
                case "quickToggle":
                    if (!_mgr.IsEnvInstalled) { _host.OpenModuleTab(Id); PromptInstallDirAndSetup(); }
                    else if (_mgr.IsRunning || _mgr.IsStarting) _mgr.StopAndroidAsync();
                    else _mgr.StartAndroidAsync();
                    break;
                case "setup": PromptInstallDirAndSetup(); break;
                case "cancelSetup": _mgr.CancelSetup(); break;
                case "start": _mgr.StartAndroidAsync(); break;
                case "startFullWindow": _mgr.StartAndroidFullEmulatorAsync(); break;
                case "stop": _mgr.StopAndroidAsync(); break;
                case "enableWhpx": _mgr.EnableWhpxAsync(); break;
                case "openPlay": _mgr.OpenPlayStoreAsync(); break;
                case "refreshApps": _mgr.RefreshAppsAsync(); _host.PushToast("Обновление списка приложений и иконок..."); break;
                case "pickApk":
                    _host.RunOnUiThread(() =>
                    {
                        using (var dlg = new OpenFileDialog { Title = "Выберите файл приложения Android (.apk)", Filter = "Android APK (*.apk)|*.apk" })
                        {
                            if (dlg.ShowDialog() == DialogResult.OK)
                                _mgr.InstallApkAsync(dlg.FileName);
                        }
                    });
                    break;
                case "launchApp":
                    if (data != null && data.ContainsKey("pkg"))
                        _mgr.LaunchAppAsync(Convert.ToString(data["pkg"]));
                    break;
                case "uninstallApp":
                    if (data != null && data.ContainsKey("pkg"))
                        _mgr.UninstallAppAsync(Convert.ToString(data["pkg"]));
                    break;
                case "shortcutApp":
                    if (data != null && data.ContainsKey("pkg"))
                    {
                        string pkg = Convert.ToString(data["pkg"]);
                        System.Threading.ThreadPool.QueueUserWorkItem(_ =>
                        {
                            _mgr.CreateAppShortcut(pkg);
                            _host.PushModuleState(Id, GetState());
                        });
                    }
                    break;
                case "pickDir":
                    _host.RunOnUiThread(() =>
                    {
                        using (var dlg = new FolderBrowserDialog { Description = "Выберите папку для среды Android 14 (~15–20 ГБ, рекомендуется быстрый SSD)", ShowNewFolderButton = true })
                        {
                            if (Directory.Exists(_mgr.RootDir)) dlg.SelectedPath = _mgr.RootDir;
                            if (dlg.ShowDialog() == DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.SelectedPath))
                            {
                                _s.AndroidRootDir = NormalizePickedAndroidDir(dlg.SelectedPath);
                                _s.Save();
                                _mgr.OnSettingsChanged();
                                _host.PushModuleState(Id, GetState());
                            }
                        }
                    });
                    break;
                case "openDir":
                    try { Directory.CreateDirectory(_mgr.RootDir); Process.Start("explorer.exe", _mgr.RootDir); } catch { }
                    break;
                case "set":
                    if (data != null && data.ContainsKey("key") && data.ContainsKey("value"))
                    {
                        string k = Convert.ToString(data["key"]);
                        object v = data["value"];
                        switch (k)
                        {
                            case "AndroidRamMb": _s.AndroidRamMb = Convert.ToInt32(v); break;
                            case "AndroidCpuCores": _s.AndroidCpuCores = Convert.ToInt32(v); break;
                            case "AndroidScreenPreset": _s.AndroidScreenPreset = Convert.ToInt32(v); break;
                            case "AndroidGpuMode": _s.AndroidGpuMode = Convert.ToInt32(v); break;
                            case "AndroidQuickBoot": _s.AndroidQuickBoot = Convert.ToBoolean(v); break;
                            case "AndroidAssocApk": _s.AndroidAssocApk = Convert.ToBoolean(v); break;
                            case "AndroidAutoShortcut": _s.AndroidAutoShortcut = Convert.ToBoolean(v); break;
                            case "nativeWindowMode": _mgr.NativeWindowMode = Convert.ToBoolean(v); SaveModPrefs(); break;
                            case "autoResources": _mgr.AutoResources = Convert.ToBoolean(v); SaveModPrefs(); break;
                            case "autoSleepEnabled": _mgr.AutoSleepEnabled = Convert.ToBoolean(v); SaveModPrefs(); break;
                        }
                        _s.Save();
                        _mgr.OnSettingsChanged();
                        _host.PushModuleState(Id, GetState());
                    }
                    break;
            }
        }

        public IEnumerable<ToolStripItem> BuildTrayItems()
        {
            string txt = _mgr.IsInstallingEnv ? ("Android 14: установка (" + _mgr.ProgressPct + "%)")
                : (!_mgr.IsEnvInstalled ? "Android 14: не установлен"
                : (_mgr.IsStarting ? "Android 14: запуск..."
                : (_mgr.IsRunning ? "Android 14: работает (нажмите для стопа)" : "Android 14: запустить (0 МБ в фоне)")));
            var item = new ToolStripMenuItem(txt) { Checked = _mgr.IsRunning };
            item.Click += (s, e) => OnCommand("quickToggle", null);
            return new ToolStripItem[] { item };
        }

        public void OnTelemetryTick(TelemetrySnapshot stats) { }
        public void OnFastTick() { }
        public void OnSystemEvent(string ev)
        {
            if (ev == "settingsChanged") _mgr.OnSettingsChanged();
            else if (ev == "shutdown" && _mgr != null) _mgr.StopForShutdown();
        }

        public bool HandleCliArgs(string[] args)
        {
            if (args == null) return false;
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (string.Equals(a, "--setup-android", StringComparison.OrdinalIgnoreCase))
                {
                    _host.OpenModuleTab(Id);
                    if (!_mgr.IsEnvInstalled) PromptInstallDirAndSetup();
                    return true;
                }
                if (string.Equals(a, "--install-apk", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    _host.OpenModuleTab(Id);
                    _mgr.InstallApkAsync(args[i + 1]);
                    return true;
                }
                if (string.Equals(a, "--launch-app", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    if (!_mgr.IsEnvInstalled) _host.OpenModuleTab(Id);
                    _mgr.LaunchAppAsync(args[i + 1]);
                    return true;
                }
                if (a.EndsWith(".apk", StringComparison.OrdinalIgnoreCase) && File.Exists(a))
                {
                    _host.OpenModuleTab(Id);
                    _mgr.InstallApkAsync(a);
                    return true;
                }
            }
            return false;
        }

        public void Dispose() { if (_mgr != null) _mgr.Dispose(); }
    }
}
