using System;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace DeskLite.Modules.Lsfg
{
    /// <summary>
    /// Free built-in FlyHigh Neural Frame Generation engine powered by native C++20 DeskLiteFlyHigh.dll:
    ///   - 100% GPU-to-GPU pipeline: WGC D3D11 zero-copy -> FlyHigh Vulkan tc-f16 -> Vulkan/D3D12 GPU-Interop -> DX12 Flip-Model overlay.
    ///   - Zero RAM/VRAM footprint while idle: DeskLiteFlyHigh.dll & D3D12/Vulkan are only initialized on first Start.
    /// </summary>
    internal sealed class FlyHighFreeEngine : IDisposable
    {
        private const uint LOAD_WITH_ALTERED_SEARCH_PATH = 0x00000008;

        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        private struct DlfhConfig
        {
            public int Multiplier;
            public int QualityK;
            public int RepairMode;
            public int KeepStatic;
            public int DrawFps;
            public int Vsync;
            public int AllowTearing;
            public float AccentR;
            public float AccentG;
            public float AccentB;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        private struct DlfhStats
        {
            public int Active;
            public int Paused;
            public int GpuInterop;
            public int Width;
            public int Height;
            public float BaseFps;
            public float OutFps;
            public float GpuMs;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 128)]
            public byte[] GpuInfo;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 256)]
            public byte[] LastError;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibraryExW(string lpLibFileName, IntPtr hFile, uint dwFlags);

        [DllImport("DeskLiteFlyHigh.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr dlfh_create();

        [DllImport("DeskLiteFlyHigh.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern void dlfh_destroy(IntPtr ctx);

        [DllImport("DeskLiteFlyHigh.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int dlfh_start(IntPtr ctx, IntPtr targetHwnd, ref DlfhConfig cfg);

        [DllImport("DeskLiteFlyHigh.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern void dlfh_stop(IntPtr ctx);

        [DllImport("DeskLiteFlyHigh.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern void dlfh_update_config(IntPtr ctx, ref DlfhConfig cfg);

        [DllImport("DeskLiteFlyHigh.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int dlfh_get_stats(IntPtr ctx, out DlfhStats outStats);

        public event Action StateChanged;

        private readonly AppSettings _s;
        private readonly string _moduleDir;
        private readonly object _nativeLock = new object();

        private IntPtr _dllHandle;
        private IntPtr _ctx;
        private Timer _pollTimer;

        private volatile bool _running;
        private volatile bool _countdown;
        private volatile int _countdownSec;
        private volatile string _statusNote = "Готов к запуску (100% GPU • 0 МБ VRAM)";
        private volatile string _targetTitle = "";
        private volatile string _gpuInfo = "";
        private volatile int _baseFps;
        private volatile int _outFps;
        private volatile int _multiplier = 2;
        private volatile int _repairMode = 1;       // 0=off, 1=safe, 2=aggressive
        private volatile bool _keepStatic = true;
        private volatile int _qualityK = 1;         // 1=fast, 2=high
        private volatile bool _drawFps = true;
        private volatile bool _disposed;

        public bool IsActive { get { return _running; } }
        public bool IsCountingDown { get { return _countdown; } }
        public int CountdownSec { get { return _countdownSec; } }
        public string StatusNote { get { return _statusNote; } }
        public string TargetTitle { get { return _targetTitle; } }
        public string GpuInfo { get { return string.IsNullOrEmpty(_gpuInfo) ? FlyHighRuntime.CachedGpuInfo : _gpuInfo; } }
        public int BaseFps { get { return _baseFps; } }
        public int OutFps { get { return _outFps; } }

        public int Multiplier { get { return _multiplier; } set { _multiplier = Math.Max(2, Math.Min(4, value)); PushLiveConfig(); } }
        public int RepairMode { get { return _repairMode; } set { _repairMode = Math.Max(0, Math.Min(2, value)); PushLiveConfig(); } }
        public bool KeepStatic { get { return _keepStatic; } set { _keepStatic = value; PushLiveConfig(); } }
        public int QualityK { get { return _qualityK; } set { _qualityK = Math.Max(1, Math.Min(2, value)); PushLiveConfig(); } }
        public bool DrawFps { get { return _drawFps; } set { _drawFps = value; PushLiveConfig(); } }

        public FlyHighFreeEngine(AppSettings settings, string moduleDir)
        {
            _s = settings;
            _moduleDir = moduleDir ?? "";
        }

        private void Notify()
        {
            var cb = StateChanged;
            if (cb != null) { try { cb(); } catch { } }
        }

        private bool EnsureNativeReady(out string err)
        {
            err = "";
            lock (_nativeLock)
            {
                if (_ctx != IntPtr.Zero) return true;

                string dllPath = Path.Combine(_moduleDir, "DeskLiteFlyHigh.dll");
                if (!File.Exists(dllPath))
                {
                    err = "Не найден DeskLiteFlyHigh.dll — обновите модуль Генерации кадров";
                    return false;
                }

                if (_dllHandle == IntPtr.Zero)
                {
                    _dllHandle = LoadLibraryExW(dllPath, IntPtr.Zero, LOAD_WITH_ALTERED_SEARCH_PATH);
                    if (_dllHandle == IntPtr.Zero)
                    {
                        err = "Не удалось загрузить DeskLiteFlyHigh.dll (Win32=" + Marshal.GetLastWin32Error() + ")";
                        return false;
                    }
                }

                try
                {
                    _ctx = dlfh_create();
                    if (_ctx == IntPtr.Zero)
                    {
                        err = "dlfh_create() вернул NULL";
                        return false;
                    }
                    return true;
                }
                catch (Exception ex)
                {
                    err = "Ошибка инициализации DeskLiteFlyHigh.dll: " + ex.Message;
                    return false;
                }
            }
        }

        private DlfhConfig BuildConfig()
        {
            float ar = 0.46f, ag = 0.88f, ab = 0.36f;
            try
            {
                string hex = (_s != null && !string.IsNullOrWhiteSpace(_s.AppAccentHex)) ? _s.AppAccentHex.Trim() : "#76E05C";
                var c = ColorTranslator.FromHtml(hex);
                ar = c.R / 255f;
                ag = c.G / 255f;
                ab = c.B / 255f;
            }
            catch { }

            return new DlfhConfig
            {
                Multiplier = _multiplier,
                QualityK = _qualityK,
                RepairMode = _repairMode,
                KeepStatic = _keepStatic ? 1 : 0,
                DrawFps = _drawFps ? 1 : 0,
                Vsync = (_s != null && _s.LsfgSyncMode == 2) ? 1 : 0,
                AllowTearing = 1,
                AccentR = ar,
                AccentG = ag,
                AccentB = ab
            };
        }

        public void PushLiveConfig()
        {
            lock (_nativeLock)
            {
                if (_ctx == IntPtr.Zero || !_running) return;
                try
                {
                    var cfg = BuildConfig();
                    dlfh_update_config(_ctx, ref cfg);
                }
                catch { }
            }
        }

        public void ToggleOnForeground()
        {
            if (_running || _countdown)
            {
                Stop();
                return;
            }
            IntPtr fg = NativeMethods.GetForegroundWindow();
            StartOnWindow(fg);
        }

        public void StartCountdownOrStop()
        {
            if (_running) { Stop(); return; }
            if (_countdown) { _countdown = false; _statusNote = "Отменено"; Notify(); return; }

            if (!FlyHighRuntime.IsInstalled())
            {
                _statusNote = "Загрузка FlyHigh v" + FlyHighRuntime.RUNTIME_VERSION + "...";
                Notify();
                FlyHighRuntime.EnsureDownloadedAsync(Notify, (ok, msg) =>
                {
                    _statusNote = msg;
                    Notify();
                });
                return;
            }

            _countdown = true;
            _countdownSec = 3;
            _statusNote = "Переключитесь на окно игры (3 с)...";
            Notify();

            ThreadPool.QueueUserWorkItem(_ =>
            {
                for (int s = 3; s > 0; s--)
                {
                    if (!_countdown || _disposed) return;
                    _countdownSec = s;
                    _statusNote = "Переключитесь на окно игры (" + s + " с)...";
                    Notify();
                    Thread.Sleep(1000);
                }
                if (!_countdown || _disposed) return;
                _countdown = false;
                IntPtr fg = NativeMethods.GetForegroundWindow();
                StartOnWindow(fg);
            });
        }

        public void StartOnWindow(IntPtr targetHwnd)
        {
            Stop();
            if (_disposed) return;

            if (targetHwnd == IntPtr.Zero || !NativeMethods.IsWindow(targetHwnd))
            {
                _statusNote = "Выберите окно игры или видео перед запуском";
                Notify();
                return;
            }

            string cls = NativeMethods.GetClassNameStr(targetHwnd);
            if (cls == "Progman" || cls == "WorkerW" || cls == "Shell_TrayWnd")
            {
                _statusNote = "Выберите окно игры (рабочий стол не поддерживается)";
                Notify();
                return;
            }

            if (!FlyHighRuntime.IsInstalled())
            {
                _statusNote = "Сначала скачайте рантайм FlyHigh v" + FlyHighRuntime.RUNTIME_VERSION;
                Notify();
                return;
            }

            string nativeErr;
            if (!EnsureNativeReady(out nativeErr))
            {
                _statusNote = nativeErr;
                Notify();
                return;
            }

            _targetTitle = NativeMethods.GetWindowTextStr(targetHwnd);
            if (string.IsNullOrWhiteSpace(_targetTitle)) _targetTitle = "Окно";

            var cfg = BuildConfig();
            int ok = 0;
            lock (_nativeLock)
            {
                if (_ctx != IntPtr.Zero)
                    ok = dlfh_start(_ctx, targetHwnd, ref cfg);
            }

            if (ok == 0)
            {
                _statusNote = "Не удалось запустить FlyHigh на этом окне";
                Notify();
                return;
            }

            _running = true;
            _statusNote = "Запуск FlyHigh Neural FG (GPU-Interop)...";
            StartPollTimer();
            Notify();
        }

        public void Stop()
        {
            _countdown = false;
            StopPollTimer();
            bool wasRunning = _running;
            _running = false;

            lock (_nativeLock)
            {
                if (_ctx != IntPtr.Zero)
                {
                    try { dlfh_stop(_ctx); } catch { }
                }
            }

            _baseFps = 0;
            _outFps = 0;
            _targetTitle = "";
            if (wasRunning)
            {
                _statusNote = "Остановлен (0 МБ VRAM)";
                Notify();
            }
        }

        private void StartPollTimer()
        {
            StopPollTimer();
            _pollTimer = new Timer(_ => PollStats(), null, 350, 500);
        }

        private void StopPollTimer()
        {
            var t = Interlocked.Exchange(ref _pollTimer, null);
            if (t != null) { try { t.Dispose(); } catch { } }
        }

        private void PollStats()
        {
            if (!_running || _disposed) return;

            DlfhStats st;
            int ok = 0;
            lock (_nativeLock)
            {
                if (_ctx == IntPtr.Zero) return;
                try { ok = dlfh_get_stats(_ctx, out st); }
                catch { return; }
            }
            if (ok == 0) return;

            string err = BytesToUtf8(st.LastError);
            string info = BytesToUtf8(st.GpuInfo);
            if (!string.IsNullOrEmpty(info)) _gpuInfo = info;

            if (st.Active == 0)
            {
                if (!string.IsNullOrEmpty(err))
                {
                    _running = false;
                    StopPollTimer();
                    _baseFps = 0;
                    _outFps = 0;
                    _statusNote = "Ошибка FlyHigh: " + err;
                    Notify();
                }
                return;
            }

            _baseFps = (int)Math.Round(st.BaseFps);
            _outFps = (int)Math.Round(st.OutFps);
            string modeLabel = st.GpuInterop != 0 ? "100% GPU" : "Hybrid";
            _statusNote = st.Paused != 0
                ? ("Пауза (окно не в фокусе) • " + _targetTitle)
                : ("Активен ×" + _multiplier + " (" + modeLabel + ") • " + _baseFps + " → " + _outFps + " FPS • " + st.GpuMs.ToString("0.0") + " мс");
            Notify();
        }

        private static string BytesToUtf8(byte[] data)
        {
            if (data == null || data.Length == 0) return "";
            int n = Array.IndexOf(data, (byte)0);
            if (n < 0) n = data.Length;
            if (n == 0) return "";
            return Encoding.UTF8.GetString(data, 0, n).Trim();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Stop();
            lock (_nativeLock)
            {
                if (_ctx != IntPtr.Zero)
                {
                    try { dlfh_destroy(_ctx); } catch { }
                    _ctx = IntPtr.Zero;
                }
            }
        }
    }
}
