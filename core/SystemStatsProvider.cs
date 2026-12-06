using System;
using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Text;
using System.Threading;

namespace DeskLite
{
    /// <summary>
    /// 100% user-mode system telemetry provider (ZERO kernel drivers / ZERO WinRing0).
    /// Safe for BattlEye, EasyAntiCheat, Rockstar/GTA5, RAGE MP & Majestic RP.
    /// Uses NVML (NVIDIA GPU), Win32 GetSystemTimes/GlobalMemoryStatusEx, and optional RTSS/Afterburner shared memory.
    /// </summary>
    public class SystemStatsProvider : IDisposable
    {
        private ulong _prevIdle, _prevKernel, _prevUser;
        private bool _hasPrevCpu;
        private bool _nvmlOk;
        private IntPtr _gpuHandle = IntPtr.Zero;
        private PerformanceCounter _diskCounter;
        private bool _diskCounterTried;
        private readonly byte[] _mahmNameBuf = new byte[260];
        private volatile bool _disposed;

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

            // Clean up any legacy WinRing0/R0DeskLite kernel driver left from older versions
            ThreadPool.QueueUserWorkItem(_ => CleanupLegacyKernelDriver());
            Update();
        }

        private static void CleanupLegacyKernelDriver()
        {
            try
            {
                string sysPath = System.IO.Path.Combine(AppSettings.DataDir, "DeskLite.sys");
                if (System.IO.File.Exists(sysPath))
                {
                    try
                    {
                        var p1 = Process.Start(new ProcessStartInfo { FileName = "sc.exe", Arguments = "stop R0DeskLite", CreateNoWindow = true, UseShellExecute = false });
                        if (p1 != null) p1.WaitForExit(1500);
                        var p2 = Process.Start(new ProcessStartInfo { FileName = "sc.exe", Arguments = "delete R0DeskLite", CreateNoWindow = true, UseShellExecute = false });
                        if (p2 != null) p2.WaitForExit(1500);
                    }
                    catch { }
                    try { System.IO.File.Delete(sysPath); } catch { }
                }
            }
            catch { }
        }

        public void Update()
        {
            if (_disposed) return;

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

            // Pure user-mode shared memory (RTSS / MSI Afterburner) if running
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

        private static bool SharedMemoryExists(string name)
        {
            IntPtr h = NativeMethods.OpenFileMapping(0x0004 /* FILE_MAP_READ */, false, name);
            if (h == IntPtr.Zero) return false;
            NativeMethods.CloseHandle(h);
            return true;
        }

        private int ReadRtssFps()
        {
            if (!SharedMemoryExists("RTSSSharedMemoryV2")) return 0;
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
            if (!SharedMemoryExists("MAHMSharedMemory")) return 0;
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

                    for (uint i = 0; i < numEntries; i++)
                    {
                        long off = hdrSize + (long)i * entrySize;
                        acc.ReadArray(off, _mahmNameBuf, 0, 260);
                        int zero = Array.IndexOf(_mahmNameBuf, (byte)0);
                        string name = Encoding.ASCII.GetString(_mahmNameBuf, 0, zero >= 0 ? zero : 260);
                        float val = acc.ReadSingle(off + 1300);
                        if (float.IsNaN(val) || float.IsInfinity(val) || val > 1e10f || val < 0f) continue;

                        if (name.Equals("Framerate", StringComparison.OrdinalIgnoreCase) && val > 0 && val < 2000)
                            mahmFps = (int)Math.Round(val);
                        else if (name.Equals("CPU temperature", StringComparison.OrdinalIgnoreCase) && val > 5 && val < 130)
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
