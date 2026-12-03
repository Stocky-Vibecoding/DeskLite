using System;
using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using LibreHardwareMonitor.Hardware;

namespace DeskLite
{
    public class SystemStatsProvider : IDisposable
    {
        private ulong _prevIdle, _prevKernel, _prevUser;
        private bool _hasPrevCpu;
        private bool _nvmlOk;
        private IntPtr _gpuHandle = IntPtr.Zero;
        private PerformanceCounter _diskCounter;
        private bool _diskCounterTried;

        // Autonomous LibreHardwareMonitor (MPL-2.0) — works without MSI Afterburner!
        private readonly object _lhmLock = new object();
        private Computer _lhmComputer;
        private volatile bool _lhmReady;
        private volatile bool _disposed;
        private DateTime _lastLhmPoll = DateTime.MinValue;

        public int Fps { get; private set; }
        public int CpuPercent { get; private set; }
        public int CpuTempC { get; private set; }
        public int GpuPercent { get; private set; }
        public int GpuTempC { get; private set; }
        public int GpuVramPercent { get; private set; }
        public int GpuPowerW { get; private set; }
        public bool HasGpu { get { return _nvmlOk || GpuTempC > 0 || GpuPercent > 0; } }
        public double RamUsedGb { get; private set; }
        public double RamTotalGb { get; private set; }
        public int RamPercent { get { return RamTotalGb > 0.1 ? Math.Max(0, Math.Min(100, (int)Math.Round(RamUsedGb / RamTotalGb * 100.0))) : 0; } }
        public int DiskPercent { get; private set; }

        public SystemStatsProvider()
        {
            try
            {
                if (NativeMethods.nvmlInit_v2() == 0 &&
                    NativeMethods.nvmlDeviceGetHandleByIndex_v2(0, out _gpuHandle) == 0)
                {
                    _nvmlOk = true;
                }
            }
            catch { _nvmlOk = false; }

            // Start LibreHardwareMonitor asynchronously so DeskLite launches instantaneously
            ThreadPool.QueueUserWorkItem(_ => InitLhmSafe());
            Update();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void InitLhmSafe()
        {
            try
            {
                if (_disposed) return;
                var comp = new Computer
                {
                    IsCpuEnabled = true,
                    IsGpuEnabled = !_nvmlOk,
                    IsMemoryEnabled = false,
                    IsMotherboardEnabled = false,
                    IsControllerEnabled = false,
                    IsNetworkEnabled = false,
                    IsStorageEnabled = false
                };
                comp.Open();
                lock (_lhmLock)
                {
                    if (_disposed)
                    {
                        try { comp.Close(); } catch { }
                        return;
                    }
                    _lhmComputer = comp;
                    _lhmReady = true;
                }
                PollLhmInternal();
            }
            catch { _lhmReady = false; }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void PollLhmInternal()
        {
            if (!_lhmReady || _disposed) return;
            lock (_lhmLock)
            {
                if (_lhmComputer == null || _disposed) return;
                try
                {
                    float bestCpuTemp = 0f;
                    int bestCpuPriority = -1;
                    float gpuTemp = 0f, gpuLoad = 0f, gpuPower = 0f, gpuMemUsed = 0f, gpuMemTotal = 0f;

                    foreach (var hw in _lhmComputer.Hardware)
                    {
                        hw.Update();
                        if (hw.HardwareType == HardwareType.Cpu)
                        {
                            foreach (var s in hw.Sensors)
                            {
                                if (s.SensorType != SensorType.Temperature || !s.Value.HasValue) continue;
                                float v = s.Value.Value;
                                if (v <= 5f || v >= 130f) continue;
                                string n = s.Name ?? "";
                                int prio = 1;
                                if (n.IndexOf("Tctl/Tdie", StringComparison.OrdinalIgnoreCase) >= 0) prio = 5;
                                else if (n.IndexOf("Package", StringComparison.OrdinalIgnoreCase) >= 0) prio = 4;
                                else if (n.IndexOf("Core Average", StringComparison.OrdinalIgnoreCase) >= 0) prio = 3;
                                else if (n.IndexOf("Core Max", StringComparison.OrdinalIgnoreCase) >= 0 || n.IndexOf("CCD", StringComparison.OrdinalIgnoreCase) >= 0) prio = 2;
                                if (prio > bestCpuPriority)
                                {
                                    bestCpuPriority = prio;
                                    bestCpuTemp = v;
                                }
                            }
                        }
                        else if (!_nvmlOk && (hw.HardwareType == HardwareType.GpuNvidia || hw.HardwareType == HardwareType.GpuAmd || hw.HardwareType == HardwareType.GpuIntel))
                        {
                            foreach (var s in hw.Sensors)
                            {
                                if (!s.Value.HasValue) continue;
                                float v = s.Value.Value;
                                string n = s.Name ?? "";
                                if (s.SensorType == SensorType.Temperature && n.IndexOf("Core", StringComparison.OrdinalIgnoreCase) >= 0 && v > 5f && v < 130f)
                                    gpuTemp = v;
                                else if (s.SensorType == SensorType.Load && n.IndexOf("Core", StringComparison.OrdinalIgnoreCase) >= 0 && v >= 0f && v <= 100f)
                                    gpuLoad = v;
                                else if (s.SensorType == SensorType.Power && v > 0f && v < 1000f)
                                    gpuPower = v;
                                else if (s.SensorType == SensorType.SmallData && n.IndexOf("Memory Used", StringComparison.OrdinalIgnoreCase) >= 0)
                                    gpuMemUsed = v;
                                else if (s.SensorType == SensorType.SmallData && n.IndexOf("Memory Total", StringComparison.OrdinalIgnoreCase) >= 0)
                                    gpuMemTotal = v;
                            }
                        }
                    }

                    if (bestCpuTemp > 5f)
                        CpuTempC = (int)Math.Round(bestCpuTemp);

                    if (!_nvmlOk)
                    {
                        if (gpuTemp > 5f) GpuTempC = (int)Math.Round(gpuTemp);
                        if (gpuLoad >= 0f) GpuPercent = (int)Math.Round(gpuLoad);
                        if (gpuPower > 0f) GpuPowerW = (int)Math.Round(gpuPower);
                        if (gpuMemTotal > 1f) GpuVramPercent = Math.Max(0, Math.Min(100, (int)Math.Round(gpuMemUsed / gpuMemTotal * 100f)));
                    }
                }
                catch { }
            }
        }

        public void Update()
        {
            NativeMethods.FILETIME idleFt, kernFt, userFt;
            if (NativeMethods.GetSystemTimes(out idleFt, out kernFt, out userFt))
            {
                ulong idle = ToUInt64(idleFt), kern = ToUInt64(kernFt), user = ToUInt64(userFt);
                if (_hasPrevCpu)
                {
                    ulong dIdle = idle - _prevIdle;
                    ulong dTotal = (kern - _prevKernel) + (user - _prevUser);
                    if (dTotal > 0)
                        CpuPercent = Math.Max(0, Math.Min(100, (int)Math.Round((1.0 - (double)dIdle / dTotal) * 100.0)));
                }
                _prevIdle = idle; _prevKernel = kern; _prevUser = user;
                _hasPrevCpu = true;
            }

            var mem = new NativeMethods.MEMORYSTATUSEX();
            if (NativeMethods.GlobalMemoryStatusEx(mem))
            {
                RamTotalGb = mem.ullTotalPhys / (1024.0 * 1024.0 * 1024.0);
                RamUsedGb = (mem.ullTotalPhys - mem.ullAvailPhys) / (1024.0 * 1024.0 * 1024.0);
            }

            if (_nvmlOk && _gpuHandle != IntPtr.Zero)
            {
                try
                {
                    NativeMethods.NvmlUtilization util;
                    if (NativeMethods.nvmlDeviceGetUtilizationRates(_gpuHandle, out util) == 0)
                        GpuPercent = (int)util.gpu;
                    uint temp;
                    if (NativeMethods.nvmlDeviceGetTemperature(_gpuHandle, 0, out temp) == 0)
                        GpuTempC = (int)temp;
                    NativeMethods.NvmlMemory vram;
                    if (NativeMethods.nvmlDeviceGetMemoryInfo(_gpuHandle, out vram) == 0 && vram.total > 0)
                        GpuVramPercent = Math.Max(0, Math.Min(100, (int)Math.Round((double)vram.used / vram.total * 100.0)));
                    uint mw;
                    if (NativeMethods.nvmlDeviceGetPowerUsage(_gpuHandle, out mw) == 0)
                        GpuPowerW = (int)Math.Round(mw / 1000.0);
                }
                catch { }
            }

            // Poll LibreHardwareMonitor every ~1.8s in background (zero MSI Afterburner dependency)
            if (_lhmReady && (DateTime.UtcNow - _lastLhmPoll).TotalMilliseconds >= 1800)
            {
                _lastLhmPoll = DateTime.UtcNow;
                ThreadPool.QueueUserWorkItem(_ => PollLhmInternal());
            }

            // Optional silent fallback for FPS if user happens to run RTSS/Afterburner
            int fpsFromRtss = ReadRtssFps();
            int fpsFromMahm = ReadMahmMetrics();
            Fps = fpsFromRtss > 0 ? fpsFromRtss : fpsFromMahm;

            UpdateDiskPercent();
        }

        private void UpdateDiskPercent()
        {
            try
            {
                if (!_diskCounterTried)
                {
                    _diskCounterTried = true;
                    ThreadPool.QueueUserWorkItem(_ =>
                    {
                        try
                        {
                            var pc = new PerformanceCounter("PhysicalDisk", "% Disk Time", "_Total", true);
                            pc.NextValue();
                            _diskCounter = pc;
                        }
                        catch { _diskCounter = null; }
                    });
                }
                else if (_diskCounter != null)
                {
                    float v = _diskCounter.NextValue();
                    if (!float.IsNaN(v) && !float.IsInfinity(v))
                        DiskPercent = Math.Max(0, Math.Min(100, (int)Math.Round(v)));
                }
            }
            catch { _diskCounter = null; }
        }

        private int ReadRtssFps()
        {
            try
            {
                using (var mmf = MemoryMappedFile.OpenExisting("RTSSSharedMemoryV2", MemoryMappedFileRights.Read))
                using (var acc = mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read))
                {
                    uint sig = acc.ReadUInt32(0);
                    if (sig != 0x52545353) return 0;
                    uint entrySize = acc.ReadUInt32(8);
                    uint arrOff = acc.ReadUInt32(12);
                    uint arrSize = acc.ReadUInt32(16);
                    if (entrySize < 284 || arrSize == 0 || arrSize > 256) return 0;

                    IntPtr fg = NativeMethods.GetForegroundWindow();
                    uint fgPid = 0;
                    if (fg != IntPtr.Zero) NativeMethods.GetWindowThreadProcessId(fg, out fgPid);

                    uint nowTick = unchecked((uint)Environment.TickCount);
                    int bestFps = 0;
                    int fgFps = 0;

                    for (uint i = 0; i < arrSize; i++)
                    {
                        long off = arrOff + (long)i * entrySize;
                        uint pid = acc.ReadUInt32(off);
                        if (pid == 0) continue;

                        uint t0 = acc.ReadUInt32(off + 268);
                        uint t1 = acc.ReadUInt32(off + 272);
                        uint frames = acc.ReadUInt32(off + 276);
                        uint frameTimeUs = acc.ReadUInt32(off + 280);

                        uint age = unchecked(nowTick - t1);
                        if (age > 3500) continue;

                        int fps = 0;
                        if (t1 > t0 && frames > 0)
                            fps = (int)Math.Round(1000.0 * frames / (t1 - t0));
                        else if (frameTimeUs > 0)
                            fps = (int)Math.Round(1000000.0 / frameTimeUs);

                        if (fps > 0 && fps < 2000)
                        {
                            if (pid == fgPid) fgFps = fps;
                            if (fps > bestFps) bestFps = fps;
                        }
                    }
                    return fgFps > 0 ? fgFps : bestFps;
                }
            }
            catch { return 0; }
        }

        private int ReadMahmMetrics()
        {
            int mahmFps = 0;
            try
            {
                using (var mmf = MemoryMappedFile.OpenExisting("MAHMSharedMemory", MemoryMappedFileRights.Read))
                using (var acc = mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read))
                {
                    uint sig = acc.ReadUInt32(0);
                    if (sig != 0x4D41484D) return 0;
                    uint hdrSize = acc.ReadUInt32(8);
                    uint numEntries = acc.ReadUInt32(12);
                    uint entrySize = acc.ReadUInt32(16);
                    if (entrySize < 1304 || numEntries == 0 || numEntries > 256) return 0;

                    byte[] nameBuf = new byte[260];
                    for (uint i = 0; i < numEntries; i++)
                    {
                        long off = hdrSize + (long)i * entrySize;
                        acc.ReadArray(off, nameBuf, 0, 260);
                        int zero = Array.IndexOf(nameBuf, (byte)0);
                        string name = Encoding.ASCII.GetString(nameBuf, 0, zero >= 0 ? zero : 260);
                        float val = acc.ReadSingle(off + 1300);
                        if (float.IsNaN(val) || float.IsInfinity(val) || val > 1e10f || val < 0f) continue;

                        if (name.Equals("Framerate", StringComparison.OrdinalIgnoreCase) && val > 0 && val < 2000)
                            mahmFps = (int)Math.Round(val);
                        else if (CpuTempC <= 0 && name.Equals("CPU temperature", StringComparison.OrdinalIgnoreCase) && val > 5 && val < 130)
                            CpuTempC = (int)Math.Round(val);
                    }
                }
            }
            catch { }
            return mahmFps;
        }

        private static ulong ToUInt64(NativeMethods.FILETIME ft)
        {
            return ((ulong)ft.dwHighDateTime << 32) | ft.dwLowDateTime;
        }

        public void Dispose()
        {
            _disposed = true;
            lock (_lhmLock)
            {
                if (_lhmComputer != null)
                {
                    try { _lhmComputer.Close(); } catch { }
                    _lhmComputer = null;
                }
                _lhmReady = false;
            }
            if (_diskCounter != null)
            {
                try { _diskCounter.Dispose(); } catch { }
                _diskCounter = null;
            }
            if (_nvmlOk)
            {
                try { NativeMethods.nvmlShutdown(); } catch { }
                _nvmlOk = false;
            }
        }
    }
}
