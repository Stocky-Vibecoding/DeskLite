using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace DeskLite
{
    public class MonitorSwitcher : IDisposable
    {
        private readonly AppSettings _settings;
        private readonly Control _invokeHost;
        private Func<bool> _nativeLsfgUnscale;
        private readonly Timer _clipGuardTimer;
        private readonly NativeMethods.LowLevelKeyboardProc _llHookProc;
        private IntPtr _llHookHandle = IntPtr.Zero;

        private IntPtr _savedPrimaryHwnd = IntPtr.Zero;
        private Point _savedPrimaryPos;
        private Point _savedSecondaryPos;
        private bool _hasSavedSecondary;
        private bool _onSecondaryMode;
        private int _pulseTicksLeft;
        private Point _pulseTarget;

        public MonitorSwitcher(AppSettings settings, Control invokeHost = null)
        {
            _settings = settings;
            _invokeHost = invokeHost;
            _clipGuardTimer = new Timer { Interval = 15 };
            _clipGuardTimer.Tick += OnClipGuardTick;
            _llHookProc = LowLevelKeyboardCallback;
            UpdateLowLevelHook();
        }

        public void SetNativeLsfgUnscaler(Func<bool> fn)
        {
            _nativeLsfgUnscale = fn;
        }

        public void UpdateLowLevelHook()
        {
            uint vk; bool c, a, s; int mx;
            bool isAltEsc = HotkeyUtil.TryParse(HotkeyUtil.ResolveMinimizeHotkey(_settings), out vk, out c, out a, out s, out mx)
                            && mx == 0 && vk == NativeMethods.VK_ESCAPE && a && !c && !s;
            bool needHook = isAltEsc;
            if (needHook && _llHookHandle == IntPtr.Zero)
            {
                using (var curProc = System.Diagnostics.Process.GetCurrentProcess())
                using (var curMod = curProc.MainModule)
                {
                    IntPtr hMod = NativeMethods.GetModuleHandle(curMod != null ? curMod.ModuleName : null);
                    _llHookHandle = NativeMethods.SetWindowsHookEx(NativeMethods.WH_KEYBOARD_LL, _llHookProc, hMod, 0);
                }
            }
            else if (!needHook && _llHookHandle != IntPtr.Zero)
            {
                NativeMethods.UnhookWindowsHookEx(_llHookHandle);
                _llHookHandle = IntPtr.Zero;
            }
        }

        public void ReinstallLowLevelHook()
        {
            if (_llHookHandle != IntPtr.Zero)
            {
                NativeMethods.UnhookWindowsHookEx(_llHookHandle);
                _llHookHandle = IntPtr.Zero;
            }
            UpdateLowLevelHook();
        }

        private IntPtr LowLevelKeyboardCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0)
            {
                int msg = wParam.ToInt32();
                if (msg == NativeMethods.WM_KEYDOWN || msg == NativeMethods.WM_SYSKEYDOWN)
                {
                    var info = (NativeMethods.KBDLLHOOKSTRUCT)System.Runtime.InteropServices.Marshal.PtrToStructure(
                        lParam, typeof(NativeMethods.KBDLLHOOKSTRUCT));

                    bool altDown = (info.flags & NativeMethods.LLKHF_ALTDOWN) != 0;
                    if (info.vkCode == NativeMethods.VK_ESCAPE && altDown)
                    {
                        bool ctrlDown = (NativeMethods.GetAsyncKeyState(NativeMethods.VK_CONTROL) & 0x8000) != 0;
                        bool shiftDown = (NativeMethods.GetAsyncKeyState(NativeMethods.VK_SHIFT) & 0x8000) != 0;
                        bool tabDown = (NativeMethods.GetAsyncKeyState(0x09 /* VK_TAB */) & 0x8000) != 0;
                        if (!ctrlDown && !shiftDown && !tabDown)
                        {
                            // Always dispatch asynchronously so the LL hook returns immediately without blocking Alt+Tab/input
                            if (_invokeHost != null && _invokeHost.IsHandleCreated)
                            {
                                _invokeHost.BeginInvoke(new Action(MinimizeActiveWindow));
                            }
                            else
                            {
                                System.Threading.SynchronizationContext ctx = System.Threading.SynchronizationContext.Current;
                                if (ctx != null) ctx.Post(_ => MinimizeActiveWindow(), null);
                                else System.Threading.ThreadPool.QueueUserWorkItem(_ => MinimizeActiveWindow());
                            }
                            return new IntPtr(1);
                        }
                    }
                }
            }
            return NativeMethods.CallNextHookEx(_llHookHandle, nCode, wParam, lParam);
        }

        public static string GetMinimizePresetShortName(MinimizeHotkeyPreset preset)
        {
            switch (preset)
            {
                case MinimizeHotkeyPreset.AltEsc: return "Alt+Esc";
                case MinimizeHotkeyPreset.AltM: return "Alt+M";
                case MinimizeHotkeyPreset.CtrlAltDown: return "Ctrl+Alt+↓";
                case MinimizeHotkeyPreset.Off:
                default: return "Выкл";
            }
        }

        public static bool GetMinimizeHotkeyParams(MinimizeHotkeyPreset preset, out uint mods, out uint vk)
        {
            switch (preset)
            {
                case MinimizeHotkeyPreset.AltM:
                    mods = NativeMethods.MOD_ALT | NativeMethods.MOD_NOREPEAT;
                    vk = (uint)Keys.M;
                    return true;
                case MinimizeHotkeyPreset.CtrlAltDown:
                    mods = NativeMethods.MOD_CONTROL | NativeMethods.MOD_ALT | NativeMethods.MOD_NOREPEAT;
                    vk = (uint)Keys.Down;
                    return true;
                default:
                    mods = 0;
                    vk = 0;
                    return false;
            }
        }

        // Force-minimize foreground window (including borderless games like GTA V / Majestic + Lossless Scaling) to taskbar
        public void MinimizeActiveWindow()
        {
            IntPtr fg = NativeMethods.GetForegroundWindow();
            IntPtr lsOverlay = NativeMethods.FindWindow("LosslessScaling", null);
            bool lsActive = (lsOverlay != IntPtr.Zero && NativeMethods.IsWindowVisible(lsOverlay));

            // If foreground is the taskbar/desktop while LosslessScaling overlay is covering primary monitor, target the game window behind it
            if (fg == IntPtr.Zero || IsShellOrSelf(fg))
            {
                if (lsActive)
                {
                    IntPtr game = FindFullscreenPrimaryWindow();
                    if (game != IntPtr.Zero) fg = game;
                }
            }
            if (fg == IntPtr.Zero || IsShellOrSelf(fg)) return;

            _onSecondaryMode = false;
            _pulseTicksLeft = 0;
            _clipGuardTimer.Stop();
            NativeMethods.ClipCursor(IntPtr.Zero);

            // If Lossless Scaling is actively drawing its fullscreen topmost overlay, unscale first so the frozen frame disappears
            if (lsActive)
            {
                bool handledNative = false;
                try { if (_nativeLsfgUnscale != null) handledNative = _nativeLsfgUnscale(); } catch { }
                if (!handledNative)
                    SendLosslessUnscaleHotkey();
                System.Threading.Thread.Sleep(90);
            }

            // Borderless WS_POPUP games (like GTA V grcWindow, style 0x94000000) lack WS_MINIMIZEBOX and often ignore SW_MINIMIZE.
            int style = NativeMethods.GetWindowLong(fg, NativeMethods.GWL_STYLE);
            bool addedMinBox = false;
            if ((style & NativeMethods.WS_MINIMIZEBOX) == 0)
            {
                NativeMethods.SetWindowLong(fg, NativeMethods.GWL_STYLE, style | NativeMethods.WS_MINIMIZEBOX);
                addedMinBox = true;
            }

            NativeMethods.ShowWindowAsync(fg, NativeMethods.SW_MINIMIZE);
            NativeMethods.PostMessage(fg, NativeMethods.WM_SYSCOMMAND, new IntPtr(NativeMethods.SC_MINIMIZE), IntPtr.Zero);
            System.Threading.Thread.Sleep(35);

            if (!NativeMethods.IsIconic(fg))
            {
                NativeMethods.ShowWindow(fg, NativeMethods.SW_FORCEMINIMIZE);
                NativeMethods.ShowWindowAsync(fg, NativeMethods.SW_SHOWMINNOACTIVE);
            }

            // Restore original style if we temporarily added WS_MINIMIZEBOX, and move focus to desktop/taskbar
            if (addedMinBox && NativeMethods.IsWindow(fg))
            {
                NativeMethods.SetWindowLong(fg, NativeMethods.GWL_STYLE, style);
            }

            IntPtr shell = NativeMethods.FindWindow("Shell_TrayWnd", null);
            if (shell != IntPtr.Zero) NativeMethods.SetForegroundWindow(shell);
        }

        private static bool IsShellOrSelf(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return true;
            uint pid;
            NativeMethods.GetWindowThreadProcessId(hwnd, out pid);
            if (pid == (uint)System.Diagnostics.Process.GetCurrentProcess().Id) return true;
            string cls = NativeMethods.GetClassNameStr(hwnd);
            return cls == "Progman" || cls == "WorkerW" || cls == "Shell_TrayWnd" || cls == "Shell_SecondaryTrayWnd" || cls == "LosslessScaling";
        }

        private static IntPtr FindFullscreenPrimaryWindow()
        {
            Rectangle pb = Screen.PrimaryScreen.Bounds;
            IntPtr found = IntPtr.Zero;
            NativeMethods.EnumWindows((h, l) =>
            {
                if (!NativeMethods.IsWindowVisible(h) || NativeMethods.IsIconic(h) || IsShellOrSelf(h)) return true;
                string cls = NativeMethods.GetClassNameStr(h);
                if (cls == "LosslessScaling" || cls == "LosslessScalingBlk") return true;
                NativeMethods.RECT r;
                if (NativeMethods.GetWindowRect(h, out r))
                {
                    if (r.Left <= pb.Left + 4 && r.Top <= pb.Top + 4 &&
                        r.Right >= pb.Right - 4 && r.Bottom >= pb.Bottom - 4)
                    {
                        found = h;
                        return false;
                    }
                }
                return true;
            }, IntPtr.Zero);
            return found;
        }

        private static void SendLosslessUnscaleHotkey()
        {
            try
            {
                // Default Lossless Scaling hotkey is Ctrl+Alt+S; read actual key from Settings.xml if present
                ushort keyVk = (ushort)Keys.S;
                bool useCtrl = true, useAlt = true, useShift = false;
                string lsCfg = System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Lossless Scaling", "Settings.xml");
                if (System.IO.File.Exists(lsCfg))
                {
                    string xml = System.IO.File.ReadAllText(lsCfg);
                    var mKey = System.Text.RegularExpressions.Regex.Match(xml, @"<Hotkey>([^<]+)</Hotkey>");
                    if (mKey.Success)
                    {
                        Keys parsed;
                        if (Enum.TryParse(mKey.Groups[1].Value.Trim(), true, out parsed))
                            keyVk = (ushort)parsed;
                    }
                    var mMod = System.Text.RegularExpressions.Regex.Match(xml, @"<HotkeyModifierKeys>([^<]*)</HotkeyModifierKeys>");
                    if (mMod.Success)
                    {
                        string mv = mMod.Groups[1].Value;
                        useCtrl = mv.IndexOf("Control", StringComparison.OrdinalIgnoreCase) >= 0;
                        useAlt = mv.IndexOf("Alt", StringComparison.OrdinalIgnoreCase) >= 0;
                        useShift = mv.IndexOf("Shift", StringComparison.OrdinalIgnoreCase) >= 0;
                    }
                }

                // Release Alt first if user triggered via Alt+Esc, then tap Ctrl+Alt+S cleanly
                var inputs = new List<NativeMethods.INPUT>();
                Action<ushort, bool> addKey = (vk, up) =>
                {
                    var inp = new NativeMethods.INPUT { type = 1 };
                    inp.u.ki.wVk = vk;
                    inp.u.ki.wScan = (ushort)NativeMethods.MapVirtualKey(vk, 0);
                    inp.u.ki.dwFlags = up ? NativeMethods.KEYEVENTF_KEYUP : 0;
                    inputs.Add(inp);
                };

                if (useCtrl) addKey((ushort)Keys.ControlKey, false);
                if (useAlt) addKey((ushort)Keys.Menu, false);
                if (useShift) addKey((ushort)Keys.ShiftKey, false);
                addKey(keyVk, false);
                addKey(keyVk, true);
                if (useShift) addKey((ushort)Keys.ShiftKey, true);
                if (useAlt) addKey((ushort)Keys.Menu, true);
                if (useCtrl) addKey((ushort)Keys.ControlKey, true);

                NativeMethods.SendInput((uint)inputs.Count, inputs.ToArray(),
                    System.Runtime.InteropServices.Marshal.SizeOf(typeof(NativeMethods.INPUT)));
            }
            catch { }
        }

        public static string GetPresetShortName(SwitchHotkeyPreset preset)
        {
            switch (preset)
            {
                case SwitchHotkeyPreset.AltTilde: return "Alt+Ё";
                case SwitchHotkeyPreset.CtrlAltSpace: return "Ctrl+Alt+Space";
                case SwitchHotkeyPreset.CtrlShiftM: return "Ctrl+Shift+M";
                case SwitchHotkeyPreset.PauseKey: return "Pause";
                default: return "Alt+Ё";
            }
        }

        public static void GetHotkeyParams(SwitchHotkeyPreset preset, out uint mods, out uint vk)
        {
            switch (preset)
            {
                case SwitchHotkeyPreset.CtrlAltSpace:
                    mods = NativeMethods.MOD_CONTROL | NativeMethods.MOD_ALT | NativeMethods.MOD_NOREPEAT;
                    vk = (uint)Keys.Space;
                    break;
                case SwitchHotkeyPreset.CtrlShiftM:
                    mods = NativeMethods.MOD_CONTROL | NativeMethods.MOD_SHIFT | NativeMethods.MOD_NOREPEAT;
                    vk = (uint)Keys.M;
                    break;
                case SwitchHotkeyPreset.PauseKey:
                    mods = NativeMethods.MOD_NOREPEAT;
                    vk = (uint)Keys.Pause;
                    break;
                case SwitchHotkeyPreset.AltTilde:
                default:
                    mods = NativeMethods.MOD_ALT | NativeMethods.MOD_NOREPEAT;
                    vk = 0xC0; // VK_OEM_3 (~ / Ё)
                    break;
            }
        }

        // Toggle cursor between Primary and Secondary monitor without minimizing borderless games
        public void ToggleCursorMonitor()
        {
            Screen[] screens = Screen.AllScreens;
            if (screens.Length < 2) return;

            Screen primary = Screen.PrimaryScreen;
            Screen secondary = screens.FirstOrDefault(s => !s.Primary) ?? screens[1];

            NativeMethods.POINT cur;
            NativeMethods.GetCursorPos(out cur);
            bool cursorOnPrimary = primary.Bounds.Contains(cur.X, cur.Y);

            if (cursorOnPrimary)
                MoveCursorToSecondary(primary, secondary, new Point(cur.X, cur.Y));
            else
                MoveCursorBackToPrimary(primary, new Point(cur.X, cur.Y));
        }

        // Alt+1 -> Primary monitor, Alt+2 -> Secondary monitor
        public void MoveActiveWindowToMonitor(bool toPrimary)
        {
            Screen[] screens = Screen.AllScreens;
            if (screens.Length < 2) return;

            IntPtr hwnd = NativeMethods.GetForegroundWindow();
            if (hwnd == IntPtr.Zero) return;

            string cls = NativeMethods.GetClassNameStr(hwnd);
            if (cls == "Progman" || cls == "WorkerW" || cls == "Shell_TrayWnd" || cls == "Shell_SecondaryTrayWnd")
                return;

            Screen target = toPrimary
                ? Screen.PrimaryScreen
                : (screens.FirstOrDefault(s => !s.Primary) ?? screens[1]);

            bool wasMaximized = NativeMethods.IsZoomed(hwnd);
            if (wasMaximized)
                NativeMethods.ShowWindow(hwnd, NativeMethods.SW_RESTORE);

            NativeMethods.RECT r;
            if (!NativeMethods.GetWindowRect(hwnd, out r)) return;

            int w = Math.Min(r.Right - r.Left, target.WorkingArea.Width - 20);
            int h = Math.Min(r.Bottom - r.Top, target.WorkingArea.Height - 20);
            if (w < 260) w = Math.Min(720, target.WorkingArea.Width - 20);
            if (h < 180) h = Math.Min(500, target.WorkingArea.Height - 20);

            int nx = target.WorkingArea.X + (target.WorkingArea.Width - w) / 2;
            int ny = target.WorkingArea.Y + (target.WorkingArea.Height - h) / 2;

            NativeMethods.SetWindowPos(hwnd, IntPtr.Zero, nx, ny, w, h, NativeMethods.SWP_NOZORDER);

            if (wasMaximized)
                NativeMethods.ShowWindow(hwnd, NativeMethods.SW_MAXIMIZE);
        }

        private static bool IsClippedToPrimary(Screen primary)
        {
            NativeMethods.RECT clip;
            if (!NativeMethods.GetClipCursor(out clip)) return false;
            return clip.Left >= primary.Bounds.Left - 2 &&
                   clip.Top >= primary.Bounds.Top - 2 &&
                   clip.Right <= primary.Bounds.Right + 2 &&
                   clip.Bottom <= primary.Bounds.Bottom + 2;
        }

        private void MoveCursorToSecondary(Screen primary, Screen secondary, Point curPrimaryPos)
        {
            IntPtr fg = NativeMethods.GetForegroundWindow();
            if (fg != IntPtr.Zero && IsWindowOnScreen(fg, primary))
                _savedPrimaryHwnd = fg;
            _savedPrimaryPos = curPrimaryPos;

            bool gameClipsCursor = IsClippedToPrimary(primary);

            Point targetPt = _hasSavedSecondary && secondary.Bounds.Contains(_savedSecondaryPos)
                ? _savedSecondaryPos
                : new Point(secondary.Bounds.X + secondary.Bounds.Width / 2, secondary.Bounds.Y + secondary.Bounds.Height / 2);

            IntPtr targetWin = FindBestWindowOnScreen(secondary);
            if (targetWin != IntPtr.Zero && !_hasSavedSecondary)
            {
                NativeMethods.RECT tr;
                if (NativeMethods.GetWindowRect(targetWin, out tr))
                    targetPt = new Point((tr.Left + tr.Right) / 2, (tr.Top + tr.Bottom) / 2);
            }

            // If Monitor 2 has no open app windows, use its taskbar (or Desktop) as the focus receiver.
            // Without releasing foreground focus from games like GTA V / RAGE / Majestic, the game loop
            // re-applies ClipCursor(primary) every frame and snaps the cursor straight back!
            IntPtr focusTarget = targetWin;
            if (focusTarget == IntPtr.Zero)
                focusTarget = FindSecondaryTaskbar(secondary);
            if (focusTarget == IntPtr.Zero)
                focusTarget = NativeMethods.FindWindow("Progman", null);

            if ((_settings.FocusSecondMonitorWindow || gameClipsCursor) && focusTarget != IntPtr.Zero)
            {
                ForceForeground(focusTarget);
            }

            NativeMethods.ClipCursor(IntPtr.Zero);
            NativeMethods.SetCursorPos(targetPt.X, targetPt.Y);

            _onSecondaryMode = true;
            _pulseTarget = targetPt;
            _pulseTicksLeft = 22; // ~330ms guard against late in-flight game frames
            _clipGuardTimer.Start();
        }

        private void MoveCursorBackToPrimary(Screen primary, Point curSecondaryPos)
        {
            _savedSecondaryPos = curSecondaryPos;
            _hasSavedSecondary = true;
            _onSecondaryMode = false;
            _pulseTicksLeft = 0;
            _clipGuardTimer.Stop();

            NativeMethods.ClipCursor(IntPtr.Zero);

            Point backPt = primary.Bounds.Contains(_savedPrimaryPos)
                ? _savedPrimaryPos
                : new Point(primary.Bounds.X + primary.Bounds.Width / 2, primary.Bounds.Y + primary.Bounds.Height / 2);

            if (_savedPrimaryHwnd != IntPtr.Zero && NativeMethods.IsWindow(_savedPrimaryHwnd))
            {
                IntPtr fg = NativeMethods.GetForegroundWindow();
                if (fg != _savedPrimaryHwnd)
                {
                    if (NativeMethods.IsIconic(_savedPrimaryHwnd))
                        NativeMethods.ShowWindow(_savedPrimaryHwnd, NativeMethods.SW_RESTORE);
                    ForceForeground(_savedPrimaryHwnd);
                }
            }

            NativeMethods.SetCursorPos(backPt.X, backPt.Y);
        }

        private void OnClipGuardTick(object sender, EventArgs e)
        {
            if (!_onSecondaryMode) { _clipGuardTimer.Stop(); return; }

            Screen primary = Screen.PrimaryScreen;
            if (IsClippedToPrimary(primary))
                NativeMethods.ClipCursor(IntPtr.Zero);

            if (_pulseTicksLeft > 0)
            {
                _pulseTicksLeft--;
                NativeMethods.POINT cur;
                NativeMethods.GetCursorPos(out cur);
                if (primary.Bounds.Contains(cur.X, cur.Y))
                {
                    NativeMethods.ClipCursor(IntPtr.Zero);
                    NativeMethods.SetCursorPos(_pulseTarget.X, _pulseTarget.Y);
                }
            }
            else
            {
                NativeMethods.POINT cur;
                NativeMethods.GetCursorPos(out cur);
                if (primary.Bounds.Contains(cur.X, cur.Y) && NativeMethods.GetForegroundWindow() == _savedPrimaryHwnd)
                {
                    _onSecondaryMode = false;
                    _clipGuardTimer.Stop();
                }
            }
        }

        private static IntPtr FindSecondaryTaskbar(Screen secondary)
        {
            IntPtr h = IntPtr.Zero;
            while ((h = NativeMethods.FindWindowEx(IntPtr.Zero, h, "Shell_SecondaryTrayWnd", null)) != IntPtr.Zero)
            {
                NativeMethods.RECT r;
                if (NativeMethods.GetWindowRect(h, out r))
                {
                    int cx = (r.Left + r.Right) / 2;
                    int cy = (r.Top + r.Bottom) / 2;
                    if (secondary.Bounds.Contains(cx, cy))
                        return h;
                }
            }
            return NativeMethods.FindWindow("Shell_SecondaryTrayWnd", null);
        }

        private static void ForceForeground(IntPtr targetHwnd)
        {
            if (targetHwnd == IntPtr.Zero || !NativeMethods.IsWindow(targetHwnd)) return;
            IntPtr fg = NativeMethods.GetForegroundWindow();
            if (fg == targetHwnd) return;

            uint targetPid;
            uint targetThread = NativeMethods.GetWindowThreadProcessId(targetHwnd, out targetPid);
            uint dummy;
            uint fgThread = fg != IntPtr.Zero ? NativeMethods.GetWindowThreadProcessId(fg, out dummy) : 0;
            uint curThread = NativeMethods.GetCurrentThreadId();

            bool attachedFg = false, attachedTarget = false;
            try
            {
                NativeMethods.AllowSetForegroundWindow(-1);

                if (fgThread != 0 && fgThread != curThread)
                    attachedFg = NativeMethods.AttachThreadInput(curThread, fgThread, true);
                if (targetThread != 0 && targetThread != curThread)
                    attachedTarget = NativeMethods.AttachThreadInput(curThread, targetThread, true);

                NativeMethods.BringWindowToTop(targetHwnd);
                NativeMethods.SetForegroundWindow(targetHwnd);

                // Fallback if Windows focus-stealing lock still left the game in foreground
                if (NativeMethods.GetForegroundWindow() != targetHwnd)
                {
                    NativeMethods.SwitchToThisWindow(targetHwnd, false);
                }
            }
            finally
            {
                if (attachedTarget) NativeMethods.AttachThreadInput(curThread, targetThread, false);
                if (attachedFg) NativeMethods.AttachThreadInput(curThread, fgThread, false);
            }
        }

        private static bool IsWindowOnScreen(IntPtr hwnd, Screen screen)
        {
            NativeMethods.RECT r;
            if (!NativeMethods.GetWindowRect(hwnd, out r)) return false;
            return screen.Bounds.Contains((r.Left + r.Right) / 2, (r.Top + r.Bottom) / 2);
        }

        private IntPtr FindBestWindowOnScreen(Screen targetScreen)
        {
            var candidates = new List<Tuple<int, IntPtr>>();
            uint myPid = (uint)System.Diagnostics.Process.GetCurrentProcess().Id;

            NativeMethods.EnumWindows((h, l) =>
            {
                if (!NativeMethods.IsWindowVisible(h) || NativeMethods.IsIconic(h)) return true;
                uint pid;
                NativeMethods.GetWindowThreadProcessId(h, out pid);
                if (pid == myPid) return true;

                int ex = NativeMethods.GetWindowLong(h, NativeMethods.GWL_EXSTYLE);
                if ((ex & NativeMethods.WS_EX_TOOLWINDOW) != 0) return true;

                string cls = NativeMethods.GetClassNameStr(h);
                if (cls == "Progman" || cls == "WorkerW" || cls == "Shell_TrayWnd" || cls == "Shell_SecondaryTrayWnd")
                    return true;

                NativeMethods.RECT r;
                if (!NativeMethods.GetWindowRect(h, out r)) return true;
                if ((r.Right - r.Left) < 80 || (r.Bottom - r.Top) < 60) return true;

                if (!targetScreen.Bounds.Contains((r.Left + r.Right) / 2, (r.Top + r.Bottom) / 2)) return true;

                string title = NativeMethods.GetWindowTextStr(h);
                if (string.IsNullOrWhiteSpace(title)) return true;

                int score = 10;
                string lower = title.ToLowerInvariant();
                if (lower.Contains("steam") || lower.Contains("чат") || lower.Contains("друз") || lower.Contains("friends"))
                    score = 30;
                else if (lower.Contains("lossless"))
                    score = 25;

                candidates.Add(Tuple.Create(score, h));
                return true;
            }, IntPtr.Zero);

            if (candidates.Count == 0) return IntPtr.Zero;
            return candidates.OrderByDescending(c => c.Item1).First().Item2;
        }

        public void Dispose()
        {
            if (_llHookHandle != IntPtr.Zero)
            {
                NativeMethods.UnhookWindowsHookEx(_llHookHandle);
                _llHookHandle = IntPtr.Zero;
            }
            _clipGuardTimer.Stop();
            _clipGuardTimer.Dispose();
        }
    }
}
