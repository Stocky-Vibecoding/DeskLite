using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace DeskLite.Modules.Lsfg
{
    /// <summary>
    /// Free built-in FlyHigh Neural Frame Generation engine (Apache-2.0 runtime + FlyHighFG model).
    /// Automatically activates when Steam Lossless Scaling license (AppID 993090) is not found.
    /// Zero RAM/VRAM footprint while idle: creates FhEngine/FhSession strictly on Start and frees them on Stop.
    /// </summary>
    internal sealed class FlyHighFreeEngine : IDisposable
    {
        private const int WS_EX_TOPMOST = 0x00000008;
        private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;
        private const uint LWA_ALPHA = 0x00000002;
        private const uint SRCCOPY = 0x00CC0020;
        private const uint DIB_RGB_COLORS = 0;

        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAPINFOHEADER
        {
            public uint biSize;
            public int biWidth;
            public int biHeight;
            public ushort biPlanes;
            public ushort biBitCount;
            public uint biCompression;
            public uint biSizeImage;
            public int biXPelsPerMeter;
            public int biYPelsPerMeter;
            public uint biClrUsed;
            public uint biClrImportant;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint dwAffinity);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint crKey, byte bAlpha, uint dwFlags);

        [DllImport("user32.dll")]
        private static extern bool GetClientRect(IntPtr hWnd, out NativeMethods.RECT lpRect);

        [DllImport("user32.dll")]
        private static extern bool ClientToScreen(IntPtr hWnd, ref NativeMethods.POINT lpPoint);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFOHEADER pbmi, uint iUsage, out IntPtr ppvBits, IntPtr hSection, uint dwOffset);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern bool BitBlt(IntPtr hdcDest, int nXDest, int nYDest, int nWidth, int nHeight, IntPtr hdcSrc, int nXSrc, int nYSrc, uint dwRop);

        [DllImport("winmm.dll")]
        private static extern uint timeBeginPeriod(uint uPeriod);

        [DllImport("winmm.dll")]
        private static extern uint timeEndPeriod(uint uPeriod);

        private sealed class FlyHighOverlayForm : Form
        {
            public FlyHighOverlayForm()
            {
                FormBorderStyle = FormBorderStyle.None;
                ShowInTaskbar = false;
                TopMost = true;
                StartPosition = FormStartPosition.Manual;
                SetStyle(ControlStyles.Opaque | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint, true);
            }

            protected override bool ShowWithoutActivation { get { return true; } }

            protected override CreateParams CreateParams
            {
                get
                {
                    var cp = base.CreateParams;
                    cp.ExStyle |= WS_EX_TOPMOST | NativeMethods.WS_EX_LAYERED |
                                  NativeMethods.WS_EX_TRANSPARENT | NativeMethods.WS_EX_NOACTIVATE |
                                  NativeMethods.WS_EX_TOOLWINDOW;
                    return cp;
                }
            }

            protected override void OnHandleCreated(EventArgs e)
            {
                base.OnHandleCreated(e);
                try { SetLayeredWindowAttributes(Handle, 0, 255, LWA_ALPHA); } catch { }
                try { SetWindowDisplayAffinity(Handle, WDA_EXCLUDEFROMCAPTURE); } catch { }
            }

            protected override void OnPaintBackground(PaintEventArgs e) { }
        }

        public event Action StateChanged;

        private readonly AppSettings _s;
        private Thread _worker;
        private volatile bool _running;
        private volatile bool _countdown;
        private volatile int _countdownSec;
        private volatile string _statusNote = "Готов к запуску (0 МБ VRAM)";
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

        public int Multiplier { get { return _multiplier; } set { _multiplier = Math.Max(2, Math.Min(4, value)); } }
        public int RepairMode { get { return _repairMode; } set { _repairMode = Math.Max(0, Math.Min(2, value)); } }
        public bool KeepStatic { get { return _keepStatic; } set { _keepStatic = value; } }
        public int QualityK { get { return _qualityK; } set { _qualityK = Math.Max(1, Math.Min(2, value)); } }
        public bool DrawFps { get { return _drawFps; } set { _drawFps = value; } }

        public FlyHighFreeEngine(AppSettings settings)
        {
            _s = settings;
        }

        private void Notify()
        {
            var cb = StateChanged;
            if (cb != null) { try { cb(); } catch { } }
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

            string loadErr;
            if (!FlyHighRuntime.EnsureLoaded(out loadErr))
            {
                _statusNote = loadErr;
                Notify();
                return;
            }

            _targetTitle = NativeMethods.GetWindowTextStr(targetHwnd);
            if (string.IsNullOrWhiteSpace(_targetTitle)) _targetTitle = "Окно";
            _running = true;
            _statusNote = "Запуск FlyHigh Neural FG...";
            Notify();

            _worker = new Thread(() => WorkerLoop(targetHwnd))
            {
                IsBackground = true,
                Name = "DeskLite-FlyHighFree",
                Priority = ThreadPriority.AboveNormal
            };
            _worker.SetApartmentState(ApartmentState.STA);
            _worker.Start();
        }

        public void Stop()
        {
            _countdown = false;
            bool wasRunning = _running;
            _running = false;
            var t = _worker;
            if (t != null && t.IsAlive && Thread.CurrentThread != t)
            {
                try { t.Join(1800); } catch { }
            }
            _worker = null;
            _baseFps = 0;
            _outFps = 0;
            _targetTitle = "";
            if (wasRunning)
            {
                _statusNote = "Остановлен (0 МБ VRAM)";
                Notify();
            }
        }

        private void WorkerLoop(IntPtr targetHwnd)
        {
            timeBeginPeriod(1);
            IntPtr engine = IntPtr.Zero;
            IntPtr model = IntPtr.Zero;
            IntPtr session = IntPtr.Zero;
            IntPtr pTuneCache = IntPtr.Zero;
            IntPtr pDxc = IntPtr.Zero;
            IntPtr pModels = IntPtr.Zero;

            FlyHighOverlayForm overlay = null;
            IntPtr capDc = IntPtr.Zero, capBmp = IntPtr.Zero, capOld = IntPtr.Zero, capBits = IntPtr.Zero;
            IntPtr outDc = IntPtr.Zero, outBmp = IntPtr.Zero, outOld = IntPtr.Zero, outBits = IntPtr.Zero;
            IntPtr rgbaStaging = IntPtr.Zero;
            int[] swapBuf = null;
            int curW = 0, curH = 0;

            try
            {
                Directory.CreateDirectory(FlyHighRuntime.TuneCacheDir);
                pTuneCache = FlyHighRuntime.AllocUtf8(FlyHighRuntime.TuneCacheDir);
                pDxc = FlyHighRuntime.AllocUtf8(FlyHighRuntime.RuntimeDir);
                pModels = FlyHighRuntime.AllocUtf8(FlyHighRuntime.ModelsDir);

                var eo = FlyHighRuntime.fh_engine_options_default();
                eo.Backend = 1;         // Prefer Vulkan (NVIDIA tc-f16 Tensor Cores)
                eo.TensorCores = 1;
                eo.Autotune = 1;
                eo.CompactMemory = 1;   // ~190 MB VRAM instead of 512 MB
                eo.TuneCache = pTuneCache;
                eo.DxcPath = pDxc;

                engine = FlyHighRuntime.fh_engine_create(ref eo);
                if (engine == IntPtr.Zero)
                {
                    // Fallback to Auto (DX12 / portable) if Vulkan unavailable
                    eo.Backend = 0;
                    engine = FlyHighRuntime.fh_engine_create(ref eo);
                }
                if (engine == IntPtr.Zero)
                {
                    _statusNote = "Ошибка GPU FlyHigh: " + FlyHighRuntime.GetLastErrorText();
                    _running = false;
                    Notify();
                    return;
                }

                _gpuInfo = FlyHighRuntime.ReadEngineInfoSummary(engine);

                model = FlyHighRuntime.fh_model_load(pModels);
                if (model == IntPtr.Zero)
                {
                    _statusNote = "Ошибка модели FlyHighFG: " + FlyHighRuntime.GetLastErrorText();
                    _running = false;
                    Notify();
                    return;
                }

                overlay = new FlyHighOverlayForm();
                var dummyHandle = overlay.Handle;

                int slotA = 0, slotB = 1, slotOut = 0;
                int currSlot = 0;
                bool hasPrev = false;

                var sw = Stopwatch.StartNew();
                double lastRealMs = sw.Elapsed.TotalMilliseconds;
                double smoothedInterval = 20.0;
                double statStart = lastRealMs;
                int baseCount = 0, outCount = 0;
                long prevQuickHash = 0;

                _statusNote = "Активен • " + _targetTitle + (string.IsNullOrEmpty(_gpuInfo) ? "" : (" (" + _gpuInfo + ")"));
                Notify();

                while (_running && !_disposed)
                {
                    Application.DoEvents();
                    if (!NativeMethods.IsWindow(targetHwnd)) break;
                    if (NativeMethods.IsIconic(targetHwnd) || NativeMethods.GetForegroundWindow() != targetHwnd)
                    {
                        if (overlay.Visible) overlay.Hide();
                        Thread.Sleep(40);
                        continue;
                    }

                    NativeMethods.RECT rc;
                    if (!GetClientRect(targetHwnd, out rc)) { Thread.Sleep(20); continue; }
                    int w = rc.Right - rc.Left;
                    int h = rc.Bottom - rc.Top;
                    if (w < 64 || h < 64) { Thread.Sleep(20); continue; }

                    var pt = new NativeMethods.POINT { X = rc.Left, Y = rc.Top };
                    ClientToScreen(targetHwnd, ref pt);

                    if (overlay.Left != pt.X || overlay.Top != pt.Y || overlay.Width != w || overlay.Height != h)
                        overlay.SetBounds(pt.X, pt.Y, w, h);
                    if (!overlay.Visible)
                        overlay.Show();

                    // Recreate session & DIB buffers on resolution change
                    if (session == IntPtr.Zero || w != curW || h != curH)
                    {
                        if (session != IntPtr.Zero) { FlyHighRuntime.fh_session_destroy(session); session = IntPtr.Zero; }
                        FreeGdi(ref capDc, ref capBmp, ref capOld);
                        FreeGdi(ref outDc, ref outBmp, ref outOld);
                        if (rgbaStaging != IntPtr.Zero) { Marshal.FreeHGlobal(rgbaStaging); rgbaStaging = IntPtr.Zero; }

                        var so = FlyHighRuntime.fh_session_options_default((uint)w, (uint)h);
                        so.K = (uint)_qualityK;
                        so.Repair = (uint)_repairMode;
                        so.KeepStatic = _keepStatic ? 1u : 0u;
                        so.FastRender = 1;
                        so.LinearT = 1;
                        session = FlyHighRuntime.fh_session_create(engine, model, ref so);
                        if (session == IntPtr.Zero)
                        {
                            _statusNote = "Ошибка сессии FlyHigh: " + FlyHighRuntime.GetLastErrorText();
                            break;
                        }
                        slotA = FlyHighRuntime.fh_session_add_input(session);
                        slotB = FlyHighRuntime.fh_session_add_input(session);
                        slotOut = FlyHighRuntime.fh_session_add_output(session);

                        IntPtr scrDc = NativeMethods.GetDC(IntPtr.Zero);
                        AllocDib(scrDc, w, h, out capDc, out capBmp, out capOld, out capBits);
                        AllocDib(scrDc, w, h, out outDc, out outBmp, out outOld, out outBits);
                        NativeMethods.ReleaseDC(IntPtr.Zero, scrDc);

                        rgbaStaging = Marshal.AllocHGlobal(w * h * 4);
                        swapBuf = new int[w * h];
                        curW = w; curH = h;
                        hasPrev = false;
                    }

                    // Capture target client region directly from DWM desktop DC (overlay excluded via WDA_EXCLUDEFROMCAPTURE)
                    IntPtr deskDc = NativeMethods.GetDC(IntPtr.Zero);
                    BitBlt(capDc, 0, 0, w, h, deskDc, pt.X, pt.Y, SRCCOPY);
                    NativeMethods.ReleaseDC(IntPtr.Zero, deskDc);

                    // Fast 64-sample hash to detect new game frames (avoids duplicating identical frames)
                    long qHash = ComputeQuickHash(capBits, w * h);
                    if (hasPrev && qHash == prevQuickHash)
                    {
                        Thread.Sleep(2);
                        continue;
                    }
                    prevQuickHash = qHash;

                    double nowMs = sw.Elapsed.TotalMilliseconds;
                    double dt = nowMs - lastRealMs;
                    if (dt > 2.0 && dt < 250.0)
                        smoothedInterval = smoothedInterval * 0.8 + dt * 0.2;
                    lastRealMs = nowMs;
                    baseCount++;

                    // Upload BGRA -> RGBA into FlyHigh input slot
                    uint targetSlot = (uint)(currSlot == 0 ? slotA : slotB);
                    uint prevSlot = (uint)(currSlot == 0 ? slotB : slotA);
                    SwapBgraRgba(capBits, rgbaStaging, swapBuf);
                    FlyHighRuntime.fh_session_write_rgba(session, targetSlot, rgbaStaging, (UIntPtr)(w * h * 4));

                    int mult = Math.Max(2, Math.Min(4, _multiplier));
                    if (hasPrev)
                    {
                        if (FlyHighRuntime.fh_session_pair(session, prevSlot, targetSlot) == 0)
                        {
                            double stepMs = Math.Max(3.0, smoothedInterval / mult);
                            for (int k = 1; k < mult && _running; k++)
                            {
                                float phase = (float)k / mult;
                                if (FlyHighRuntime.fh_session_mid(session, phase, (uint)slotOut) == 0)
                                {
                                    FlyHighRuntime.fh_session_read_rgba(session, (uint)slotOut, rgbaStaging, (UIntPtr)(w * h * 4));
                                    SwapBgraRgba(rgbaStaging, outBits, swapBuf);
                                    PresentDib(overlay.Handle, outDc, w, h);
                                    outCount++;

                                    double due = lastRealMs + stepMs * k;
                                    int rem = (int)(due - sw.Elapsed.TotalMilliseconds);
                                    if (rem > 1 && rem < 30) Thread.Sleep(rem);
                                }
                            }
                        }
                    }

                    // Present real captured frame
                    PresentDib(overlay.Handle, capDc, w, h);
                    outCount++;
                    currSlot = 1 - currSlot;
                    hasPrev = true;

                    double statElapsed = sw.Elapsed.TotalMilliseconds - statStart;
                    if (statElapsed >= 600.0)
                    {
                        double sec = statElapsed / 1000.0;
                        _baseFps = (int)Math.Round(baseCount / sec);
                        _outFps = (int)Math.Round(outCount / sec);
                        baseCount = 0; outCount = 0;
                        statStart = sw.Elapsed.TotalMilliseconds;
                        Notify();
                    }
                }
            }
            catch (Exception ex)
            {
                _statusNote = "Ошибка FlyHigh: " + ex.Message;
            }
            finally
            {
                try { if (overlay != null && !overlay.IsDisposed) { overlay.Hide(); overlay.Close(); overlay.Dispose(); } } catch { }
                FreeGdi(ref capDc, ref capBmp, ref capOld);
                FreeGdi(ref outDc, ref outBmp, ref outOld);
                if (rgbaStaging != IntPtr.Zero) { Marshal.FreeHGlobal(rgbaStaging); }
                if (session != IntPtr.Zero) { try { FlyHighRuntime.fh_session_destroy(session); } catch { } }
                if (model != IntPtr.Zero) { try { FlyHighRuntime.fh_model_destroy(model); } catch { } }
                if (engine != IntPtr.Zero) { try { FlyHighRuntime.fh_engine_destroy(engine); } catch { } }
                if (pTuneCache != IntPtr.Zero) Marshal.FreeHGlobal(pTuneCache);
                if (pDxc != IntPtr.Zero) Marshal.FreeHGlobal(pDxc);
                if (pModels != IntPtr.Zero) Marshal.FreeHGlobal(pModels);
                timeEndPeriod(1);
                _running = false;
                _baseFps = 0;
                _outFps = 0;
                Notify();
            }
        }

        private void PresentDib(IntPtr overlayHwnd, IntPtr srcDc, int w, int h)
        {
            if (_drawFps && _outFps > 0)
            {
                try
                {
                    using (var g = Graphics.FromHdc(srcDc))
                    {
                        string txt = _baseFps + " / " + _outFps + " FPS";
                        Color acc = Color.FromArgb(118, 224, 92);
                        try { acc = ColorTranslator.FromHtml(string.IsNullOrWhiteSpace(_s.AppAccentHex) ? "#76E05C" : _s.AppAccentHex); } catch { }
                        using (var bg = new SolidBrush(Color.FromArgb(185, 11, 13, 17)))
                        using (var fg = new SolidBrush(acc))
                        using (var f = new Font("Consolas", 11f, FontStyle.Bold))
                        {
                            var sz = g.MeasureString(txt, f);
                            g.FillRectangle(bg, 10, 10, sz.Width + 12, sz.Height + 6);
                            g.DrawString(txt, f, fg, 16, 13);
                        }
                    }
                }
                catch { }
            }
            IntPtr dstDc = NativeMethods.GetDC(overlayHwnd);
            if (dstDc != IntPtr.Zero)
            {
                BitBlt(dstDc, 0, 0, w, h, srcDc, 0, 0, SRCCOPY);
                NativeMethods.ReleaseDC(overlayHwnd, dstDc);
            }
        }

        private static void AllocDib(IntPtr refDc, int w, int h, out IntPtr memDc, out IntPtr hBmp, out IntPtr oldObj, out IntPtr bits)
        {
            memDc = NativeMethods.CreateCompatibleDC(refDc);
            var bmi = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf(typeof(BITMAPINFOHEADER)),
                biWidth = w,
                biHeight = -h, // top-down DIB
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0
            };
            hBmp = CreateDIBSection(memDc, ref bmi, DIB_RGB_COLORS, out bits, IntPtr.Zero, 0);
            oldObj = NativeMethods.SelectObject(memDc, hBmp);
        }

        private static void FreeGdi(ref IntPtr memDc, ref IntPtr hBmp, ref IntPtr oldObj)
        {
            if (memDc != IntPtr.Zero)
            {
                if (oldObj != IntPtr.Zero) { NativeMethods.SelectObject(memDc, oldObj); oldObj = IntPtr.Zero; }
                NativeMethods.DeleteDC(memDc);
                memDc = IntPtr.Zero;
            }
            if (hBmp != IntPtr.Zero) { NativeMethods.DeleteObject(hBmp); hBmp = IntPtr.Zero; }
        }

        private static long ComputeQuickHash(IntPtr bits, int pixelCount)
        {
            long h = 1469598103934665603L;
            int step = Math.Max(1, pixelCount / 64);
            for (int i = 0; i < pixelCount; i += step)
            {
                int px = Marshal.ReadInt32(bits, i * 4);
                h ^= px;
                h *= 1099511628211L;
            }
            return h;
        }

        private static void SwapBgraRgba(IntPtr src, IntPtr dst, int[] buf)
        {
            int n = buf.Length;
            Marshal.Copy(src, buf, 0, n);
            for (int i = 0; i < n; i++)
            {
                int p = buf[i];
                buf[i] = (int)(((uint)p & 0xFF00FF00u) | (((uint)p & 0x00FF0000u) >> 16) | (((uint)p & 0x000000FFu) << 16));
            }
            Marshal.Copy(buf, 0, dst, n);
        }

        public void Dispose()
        {
            _disposed = true;
            Stop();
        }
    }
}
