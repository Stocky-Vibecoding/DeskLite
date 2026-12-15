using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Windows.Forms;
using DeskLite;
using DeskLite.Contracts;

namespace DeskLite.Modules.Style
{
    internal class StyleHotkeyWindow : NativeWindow, IDisposable
    {
        public event Action<int> HotkeyPressed;
        public StyleHotkeyWindow()
        {
            CreateHandle(new CreateParams());
        }
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == NativeMethods.WM_HOTKEY)
            {
                var h = HotkeyPressed;
                if (h != null) h(m.WParam.ToInt32());
            }
            base.WndProc(ref m);
        }
        public void Dispose()
        {
            if (Handle != IntPtr.Zero) DestroyHandle();
        }
    }

    public class StyleModule : IDeskLiteModule
    {
        private const int HK_SWITCH_MON = 2001;
        private const int HK_MOVE_MON1 = 2002;
        private const int HK_MOVE_MON2 = 2003;
        private const int HK_TOGGLE_LOCK = 2004;
        private const int HK_MINIMIZE_WIN = 2005;

        public string Id { get { return "style"; } }
        public bool IsBusyPreventingClose { get { return false; } }

        private IModuleHost _host;
        private AppSettings _s;
        private StyleHotkeyWindow _hkWin;
        private MonitorSwitcher _switcher;
        private ClockWidget _clock;
        private BinWidget _bin;
        private PcMonitorWidget _monitorBar;
        private NetSpeedWidget _netWidget;
        private MediaWidget _mediaWidget;
        private NotesWidget _notesWidget;
        private bool _isFullscreenPaused;
        private int _barSlowCounter;
        private int _hookWatchdogSec;

        public void Initialize(IModuleHost host)
        {
            _host = host;
            _s = host.Settings;

            string assetsDir = Path.Combine(host.GetModuleDir(Id), "assets");
            AssetManager.RegisterAssetDir(assetsDir);

            _host.RunOnUiThread(() =>
            {
                _hkWin = new StyleHotkeyWindow();
                _hkWin.HotkeyPressed += OnHotkeyPressed;

                _switcher = new MonitorSwitcher(_s, _host.HostForm);
                _switcher.SetNativeLsfgUnscaler(() =>
                {
                    object r = _host.GetSharedData("lsfg.forceUnscale");
                    return r is bool && (bool)r;
                });

                _clock = new ClockWidget(_s);
                _bin = new BinWidget(_s);
                _monitorBar = new PcMonitorWidget(_s, _host.Stats, () => _switcher.ToggleCursorMonitor());
                _netWidget = new NetSpeedWidget(
                    _s,
                    () => { object v = _host.GetSharedData("vpn.connected"); return v is bool && (bool)v; },
                    () => { object v = _host.GetSharedData("vpn.tag"); return v as string ?? "VPN: —"; },
                    () => { object v = _host.GetSharedData("wifi.active"); return v is bool && (bool)v; });
                _mediaWidget = new MediaWidget(_s);
                _notesWidget = new NotesWidget(_s);

                ApplyWidgetVisibility();
                RegisterHotkeys();
                TaskbarManager.Apply(_s.TaskbarMode);
                TaskbarManager.TickExtendMaximizedWindows(_s.ExtendWindowsUnderTaskbar && _s.TaskbarMode != TaskbarMode.Off);
            });
        }

        private void OnHotkeyPressed(int id)
        {
            if (_switcher == null) return;
            if (id == HK_SWITCH_MON) _switcher.ToggleCursorMonitor();
            else if (id == HK_MOVE_MON1) _switcher.MoveActiveWindowToMonitor(true);
            else if (id == HK_MOVE_MON2) _switcher.MoveActiveWindowToMonitor(false);
            else if (id == HK_TOGGLE_LOCK) ToggleUnlock();
            else if (id == HK_MINIMIZE_WIN) _switcher.MinimizeActiveWindow();
        }

        private void RegisterHotkeys()
        {
            if (_hkWin == null || _hkWin.Handle == IntPtr.Zero) return;
            NativeMethods.UnregisterHotKey(_hkWin.Handle, HK_SWITCH_MON);
            NativeMethods.UnregisterHotKey(_hkWin.Handle, HK_MOVE_MON1);
            NativeMethods.UnregisterHotKey(_hkWin.Handle, HK_MOVE_MON2);
            NativeMethods.UnregisterHotKey(_hkWin.Handle, HK_TOGGLE_LOCK);
            NativeMethods.UnregisterHotKey(_hkWin.Handle, HK_MINIMIZE_WIN);

            uint vk; bool c, a, s; int mx;
            if (HotkeyUtil.TryParse(HotkeyUtil.ResolveSwitchHotkey(_s), out vk, out c, out a, out s, out mx) && mx == 0)
                NativeMethods.RegisterHotKey(_hkWin.Handle, HK_SWITCH_MON, HotkeyUtil.ToWin32Mods(c, a, s), vk);
            if (HotkeyUtil.TryParse(string.IsNullOrWhiteSpace(_s.MoveMon1Hotkey) ? "Alt+1" : _s.MoveMon1Hotkey, out vk, out c, out a, out s, out mx) && mx == 0)
                NativeMethods.RegisterHotKey(_hkWin.Handle, HK_MOVE_MON1, HotkeyUtil.ToWin32Mods(c, a, s), vk);
            if (HotkeyUtil.TryParse(string.IsNullOrWhiteSpace(_s.MoveMon2Hotkey) ? "Alt+2" : _s.MoveMon2Hotkey, out vk, out c, out a, out s, out mx) && mx == 0)
                NativeMethods.RegisterHotKey(_hkWin.Handle, HK_MOVE_MON2, HotkeyUtil.ToWin32Mods(c, a, s), vk);
            if (HotkeyUtil.TryParse(string.IsNullOrWhiteSpace(_s.UnlockCustomHotkey) ? "Ctrl+Alt+L" : _s.UnlockCustomHotkey, out vk, out c, out a, out s, out mx) && mx == 0)
                NativeMethods.RegisterHotKey(_hkWin.Handle, HK_TOGGLE_LOCK, HotkeyUtil.ToWin32Mods(c, a, s), vk);
            if (HotkeyUtil.TryParse(HotkeyUtil.ResolveMinimizeHotkey(_s), out vk, out c, out a, out s, out mx) && mx == 0)
            {
                bool isAltEsc = (vk == NativeMethods.VK_ESCAPE && a && !c && !s);
                if (!isAltEsc)
                    NativeMethods.RegisterHotKey(_hkWin.Handle, HK_MINIMIZE_WIN, HotkeyUtil.ToWin32Mods(c, a, s), vk);
            }
        }

        private void ApplyWidgetVisibility()
        {
            if (_clock == null) return;
            if (_s.ShowClock) { if (!_clock.Visible) _clock.Show(); _clock.SetUnlocked(_s.WidgetsUnlocked); _clock.RenderNow(); }
            else if (_clock.Visible) _clock.Hide();

            if (_s.ShowBin) { if (!_bin.Visible) _bin.Show(); _bin.SetUnlocked(_s.WidgetsUnlocked); _bin.RenderNow(); }
            else if (_bin.Visible) _bin.Hide();

            bool canShowBar = _s.ShowMonitorWidget && Screen.AllScreens.Length >= 2;
            if (canShowBar)
            {
                if (!_monitorBar.Visible) _monitorBar.Show();
                _monitorBar.SetUnlocked(_s.WidgetsUnlocked);
                _monitorBar.SetAlwaysOnTop(_s.BarAlwaysOnTop);
                _monitorBar.RenderNow();
            }
            else if (_monitorBar.Visible) _monitorBar.Hide();

            if (_s.ShowNetWidget) { if (!_netWidget.Visible) _netWidget.Show(); _netWidget.SetUnlocked(_s.WidgetsUnlocked); _netWidget.RenderNow(); }
            else if (_netWidget.Visible) _netWidget.Hide();

            if (_s.ShowMediaWidget) { if (!_mediaWidget.Visible) _mediaWidget.Show(); _mediaWidget.SetUnlocked(_s.WidgetsUnlocked); _mediaWidget.RenderNow(); _mediaWidget.PollMediaAsync(); }
            else if (_mediaWidget.Visible) _mediaWidget.Hide();

            if (_s.ShowNotesWidget) { if (!_notesWidget.Visible) _notesWidget.Show(); _notesWidget.SetUnlocked(_s.WidgetsUnlocked); _notesWidget.RenderNow(); }
            else if (_notesWidget.Visible) _notesWidget.Hide();
        }

        private void ToggleUnlock()
        {
            _s.WidgetsUnlocked = !_s.WidgetsUnlocked;
            _s.Save();
            _host.RunOnUiThread(() =>
            {
                if (_clock != null) _clock.SetUnlocked(_s.WidgetsUnlocked);
                if (_bin != null) _bin.SetUnlocked(_s.WidgetsUnlocked);
                if (_monitorBar != null) _monitorBar.SetUnlocked(_s.WidgetsUnlocked);
                if (_netWidget != null) _netWidget.SetUnlocked(_s.WidgetsUnlocked);
                if (_mediaWidget != null) _mediaWidget.SetUnlocked(_s.WidgetsUnlocked);
                if (_notesWidget != null) _notesWidget.SetUnlocked(_s.WidgetsUnlocked);
            });
            _host.PushModuleState(Id, GetState());
            _host.RequestTrayRefresh();
        }

        private void ResetPositions()
        {
            _host.RunOnUiThread(() =>
            {
                Screen p = Screen.PrimaryScreen;
                _s.ClockX = p.Bounds.X + (p.Bounds.Width - 380) / 2; _s.ClockY = p.Bounds.Y + 72; _s.ClockScale = 1.0f;
                _s.BinX = p.Bounds.Right - 246; _s.BinY = p.Bounds.Bottom - 130; _s.BinScale = 1.0f;
                if (Screen.AllScreens.Length >= 2)
                {
                    Screen s2 = Screen.AllScreens[0].Primary ? Screen.AllScreens[1] : Screen.AllScreens[0];
                    _s.BarX = s2.Bounds.X + (s2.Bounds.Width - 640) / 2; _s.BarY = s2.Bounds.Y + 10; _s.BarScale = 1.0f;
                }
                _s.NetX = p.Bounds.X + 48; _s.NetY = p.Bounds.Y + 72; _s.NetScale = 1.0f;
                _s.MediaX = p.Bounds.X + 48; _s.MediaY = p.Bounds.Y + 176; _s.MediaScale = 1.0f;
                _s.NotesX = p.Bounds.X + 48; _s.NotesY = p.Bounds.Y + 270; _s.NotesScale = 1.0f;
                _s.Save();

                if (_clock != null) _clock.Location = new Point(_s.ClockX, _s.ClockY);
                if (_bin != null) _bin.Location = new Point(_s.BinX, _s.BinY);
                if (_monitorBar != null) _monitorBar.Location = new Point(_s.BarX, _s.BarY);
                if (_netWidget != null) _netWidget.Location = new Point(_s.NetX, _s.NetY);
                if (_mediaWidget != null) _mediaWidget.Location = new Point(_s.MediaX, _s.MediaY);
                if (_notesWidget != null) _notesWidget.Location = new Point(_s.NotesX, _s.NotesY);
                ApplyWidgetVisibility();
            });
            _host.PushModuleState(Id, GetState());
            _host.PushToast("Позиции виджетов сброшены");
        }

        public object GetState()
        {
            return new Dictionary<string, object>
            {
                { "ClockTheme", (int)_s.ClockTheme },
                { "BinTheme", (int)_s.BinTheme },
                { "ClockFont", (int)_s.ClockFont },
                { "BoldDigits", _s.BoldDigits },
                { "ClockRussian", _s.ClockRussian },
                { "BinRussian", _s.BinRussian },
                { "ShowSeconds", _s.ShowSeconds },
                { "AccentHex", _s.AccentHex ?? "#38BDF8" },
                { "ShowClock", _s.ShowClock },
                { "ShowBin", _s.ShowBin },
                { "ShowMonitorWidget", _s.ShowMonitorWidget },
                { "BarAlwaysOnTop", _s.BarAlwaysOnTop },
                { "WidgetsUnlocked", _s.WidgetsUnlocked },
                { "PauseOnFullscreen", _s.PauseOnFullscreen },
                { "TaskbarMode", (int)_s.TaskbarMode },
                { "ExtendWindowsUnderTaskbar", _s.ExtendWindowsUnderTaskbar },
                { "FocusSecondMonitorWindow", _s.FocusSecondMonitorWindow },
                { "ShowNetWidget", _s.ShowNetWidget },
                { "ShowMediaWidget", _s.ShowMediaWidget },
                { "ShowNotesWidget", _s.ShowNotesWidget },
                { "NotesTitle", _s.NotesTitle ?? "ЗАМЕТКИ" },
                { "NotesText", _s.NotesText ?? "" },
                { "blurActive", !string.IsNullOrEmpty(ExplorerBlurManager.GetRegisteredDllPath()) },
                { "switchHk", HotkeyUtil.FormatDisplay(HotkeyUtil.ResolveSwitchHotkey(_s)) },
                { "minHk", HotkeyUtil.FormatDisplay(HotkeyUtil.ResolveMinimizeHotkey(_s)) },
                { "mon1Hk", HotkeyUtil.FormatDisplay(string.IsNullOrWhiteSpace(_s.MoveMon1Hotkey) ? "Alt+1" : _s.MoveMon1Hotkey) },
                { "mon2Hk", HotkeyUtil.FormatDisplay(string.IsNullOrWhiteSpace(_s.MoveMon2Hotkey) ? "Alt+2" : _s.MoveMon2Hotkey) },
                { "unlockHk", HotkeyUtil.FormatDisplay(string.IsNullOrWhiteSpace(_s.UnlockCustomHotkey) ? "Ctrl+Alt+L" : _s.UnlockCustomHotkey) }
            };
        }

        public List<QuickTileInfo> GetQuickTiles()
        {
            return new List<QuickTileInfo>
            {
                new QuickTileInfo
                {
                    Id = "style_unlock",
                    ModuleId = Id,
                    Title = "Виджеты стола",
                    StateText = _s.WidgetsUnlocked ? "ПРАВКА" : "ЗАКРЕПЛЕНЫ",
                    MetaText = "Режим перемещения",
                    StyleClass = _s.WidgetsUnlocked ? "active" : "",
                    IconSvg = "<rect x=\"3\" y=\"11\" width=\"18\" height=\"11\" rx=\"2\"/><path d=\"M7 11V7a5 5 0 0 1 10 0v4\"/>",
                    ActionCmd = "toggleUnlock"
                }
            };
        }

        public string GetSidebarDotClass()
        {
            return (_s.ShowClock || _s.ShowBin || _s.ShowMonitorWidget || _s.TaskbarMode != TaskbarMode.Off) ? "on" : "off";
        }

        public List<HotkeyDisplayInfo> GetHotkeysSummary()
        {
            return new List<HotkeyDisplayInfo>
            {
                new HotkeyDisplayInfo { Label = "Курсор 1↔2 / свернуть активное окно", HotkeyText = HotkeyUtil.FormatDisplay(HotkeyUtil.ResolveSwitchHotkey(_s)) + "  /  " + HotkeyUtil.FormatDisplay(HotkeyUtil.ResolveMinimizeHotkey(_s)) },
                new HotkeyDisplayInfo { Label = "Окно на 1-й / 2-й монитор", HotkeyText = HotkeyUtil.FormatDisplay(string.IsNullOrWhiteSpace(_s.MoveMon1Hotkey) ? "Alt+1" : _s.MoveMon1Hotkey) + "  /  " + HotkeyUtil.FormatDisplay(string.IsNullOrWhiteSpace(_s.MoveMon2Hotkey) ? "Alt+2" : _s.MoveMon2Hotkey) },
                new HotkeyDisplayInfo { Label = "Режим перемещения виджетов", HotkeyText = HotkeyUtil.FormatDisplay(string.IsNullOrWhiteSpace(_s.UnlockCustomHotkey) ? "Ctrl+Alt+L" : _s.UnlockCustomHotkey) }
            };
        }

        public void OnCommand(string cmd, Dictionary<string, object> data)
        {
            switch (cmd)
            {
                case "toggleUnlock":
                case "quickToggle":
                    ToggleUnlock();
                    break;
                case "resetPositions":
                    ResetPositions();
                    break;
                case "pickAccentColor":
                    _host.RunOnUiThread(() =>
                    {
                        using (var dlg = new ColorDialog { Color = _s.GetAccentColor(), FullOpen = true })
                        {
                            if (dlg.ShowDialog() == DialogResult.OK)
                            {
                                _s.AccentHex = ColorTranslator.ToHtml(dlg.Color);
                                _s.Save();
                                ApplyWidgetVisibility();
                                _host.PushModuleState(Id, GetState());
                            }
                        }
                    });
                    break;
                case "blurOn":
                    ExplorerBlurManager.InstallAndRestartExplorer();
                    _host.PushModuleState(Id, GetState());
                    _host.PushToast("Размытие Проводника включено");
                    break;
                case "blurOff":
                    ExplorerBlurManager.UninstallAndRestartExplorer();
                    _host.PushModuleState(Id, GetState());
                    _host.PushToast("Размытие Проводника отключено");
                    break;
                case "blurEffect":
                    if (data != null && data.ContainsKey("value"))
                    {
                        ExplorerBlurManager.SetEffect(Convert.ToInt32(data["value"]));
                        _host.PushToast("Эффект ExplorerBlurMica обновлён");
                    }
                    break;
                case "setBatch":
                    if (data != null)
                    {
                        foreach (var kv in data) ApplySetting(kv.Key, kv.Value);
                        _s.Save();
                        ApplyAll();
                        _host.PushModuleState(Id, GetState());
                    }
                    break;
                case "set":
                    if (data != null && data.ContainsKey("key") && data.ContainsKey("value"))
                    {
                        ApplySetting(Convert.ToString(data["key"]), data["value"]);
                        _s.Save();
                        ApplyAll();
                        _host.PushModuleState(Id, GetState());
                        _host.RequestTrayRefresh();
                    }
                    break;
            }
        }

        private void ApplySetting(string key, object val)
        {
            switch (key)
            {
                case "ClockTheme": _s.ClockTheme = (ClockTheme)Convert.ToInt32(val); break;
                case "BinTheme": _s.BinTheme = (BinTheme)Convert.ToInt32(val); break;
                case "ClockFont": _s.ClockFont = (FontPreset)Convert.ToInt32(val); break;
                case "BoldDigits": _s.BoldDigits = Convert.ToBoolean(val); break;
                case "ClockRussian": _s.ClockRussian = Convert.ToBoolean(val); break;
                case "BinRussian": _s.BinRussian = Convert.ToBoolean(val); break;
                case "ShowSeconds": _s.ShowSeconds = Convert.ToBoolean(val); break;
                case "AccentHex": _s.AccentHex = Convert.ToString(val); break;
                case "ShowClock": _s.ShowClock = Convert.ToBoolean(val); break;
                case "ShowBin": _s.ShowBin = Convert.ToBoolean(val); break;
                case "ShowMonitorWidget": _s.ShowMonitorWidget = Convert.ToBoolean(val); break;
                case "BarAlwaysOnTop": _s.BarAlwaysOnTop = Convert.ToBoolean(val); break;
                case "PauseOnFullscreen": _s.PauseOnFullscreen = Convert.ToBoolean(val); break;
                case "TaskbarMode": _s.TaskbarMode = (TaskbarMode)Convert.ToInt32(val); break;
                case "ExtendWindowsUnderTaskbar": _s.ExtendWindowsUnderTaskbar = Convert.ToBoolean(val); break;
                case "FocusSecondMonitorWindow": _s.FocusSecondMonitorWindow = Convert.ToBoolean(val); break;
                case "ShowNetWidget": _s.ShowNetWidget = Convert.ToBoolean(val); break;
                case "ShowMediaWidget": _s.ShowMediaWidget = Convert.ToBoolean(val); break;
                case "ShowNotesWidget": _s.ShowNotesWidget = Convert.ToBoolean(val); break;
                case "NotesTitle": _s.NotesTitle = Convert.ToString(val); break;
                case "NotesText": _s.NotesText = Convert.ToString(val); break;
                case "SwitchCustomHotkey": _s.SwitchCustomHotkey = Convert.ToString(val); break;
                case "MinimizeCustomHotkey": _s.MinimizeCustomHotkey = Convert.ToString(val); break;
                case "MoveMon1Hotkey": _s.MoveMon1Hotkey = Convert.ToString(val); break;
                case "MoveMon2Hotkey": _s.MoveMon2Hotkey = Convert.ToString(val); break;
                case "UnlockCustomHotkey": _s.UnlockCustomHotkey = Convert.ToString(val); break;
            }
        }

        private void ApplyAll()
        {
            _host.RunOnUiThread(() =>
            {
                ApplyWidgetVisibility();
                RegisterHotkeys();
                if (_switcher != null) _switcher.UpdateLowLevelHook();
                TaskbarManager.Apply(_s.TaskbarMode);
                TaskbarManager.TickExtendMaximizedWindows(_s.ExtendWindowsUnderTaskbar && _s.TaskbarMode != TaskbarMode.Off);
            });
        }

        public IEnumerable<ToolStripItem> BuildTrayItems()
        {
            var items = new List<ToolStripItem>();
            var ul = new ToolStripMenuItem("Перемещать виджеты (" + HotkeyUtil.FormatDisplay(string.IsNullOrWhiteSpace(_s.UnlockCustomHotkey) ? "Ctrl+Alt+L" : _s.UnlockCustomHotkey) + ")")
            {
                Checked = _s.WidgetsUnlocked
            };
            ul.Click += (s, e) => ToggleUnlock();
            items.Add(ul);
            items.Add(new ToolStripMenuItem("Курсор 1↔2 (" + HotkeyUtil.FormatDisplay(HotkeyUtil.ResolveSwitchHotkey(_s)) + ")", null, (s, e) => { if (_switcher != null) _switcher.ToggleCursorMonitor(); }));
            items.Add(new ToolStripMenuItem("Свернуть окно (" + HotkeyUtil.FormatDisplay(HotkeyUtil.ResolveMinimizeHotkey(_s)) + ")", null, (s, e) => { if (_switcher != null) _switcher.MinimizeActiveWindow(); }));
            return items;
        }

        private bool DetectPrimaryFullscreenApp()
        {
            IntPtr fg = NativeMethods.GetForegroundWindow();
            if (fg == IntPtr.Zero) return false;
            string cls = NativeMethods.GetClassNameStr(fg);
            if (cls == "Progman" || cls == "WorkerW" || cls == "Shell_TrayWnd" || cls == "Shell_SecondaryTrayWnd") return false;
            NativeMethods.RECT r;
            if (!NativeMethods.GetWindowRect(fg, out r)) return false;
            Rectangle pb = Screen.PrimaryScreen.Bounds;
            if (NativeMethods.IsZoomed(fg)) return false;
            return r.Left <= pb.Left + 2 && r.Top <= pb.Top + 2 && r.Right >= pb.Right - 2 && r.Bottom >= pb.Bottom - 2;
        }

        private bool AnyWidgetVisible()
        {
            return (_clock != null && _clock.Visible) ||
                   (_bin != null && _bin.Visible) ||
                   (_monitorBar != null && _monitorBar.Visible) ||
                   (_netWidget != null && _netWidget.Visible) ||
                   (_mediaWidget != null && _mediaWidget.Visible) ||
                   (_notesWidget != null && _notesWidget.Visible);
        }

        public void OnTelemetryTick(TelemetrySnapshot stats)
        {
            if (_switcher != null && ++_hookWatchdogSec >= 15)
            {
                _hookWatchdogSec = 0;
                _host.RunOnUiThread(() => { try { if (_switcher != null) _switcher.ReinstallLowLevelHook(); } catch { } });
            }
            if (_clock == null || !AnyWidgetVisible()) return;
            bool shouldPause = _s.PauseOnFullscreen && !_s.WidgetsUnlocked && DetectPrimaryFullscreenApp();
            if (shouldPause != _isFullscreenPaused)
            {
                _isFullscreenPaused = shouldPause;
                if (!_isFullscreenPaused)
                {
                    if (_clock.Visible) _clock.RenderNow();
                    if (_bin.Visible) _bin.RefreshData(true);
                    if (_monitorBar.Visible) _monitorBar.RenderNow();
                    if (_netWidget.Visible) _netWidget.SampleAndRender();
                    if (_mediaWidget.Visible) _mediaWidget.PollMediaAsync();
                    if (_notesWidget.Visible) _notesWidget.RenderNow();
                }
            }
            if (_isFullscreenPaused)
            {
                if (_monitorBar.Visible && ++_barSlowCounter >= 2) { _barSlowCounter = 0; _monitorBar.RenderNow(); }
                return;
            }
            if (_monitorBar.Visible) _monitorBar.RenderNow();
            if (_clock.Visible) _clock.RenderTick();
            if (_bin.Visible) _bin.RefreshData(true);
            if (_netWidget.Visible) _netWidget.SampleAndRender();
            if (_mediaWidget.Visible) _mediaWidget.PollMediaAsync();
        }

        private static bool IsAltTabOrShellOverlay(string cls)
        {
            return cls == "XamlExplorerHostIslandWindow" || cls == "MultitaskingViewFrame" || cls == "TaskSwitcherWnd" || cls == "TaskListThumbnailWnd";
        }

        public void OnFastTick()
        {
            if (_clock == null) return;
            bool anyWidget = AnyWidgetVisible();
            bool needTaskbar = (_s.TaskbarMode != TaskbarMode.Off);
            if (!anyWidget && !needTaskbar) return;

            IntPtr fg = NativeMethods.GetForegroundWindow();
            string cls = fg != IntPtr.Zero ? NativeMethods.GetClassNameStr(fg) : "";
            if (IsAltTabOrShellOverlay(cls)) return;
            if (needTaskbar)
            {
                TaskbarManager.Apply(_s.TaskbarMode);
                TaskbarManager.TickExtendMaximizedWindows(_s.ExtendWindowsUnderTaskbar);
            }
            if (_isFullscreenPaused || !anyWidget) return;
            bool desktopFg = (cls == "Progman" || cls == "WorkerW");
            if (_clock.Visible) _clock.EnsureDesktopLayer(desktopFg);
            if (_bin.Visible) _bin.EnsureDesktopLayer(desktopFg);
            if (_monitorBar.Visible) _monitorBar.EnsureDesktopLayer(desktopFg);
            if (_netWidget.Visible) _netWidget.EnsureDesktopLayer(desktopFg);
            if (_mediaWidget.Visible) _mediaWidget.EnsureDesktopLayer(desktopFg);
            if (_notesWidget.Visible) _notesWidget.EnsureDesktopLayer(desktopFg);
        }

        public void OnSystemEvent(string ev)
        {
            if (ev == "displayChanged" || ev == "settingsChanged")
            {
                ApplyAll();
            }
            else if (ev == "resume" || ev == "unlock")
            {
                _host.RunOnUiThread(() =>
                {
                    try { RegisterHotkeys(); } catch { }
                    try { if (_switcher != null) _switcher.ReinstallLowLevelHook(); } catch { }
                });
            }
        }

        public bool HandleCliArgs(string[] args) { return false; }

        public void Dispose()
        {
            _host.RunOnUiThread(() =>
            {
                try { TaskbarManager.RestoreOnExit(); } catch { }
                try { if (_hkWin != null) { _hkWin.Dispose(); _hkWin = null; } } catch { }
                try { if (_switcher != null) { _switcher.Dispose(); _switcher = null; } } catch { }
                try { if (_clock != null) _clock.Dispose(); } catch { }
                try { if (_bin != null) _bin.Dispose(); } catch { }
                try { if (_monitorBar != null) _monitorBar.Dispose(); } catch { }
                try { if (_netWidget != null) _netWidget.Dispose(); } catch { }
                try { if (_mediaWidget != null) _mediaWidget.Dispose(); } catch { }
                try { if (_notesWidget != null) _notesWidget.Dispose(); } catch { }
            });
        }
    }
}
