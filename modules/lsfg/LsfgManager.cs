using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace DeskLite
{
    public enum LsfgEngineMode
    {
        NotFound = 0,
        NativeDll = 1,
        FallbackExe = 2,
        LicenseMissing = 3
    }

    public enum LsfgRunStatus
    {
        Disabled = 0,
        TempDisabled = 1,
        Enabled = 2,
        Countdown = 3
    }

    // Native C# 5 integration for Lossless Scaling (LSFG):
    // - Auto-discovers Lossless Scaling installed via Steam (Registry + libraryfolders.vdf + common paths)
    // - Primary mode (v3.2.x): runs Lossless.dll directly in-process on a dedicated STA thread with Win32 message loop
    //   (NO Steam launch, NO LosslessScaling.exe window or background process)
    // - Automatic fallback mode (v3.3+ or DLL ABI mismatch): syncs Settings.xml & launches LosslessScaling.exe directly
    public class LsfgManager : IDisposable
    {
        #region Native Lossless.dll Delegates (v3.2.x Cdecl ABI)

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void StatusListenerDelegate(
            int status,
            IntPtr hwnd,
            int inputWidth,
            int inputHeight,
            int outputWidth,
            int outputHeight,
            [MarshalAs(UnmanagedType.I1)] bool resized,
            float scaleFactor,
            int errorCode);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.I1)]
        private delegate bool InitDelegate([MarshalAs(UnmanagedType.FunctionPtr)] StatusListenerDelegate callback);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void UnInitDelegate();

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.I1)]
        private delegate bool ActivateDelegate(IntPtr hwnd);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate IntPtr GetForegroundWindowExDelegate();

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.BStr)]
        private delegate string GetNamesDelegate();

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate float GetDwmRefreshRateDelegate();

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.I1)]
        private delegate bool SetWindowsSettingsDelegate(int gpuPreference);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void ApplySettingsDelegate(
            int scalingMode,
            int scalingFitMode,
            int scalingType,
            int scalingSubtype,
            float scaleFactor,
            [MarshalAs(UnmanagedType.I1)] bool resizeBeforeScale,
            int sharpness,
            [MarshalAs(UnmanagedType.I1)] bool vrs,
            int frameGenerationType,
            int frameGenerationSize,
            int frameGenerationMode,
            float frameGenerationMultiplier,
            float frameGenerationTarget,
            int frameGenerationFlowScale,
            [MarshalAs(UnmanagedType.I1)] bool clipCursor,
            [MarshalAs(UnmanagedType.I1)] bool cursorSensitivity,
            [MarshalAs(UnmanagedType.I1)] bool hideCursor,
            [MarshalAs(UnmanagedType.I1)] bool scaleCursor,
            int syncMode,
            int maxFrameLatency,
            [MarshalAs(UnmanagedType.I1)] bool gsyncSupport,
            [MarshalAs(UnmanagedType.I1)] bool hdrSupport,
            int captureApi,
            int queueTarget,
            [MarshalAs(UnmanagedType.I1)] bool drawFps,
            int gpuId,
            int displayId,
            int captureOffsetLeft,
            int captureOffsetTop,
            int captureOffsetRight,
            int captureOffsetBottom,
            [MarshalAs(UnmanagedType.I1)] bool multiDisplayMode,
            int setupPhase);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetDllDirectory(string lpPathName);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibrary(string lpFileName);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool FreeLibrary(IntPtr hModule);

        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
        private static extern IntPtr GetProcAddress(IntPtr hModule, string lpProcName);

        #endregion

        // Hidden STA message-pump host so Lossless.dll always runs on an STA thread without blocking DeskLite UI
        private class StaDispatcherControl : Control
        {
            public event Action HotkeyTriggered;
            public StaDispatcherControl()
            {
                CreateHandle();
            }
            protected override void WndProc(ref Message m)
            {
                if (m.Msg == NativeMethods.WM_HOTKEY)
                {
                    var cb = HotkeyTriggered;
                    if (cb != null) { try { cb(); } catch { } }
                }
                base.WndProc(ref m);
            }
        }

        private readonly AppSettings _s;
        private readonly object _lock = new object();
        private readonly ManualResetEvent _staReady = new ManualResetEvent(false);
        private readonly ManualResetEvent _hookReady = new ManualResetEvent(false);

        private Thread _staThread;
        private StaDispatcherControl _staCtrl;
        private Thread _hookThread;
        private StaDispatcherControl _hookCtrl;

        private IntPtr _dllHandle = IntPtr.Zero;
        private StatusListenerDelegate _statusCb; // keep rooted so GC never collects native callback!
        private InitDelegate _fnInit;
        private UnInitDelegate _fnUnInit;
        private ActivateDelegate _fnActivate;
        private ApplySettingsDelegate _fnApplySettings;
        private GetNamesDelegate _fnGetAdapterNames;
        private GetNamesDelegate _fnGetDisplayNames;
        private GetDwmRefreshRateDelegate _fnGetDwmRefreshRate;
        private GetForegroundWindowExDelegate _fnGetForegroundWindowEx;
        private SetWindowsSettingsDelegate _fnSetWindowsSettings;

        private NativeMethods.LowLevelKeyboardProc _llHookProc;
        private IntPtr _llHookHandle = IntPtr.Zero;
        private bool _regHotkeyOk;
        private const int HK_LSFG_ID = 0x51F6;
        private int _watchdogTickCount;
        private bool _hotkeyHeld;
        private int _lastHotkeyTick;
        private int _lastTargetDownTick;

        private volatile bool _dllInitialized;
        private volatile bool _disposed;
        private volatile LsfgEngineMode _engineMode = LsfgEngineMode.NotFound;
        private volatile LsfgRunStatus _runStatus = LsfgRunStatus.Disabled;
        private volatile int _countdownSec;
        private volatile int _inW, _inH, _outW, _outH;
        private volatile int _lastErrorCode;
        private volatile float _dwmRefreshHz = 60f;
        private volatile string _installDir = "";
        private volatile string _dllVersion = "";
        private volatile string _activeWindowTitle = "";
        private volatile string _statusNote = "Инициализация Lossless.dll...";

        private IntPtr _activeTargetHwnd = IntPtr.Zero;
        private List<string> _adapters = new List<string>();
        private List<string> _displays = new List<string>();
        private System.Threading.Timer _countdownTimer;
        private System.Threading.Timer _watchdogTimer;
        private long _tempDisabledSinceTicks;
        private long _zeroSizeSinceTicks;

        public event Action StateChanged;
        public Func<bool> InterceptHotkey;

        public LsfgEngineMode EngineMode { get { return _engineMode; } }
        public LsfgRunStatus RunStatus { get { return _runStatus; } }
        public bool IsScalingActive { get { return _runStatus == LsfgRunStatus.Enabled || _runStatus == LsfgRunStatus.TempDisabled; } }
        public bool IsCountingDown { get { return _runStatus == LsfgRunStatus.Countdown; } }
        public int CountdownSec { get { return _countdownSec; } }
        public string InstallDir { get { return _installDir; } }
        public string DllVersion { get { return _dllVersion; } }
        public string ActiveWindowTitle { get { return _activeWindowTitle; } }
        public string StatusNote { get { return _statusNote; } }
        public float DwmRefreshHz { get { return _dwmRefreshHz; } }
        public int InputW { get { return _inW; } }
        public int InputH { get { return _inH; } }
        public int OutputW { get { return _outW; } }
        public int OutputH { get { return _outH; } }
        public int LastErrorCode { get { return _lastErrorCode; } }

        public LsfgManager(AppSettings settings)
        {
            _s = settings;
            _statusCb = OnNativeStatusChanged;
            _llHookProc = LowLevelKeyboardCallback;

            // Dedicated STA thread for Lossless.dll (blocking DXGI/shader calls live here)
            _staThread = new Thread(StaThreadMain) { IsBackground = true, Name = "DeskLite-LsfgSta" };
            _staThread.SetApartmentState(ApartmentState.STA);
            _staThread.Start();

            // Separate ultra-lightweight hook thread so WH_KEYBOARD_LL NEVER blocks on Lossless.dll calls
            // (prevents Windows LowLevelHooksTimeout from silently removing the hook during Activate/Deactivate)
            _hookThread = new Thread(HookThreadMain) { IsBackground = true, Name = "DeskLite-LsfgHook" };
            _hookThread.SetApartmentState(ApartmentState.STA);
            _hookThread.Start();

            // Watchdog prevents LSFG from clinging to desktop / minimized game / 0 FPS DWM stalls
            _watchdogTimer = new System.Threading.Timer(OnWatchdogTick, null, 1500, 1500);
        }

        private void StaThreadMain()
        {
            try
            {
                _staCtrl = new StaDispatcherControl();
                _staReady.Set();
                ProbeLicenseOnlyOnSta();
                Application.Run();
            }
            catch
            {
                _staReady.Set();
            }
            finally
            {
                try { ShutdownNativeOnSta(); } catch { }
                try { if (_staCtrl != null) { _staCtrl.Dispose(); _staCtrl = null; } } catch { }
            }
        }

        private void HookThreadMain()
        {
            try
            {
                _hookCtrl = new StaDispatcherControl();
                _hookCtrl.HotkeyTriggered += () =>
                {
                    int now = Environment.TickCount;
                    if (unchecked(now - _lastHotkeyTick) > 350)
                    {
                        _lastHotkeyTick = now;
                        ThreadPool.QueueUserWorkItem(_ => PostToSta(ToggleOnSta));
                    }
                };
                _hookReady.Set();
                UpdateHotkeyHookOnHookThread(false);
                Application.Run();
            }
            catch
            {
                _hookReady.Set();
            }
            finally
            {
                try { UnhookKeyboardOnHookThread(); } catch { }
                try { if (_hookCtrl != null) { _hookCtrl.Dispose(); _hookCtrl = null; } } catch { }
            }
        }

        private void PostToHook(Action action)
        {
            if (_disposed || action == null) return;
            try
            {
                if (!_hookReady.WaitOne(1500)) return;
                var ctrl = _hookCtrl;
                if (ctrl == null || ctrl.IsDisposed || !ctrl.IsHandleCreated) return;
                ctrl.BeginInvoke(action);
            }
            catch { }
        }

        public void ReinstallHotkeyHookAsync()
        {
            if (_disposed) return;
            PostToHook(() => UpdateHotkeyHookOnHookThread(true));
        }

        private void UpdateHotkeyHookOnHookThread(bool forceReinstall)
        {
            uint dVk; bool dc, da, ds; int dmx;
            bool hasHk = HotkeyUtil.TryParse(HotkeyUtil.ResolveLsfgHotkey(_s), out dVk, out dc, out da, out ds, out dmx) && dmx == 0 && dVk != 0;
            bool needHook = !_disposed && _s.LsfgEnabled && hasHk;

            if (forceReinstall || !needHook)
            {
                UnhookKeyboardOnHookThread();
            }

            if (!needHook) return;

            // Primary: kernel-guaranteed Win32 RegisterHotKey (NEVER dropped by Windows LowLevelHooksTimeout during heavy games!)
            if (!_regHotkeyOk && _hookCtrl != null && _hookCtrl.IsHandleCreated)
            {
                try
                {
                    uint mods = HotkeyUtil.ToWin32Mods(dc, da, ds);
                    _regHotkeyOk = NativeMethods.RegisterHotKey(_hookCtrl.Handle, HK_LSFG_ID, mods, dVk);
                }
                catch { _regHotkeyOk = false; }
            }

            // Fallback: WH_KEYBOARD_LL only if RegisterHotKey was already claimed by another app
            if (!_regHotkeyOk && _llHookHandle == IntPtr.Zero)
            {
                try
                {
                    using (var curProc = Process.GetCurrentProcess())
                    using (var curMod = curProc.MainModule)
                    {
                        IntPtr hMod = NativeMethods.GetModuleHandle(curMod != null ? curMod.ModuleName : null);
                        _llHookHandle = NativeMethods.SetWindowsHookEx(NativeMethods.WH_KEYBOARD_LL, _llHookProc, hMod, 0);
                    }
                    _hotkeyHeld = false;
                }
                catch { }
            }
        }

        private void UnhookKeyboardOnHookThread()
        {
            if (_regHotkeyOk && _hookCtrl != null && _hookCtrl.IsHandleCreated)
            {
                try { NativeMethods.UnregisterHotKey(_hookCtrl.Handle, HK_LSFG_ID); } catch { }
                _regHotkeyOk = false;
            }
            if (_llHookHandle != IntPtr.Zero)
            {
                try { NativeMethods.UnhookWindowsHookEx(_llHookHandle); } catch { }
                _llHookHandle = IntPtr.Zero;
            }
            _hotkeyHeld = false;
        }

        private IntPtr LowLevelKeyboardCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0 && !_disposed && _s.LsfgEnabled)
            {
                try
                {
                    int msg = wParam.ToInt32();
                    bool isDown = (msg == NativeMethods.WM_KEYDOWN || msg == NativeMethods.WM_SYSKEYDOWN);
                    bool isUp = (msg == NativeMethods.WM_KEYUP || msg == NativeMethods.WM_SYSKEYUP);
                    if (isDown || isUp)
                    {
                        uint targetVk;
                        bool needCtrl, needAlt, needShift;
                        int mouseX;
                        if (HotkeyUtil.TryParse(HotkeyUtil.ResolveLsfgHotkey(_s), out targetVk, out needCtrl, out needAlt, out needShift, out mouseX) && mouseX == 0 && targetVk != 0)
                        {
                            var kb = (NativeMethods.KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(NativeMethods.KBDLLHOOKSTRUCT));
                            if (kb.vkCode == targetVk)
                            {
                                if (isUp)
                                {
                                    _hotkeyHeld = false;
                                }
                                else if (isDown)
                                {
                                    int now = Environment.TickCount;
                                    // Auto-clear stuck _hotkeyHeld if a KEYUP was ever lost (UAC, sleep, lock screen)
                                    if (_hotkeyHeld && unchecked(now - _lastTargetDownTick) > 600)
                                        _hotkeyHeld = false;
                                    _lastTargetDownTick = now;

                                    if (!_hotkeyHeld)
                                    {
                                        bool ctrl = (NativeMethods.GetAsyncKeyState(NativeMethods.VK_CONTROL) & 0x8000) != 0 ||
                                                    (NativeMethods.GetAsyncKeyState(0xA2) & 0x8000) != 0 ||
                                                    (NativeMethods.GetAsyncKeyState(0xA3) & 0x8000) != 0;
                                        bool alt = ((kb.flags & NativeMethods.LLKHF_ALTDOWN) != 0) ||
                                                   (NativeMethods.GetAsyncKeyState(NativeMethods.VK_MENU) & 0x8000) != 0 ||
                                                   (NativeMethods.GetAsyncKeyState(0xA4) & 0x8000) != 0 ||
                                                   (NativeMethods.GetAsyncKeyState(0xA5) & 0x8000) != 0;
                                        bool shift = (NativeMethods.GetAsyncKeyState(NativeMethods.VK_SHIFT) & 0x8000) != 0 ||
                                                     (NativeMethods.GetAsyncKeyState(0xA0) & 0x8000) != 0 ||
                                                     (NativeMethods.GetAsyncKeyState(0xA1) & 0x8000) != 0;

                                        if (ctrl == needCtrl && alt == needAlt && shift == needShift)
                                        {
                                            if (unchecked(now - _lastHotkeyTick) > 350)
                                            {
                                                _hotkeyHeld = true;
                                                _lastHotkeyTick = now;
                                                // Dispatch completely off the hook thread so CallNextHookEx returns in <0.05ms
                                                ThreadPool.QueueUserWorkItem(_ => PostToSta(ToggleOnSta));
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
                catch { }
            }
            return NativeMethods.CallNextHookEx(_llHookHandle, nCode, wParam, lParam);
        }

        private static bool GetLlHotkeySpec(LsfgHotkeyPreset preset, out uint vk, out bool ctrl, out bool alt, out bool shift)
        {
            vk = 0; ctrl = false; alt = false; shift = false;
            switch (preset)
            {
                case LsfgHotkeyPreset.CtrlAltS:
                    vk = (uint)Keys.S; ctrl = true; alt = true; return true;
                case LsfgHotkeyPreset.CtrlShiftS:
                    vk = (uint)Keys.S; ctrl = true; shift = true; return true;
                case LsfgHotkeyPreset.AltF11:
                    vk = (uint)Keys.F11; alt = true; return true;
                case LsfgHotkeyPreset.F11:
                    vk = (uint)Keys.F11; return true;
                default:
                    return false;
            }
        }

        private void ToggleOnSta()
        {
            if (_disposed) return;
            var intercept = InterceptHotkey;
            if (intercept != null && intercept())
                return;
            if (!_s.LsfgEnabled) return;
            if (_engineMode == LsfgEngineMode.NotFound || _engineMode == LsfgEngineMode.LicenseMissing)
                return;
            if (_runStatus == LsfgRunStatus.Countdown)
            {
                CancelCountdown();
                Notify();
                return;
            }
            if (IsScalingActive)
            {
                // Always deactivate cleanly when active so LSFG never gets stuck on desktop or frozen window
                DeactivateOnSta();
                return;
            }
            if (_engineMode == LsfgEngineMode.FallbackExe)
            {
                TriggerFallbackToggle();
                return;
            }
            ActivateForegroundOnSta();
        }

        private void PostToSta(Action action)
        {
            if (_disposed || action == null) return;
            try
            {
                if (!_staReady.WaitOne(2000)) return;
                var ctrl = _staCtrl;
                if (ctrl == null || ctrl.IsDisposed || !ctrl.IsHandleCreated) return;
                if (!ctrl.InvokeRequired)
                {
                    action();
                    return;
                }
                ctrl.BeginInvoke(action);
            }
            catch { }
        }

        private void SendToSta(Action action)
        {
            if (action == null) return;
            try
            {
                if (!_staReady.WaitOne(2000)) return;
                var ctrl = _staCtrl;
                if (ctrl == null || ctrl.IsDisposed || !ctrl.IsHandleCreated) return;
                if (!ctrl.InvokeRequired)
                {
                    action();
                    return;
                }
                ctrl.Invoke(action);
            }
            catch { }
        }

        public List<string> GetAdaptersSnapshot()
        {
            lock (_lock) { return new List<string>(_adapters); }
        }

        public List<string> GetDisplaysSnapshot()
        {
            lock (_lock) { return new List<string>(_displays); }
        }

        public void RescanAndReinitAsync()
        {
            PostToSta(() =>
            {
                ShutdownNativeOnSta();
                InitializeEngineOnSta();
            });
        }

        public void OnSettingsChanged()
        {
            if (_disposed) return;

            // Force re-register hotkey so changing LsfgCustomHotkey takes effect immediately
            PostToHook(() => UpdateHotkeyHookOnHookThread(true));

            if (!_s.LsfgEnabled)
            {
                CancelCountdown();
                PostToSta(() =>
                {
                    if (IsScalingActive) DeactivateOnSta();
                    ShutdownNativeOnSta();
                    _statusNote = "LSFG отключён в DeskLite";
                    Notify();
                });
                return;
            }

            if (_engineMode == LsfgEngineMode.NotFound)
            {
                PostToSta(ProbeLicenseOnlyOnSta);
                return;
            }

            if (_engineMode == LsfgEngineMode.NativeDll && _dllInitialized)
            {
                PostToSta(() =>
                {
                    ApplyCurrentSettingsToNativeOnSta();
                    SyncToLosslessXmlSafe();
                    Notify();
                });
            }
            else if (_engineMode == LsfgEngineMode.FallbackExe)
            {
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    SyncToLosslessXmlSafe();
                    Notify();
                });
            }
        }

        // Zero-RAM startup license & version probe (does NOT LoadLibrary Lossless.dll until LSFG is actually activated)
        private void ProbeLicenseOnlyOnSta()
        {
            if (_disposed) return;

            string dir = DiscoverInstallDirectory();
            _installDir = dir ?? "";

            if (string.IsNullOrEmpty(dir))
            {
                _engineMode = LsfgEngineMode.NotFound;
                _dllVersion = "";
                _statusNote = "Лицензия Steam LSFG (AppID 993090) не найдена";
                Notify();
                return;
            }

            string licErr;
            if (!VerifySteamLicense(dir, out licErr))
            {
                _engineMode = LsfgEngineMode.LicenseMissing;
                _dllVersion = "";
                _statusNote = licErr;
                Notify();
                return;
            }

            string dllPath = Path.Combine(dir, "Lossless.dll");
            string exePath = Path.Combine(dir, "LosslessScaling.exe");
            if (File.Exists(dllPath))
            {
                Version ver = ReadFileVersion(dllPath);
                _dllVersion = ver != null ? (ver.Major + "." + ver.Minor + "." + ver.Build) : "";
                bool abiCompatible = (ver != null && ver.Major == 3 && ver.Minor == 2);
                _engineMode = abiCompatible ? LsfgEngineMode.NativeDll : LsfgEngineMode.FallbackExe;
                _statusNote = _s.LsfgEnabled
                    ? ("Лицензия Steam OK • Lossless.dll v" + _dllVersion + " (0 МБ до запуска)")
                    : "LSFG отключён в DeskLite";
                Notify();
                return;
            }
            if (File.Exists(exePath))
            {
                _engineMode = LsfgEngineMode.FallbackExe;
                _statusNote = "Лицензия Steam OK • режим через LosslessScaling.exe";
                Notify();
                return;
            }

            _engineMode = LsfgEngineMode.NotFound;
            _statusNote = "В папке не найден Lossless.dll";
            Notify();
        }

        // ==================== INITIALIZATION & STEAM AUTO-DISCOVERY (ON STA) ====================

        private void InitializeEngineOnSta()
        {
            if (_disposed) return;

            string dir = DiscoverInstallDirectory();
            _installDir = dir ?? "";

            if (string.IsNullOrEmpty(dir))
            {
                _engineMode = LsfgEngineMode.NotFound;
                _dllVersion = "";
                _statusNote = "Требуется лицензионная копия Lossless Scaling в Steam (AppID 993090)";
                Notify();
                return;
            }

            string licErr;
            if (!VerifySteamLicense(dir, out licErr))
            {
                _engineMode = LsfgEngineMode.LicenseMissing;
                _dllVersion = "";
                _statusNote = licErr;
                Notify();
                return;
            }

            if (!_s.LsfgEnabled)
            {
                _engineMode = File.Exists(Path.Combine(dir, "Lossless.dll"))
                    ? LsfgEngineMode.NativeDll
                    : LsfgEngineMode.FallbackExe;
                _statusNote = "LSFG отключён в DeskLite";
                Notify();
                return;
            }

            string dllPath = Path.Combine(dir, "Lossless.dll");
            string exePath = Path.Combine(dir, "LosslessScaling.exe");

            if (File.Exists(dllPath))
            {
                Version ver = ReadFileVersion(dllPath);
                _dllVersion = ver != null ? (ver.Major + "." + ver.Minor + "." + ver.Build) : "";

                // Native Cdecl ABI verified for v3.2.x; if Steam updates to 3.3+ or 4.x, auto-fallback to exe safely
                bool abiCompatible = (ver != null && ver.Major == 3 && ver.Minor == 2);
                if (abiCompatible && TryInitNativeDllOnSta(dir, dllPath))
                {
                    _engineMode = LsfgEngineMode.NativeDll;
                    _statusNote = "Лицензия Steam OK • Lossless.dll v" + _dllVersion;
                    ApplyCurrentSettingsToNativeOnSta();
                    Notify();
                    return;
                }
            }

            // Fallback mode: use official LosslessScaling.exe directly
            if (File.Exists(exePath))
            {
                _engineMode = LsfgEngineMode.FallbackExe;
                _statusNote = string.IsNullOrEmpty(_dllVersion)
                    ? "Лицензия Steam OK • режим через LosslessScaling.exe"
                    : ("Лицензия Steam OK • v" + _dllVersion + " (LosslessScaling.exe)");
                Notify();
                return;
            }

            _engineMode = LsfgEngineMode.NotFound;
            _statusNote = "В папке не найден Lossless.dll";
            Notify();
        }

        // Strict Steam license verification (AppID 993090):
        // Requires official Steam library layout + appmanifest_993090.acf with StateFlags=4 and LastOwner SteamID64,
        // plus official LosslessScaling.exe & Lossless.dll. Blocks standalone/pirated DLL copies.
        public static bool VerifySteamLicense(string installDir, out string error)
        {
            error = "";
            try
            {
                if (string.IsNullOrWhiteSpace(installDir) || !Directory.Exists(installDir))
                {
                    error = "Не найдена лицензионная копия Lossless Scaling в Steam (AppID 993090)";
                    return false;
                }
                if (!File.Exists(Path.Combine(installDir, "LosslessScaling.exe")) ||
                    !File.Exists(Path.Combine(installDir, "Lossless.dll")))
                {
                    error = "Отсутствуют оригинальные файлы Lossless Scaling (требуется полная установка из Steam)";
                    return false;
                }

                // Walk up from ...\steamapps\common\Lossless Scaling -> ...\steamapps\appmanifest_993090.acf
                DirectoryInfo di = new DirectoryInfo(installDir);
                DirectoryInfo commonDir = di.Parent;
                DirectoryInfo steamappsDir = commonDir != null ? commonDir.Parent : null;
                if (commonDir == null || steamappsDir == null ||
                    !string.Equals(commonDir.Name, "common", StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(steamappsDir.Name, "steamapps", StringComparison.OrdinalIgnoreCase))
                {
                    error = "Запуск заблокирован: Lossless Scaling должен быть установлен официально через Steam";
                    return false;
                }

                string manifestPath = Path.Combine(steamappsDir.FullName, "appmanifest_993090.acf");
                if (!File.Exists(manifestPath))
                {
                    error = "Не найдена лицензия Steam (отсутствует appmanifest_993090.acf). Купите Lossless Scaling в Steam.";
                    return false;
                }

                string acf = File.ReadAllText(manifestPath, Encoding.UTF8);
                bool hasAppId = Regex.IsMatch(acf, "\"appid\"\\s+\"993090\"", RegexOptions.IgnoreCase);
                bool hasState = Regex.IsMatch(acf, "\"StateFlags\"\\s+\"4\"", RegexOptions.IgnoreCase);
                Match ownerM = Regex.Match(acf, "\"LastOwner\"\\s+\"(\\d{10,})\"", RegexOptions.IgnoreCase);
                if (!hasAppId || !hasState || !ownerM.Success)
                {
                    error = "Лицензия Lossless Scaling в Steam не подтверждена (проверьте установку в Steam)";
                    return false;
                }
                return true;
            }
            catch
            {
                error = "Ошибка проверки лицензии Steam для Lossless Scaling";
                return false;
            }
        }

        private bool TryInitNativeDllOnSta(string dir, string dllPath)
        {
            try
            {
                if (_dllInitialized) return true;

                // Stop conflicting LosslessScaling.exe so DeskLite exclusively owns the hotkey & DXGI overlay
                StopExternalLosslessExe();

                SetDllDirectory(dir);
                if (_dllHandle == IntPtr.Zero)
                {
                    _dllHandle = LoadLibrary(dllPath);
                    if (_dllHandle == IntPtr.Zero) return false;
                }

                _fnInit = BindExport<InitDelegate>("Init");
                _fnUnInit = BindExport<UnInitDelegate>("UnInit");
                _fnActivate = BindExport<ActivateDelegate>("Activate");
                _fnApplySettings = BindExport<ApplySettingsDelegate>("ApplySettings");
                _fnGetAdapterNames = BindExport<GetNamesDelegate>("GetAdapterNames");
                _fnGetDisplayNames = BindExport<GetNamesDelegate>("GetDisplayNames");
                _fnGetDwmRefreshRate = BindExport<GetDwmRefreshRateDelegate>("GetDwmRefreshRate");
                _fnGetForegroundWindowEx = BindExport<GetForegroundWindowExDelegate>("GetForegroundWindowEx");
                _fnSetWindowsSettings = BindExport<SetWindowsSettingsDelegate>("SetWindowsSettings");

                if (_fnInit == null || _fnUnInit == null || _fnActivate == null || _fnApplySettings == null)
                    return false;

                // Keep CurrentDirectory pinned to Lossless Scaling folder permanently (just like stock LosslessScaling.exe)
                // so Lossless.dll's async render thread always finds config.ini ([fps_counter] show_captured = 1 & [lsfg])
                try { Environment.CurrentDirectory = dir; } catch { }
                try { if (_fnSetWindowsSettings != null) _fnSetWindowsSettings(0); } catch { }

                bool ok = _fnInit(_statusCb);

                if (!ok) return false;
                _dllInitialized = true;

                // Populate GPU adapters, displays & refresh rate
                try
                {
                    var adList = new List<string>();
                    if (_fnGetAdapterNames != null)
                    {
                        string raw = _fnGetAdapterNames() ?? "";
                        foreach (var part in raw.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
                        {
                            string t = part.Trim();
                            if (!string.IsNullOrEmpty(t)) adList.Add(t);
                        }
                    }
                    lock (_lock) { _adapters = adList; }
                }
                catch { }

                try
                {
                    var dispList = new List<string>();
                    if (_fnGetDisplayNames != null)
                    {
                        string raw = _fnGetDisplayNames() ?? "";
                        foreach (var part in raw.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
                        {
                            string t = part.Trim();
                            if (!string.IsNullOrEmpty(t)) dispList.Add(t);
                        }
                    }
                    lock (_lock) { _displays = dispList; }
                }
                catch { }

                try
                {
                    if (_fnGetDwmRefreshRate != null)
                    {
                        float hz = _fnGetDwmRefreshRate();
                        if (hz >= 24f && hz <= 600f) _dwmRefreshHz = hz;
                    }
                }
                catch { }

                return true;
            }
            catch
            {
                return false;
            }
        }

        private T BindExport<T>(string name) where T : class
        {
            if (_dllHandle == IntPtr.Zero) return null;
            IntPtr addr = GetProcAddress(_dllHandle, name);
            if (addr == IntPtr.Zero) return null;
            return Marshal.GetDelegateForFunctionPointer(addr, typeof(T)) as T;
        }

        private string DiscoverInstallDirectory()
        {
            var candidates = new List<string>();
            if (!string.IsNullOrWhiteSpace(_s.LsfgInstallPath))
                candidates.Add(_s.LsfgInstallPath.Trim());

            // 1) Read Steam installation path from Registry + parse libraryfolders.vdf
            var steamRoots = new List<string>();
            TryAddRegistrySteamPath(Registry.CurrentUser, @"Software\Valve\Steam", "SteamPath", steamRoots);
            TryAddRegistrySteamPath(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath", steamRoots);
            TryAddRegistrySteamPath(Registry.LocalMachine, @"SOFTWARE\Valve\Steam", "InstallPath", steamRoots);

            foreach (var root in steamRoots)
            {
                candidates.Add(Path.Combine(root, @"steamapps\common\Lossless Scaling"));
                string vdf = Path.Combine(root, @"steamapps\libraryfolders.vdf");
                if (File.Exists(vdf))
                {
                    try
                    {
                        string txt = File.ReadAllText(vdf, Encoding.UTF8);
                        foreach (Match m in Regex.Matches(txt, "\"path\"\\s+\"([^\"]+)\"", RegexOptions.IgnoreCase))
                        {
                            string lib = m.Groups[1].Value.Replace("\\\\", "\\");
                            candidates.Add(Path.Combine(lib, @"steamapps\common\Lossless Scaling"));
                        }
                    }
                    catch { }
                }
            }

            // 2) Common locations across all local fixed drives
            try
            {
                foreach (var drv in DriveInfo.GetDrives())
                {
                    if (drv.DriveType != DriveType.Fixed || !drv.IsReady) continue;
                    string r = drv.RootDirectory.FullName;
                    candidates.Add(Path.Combine(r, @"Steam\steamapps\common\Lossless Scaling"));
                    candidates.Add(Path.Combine(r, @"SteamLibrary\steamapps\common\Lossless Scaling"));
                    candidates.Add(Path.Combine(r, @"Program Files (x86)\Steam\steamapps\common\Lossless Scaling"));
                    candidates.Add(Path.Combine(r, @"Games\Steam\steamapps\common\Lossless Scaling"));
                }
            }
            catch { }

            foreach (var dir in candidates)
            {
                try
                {
                    if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir) &&
                        (File.Exists(Path.Combine(dir, "Lossless.dll")) || File.Exists(Path.Combine(dir, "LosslessScaling.exe"))))
                    {
                        if (!string.Equals(_s.LsfgInstallPath, dir, StringComparison.OrdinalIgnoreCase))
                        {
                            _s.LsfgInstallPath = dir;
                            _s.Save();
                        }
                        return dir;
                    }
                }
                catch { }
            }
            return null;
        }

        private static void TryAddRegistrySteamPath(RegistryKey hive, string subKey, string valName, List<string> target)
        {
            try
            {
                using (var rk = hive.OpenSubKey(subKey, false))
                {
                    if (rk == null) return;
                    string v = rk.GetValue(valName) as string;
                    if (!string.IsNullOrWhiteSpace(v))
                    {
                        v = v.Replace('/', '\\').Trim();
                        if (Directory.Exists(v) && !target.Contains(v))
                            target.Add(v);
                    }
                }
            }
            catch { }
        }

        private static Version ReadFileVersion(string path)
        {
            try
            {
                var vi = FileVersionInfo.GetVersionInfo(path);
                return new Version(vi.FileMajorPart, vi.FileMinorPart, vi.FileBuildPart, vi.FilePrivatePart);
            }
            catch { return null; }
        }

        private static void StopExternalLosslessExe()
        {
            try
            {
                foreach (var p in Process.GetProcessesByName("LosslessScaling"))
                {
                    try { p.CloseMainWindow(); if (!p.WaitForExit(600)) p.Kill(); } catch { }
                }
            }
            catch { }
        }

        // ==================== SETTINGS APPLICATION (ON STA) ====================

        private void ApplyCurrentSettingsToNativeOnSta()
        {
            if (!_dllInitialized || _fnApplySettings == null) return;
            try
            {
                int adCount, dispCount;
                lock (_lock) { adCount = _adapters.Count; dispCount = _displays.Count; }

                int scalingType = ClampInt(_s.LsfgScalingType, 0, 10);
                int scalingSubtype = 0;
                if (scalingType == 1) scalingSubtype = _s.LsfgPerformance ? 1 : 0; // LS1
                else if (scalingType == 2) scalingSubtype = 0; // FSR Original

                int fgType = ClampInt(_s.LsfgFrameGen, 0, 2); // 0=Off, 1=LSFG3, 2=LSFG2
                int fgSize = _s.LsfgPerformance ? 1 : 0;      // 0=Balanced, 1=Performance
                int fgMode = (fgType == 1)
                    ? ClampInt(_s.Lsfg3Mode, 0, 1)            // LSFG3: 0=Fixed, 1=Adaptive
                    : ClampInt(_s.LsfgMultiplier - 2, 0, 2);  // LSFG2: 0=X2, 1=X3, 2=X4

                float mult = Math.Max(2f, Math.Min(20f, (float)_s.LsfgMultiplier));
                float target = Math.Max(30f, Math.Min(360f, (float)_s.LsfgTargetFps));
                int flow = ClampInt(_s.LsfgFlowScale, 25, 100);
                int sharp = (scalingType == 1) ? 1 : ClampInt(_s.LsfgSharpness, 0, 10);
                int syncMode = ClampInt(_s.LsfgSyncMode, 0, 5);
                int maxLat = ClampInt(_s.LsfgMaxFrameLatency, 1, 10);
                int capApi = ClampInt(_s.LsfgCaptureApi, 0, 2);
                int qTarget = ClampInt(_s.LsfgQueueTarget, 0, 2);
                int gpuId = ClampInt(_s.LsfgGpuId, 0, Math.Max(0, adCount));
                int dispId = ClampInt(_s.LsfgDisplayId, 0, Math.Max(0, dispCount));

                _fnApplySettings(
                    0,                  // scalingMode: Auto
                    0,                  // scalingFitMode: AspectRatio
                    scalingType,        // scalingType
                    scalingSubtype,     // scalingSubtype
                    1.5f,               // scaleFactor
                    false,              // resizeBeforeScale
                    sharp,              // sharpness
                    false,              // vrs
                    fgType,             // frameGenerationType
                    fgSize,             // frameGenerationSize
                    fgMode,             // frameGenerationMode
                    mult,               // frameGenerationMultiplier
                    target,             // frameGenerationTarget
                    flow,               // frameGenerationFlowScale
                    _s.LsfgClipCursor,  // clipCursor
                    false,              // cursorSensitivity
                    _s.LsfgHideCursor,  // hideCursor
                    false,              // scaleCursor
                    syncMode,           // syncMode
                    maxLat,             // maxFrameLatency
                    _s.LsfgGsyncSupport,// gsyncSupport
                    _s.LsfgHdrSupport,  // hdrSupport
                    capApi,             // captureApi
                    qTarget,            // queueTarget
                    _s.LsfgDrawFps,     // drawFps
                    gpuId,              // gpuId
                    dispId,             // displayId
                    0, 0, 0, 0,         // captureOffsets
                    _s.LsfgMultiDisplay,// multiDisplayMode
                    0);                 // setupPhase
            }
            catch { }
        }

        // ==================== ACTIVATE / DEACTIVATE / COUNTDOWN ====================

        public void ToggleScalingOnForeground()
        {
            if (!_s.LsfgEnabled) return;

            if (_runStatus == LsfgRunStatus.Countdown)
            {
                CancelCountdown();
                Notify();
                return;
            }

            if (IsScalingActive)
            {
                DeactivateAsync();
                return;
            }

            if (_engineMode == LsfgEngineMode.FallbackExe)
            {
                TriggerFallbackToggle();
                return;
            }

            PostToSta(ActivateForegroundOnSta);
        }

        public void StartCountdownOrStop()
        {
            if (!_s.LsfgEnabled) return;

            if (IsScalingActive)
            {
                DeactivateAsync();
                return;
            }
            if (_runStatus == LsfgRunStatus.Countdown)
            {
                CancelCountdown();
                Notify();
                return;
            }

            if (_engineMode == LsfgEngineMode.FallbackExe)
            {
                TriggerFallbackToggle();
                return;
            }

            CancelCountdown();
            _countdownSec = 5;
            _runStatus = LsfgRunStatus.Countdown;
            _statusNote = "Переключитесь на окно игры (5 с)...";
            Notify();

            _countdownTimer = new System.Threading.Timer(_ =>
            {
                if (_disposed || _runStatus != LsfgRunStatus.Countdown)
                {
                    CancelCountdown();
                    return;
                }
                int rem = _countdownSec - 1;
                if (rem > 0)
                {
                    _countdownSec = rem;
                    _statusNote = "Переключитесь на окно игры (" + rem + " с)...";
                    Notify();
                }
                else
                {
                    CancelCountdown();
                    PostToSta(ActivateForegroundOnSta);
                }
            }, null, 1000, 1000);
        }

        public void DeactivateAsync()
        {
            CancelCountdown();
            PostToSta(DeactivateOnSta);
        }

        // Called directly by MonitorSwitcher before Alt+Esc force-minimize
        public bool ForceUnscaleIfActive()
        {
            if (_engineMode == LsfgEngineMode.NativeDll && _dllInitialized && IsScalingActive)
            {
                SendToSta(DeactivateOnSta);
                return true;
            }
            return false;
        }

        private void ActivateForegroundOnSta()
        {
            if (_disposed || !_s.LsfgEnabled) return;
            if (_engineMode != LsfgEngineMode.NativeDll || !_dllInitialized || _fnActivate == null)
            {
                InitializeEngineOnSta();
                if (!_dllInitialized || _fnActivate == null) return;
            }

            StopExternalLosslessExe();

            IntPtr target = NativeMethods.GetForegroundWindow();
            if (target == IntPtr.Zero)
            {
                try
                {
                    if (_fnGetForegroundWindowEx != null)
                        target = _fnGetForegroundWindowEx();
                }
                catch { }
            }

            if (target == IntPtr.Zero || IsBlockedTargetWindow(target))
            {
                _runStatus = LsfgRunStatus.Disabled;
                _activeTargetHwnd = IntPtr.Zero;
                _statusNote = "Выберите окно игры или видео перед активацией";
                Notify();
                return;
            }

            _activeTargetHwnd = target;
            _activeWindowTitle = NativeMethods.GetWindowTextStr(target);
            if (string.IsNullOrWhiteSpace(_activeWindowTitle)) _activeWindowTitle = "Окно";

            ApplyCurrentSettingsToNativeOnSta();

            // Keep CurrentDirectory pinned to Lossless Scaling dir so async render thread reads config.ini & draws FPS counter
            bool ok = false;
            try
            {
                if (!string.IsNullOrEmpty(_installDir))
                    Environment.CurrentDirectory = _installDir;
                ok = _fnActivate(target);
            }
            catch { ok = false; }

            if (!ok)
            {
                _runStatus = LsfgRunStatus.Disabled;
                _statusNote = "Не удалось активировать на окне «" + _activeWindowTitle + "»";
                Notify();
            }
        }

        private void DeactivateOnSta()
        {
            if (!_dllInitialized || _fnActivate == null)
            {
                _runStatus = LsfgRunStatus.Disabled;
                Notify();
                return;
            }
            try
            {
                _fnActivate(IntPtr.Zero);
            }
            catch { }
            _runStatus = LsfgRunStatus.Disabled;
            _activeTargetHwnd = IntPtr.Zero;
            _inW = _inH = _outW = _outH = 0;
            _statusNote = "Ядро Lossless.dll v" + _dllVersion + " готово (без Steam)";
            Notify();
        }

        private void OnNativeStatusChanged(
            int status,
            IntPtr hwnd,
            int inputWidth,
            int inputHeight,
            int outputWidth,
            int outputHeight,
            bool resized,
            float scaleFactor,
            int errorCode)
        {
            try
            {
                _lastErrorCode = errorCode;
                _inW = inputWidth;
                _inH = inputHeight;
                _outW = outputWidth;
                _outH = outputHeight;

                if (status == 2)
                {
                    if (hwnd != IntPtr.Zero && IsBlockedTargetWindow(hwnd))
                    {
                        // Never allow Lossless.dll to latch onto Desktop / Shell / Control Center
                        _statusNote = "Защита: захват системного окна отменён";
                        PostToSta(DeactivateOnSta);
                        return;
                    }
                    _runStatus = LsfgRunStatus.Enabled;
                    Interlocked.Exchange(ref _tempDisabledSinceTicks, 0);
                    if (inputWidth <= 0 || inputHeight <= 0)
                        Interlocked.CompareExchange(ref _zeroSizeSinceTicks, DateTime.UtcNow.Ticks, 0);
                    else
                        Interlocked.Exchange(ref _zeroSizeSinceTicks, 0);

                    if (hwnd != IntPtr.Zero)
                    {
                        _activeTargetHwnd = hwnd;
                        string title = NativeMethods.GetWindowTextStr(hwnd);
                        if (!string.IsNullOrWhiteSpace(title)) _activeWindowTitle = title;
                    }
                    _statusNote = "Активно • " + inputWidth + "×" + inputHeight + " → " + outputWidth + "×" + outputHeight;
                }
                else if (status == 1)
                {
                    _runStatus = LsfgRunStatus.TempDisabled;
                    Interlocked.CompareExchange(ref _tempDisabledSinceTicks, DateTime.UtcNow.Ticks, 0);
                    _statusNote = "Пауза (окно потеряло фокус)";
                }
                else
                {
                    _runStatus = LsfgRunStatus.Disabled;
                    Interlocked.Exchange(ref _tempDisabledSinceTicks, 0);
                    Interlocked.Exchange(ref _zeroSizeSinceTicks, 0);
                    if (errorCode != 0)
                        _statusNote = "Ошибка Lossless.dll (код " + errorCode + ")";
                    else
                        _statusNote = "Лицензия Steam OK • Lossless.dll v" + _dllVersion;
                }
                Notify();
            }
            catch { }
        }

        private void OnWatchdogTick(object state)
        {
            if (_disposed) return;

            // Every ~15s verify fallback WH_KEYBOARD_LL hook is still alive (kernel RegisterHotKey never drops)
            if ((++_watchdogTickCount % 10) == 0 && _s.LsfgEnabled && !_regHotkeyOk)
            {
                PostToHook(() => UpdateHotkeyHookOnHookThread(false));
            }

            if (!IsScalingActive || _engineMode != LsfgEngineMode.NativeDll) return;
            try
            {
                IntPtr target = _activeTargetHwnd;
                if (target == IntPtr.Zero || !NativeMethods.IsWindow(target) || NativeMethods.IsIconic(target) || IsBlockedTargetWindow(target))
                {
                    PostToSta(DeactivateOnSta);
                    return;
                }

                // If Win+D / desktop took foreground while scaling was active -> release DWM immediately
                IntPtr fg = NativeMethods.GetForegroundWindow();
                if (fg != IntPtr.Zero)
                {
                    string fgCls = NativeMethods.GetClassNameStr(fg);
                    if ((fgCls == "Progman" || fgCls == "WorkerW") && NativeMethods.IsIconic(target))
                    {
                        PostToSta(DeactivateOnSta);
                        return;
                    }
                }

                long nowTicks = DateTime.UtcNow.Ticks;
                long tdTicks = Interlocked.Read(ref _tempDisabledSinceTicks);
                if (_runStatus == LsfgRunStatus.TempDisabled && tdTicks > 0 &&
                    TimeSpan.FromTicks(nowTicks - tdTicks).TotalSeconds >= 30.0)
                {
                    PostToSta(DeactivateOnSta);
                    return;
                }

                // Do NOT kill scaling on inputWidth==0 callbacks (newer Lossless.dll builds often omit sizes in status callbacks)
                // Only deactivate above if the target window itself was actually closed or minimized.
            }
            catch { }
        }

        private static bool IsBlockedTargetWindow(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return true;
            uint pid;
            NativeMethods.GetWindowThreadProcessId(hwnd, out pid);
            if (pid == (uint)Process.GetCurrentProcess().Id) return true;
            if (NativeMethods.IsIconic(hwnd)) return true;

            string cls = NativeMethods.GetClassNameStr(hwnd);
            if (cls == "Progman" || cls == "WorkerW" || cls == "Shell_TrayWnd" ||
                cls == "Shell_SecondaryTrayWnd" || cls == "LosslessScaling" ||
                cls == "Windows.UI.Core.CoreWindow" || cls == "XamlExplorerHostIslandWindow" ||
                cls == "ControlCenterWindow" || cls == "Shell_InputSwitchTopLevelWindow" ||
                cls == "TaskListThumbnailWnd" || cls == "MultitaskingViewFrame" ||
                cls == "NotifyIconOverflowWindow" || cls == "TopLevelWindowForOverflowXamlIsland" ||
                cls == "Windows.UI.Input.InputSite.WindowClass")
                return true;

            NativeMethods.RECT r;
            if (NativeMethods.GetWindowRect(hwnd, out r))
            {
                if ((r.Right - r.Left) < 120 || (r.Bottom - r.Top) < 120)
                    return true;
            }
            return false;
        }

        private void CancelCountdown()
        {
            var t = Interlocked.Exchange(ref _countdownTimer, null);
            if (t != null) { try { t.Dispose(); } catch { } }
            _countdownSec = 0;
            if (_runStatus == LsfgRunStatus.Countdown)
                _runStatus = LsfgRunStatus.Disabled;
        }

        // ==================== FALLBACK MODE & SETTINGS.XML SYNC ====================

        private void TriggerFallbackToggle()
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    SyncToLosslessXmlSafe();
                    if (Process.GetProcessesByName("LosslessScaling").Length == 0 && !string.IsNullOrEmpty(_installDir))
                    {
                        string exe = Path.Combine(_installDir, "LosslessScaling.exe");
                        if (File.Exists(exe))
                        {
                            Process.Start(new ProcessStartInfo
                            {
                                FileName = exe,
                                WorkingDirectory = _installDir,
                                WindowStyle = ProcessWindowStyle.Minimized
                            });
                            Thread.Sleep(1500);
                        }
                    }
                    _statusNote = "Запущен LosslessScaling.exe (нажмите хоткей в игре)";
                    Notify();
                }
                catch { }
            });
        }

        public void SyncToLosslessXmlSafe()
        {
            try
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Lossless Scaling");
                Directory.CreateDirectory(dir);
                string xmlPath = Path.Combine(dir, "Settings.xml");
                if (!File.Exists(xmlPath)) return;

                string xml = File.ReadAllText(xmlPath, Encoding.UTF8);
                string fgName = _s.LsfgFrameGen == 1 ? "LSFG3" : (_s.LsfgFrameGen == 2 ? "LSFG2" : "Off");
                string fg3Mode = _s.Lsfg3Mode == 1 ? "ADAPTIVE" : "FIXED";
                string fg2Mode = _s.LsfgMultiplier >= 4 ? "X4" : (_s.LsfgMultiplier == 3 ? "X3" : "X2");
                string fgSize = _s.LsfgPerformance ? "PERFORMANCE" : "BALANCED";
                string[] syncNames = { "OFF", "DEFAULT", "VSYNC1", "VSYNC2", "VSYNC3", "VSYNC4" };
                string syncName = syncNames[ClampInt(_s.LsfgSyncMode, 0, syncNames.Length - 1)];
                string[] capNames = { "DXGI", "WGC", "GDI" };
                string capName = capNames[ClampInt(_s.LsfgCaptureApi, 0, capNames.Length - 1)];
                string[] scaleNames = { "Off", "LS1", "FSR", "NIS", "SGSR", "BicubicCAS", "Anime4K", "XBR", "SharpBilinear", "Integer", "Nearest" };
                string scaleName = scaleNames[ClampInt(_s.LsfgScalingType, 0, scaleNames.Length - 1)];

                xml = ReplaceXmlTag(xml, "FrameGeneration", fgName);
                xml = ReplaceXmlTag(xml, "LSFG3Mode1", fg3Mode);
                xml = ReplaceXmlTag(xml, "LSFG2Mode", fg2Mode);
                xml = ReplaceXmlTag(xml, "LSFG3Multiplier", _s.LsfgMultiplier.ToString(CultureInfo.InvariantCulture));
                xml = ReplaceXmlTag(xml, "LSFG3Target", _s.LsfgTargetFps.ToString(CultureInfo.InvariantCulture));
                xml = ReplaceXmlTag(xml, "LSFGFlowScale", _s.LsfgFlowScale.ToString(CultureInfo.InvariantCulture));
                xml = ReplaceXmlTag(xml, "LSFGSize", fgSize);
                xml = ReplaceXmlTag(xml, "ScalingType", scaleName);
                xml = ReplaceXmlTag(xml, "Sharpness", _s.LsfgSharpness.ToString(CultureInfo.InvariantCulture));
                xml = ReplaceXmlTag(xml, "SyncMode", syncName);
                xml = ReplaceXmlTag(xml, "MaxFrameLatency", _s.LsfgMaxFrameLatency.ToString(CultureInfo.InvariantCulture));
                xml = ReplaceXmlTag(xml, "CaptureApi", capName);
                xml = ReplaceXmlTag(xml, "QueueTarget", _s.LsfgQueueTarget.ToString(CultureInfo.InvariantCulture));
                xml = ReplaceXmlTag(xml, "PreferredGpuId", _s.LsfgGpuId.ToString(CultureInfo.InvariantCulture));
                xml = ReplaceXmlTag(xml, "OutputDisplayId", _s.LsfgDisplayId.ToString(CultureInfo.InvariantCulture));
                xml = ReplaceXmlTag(xml, "DrawFps", _s.LsfgDrawFps ? "true" : "false");
                xml = ReplaceXmlTag(xml, "ClipCursor", _s.LsfgClipCursor ? "true" : "false");
                xml = ReplaceXmlTag(xml, "HideCursor", _s.LsfgHideCursor ? "true" : "false");
                xml = ReplaceXmlTag(xml, "GsyncSupport", _s.LsfgGsyncSupport ? "true" : "false");
                xml = ReplaceXmlTag(xml, "HdrSupport", _s.LsfgHdrSupport ? "true" : "false");
                xml = ReplaceXmlTag(xml, "MultiDisplayMode", _s.LsfgMultiDisplay ? "true" : "false");

                File.WriteAllText(xmlPath, xml, new UTF8Encoding(false));
            }
            catch { }
        }

        private static string ReplaceXmlTag(string xml, string tag, string val)
        {
            return Regex.Replace(xml, "<" + tag + ">[^<]*</" + tag + ">", "<" + tag + ">" + val + "</" + tag + ">");
        }

        // ==================== HOTKEY HELPERS ====================

        public static bool GetHotkeyParams(LsfgHotkeyPreset preset, out uint mods, out uint vk)
        {
            mods = 0; vk = 0;
            switch (preset)
            {
                case LsfgHotkeyPreset.CtrlAltS:
                    mods = NativeMethods.MOD_CONTROL | NativeMethods.MOD_ALT | NativeMethods.MOD_NOREPEAT;
                    vk = (uint)Keys.S;
                    return true;
                case LsfgHotkeyPreset.CtrlShiftS:
                    mods = NativeMethods.MOD_CONTROL | NativeMethods.MOD_SHIFT | NativeMethods.MOD_NOREPEAT;
                    vk = (uint)Keys.S;
                    return true;
                case LsfgHotkeyPreset.AltF11:
                    mods = NativeMethods.MOD_ALT | NativeMethods.MOD_NOREPEAT;
                    vk = (uint)Keys.F11;
                    return true;
                case LsfgHotkeyPreset.F11:
                    mods = NativeMethods.MOD_NOREPEAT;
                    vk = (uint)Keys.F11;
                    return true;
                case LsfgHotkeyPreset.Off:
                default:
                    return false;
            }
        }

        public static string GetHotkeyShortName(LsfgHotkeyPreset preset)
        {
            switch (preset)
            {
                case LsfgHotkeyPreset.CtrlAltS: return "Ctrl+Alt+S";
                case LsfgHotkeyPreset.CtrlShiftS: return "Ctrl+Shift+S";
                case LsfgHotkeyPreset.AltF11: return "Alt+F11";
                case LsfgHotkeyPreset.F11: return "F11";
                default: return "Выкл";
            }
        }

        public string GetCompactSummary()
        {
            if (_s.LsfgFrameGen == 0)
            {
                string[] sc = { "Выкл", "LS1", "FSR", "NIS", "SGSR", "BCAS", "Anime4K", "xBR", "Sharp", "Integer", "Nearest" };
                return "Без FG • Масштаб: " + sc[ClampInt(_s.LsfgScalingType, 0, sc.Length - 1)];
            }
            string fg = _s.LsfgFrameGen == 1 ? "LSFG 3.1" : "LSFG 2.3";
            string mode = (_s.LsfgFrameGen == 1 && _s.Lsfg3Mode == 1)
                ? ("Адапт. " + _s.LsfgTargetFps + " FPS")
                : ("x" + _s.LsfgMultiplier);
            string perf = _s.LsfgPerformance ? " • Perf" : "";
            return fg + " • " + mode + " • Flow " + _s.LsfgFlowScale + "%" + perf;
        }

        private static int ClampInt(int v, int min, int max)
        {
            if (v < min) return min;
            if (v > max) return max;
            return v;
        }

        private void ShutdownNativeOnSta()
        {
            if (_dllInitialized)
            {
                try { if (_fnActivate != null) _fnActivate(IntPtr.Zero); } catch { }
                try { if (_fnUnInit != null) _fnUnInit(); } catch { }
                _dllInitialized = false;
            }
            _runStatus = LsfgRunStatus.Disabled;
        }

        private void Notify()
        {
            var cb = StateChanged;
            if (cb != null) { try { cb(); } catch { } }
        }

        public void Dispose()
        {
            _disposed = true;
            CancelCountdown();
            var wt = Interlocked.Exchange(ref _watchdogTimer, null);
            if (wt != null) { try { wt.Dispose(); } catch { } }
            try
            {
                if (_hookReady.WaitOne(300) && _hookCtrl != null && !_hookCtrl.IsDisposed && _hookCtrl.IsHandleCreated)
                {
                    _hookCtrl.BeginInvoke(new Action(() =>
                    {
                        UnhookKeyboardOnHookThread();
                        Application.ExitThread();
                    }));
                }
            }
            catch { }
            try { if (_hookThread != null && _hookThread.IsAlive) _hookThread.Join(600); } catch { }

            PostToSta(() =>
            {
                ShutdownNativeOnSta();
                Application.ExitThread();
            });
            try { if (_staThread != null && _staThread.IsAlive) _staThread.Join(1000); } catch { }
            // NEVER call FreeLibrary on Lossless.dll!
            // Lossless.dll keeps background worker/DXGI threads that crash with 0xC0000005 (Lossless.dll_unloaded)
            // if the DLL image is unmapped before process termination.
            lock (_lock)
            {
                _dllHandle = IntPtr.Zero;
            }
        }
    }
}
