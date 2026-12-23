using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;
using DeskLite.Contracts;

namespace DeskLite
{
    internal class DeskLiteHost : Form
    {
        private readonly AppSettings _settings;
        private readonly SystemStatsProvider _stats;
        private readonly ModuleManager _modules;
        private WebSettingsForm _webSettingsForm;
        private readonly NotifyIcon _tray;
        private readonly System.Windows.Forms.Timer _tickTimer;
        private readonly System.Windows.Forms.Timer _fastTimer;

        private readonly bool _openSettingsOnStart;
        private readonly string _initialTab;
        private readonly string[] _initialArgs;
        private EventWaitHandle _wakeEvent;
        private volatile bool _exiting;
        private volatile bool _pendingWake;
        private int _shutdownDispatched;
        private int _exitStarted;
        private bool _trayRebuildPending;

        public DeskLiteHost(bool openSettingsOnStart, string initialTab, string[] initialArgs)
        {
            _openSettingsOnStart = openSettingsOnStart;
            _initialTab = initialTab ?? "overview";
            _initialArgs = initialArgs ?? new string[0];

            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            Opacity = 0;
            Size = new Size(1, 1);
            Location = new Point(-20000, -20000);

            AssetManager.Initialize();

            _settings = AppSettings.Load();
            _stats = new SystemStatsProvider();
            _modules = new ModuleManager(_settings, _stats, this);

            _modules.TrayRefreshRequested += () =>
            {
                if (IsHandleCreated)
                    try { BeginInvoke(new Action(RebuildTrayMenu)); } catch { }
            };
            _modules.OpenTabRequested += tab =>
            {
                if (IsHandleCreated)
                    try { BeginInvoke(new Action(() => OpenSettings("mod-" + tab))); } catch { }
            };
            _modules.RestartAppRequested += () =>
            {
                if (IsHandleCreated)
                    try { BeginInvoke(new Action(RestartCleanly)); } catch { }
            };

            _modules.RegisterSharedData("core.uiForm", () => (_webSettingsForm != null && !_webSettingsForm.IsDisposed) ? (object)_webSettingsForm : null);
            _modules.RegisterSharedData("core.activeTab", () => (_webSettingsForm != null && !_webSettingsForm.IsDisposed) ? (object)_webSettingsForm.ActiveTab : "");

            // Start wake listener BEFORE loading modules so a second launch never misses the wake event during boot
            StartWakeListener();

            _modules.LoadInstalledModules();

            _tray = new NotifyIcon
            {
                Icon = AssetManager.AppIcon ?? CreateTrayIcon(_settings.GetAccentColor()),
                Text = "DeskLite " + ModuleManager.CORE_VERSION + " — ЛКМ: Настройки, ПКМ: Меню",
                Visible = true,
                ContextMenuStrip = BuildTrayMenu()
            };
            _tray.MouseClick += (s, e) =>
            {
                if (e.Button == MouseButtons.Left) OpenSettings();
            };

            ThreadPool.QueueUserWorkItem(_ => EnsureStartMenuShortcut());

            _tickTimer = new System.Windows.Forms.Timer { Interval = 1000 };
            _tickTimer.Tick += OnSecondTick;

            _fastTimer = new System.Windows.Forms.Timer { Interval = 250 };
            _fastTimer.Tick += OnFastTick;

            SystemEvents.DisplaySettingsChanged += OnDisplayChanged;
            SystemEvents.SessionEnding += OnSessionEnding;
            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            SystemEvents.SessionSwitch += OnSessionSwitch;

            try { NativeMethods.SetProcessShutdownParameters(0x3FF, 0); } catch { }
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE;
                return cp;
            }
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            Visible = false;

            _stats.Update();
            _modules.DispatchTelemetryTick();
            RebuildTrayMenu();

            _tickTimer.Start();
            _fastTimer.Start();

            BeginInvoke(new Action(() =>
            {
                bool handled = _modules.DispatchCliArgs(_initialArgs);
                if (!handled && _pendingWake)
                {
                    _pendingWake = false;
                    ProcessIpcWakeCommand();
                }
                else if (!handled && _openSettingsOnStart)
                {
                    OpenSettings(_initialTab);
                }
            }));

            // Trim idle working set once initial module boot finishes
            ThreadPool.QueueUserWorkItem(_ =>
            {
                Thread.Sleep(6000);
                if (_exiting) return;
                try
                {
                    GC.Collect(2, GCCollectionMode.Optimized, false);
                    NativeMethods.SetProcessWorkingSetSize(Process.GetCurrentProcess().Handle, new IntPtr(-1), new IntPtr(-1));
                }
                catch { }
            });
        }

        private void OnSettingsChanged()
        {
            _tray.Icon = AssetManager.AppIcon ?? CreateTrayIcon(_settings.GetAccentColor());
            RebuildTrayMenu();
            _modules.DispatchSystemEvent("settingsChanged");
        }

        private void OnDisplayChanged(object sender, EventArgs e)
        {
            if (!IsHandleCreated) return;
            BeginInvoke(new Action(() => _modules.DispatchSystemEvent("displayChanged")));
        }

        private void DispatchShutdownOnce()
        {
            if (Interlocked.Exchange(ref _shutdownDispatched, 1) == 0)
            {
                _exiting = true;
                _modules.DispatchSystemEvent("shutdown");
            }
        }

        private void OnSessionEnding(object sender, SessionEndingEventArgs e)
        {
            DispatchShutdownOnce();
        }

        private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Suspend)
                _modules.DispatchSystemEvent("suspend");
            else if (e.Mode == PowerModes.Resume)
                _modules.DispatchSystemEvent("resume");
        }

        private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
        {
            if (e.Reason == SessionSwitchReason.SessionUnlock || e.Reason == SessionSwitchReason.ConsoleConnect)
                _modules.DispatchSystemEvent("unlock");
        }

        private void OnSecondTick(object sender, EventArgs e)
        {
            bool uiOpen = _webSettingsForm != null && !_webSettingsForm.IsDisposed && _webSettingsForm.Visible;
            bool needStats = uiOpen || _modules.FindModule("aio-screen") != null || _sWidgetActive();
            if (needStats)
                _stats.Update();
            _modules.DispatchTelemetryTick();
        }

        private bool _sWidgetActive()
        {
            return _settings != null && _settings.ShowMonitorWidget &&
                   Screen.AllScreens.Length >= 2 && _modules.FindModule("style") != null;
        }

        private void OnFastTick(object sender, EventArgs e)
        {
            _modules.DispatchFastTick();
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == NativeMethods.WM_QUERYENDSESSION)
            {
                DispatchShutdownOnce();
                m.Result = new IntPtr(1);
                return;
            }
            if (m.Msg == NativeMethods.WM_ENDSESSION)
            {
                if (m.WParam == IntPtr.Zero)
                {
                    Interlocked.Exchange(ref _shutdownDispatched, 0);
                    _exiting = false;
                    _modules.DispatchSystemEvent("resume");
                }
                else
                {
                    DispatchShutdownOnce();
                }
            }
            if (m.Msg == NativeMethods.WM_POWERBROADCAST)
            {
                int ev = m.WParam.ToInt32();
                if (ev == NativeMethods.PBT_APMSUSPEND) _modules.DispatchSystemEvent("suspend");
                else if (ev == NativeMethods.PBT_APMRESUMEAUTOMATIC || ev == NativeMethods.PBT_APMRESUMESUSPEND)
                    _modules.DispatchSystemEvent("resume");
            }
            base.WndProc(ref m);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private WebSettingsForm CreateWebSettingsForm()
        {
            var wf = new WebSettingsForm(
                _settings,
                _stats,
                _modules,
                OnSettingsChanged,
                ToggleAutostart,
                IsAutostartEnabled,
                ExitCleanly);
            wf.RequestDisposeFromHost += () =>
            {
                if (_webSettingsForm != null)
                {
                    var old = _webSettingsForm;
                    _webSettingsForm = null;
                    old.ForceCloseAndDispose();
                    try { GC.Collect(); NativeMethods.SetProcessWorkingSetSize(Process.GetCurrentProcess().Handle, new IntPtr(-1), new IntPtr(-1)); } catch { }
                }
            };
            return wf;
        }

        private void SyncSettingsUi()
        {
            if (_webSettingsForm != null && !_webSettingsForm.IsDisposed) _webSettingsForm.SyncExternalState();
        }

        private void OpenSettings(string tabName = null)
        {
            try
            {
                if (_webSettingsForm == null || _webSettingsForm.IsDisposed)
                    _webSettingsForm = CreateWebSettingsForm();

                if (!string.IsNullOrEmpty(tabName)) _webSettingsForm.SelectTab(tabName);
                _webSettingsForm.SyncExternalState();
                if (!_webSettingsForm.Visible) _webSettingsForm.Show();
                if (_webSettingsForm.WindowState == FormWindowState.Minimized)
                    _webSettingsForm.WindowState = FormWindowState.Normal;
                _webSettingsForm.BringToFront();
                _webSettingsForm.Activate();
                NativeMethods.SetForegroundWindow(_webSettingsForm.Handle);
            }
            catch { }
        }

        private void RebuildTrayMenu()
        {
            try
            {
                var old = _tray.ContextMenuStrip;
                if (old != null && old.Visible)
                {
                    _trayRebuildPending = true;
                    return;
                }
                _trayRebuildPending = false;
                _tray.ContextMenuStrip = BuildTrayMenu();
                if (old != null) old.Dispose();
            }
            catch { }
        }

        private static readonly string[] PrimaryTrayModuleOrder = { "vpn", "lsfg", "discord", "voice", "wifi-guard" };

        private static void StyleMenuItem(ToolStripItem item, Font font)
        {
            if (item == null) return;
            item.Font = font;
            if (item is ToolStripMenuItem)
                item.Padding = new Padding(4, 4, 14, 4);
        }

        private ContextMenuStrip BuildTrayMenu()
        {
            Color accent = M3MenuRenderer.ParseHexAccent(_settings.AppAccentHex, _settings.GetAccentColor());
            var renderer = new M3MenuRenderer(_settings.AppSurfaceTheme, accent);

            var menu = new ContextMenuStrip
            {
                Renderer = renderer,
                BackColor = renderer.SurfaceBg,
                ForeColor = M3.TextPrimary,
                Font = M3.FontBody,
                Padding = new Padding(4, 6, 4, 6),
                ShowImageMargin = true,
                ShowCheckMargin = false
            };
            menu.HandleCreated += (s, e) => NativeMethods.ApplyTrayMenuStyle(((Control)s).Handle, renderer.BorderCol);
            menu.Closed += (s, e) =>
            {
                if (_trayRebuildPending && IsHandleCreated && !_exiting)
                    try { BeginInvoke(new Action(RebuildTrayMenu)); } catch { }
            };

            var openItem = new ToolStripMenuItem("Открыть DeskLite", null, (s, e) => OpenSettings("overview"))
            {
                Font = M3.FontBodyBold,
                Padding = new Padding(4, 5, 14, 5)
            };
            menu.Items.Add(openItem);

            // Split module tray items into compact primary quick-toggles and secondary "Ещё модули" submenu
            var groups = _modules.CollectTrayItemsByModule();
            var byId = new Dictionary<string, List<ToolStripItem>>(StringComparer.OrdinalIgnoreCase);
            var secondaryGroups = new List<List<ToolStripItem>>();

            foreach (var grp in groups)
            {
                bool isPrimary = false;
                foreach (var pid in PrimaryTrayModuleOrder)
                {
                    if (string.Equals(grp.Key, pid, StringComparison.OrdinalIgnoreCase))
                    {
                        isPrimary = true;
                        break;
                    }
                }
                if (isPrimary) byId[grp.Key] = grp.Value;
                else secondaryGroups.Add(grp.Value);
            }

            var primaryItems = new List<ToolStripItem>();
            foreach (var pid in PrimaryTrayModuleOrder)
            {
                List<ToolStripItem> list;
                if (byId.TryGetValue(pid, out list) && list != null)
                    primaryItems.AddRange(list);
            }

            if (primaryItems.Count > 0)
            {
                menu.Items.Add(new ToolStripSeparator());
                foreach (var it in primaryItems)
                {
                    StyleMenuItem(it, M3.FontBody);
                    menu.Items.Add(it);
                }
            }

            menu.Items.Add(new ToolStripSeparator());

            if (secondaryGroups.Count > 0)
            {
                var moreMenu = new ToolStripMenuItem("Ещё модули и окна");
                StyleMenuItem(moreMenu, M3.FontBody);
                moreMenu.DropDown.Renderer = renderer;
                moreMenu.DropDown.BackColor = renderer.SurfaceBg;
                moreMenu.DropDown.ForeColor = M3.TextPrimary;
                moreMenu.DropDown.Font = M3.FontBody;
                moreMenu.DropDown.Padding = new Padding(4, 6, 4, 6);
                var dd = moreMenu.DropDown as ToolStripDropDownMenu;
                if (dd != null)
                {
                    dd.ShowImageMargin = true;
                    dd.ShowCheckMargin = false;
                }
                moreMenu.DropDown.HandleCreated += (s, e) => NativeMethods.ApplyTrayMenuStyle(((Control)s).Handle, renderer.BorderCol);

                bool firstGroup = true;
                foreach (var list in secondaryGroups)
                {
                    if (!firstGroup && list.Count > 1)
                        moreMenu.DropDownItems.Add(new ToolStripSeparator());
                    foreach (var it in list)
                    {
                        StyleMenuItem(it, M3.FontBody);
                        moreMenu.DropDownItems.Add(it);
                    }
                    firstGroup = false;
                }
                menu.Items.Add(moreMenu);
            }

            var modsItem = new ToolStripMenuItem("Модули и обновления...", null, (s, e) => OpenSettings("modules"));
            StyleMenuItem(modsItem, M3.FontBody);
            menu.Items.Add(modsItem);

            menu.Items.Add(new ToolStripSeparator());

            var restartItem = new ToolStripMenuItem("Перезапустить", null, (s, e) => RestartCleanly());
            StyleMenuItem(restartItem, M3.FontBody);
            menu.Items.Add(restartItem);

            var exitItem = new ToolStripMenuItem("Выход", null, (s, e) => ExitCleanly()) { Tag = "danger" };
            StyleMenuItem(exitItem, M3.FontBody);
            menu.Items.Add(exitItem);

            return menu;
        }

        private const string AUTOSTART_TASK_NAME = "DeskLite";

        private static object ComInvoke(object obj, string method, params object[] args)
        {
            return obj.GetType().InvokeMember(method, BindingFlags.InvokeMethod, null, obj, args);
        }

        private static object ComGet(object obj, string prop)
        {
            return obj.GetType().InvokeMember(prop, BindingFlags.GetProperty, null, obj, null);
        }

        private static void ComSet(object obj, string prop, object val)
        {
            obj.GetType().InvokeMember(prop, BindingFlags.SetProperty, null, obj, new object[] { val });
        }

        private static void ReleaseCom(object obj)
        {
            if (obj != null)
            {
                try { if (Marshal.IsComObject(obj)) Marshal.FinalReleaseComObject(obj); } catch { }
            }
        }

        private static bool IsProcessElevated()
        {
            try
            {
                using (var id = WindowsIdentity.GetCurrent())
                {
                    var principal = new WindowsPrincipal(id);
                    return principal.IsInRole(WindowsBuiltInRole.Administrator);
                }
            }
            catch { return false; }
        }

        private static bool HasScheduledAutostartTask()
        {
            object svc = null, root = null, task = null;
            try
            {
                Type t = Type.GetTypeFromProgID("Schedule.Service");
                if (t == null) return false;
                svc = Activator.CreateInstance(t);
                ComInvoke(svc, "Connect");
                root = ComInvoke(svc, "GetFolder", "\\");
                task = ComInvoke(root, "GetTask", AUTOSTART_TASK_NAME);
                if (task == null) return false;
                object en = ComGet(task, "Enabled");
                return en != null && Convert.ToBoolean(en);
            }
            catch { return false; }
            finally
            {
                ReleaseCom(task);
                ReleaseCom(root);
                ReleaseCom(svc);
            }
        }

        private static bool RegisterScheduledAutostartTask(string exePath)
        {
            object svc = null, root = null, td = null, regInfo = null, principal = null,
                   settings = null, triggers = null, trigger = null, actions = null, action = null, regTask = null;
            try
            {
                Type t = Type.GetTypeFromProgID("Schedule.Service");
                if (t == null) return false;
                svc = Activator.CreateInstance(t);
                ComInvoke(svc, "Connect");
                root = ComInvoke(svc, "GetFolder", "\\");
                td = ComInvoke(svc, "NewTask", 0);

                string userId = Environment.UserDomainName + "\\" + Environment.UserName;
                string workDir = Path.GetDirectoryName(exePath) ?? "";

                regInfo = ComGet(td, "RegistrationInfo");
                ComSet(regInfo, "Description", "Instant logon autostart for DeskLite (replaces delayed HKCU Run)");

                principal = ComGet(td, "Principal");
                ComSet(principal, "UserId", userId);
                ComSet(principal, "LogonType", 3); // TASK_LOGON_INTERACTIVE_TOKEN
                ComSet(principal, "RunLevel", IsProcessElevated() ? 1 : 0); // Highest if admin, else LUA

                settings = ComGet(td, "Settings");
                ComSet(settings, "Enabled", true);
                ComSet(settings, "DisallowStartIfOnBatteries", false);
                ComSet(settings, "StopIfGoingOnBatteries", false);
                ComSet(settings, "StartWhenAvailable", true);
                ComSet(settings, "ExecutionTimeLimit", "PT0S");
                ComSet(settings, "MultipleInstances", 2); // TASK_INSTANCES_IGNORE_NEW
                ComSet(settings, "Priority", 5); // Normal priority

                triggers = ComGet(td, "Triggers");
                trigger = ComInvoke(triggers, "Create", 9); // TASK_TRIGGER_LOGON
                ComSet(trigger, "UserId", userId);
                ComSet(trigger, "Enabled", true);

                actions = ComGet(td, "Actions");
                action = ComInvoke(actions, "Create", 0); // TASK_ACTION_EXEC
                ComSet(action, "Path", exePath);
                ComSet(action, "WorkingDirectory", workDir);

                regTask = ComInvoke(root, "RegisterTaskDefinition", AUTOSTART_TASK_NAME, td, 6, null, null, 3, null);
                return regTask != null;
            }
            catch { return false; }
            finally
            {
                ReleaseCom(regTask);
                ReleaseCom(action);
                ReleaseCom(actions);
                ReleaseCom(trigger);
                ReleaseCom(triggers);
                ReleaseCom(settings);
                ReleaseCom(principal);
                ReleaseCom(regInfo);
                ReleaseCom(td);
                ReleaseCom(root);
                ReleaseCom(svc);
            }
        }

        private static void DeleteScheduledAutostartTask()
        {
            object svc = null, root = null;
            try
            {
                Type t = Type.GetTypeFromProgID("Schedule.Service");
                if (t == null) return;
                svc = Activator.CreateInstance(t);
                ComInvoke(svc, "Connect");
                root = ComInvoke(svc, "GetFolder", "\\");
                ComInvoke(root, "DeleteTask", AUTOSTART_TASK_NAME, 0);
            }
            catch { }
            finally
            {
                ReleaseCom(root);
                ReleaseCom(svc);
            }
        }

        private static bool HasLegacyRegistryAutostart()
        {
            try
            {
                using (var rk = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", false))
                    return rk != null && rk.GetValue("DeskLite") != null;
            }
            catch { return false; }
        }

        private static void RemoveLegacyRegistryAutostart()
        {
            try
            {
                using (var rk = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true))
                    if (rk != null) rk.DeleteValue("DeskLite", false);
            }
            catch { }
            try
            {
                using (var rk = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run", true))
                    if (rk != null) rk.DeleteValue("DeskLite", false);
            }
            catch { }
        }

        private static bool IsAutostartEnabled()
        {
            return HasScheduledAutostartTask() || HasLegacyRegistryAutostart();
        }

        private void ToggleAutostart()
        {
            try
            {
                if (IsAutostartEnabled())
                {
                    DeleteScheduledAutostartTask();
                    RemoveLegacyRegistryAutostart();
                }
                else
                {
                    // Prefer instant logon Scheduled Task (zero HKCU\Run startup delay) and remove legacy registry duplicate
                    if (RegisterScheduledAutostartTask(Application.ExecutablePath))
                    {
                        RemoveLegacyRegistryAutostart();
                    }
                    else
                    {
                        using (var rk = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true))
                            if (rk != null) rk.SetValue("DeskLite", "\"" + Application.ExecutablePath + "\"");
                    }
                }
            }
            catch { }
            SyncSettingsUi();
        }

        private void RestartCleanly()
        {
            try
            {
                string exe = Application.ExecutablePath;
                int pid = Process.GetCurrentProcess().Id;
                Process.Start(new ProcessStartInfo
                {
                    FileName = exe,
                    Arguments = "--wait-pid=" + pid + " --settings --tab=modules",
                    WorkingDirectory = Path.GetDirectoryName(exe),
                    UseShellExecute = false
                });
            }
            catch { }
            ExitCleanly();
        }

        private void ExitCleanly()
        {
            if (Interlocked.Exchange(ref _exitStarted, 1) != 0) return;
            _exiting = true;

            // Hard exit watchdog: guarantee DeskLite NEVER lingers as a zombie holding the single-instance mutex
            var exitWatchdog = new Thread(() =>
            {
                Thread.Sleep(4500);
                try { Environment.Exit(0); } catch { }
                try { Process.GetCurrentProcess().Kill(); } catch { }
            }) { IsBackground = true, Name = "DeskLite-ExitWatchdog" };
            exitWatchdog.Start();

            try { if (_wakeEvent != null) { _wakeEvent.Set(); _wakeEvent.Dispose(); _wakeEvent = null; } } catch { }
            try { _tickTimer.Stop(); } catch { }
            try { _fastTimer.Stop(); } catch { }
            try { SystemEvents.DisplaySettingsChanged -= OnDisplayChanged; } catch { }
            try { SystemEvents.SessionEnding -= OnSessionEnding; } catch { }
            try { SystemEvents.PowerModeChanged -= OnPowerModeChanged; } catch { }
            try { SystemEvents.SessionSwitch -= OnSessionSwitch; } catch { }
            try { _tray.Visible = false; _tray.Dispose(); } catch { }
            if (_webSettingsForm != null) { try { _webSettingsForm.ForceCloseAndDispose(); } catch { } _webSettingsForm = null; }
            try { _modules.Dispose(); } catch { }
            try { _stats.Dispose(); } catch { }
            Application.Exit();
        }

        private void StartWakeListener()
        {
            try
            {
                _wakeEvent = Program.CreateWorldWakeEvent();
                if (_wakeEvent == null) return;
                var t = new Thread(() =>
                {
                    while (!_exiting)
                    {
                        try
                        {
                            if (_wakeEvent.WaitOne())
                            {
                                if (_exiting) break;
                                if (IsHandleCreated)
                                    BeginInvoke(new Action(ProcessIpcWakeCommand));
                                else
                                    _pendingWake = true;
                            }
                        }
                        catch { break; }
                    }
                }) { IsBackground = true, Name = "DeskLite-WakeListener" };
                t.Start();
            }
            catch { }
        }

        private void ProcessIpcWakeCommand()
        {
            string ipcPath = Path.Combine(AppSettings.DataDir, "ipc_cmd.txt");
            string raw = null;
            try
            {
                if (File.Exists(ipcPath))
                {
                    raw = File.ReadAllText(ipcPath, Encoding.UTF8).Trim();
                    File.Delete(ipcPath);
                }
            }
            catch { }

            if (!string.IsNullOrEmpty(raw))
            {
                if (raw.StartsWith("ARGS|", StringComparison.OrdinalIgnoreCase))
                {
                    var parts = raw.Substring(5).Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries);
                    if (_modules.DispatchCliArgs(parts)) return;
                }
                else if (raw.StartsWith("TAB|", StringComparison.OrdinalIgnoreCase))
                {
                    OpenSettings(raw.Substring(4).Trim());
                    return;
                }
            }
            OpenSettings();
        }

        private static void EnsureStartMenuShortcut()
        {
            try
            {
                string programsDir = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
                if (string.IsNullOrEmpty(programsDir)) return;
                string lnkPath = Path.Combine(programsDir, "DeskLite.lnk");
                string exePath = Application.ExecutablePath;
                string workDir = Path.GetDirectoryName(exePath);

                Type shellType = Type.GetTypeFromProgID("WScript.Shell");
                if (shellType == null) return;
                object shell = Activator.CreateInstance(shellType);
                try
                {
                    object sc = shellType.InvokeMember("CreateShortcut", System.Reflection.BindingFlags.InvokeMethod, null, shell, new object[] { lnkPath });
                    Type scType = sc.GetType();
                    scType.InvokeMember("TargetPath", System.Reflection.BindingFlags.SetProperty, null, sc, new object[] { exePath });
                    scType.InvokeMember("Arguments", System.Reflection.BindingFlags.SetProperty, null, sc, new object[] { "--settings" });
                    scType.InvokeMember("WorkingDirectory", System.Reflection.BindingFlags.SetProperty, null, sc, new object[] { workDir });
                    scType.InvokeMember("IconLocation", System.Reflection.BindingFlags.SetProperty, null, sc, new object[] { exePath + ",0" });
                    scType.InvokeMember("Description", System.Reflection.BindingFlags.SetProperty, null, sc, new object[] { "DeskLite — Модульный центр управления ПК" });
                    scType.InvokeMember("Save", System.Reflection.BindingFlags.InvokeMethod, null, sc, null);
                    System.Runtime.InteropServices.Marshal.FinalReleaseComObject(sc);
                }
                finally
                {
                    System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell);
                }
            }
            catch { }
        }

        private static Icon CreateTrayIcon(Color accent)
        {
            using (var bmp = new Bitmap(32, 32, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (var bg = new SolidBrush(Color.FromArgb(245, 16, 20, 30))) g.FillEllipse(bg, 2, 2, 28, 28);
                using (var pen = new Pen(accent, 3.0f)) g.DrawEllipse(pen, 4, 4, 24, 24);
                using (var b = new SolidBrush(Color.White)) g.FillEllipse(b, 12, 12, 8, 8);
                IntPtr hIcon = bmp.GetHicon();
                try
                {
                    using (var tmp = Icon.FromHandle(hIcon))
                        return (Icon)tmp.Clone();
                }
                finally { NativeMethods.DestroyIcon(hIcon); }
            }
        }
    }

    internal static class Program
    {
        private const string MUTEX_NAME = "Global\\StockyDeskLiteSingleInstance";
        private const string WAKE_EVENT_NAME = "Global\\StockyDeskLiteWake";

        internal static EventWaitHandle CreateWorldWakeEvent()
        {
            try
            {
                var sec = new EventWaitHandleSecurity();
                sec.AddAccessRule(new EventWaitHandleAccessRule(
                    new SecurityIdentifier(WellKnownSidType.WorldSid, null),
                    EventWaitHandleRights.FullControl,
                    AccessControlType.Allow));
                bool created;
                var ev = new EventWaitHandle(false, EventResetMode.AutoReset, WAKE_EVENT_NAME, out created, sec);
                if (!created) { try { ev.Reset(); } catch { } }
                return ev;
            }
            catch
            {
                try { return new EventWaitHandle(false, EventResetMode.AutoReset, WAKE_EVENT_NAME); }
                catch { return null; }
            }
        }

        private static Mutex TryAcquireSingleInstanceMutex(out bool createdNew, out bool accessDenied)
        {
            createdNew = false;
            accessDenied = false;
            try
            {
                var sec = new MutexSecurity();
                sec.AddAccessRule(new MutexAccessRule(
                    new SecurityIdentifier(WellKnownSidType.WorldSid, null),
                    MutexRights.FullControl,
                    AccessControlType.Allow));
                return new Mutex(true, MUTEX_NAME, out createdNew, sec);
            }
            catch (UnauthorizedAccessException)
            {
                accessDenied = true;
                return null;
            }
            catch
            {
                try { return new Mutex(true, MUTEX_NAME, out createdNew); }
                catch (UnauthorizedAccessException)
                {
                    accessDenied = true;
                    return null;
                }
                catch { return null; }
            }
        }

        private static bool TrySignalRunningInstance(string ipcPath, string payload, out bool wakeEventMissing)
        {
            wakeEventMissing = false;
            try
            {
                File.WriteAllText(ipcPath, payload, Encoding.UTF8);
            }
            catch { }

            for (int attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    using (var ev = EventWaitHandle.OpenExisting(WAKE_EVENT_NAME, EventWaitHandleRights.Modify | EventWaitHandleRights.Synchronize))
                    {
                        ev.Set();
                    }
                    // Wait up to 2.5s for the live UI thread to consume & delete ipc_cmd.txt
                    for (int i = 0; i < 25; i++)
                    {
                        Thread.Sleep(100);
                        if (!File.Exists(ipcPath)) return true;
                    }
                    return false;
                }
                catch (WaitHandleCannotBeOpenedException)
                {
                    wakeEventMissing = true;
                    if (attempt == 0) Thread.Sleep(1000);
                }
                catch (UnauthorizedAccessException)
                {
                    // Elevated old instance without WorldSid ACL; cannot signal or kill from non-admin
                    return true;
                }
                catch
                {
                    return false;
                }
            }
            return false;
        }

        private static bool KillHungDeskLiteInstances()
        {
            bool killedAny = false;
            int myPid = Process.GetCurrentProcess().Id;
            try
            {
                var procs = Process.GetProcessesByName("DeskLite");
                foreach (var p in procs)
                {
                    try
                    {
                        if (p.Id == myPid || p.HasExited) continue;
                        p.Kill();
                        try { p.WaitForExit(1500); } catch { }
                        killedAny = true;
                    }
                    catch { }
                    finally { try { p.Dispose(); } catch { } }
                }
            }
            catch { }
            return killedAny;
        }

        [STAThread]
        private static void Main(string[] args)
        {
            WebViewBootstrap.RegisterAssemblyResolver();
            bool openSettings = false;
            string initialTab = "overview";
            int waitPid = 0;
            if (args != null)
            {
                foreach (var a in args)
                {
                    if (string.Equals(a, "--settings", StringComparison.OrdinalIgnoreCase)) openSettings = true;
                    else if (a.StartsWith("--tab=", StringComparison.OrdinalIgnoreCase))
                    {
                        openSettings = true;
                        initialTab = a.Substring(6).Trim();
                    }
                    else if (a.StartsWith("--wait-pid=", StringComparison.OrdinalIgnoreCase))
                    {
                        int.TryParse(a.Substring(11).Trim(), out waitPid);
                    }
                }
            }

            if (waitPid > 0)
            {
                try
                {
                    using (var oldProc = Process.GetProcessById(waitPid))
                    {
                        if (!oldProc.HasExited)
                            oldProc.WaitForExit(8000);
                    }
                }
                catch { }
                Thread.Sleep(250);
            }

            bool createdNew = false;
            bool accessDenied = false;
            Mutex mutex = null;
            int maxTries = waitPid > 0 ? 25 : 1;
            for (int attempt = 0; attempt < maxTries; attempt++)
            {
                mutex = TryAcquireSingleInstanceMutex(out createdNew, out accessDenied);
                if (createdNew) break;
                if (mutex != null) { mutex.Dispose(); mutex = null; }
                if (accessDenied) break;
                if (attempt + 1 < maxTries) Thread.Sleep(200);
            }

            if (!createdNew)
            {
                string ipcPath = Path.Combine(AppSettings.DataDir, "ipc_cmd.txt");
                string payload = (args != null && args.Length > 0 && !openSettings)
                    ? ("ARGS|" + string.Join("\n", args))
                    : ("TAB|" + initialTab);

                bool wakeMissing;
                if (TrySignalRunningInstance(ipcPath, payload, out wakeMissing))
                    return;

                // Running instance is unresponsive or a zombie holding the mutex without a wake event: recover automatically
                if (KillHungDeskLiteInstances())
                {
                    try { if (File.Exists(ipcPath)) File.Delete(ipcPath); } catch { }
                    Thread.Sleep(300);
                    for (int attempt = 0; attempt < 10; attempt++)
                    {
                        mutex = TryAcquireSingleInstanceMutex(out createdNew, out accessDenied);
                        if (createdNew) break;
                        if (mutex != null) { mutex.Dispose(); mutex = null; }
                        Thread.Sleep(200);
                    }
                }

                if (!createdNew) return;
            }

            using (mutex)
            {
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new DeskLiteHost(openSettings, initialTab, args));
            }
        }
    }
}
