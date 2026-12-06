using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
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

            StartWakeListener();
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
                if (!handled && _openSettingsOnStart)
                    OpenSettings(_initialTab);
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

        private void OnSessionEnding(object sender, SessionEndingEventArgs e)
        {
            _modules.DispatchSystemEvent("shutdown");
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
                _modules.DispatchSystemEvent("shutdown");
                m.Result = new IntPtr(1);
                return;
            }
            if (m.Msg == NativeMethods.WM_ENDSESSION)
            {
                if (m.WParam == IntPtr.Zero) _modules.DispatchSystemEvent("resume");
                else _modules.DispatchSystemEvent("shutdown");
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
                _tray.ContextMenuStrip = BuildTrayMenu();
                if (old != null) old.Dispose();
            }
            catch { }
        }

        private ContextMenuStrip BuildTrayMenu()
        {
            var menu = new ContextMenuStrip
            {
                Renderer = new M3MenuRenderer(),
                BackColor = M3.CardElevated,
                ForeColor = M3.TextPrimary,
                Font = M3.FontBody,
                ShowImageMargin = true
            };
            menu.HandleCreated += (s, e) => NativeMethods.ApplyDarkTitleBar(((Control)s).Handle);
            menu.Items.Add("Открыть DeskLite", null, (s, e) => OpenSettings("overview"));
            menu.Items.Add("Модули...", null, (s, e) => OpenSettings("modules"));

            var modItems = _modules.CollectTrayItems();
            if (modItems.Count > 0)
            {
                menu.Items.Add(new ToolStripSeparator());
                foreach (var it in modItems) menu.Items.Add(it);
            }

            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Перезапустить DeskLite", null, (s, e) => RestartCleanly());
            menu.Items.Add("Закрыть DeskLite", null, (s, e) => ExitCleanly());
            return menu;
        }

        private static bool IsAutostartEnabled()
        {
            try
            {
                using (var rk = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", false))
                    return rk != null && rk.GetValue("DeskLite") != null;
            }
            catch { return false; }
        }

        private void ToggleAutostart()
        {
            try
            {
                using (var rk = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true))
                {
                    if (rk == null) return;
                    if (IsAutostartEnabled()) rk.DeleteValue("DeskLite", false);
                    else rk.SetValue("DeskLite", "\"" + Application.ExecutablePath + "\"");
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
                Process.Start(new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = "/c timeout /t 1 /nobreak >nul & start \"\" \"" + exe + "\" --settings --tab=modules",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                });
            }
            catch { }
            ExitCleanly();
        }

        private void ExitCleanly()
        {
            _exiting = true;
            try { if (_wakeEvent != null) { _wakeEvent.Set(); _wakeEvent.Dispose(); } } catch { }
            _tickTimer.Stop();
            _fastTimer.Stop();
            SystemEvents.DisplaySettingsChanged -= OnDisplayChanged;
            SystemEvents.SessionEnding -= OnSessionEnding;
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            SystemEvents.SessionSwitch -= OnSessionSwitch;
            _tray.Visible = false;
            _tray.Dispose();
            if (_webSettingsForm != null) { try { _webSettingsForm.ForceCloseAndDispose(); } catch { } _webSettingsForm = null; }
            _modules.Dispose();
            _stats.Dispose();
            Application.Exit();
        }

        private void StartWakeListener()
        {
            try
            {
                _wakeEvent = new EventWaitHandle(false, EventResetMode.AutoReset, "Global\\StockyDeskLiteWake");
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
        [STAThread]
        private static void Main(string[] args)
        {
            WebViewBootstrap.RegisterAssemblyResolver();
            bool openSettings = false;
            string initialTab = "overview";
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
                }
            }

            bool createdNew;
            using (var mutex = new Mutex(true, "Global\\StockyDeskLiteSingleInstance", out createdNew))
            {
                if (!createdNew)
                {
                    try
                    {
                        string ipcPath = Path.Combine(AppSettings.DataDir, "ipc_cmd.txt");
                        if (args != null && args.Length > 0 && !openSettings)
                            File.WriteAllText(ipcPath, "ARGS|" + string.Join("\n", args), Encoding.UTF8);
                        else
                            File.WriteAllText(ipcPath, "TAB|" + initialTab, Encoding.UTF8);

                        using (var ev = EventWaitHandle.OpenExisting("Global\\StockyDeskLiteWake"))
                            ev.Set();
                    }
                    catch { }
                    return;
                }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new DeskLiteHost(openSettings, initialTab, args));
            }
        }
    }
}
