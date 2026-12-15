using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace DeskLite
{
    public static class TaskbarManager
    {
        private const int WCA_ACCENT_POLICY = 19;
        private static readonly Guid TapClsid = new Guid("9F7C2E11-8B4A-4D3E-9C12-71A5B8D0E4FB");

        private static MemoryMappedFile _stateMmf;
        private static MemoryMappedViewAccessor _stateAcc;
        private static EventWaitHandle _updateEvent;
        private static uint _injectedExplorerPid;
        private static DateTime _lastInjectAttempt = DateTime.MinValue;
        private static int _stateVersion;
        private static int _lastTapMode = -1;
        private static int _lastTapStroke = -1;
        private static DateTime _lastTapHeartbeat = DateTime.MinValue;
        private static TaskbarMode _lastAppliedMode = (TaskbarMode)(-1);
        private static DateTime _lastWcaRefresh = DateTime.MinValue;

        private static readonly Dictionary<IntPtr, int> _extendedWindows = new Dictionary<IntPtr, int>();
        private static bool _workAreaModified;

        private static string TapDllPath
        {
            get { return Path.Combine(AssetManager.TapDir, "DeskLiteTaskbarTap_v5.dll"); }
        }

        private static void EnsureSharedState()
        {
            if (_stateMmf == null)
            {
                try
                {
                    _stateMmf = MemoryMappedFile.CreateOrOpen("Local\\DeskLiteTaskbarStateV2", 16);
                    _stateAcc = _stateMmf.CreateViewAccessor(0, 16);
                    _updateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, "Local\\DeskLiteTaskbarUpdateEventV2");
                }
                catch { }
            }
        }

        private static void WriteTapState(bool hideXamlFill, bool hideStroke, bool force = false)
        {
            EnsureSharedState();
            if (_stateAcc == null) return;
            int m = hideXamlFill ? 1 : 0;
            int s = hideStroke ? 1 : 0;
            bool changed = (m != _lastTapMode || s != _lastTapStroke);
            if (!force && !changed && (DateTime.UtcNow - _lastTapHeartbeat).TotalSeconds < 5.0)
                return;
            try
            {
                _lastTapMode = m;
                _lastTapStroke = s;
                _lastTapHeartbeat = DateTime.UtcNow;
                _stateVersion++;
                _stateAcc.Write(0, m);
                _stateAcc.Write(4, _stateVersion);
                _stateAcc.Write(8, s);
                _stateAcc.Write(12, Process.GetCurrentProcess().Id);
                if (_updateEvent != null) _updateEvent.Set();
            }
            catch { }
        }

        public static void EnsureTapInjected(bool needed)
        {
            if (!needed) return;

            IntPtr tray = NativeMethods.FindWindow("Shell_TrayWnd", null);
            if (tray == IntPtr.Zero) return;
            uint explorerPid;
            NativeMethods.GetWindowThreadProcessId(tray, out explorerPid);
            if (explorerPid == 0) return;

            if (_injectedExplorerPid == explorerPid) return;
            if ((DateTime.UtcNow - _lastInjectAttempt).TotalSeconds < 3.0) return;
            _lastInjectAttempt = DateTime.UtcNow;

            AssetManager.ExtractResourceIfMissing("DeskLiteTaskbarTap.dll", TapDllPath, false);
            if (!File.Exists(TapDllPath)) return;

            try
            {
                int hr = NativeMethods.InitializeXamlDiagnosticsEx(
                    "VisualDiagConnection1",
                    (int)explorerPid,
                    "",
                    TapDllPath,
                    TapClsid,
                    "");
                if (hr == 0)
                {
                    _injectedExplorerPid = explorerPid;
                }
            }
            catch { }
        }

        public static void Apply(TaskbarMode mode)
        {
            bool active = (mode != TaskbarMode.Off);
            bool modeChanged = (mode != _lastAppliedMode);
            WriteTapState(active, active, modeChanged);
            EnsureTapInjected(active);

            if (!modeChanged && (DateTime.UtcNow - _lastWcaRefresh).TotalSeconds < 1.2)
                return;

            _lastAppliedMode = mode;
            _lastWcaRefresh = DateTime.UtcNow;
            var handles = GetTaskbarHandles();
            foreach (IntPtr hwnd in handles)
            {
                ApplyToWindow(hwnd, mode);
            }
        }

        public static void RestoreOnExit()
        {
            RestoreExtendedWindows();
            WriteTapState(false, false);
            Apply(TaskbarMode.Off);
            Thread.Sleep(220);
            try
            {
                if (_stateAcc != null) { _stateAcc.Dispose(); _stateAcc = null; }
                if (_stateMmf != null) { _stateMmf.Dispose(); _stateMmf = null; }
                if (_updateEvent != null) { _updateEvent.Dispose(); _updateEvent = null; }
            }
            catch { }
        }

        private static List<IntPtr> GetTaskbarHandles()
        {
            var list = new List<IntPtr>();
            IntPtr main = NativeMethods.FindWindow("Shell_TrayWnd", null);
            if (main != IntPtr.Zero) list.Add(main);

            IntPtr sec = IntPtr.Zero;
            while ((sec = NativeMethods.FindWindowEx(IntPtr.Zero, sec, "Shell_SecondaryTrayWnd", null)) != IntPtr.Zero)
            {
                list.Add(sec);
            }
            return list;
        }

        private static void ApplyToWindow(IntPtr hwnd, TaskbarMode mode)
        {
            var accent = new NativeMethods.AccentPolicy();
            switch (mode)
            {
                case TaskbarMode.Clear:
                    accent.AccentState = NativeMethods.AccentState.ACCENT_ENABLE_TRANSPARENTGRADIENT;
                    accent.AccentFlags = 2;
                    accent.GradientColor = 0x00000000;
                    break;
                case TaskbarMode.Blur:
                    accent.AccentState = NativeMethods.AccentState.ACCENT_ENABLE_BLURBEHIND;
                    accent.AccentFlags = 2;
                    accent.GradientColor = 0x01000000;
                    break;
                case TaskbarMode.Acrylic:
                    accent.AccentState = NativeMethods.AccentState.ACCENT_ENABLE_ACRYLICBLURBEHIND;
                    accent.AccentFlags = 2;
                    accent.GradientColor = unchecked((int)0x5510141C);
                    break;
                case TaskbarMode.Off:
                default:
                    accent.AccentState = NativeMethods.AccentState.ACCENT_DISABLED;
                    accent.AccentFlags = 0;
                    accent.GradientColor = 0;
                    break;
            }

            int size = Marshal.SizeOf(accent);
            IntPtr ptr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(accent, ptr, false);
                var data = new NativeMethods.WindowCompositionAttributeData
                {
                    Attribute = WCA_ACCENT_POLICY,
                    SizeOfData = size,
                    Data = ptr
                };
                NativeMethods.SetWindowCompositionAttribute(hwnd, ref data);
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }
        }

        private static List<NativeMethods.MONITORINFO> GetAllMonitors()
        {
            var list = new List<NativeMethods.MONITORINFO>();
            NativeMethods.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (hMon, hdc, lprc, data) =>
            {
                var mi = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf(typeof(NativeMethods.MONITORINFO)) };
                if (NativeMethods.GetMonitorInfo(hMon, ref mi))
                    list.Add(mi);
                return true;
            }, IntPtr.Zero);
            return list;
        }

        // Extend OS monitor work areas down to rcMonitor.Bottom - 1 (without SPIF_SENDCHANGE so
        // explorer.exe does not reset it, and 1px shy of Bottom so Windows 11 RUDEAPP fullscreen
        // detector never hides the taskbar). Every newly maximized window (Edge, Chrome, Explorer, etc.)
        // then natively maximizes behind the transparent Start/taskbar!
        public static void TickExtendMaximizedWindows(bool enable)
        {
            if (!enable)
            {
                if (_workAreaModified || _extendedWindows.Count > 0) RestoreExtendedWindows();
                return;
            }

            bool workAreaJustChanged = false;
            foreach (var mi in GetAllMonitors())
            {
                int gap = mi.rcMonitor.Bottom - mi.rcWork.Bottom;
                // Only extend if taskbar is docked at bottom (gap >= 24px) and not yet extended
                if (gap >= 24)
                {
                    var newWork = mi.rcMonitor;
                    newWork.Bottom = mi.rcMonitor.Bottom - 1;
                    if (NativeMethods.SystemParametersInfo(NativeMethods.SPI_SETWORKAREA, 0, ref newWork, 0))
                    {
                        _workAreaModified = true;
                        workAreaJustChanged = true;
                    }
                }
            }

            // Also stretch any already-maximized windows that opened before work area was extended
            uint myPid = (uint)Process.GetCurrentProcess().Id;
            NativeMethods.EnumWindows((hwnd, l) =>
            {
                if (!NativeMethods.IsWindowVisible(hwnd) || NativeMethods.IsIconic(hwnd)) return true;
                if (!NativeMethods.IsZoomed(hwnd)) return true;

                uint pid;
                NativeMethods.GetWindowThreadProcessId(hwnd, out pid);
                if (pid == myPid) return true;

                string cls = NativeMethods.GetClassNameStr(hwnd);
                if (cls == "Progman" || cls == "WorkerW" || cls == "Shell_TrayWnd" || cls == "Shell_SecondaryTrayWnd")
                    return true;

                IntPtr hMon = NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MONITOR_DEFAULTTONEAREST);
                var mi = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf(typeof(NativeMethods.MONITORINFO)) };
                if (!NativeMethods.GetMonitorInfo(hMon, ref mi)) return true;

                NativeMethods.RECT r;
                if (!NativeMethods.GetWindowRect(hwnd, out r)) return true;

                int border = Math.Max(0, Math.Min(24, mi.rcMonitor.Top - r.Top));
                int targetBottom = mi.rcMonitor.Bottom - 1 + border;

                // If maximized window is still stopping above the taskbar (e.g., at 1032 instead of 1079)
                if (r.Bottom < mi.rcMonitor.Bottom - 12 && (workAreaJustChanged || !_extendedWindows.ContainsKey(hwnd)))
                {
                    int newH = targetBottom - r.Top;
                    NativeMethods.SetWindowPos(
                        hwnd, IntPtr.Zero,
                        r.Left, r.Top, r.Right - r.Left, newH,
                        NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_FRAMECHANGED | NativeMethods.SWP_ASYNCWINDOWPOS);

                    _extendedWindows[hwnd] = border;
                }
                return true;
            }, IntPtr.Zero);

            if (_extendedWindows.Count > 32)
            {
                var dead = new List<IntPtr>();
                foreach (var kv in _extendedWindows)
                    if (!NativeMethods.IsWindow(kv.Key)) dead.Add(kv.Key);
                foreach (var d in dead) _extendedWindows.Remove(d);
            }
        }

        public static void RestoreExtendedWindows()
        {
            var trayRects = new List<NativeMethods.RECT>();
            foreach (IntPtr th in GetTaskbarHandles())
            {
                NativeMethods.RECT tr;
                if (NativeMethods.GetWindowRect(th, out tr))
                    trayRects.Add(tr);
            }

            foreach (var mi in GetAllMonitors())
            {
                if (mi.rcMonitor.Bottom - mi.rcWork.Bottom < 20)
                {
                    var restore = mi.rcMonitor;
                    bool foundTray = false;
                    foreach (var tr in trayRects)
                    {
                        int cx = (tr.Left + tr.Right) / 2;
                        int cy = (tr.Top + tr.Bottom) / 2;
                        if (cx >= mi.rcMonitor.Left && cx <= mi.rcMonitor.Right &&
                            cy >= mi.rcMonitor.Top && cy <= mi.rcMonitor.Bottom &&
                            tr.Top > mi.rcMonitor.Top + 100 && tr.Bottom >= mi.rcMonitor.Bottom - 4)
                        {
                            restore.Bottom = tr.Top;
                            foundTray = true;
                            break;
                        }
                    }
                    if (foundTray)
                    {
                        NativeMethods.SystemParametersInfo(NativeMethods.SPI_SETWORKAREA, 0, ref restore, 0);
                    }
                }
            }
            _workAreaModified = false;

            // Shrink currently maximized windows back to normal working area
            uint myPid = (uint)Process.GetCurrentProcess().Id;
            NativeMethods.EnumWindows((hwnd, l) =>
            {
                if (!NativeMethods.IsWindowVisible(hwnd) || NativeMethods.IsIconic(hwnd) || !NativeMethods.IsZoomed(hwnd))
                    return true;
                uint pid;
                NativeMethods.GetWindowThreadProcessId(hwnd, out pid);
                if (pid == myPid) return true;

                IntPtr hMon = NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MONITOR_DEFAULTTONEAREST);
                var mi = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf(typeof(NativeMethods.MONITORINFO)) };
                if (!NativeMethods.GetMonitorInfo(hMon, ref mi)) return true;

                NativeMethods.RECT r;
                if (!NativeMethods.GetWindowRect(hwnd, out r)) return true;

                int border = Math.Max(0, Math.Min(24, mi.rcMonitor.Top - r.Top));
                int normalBottom = mi.rcWork.Bottom + border;
                if (r.Bottom > normalBottom + 6)
                {
                    NativeMethods.SetWindowPos(
                        hwnd, IntPtr.Zero,
                        r.Left, r.Top, r.Right - r.Left, normalBottom - r.Top,
                        NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_FRAMECHANGED | NativeMethods.SWP_ASYNCWINDOWPOS);
                }
                return true;
            }, IntPtr.Zero);

            _extendedWindows.Clear();
        }
    }

    public static class ExplorerBlurManager
    {
        public static string DllPath
        {
            get { return Path.Combine(AssetManager.BlurDir, "ExplorerBlurMica.dll"); }
        }

        public static string ConfigPath
        {
            get { return Path.Combine(AssetManager.BlurDir, "config.ini"); }
        }

        public static string GetRegisteredDllPath()
        {
            try
            {
                using (var clsid = Registry.ClassesRoot.OpenSubKey("CLSID"))
                {
                    if (clsid == null) return null;
                    foreach (var name in clsid.GetSubKeyNames())
                    {
                        using (var sub = clsid.OpenSubKey(name + "\\InprocServer32"))
                        {
                            if (sub == null) continue;
                            var val = sub.GetValue("") as string;
                            if (!string.IsNullOrEmpty(val) &&
                                val.IndexOf("ExplorerBlurMica.dll", StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                return val;
                            }
                        }
                    }
                }
            }
            catch { }
            return null;
        }

        public static void EnsureExtracted(int effect = 1, int darkAlpha = 120, int lightAlpha = 200)
        {
            AssetManager.ExtractResourceIfMissing("ExplorerBlurMica.dll", DllPath, false);
            if (!File.Exists(ConfigPath))
                WriteConfig(ConfigPath, effect, darkAlpha, lightAlpha);
        }

        public static void WriteConfig(string path, int effect, int darkAlpha = 120, int lightAlpha = 200)
        {
            var sb = new StringBuilder();
            sb.AppendLine("[config]");
            sb.AppendLine("effect=" + effect);
            sb.AppendLine("clearAddress=true");
            sb.AppendLine("clearBarBg=true");
            sb.AppendLine("clearWinUIBg=true");
            sb.AppendLine("showLine=true");
            sb.AppendLine("[light]");
            sb.AppendLine("r=255");
            sb.AppendLine("g=255");
            sb.AppendLine("b=255");
            sb.AppendLine("a=" + lightAlpha);
            sb.AppendLine("[dark]");
            sb.AppendLine("r=0");
            sb.AppendLine("g=0");
            sb.AppendLine("b=0");
            sb.AppendLine("a=" + darkAlpha);
            File.WriteAllText(path, sb.ToString(), Encoding.ASCII);
        }

        public static bool SetEffect(int effect)
        {
            string regDll = GetRegisteredDllPath();
            string cfgPath = !string.IsNullOrEmpty(regDll) && File.Exists(regDll)
                ? Path.Combine(Path.GetDirectoryName(regDll), "config.ini")
                : ConfigPath;

            try { WriteConfig(cfgPath, effect); return true; }
            catch { return false; }
        }

        private static bool IsSafeCmdPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            return path.IndexOfAny(new[] { '"', '&', '|', '<', '>', '%', '^', '\r', '\n', ';' }) < 0;
        }

        public static void InstallAndRestartExplorer()
        {
            EnsureExtracted();
            if (!File.Exists(DllPath) || !IsSafeCmdPath(DllPath))
            {
                MessageBox.Show("Не удалось извлечь встроенную ExplorerBlurMica.dll.", "DeskLite", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
            RunElevatedCmd(string.Format("regsvr32 /s \"{0}\" && taskkill /F /IM explorer.exe && start explorer.exe", DllPath));
        }

        public static void UninstallAndRestartExplorer()
        {
            string target = GetRegisteredDllPath();
            if (string.IsNullOrEmpty(target) || !File.Exists(target)) target = DllPath;
            if (!File.Exists(target) || !IsSafeCmdPath(target)) return;
            RunElevatedCmd(string.Format("regsvr32 /u /s \"{0}\" && taskkill /F /IM explorer.exe && start explorer.exe", target));
        }

        private static void RunElevatedCmd(string cmdLine)
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = "/c " + cmdLine,
                    Verb = "runas",
                    UseShellExecute = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                });
            }
            catch { }
        }
    }
}
