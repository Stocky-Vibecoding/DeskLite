using System;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace DeskLite.Modules.Lsfg
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct FhEngineOptions
    {
        public uint Backend;        // 0=Auto, 1=Vulkan, 2=DX12
        public uint TensorCores;    // 1=cooperative-matrix kernels on NVIDIA Vulkan
        public uint Autotune;       // 1=autotune kernels per shape
        public IntPtr Adapter;      // UTF-8 string or IntPtr.Zero
        public uint Precision;      // 0=Auto (f16), 1=f16, 2=f32
        public IntPtr TuneCache;    // UTF-8 path or IntPtr.Zero
        public uint CompactMemory;  // 1=small allocator blocks (~190 MB vs 512 MB)
        public IntPtr DxcPath;      // UTF-8 path to dxcompiler.dll dir or IntPtr.Zero
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct FhSessionOptions
    {
        public uint Width;
        public uint Height;
        public uint InternalW;
        public uint InternalH;
        public uint K;                // 1..3 (default 1)
        public uint Repair;           // 0=off, 1=safe, 2=aggressive
        public uint Render;           // 0=model, 1=bilinear, 2=bicubic
        public uint KeepStatic;       // 1=static HUD protection
        public uint StaticFrames;     // default 8
        public uint StaticTolerance;  // default 4
        public uint FastRender;       // 1=cheaper per generated frame
        public uint LinearT;          // 1=with fast_render: linear phase scaling
        public uint KeepMaps;         // 0/1
        public uint ProtectionMask;   // 0/1
        public IntPtr Tune;           // IntPtr.Zero
    }

    /// <summary>
    /// Shared FlyHigh v0.8.2 runtime manager stored in %LOCALAPPDATA%\DeskLite\flyhigh\.
    /// Used by both the free FlyHigh Neural FG backend and DeskLite-Pro FrameGen Hybrid (zero duplication).
    /// </summary>
    internal static class FlyHighRuntime
    {
        public const string RUNTIME_VERSION = "0.8.2";
        private static readonly string[] _urlParts = new[] { "https://", "github.com/", "getflyhigh/", "flyhigh-engine/", "releases/download/v", RUNTIME_VERSION, "/flyhigh-v", RUNTIME_VERSION, "-windows-x86_64.zip" };
        public static string DownloadUrl { get { return string.Concat(_urlParts); } }

        private const uint LOAD_WITH_ALTERED_SEARCH_PATH = 0x00000008;

        private static readonly object _sync = new object();
        private static IntPtr _hDll = IntPtr.Zero;
        private static volatile bool _downloading;
        private static volatile int _downloadPct;
        private static volatile string _downloadStatus = "";
        private static volatile string _cachedGpuInfo = "";

        public static string RuntimeDir { get { return Path.Combine(AppSettings.DataDir, "flyhigh"); } }
        public static string DllPath { get { return Path.Combine(RuntimeDir, "flyhigh.dll"); } }
        public static string ModelsDir { get { return Path.Combine(RuntimeDir, "models"); } }
        public static string TuneCacheDir { get { return Path.Combine(RuntimeDir, "tune_cache"); } }

        public static bool IsDownloading { get { return _downloading; } }
        public static int DownloadPercent { get { return _downloadPct; } }
        public static string DownloadStatus { get { return _downloadStatus; } }
        public static string CachedGpuInfo { get { return _cachedGpuInfo; } }

        public static bool IsInstalled()
        {
            return File.Exists(DllPath) &&
                   File.Exists(Path.Combine(ModelsDir, "flyhighfg.bin")) &&
                   File.Exists(Path.Combine(ModelsDir, "flyhighfg.json")) &&
                   File.Exists(Path.Combine(ModelsDir, "graph.json"));
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibraryExW(string lpFileName, IntPtr hFile, uint dwFlags);

        [DllImport("flyhigh.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr fh_last_error();

        [DllImport("flyhigh.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern FhEngineOptions fh_engine_options_default();

        [DllImport("flyhigh.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr fh_engine_create(ref FhEngineOptions options);

        [DllImport("flyhigh.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern void fh_engine_destroy(IntPtr engine);

        [DllImport("flyhigh.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern int fh_engine_info(IntPtr engine, byte[] buf, UIntPtr cap);

        [DllImport("flyhigh.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr fh_model_load(IntPtr dirUtf8);

        [DllImport("flyhigh.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern void fh_model_destroy(IntPtr model);

        [DllImport("flyhigh.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern FhSessionOptions fh_session_options_default(uint width, uint height);

        [DllImport("flyhigh.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr fh_session_create(IntPtr engine, IntPtr model, ref FhSessionOptions options);

        [DllImport("flyhigh.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern void fh_session_destroy(IntPtr session);

        [DllImport("flyhigh.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern int fh_session_add_input(IntPtr session);

        [DllImport("flyhigh.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern int fh_session_add_output(IntPtr session);

        [DllImport("flyhigh.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern int fh_session_write_rgba(IntPtr session, uint slot, IntPtr rgba, UIntPtr len);

        [DllImport("flyhigh.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern int fh_session_pair(IntPtr session, uint a, uint b);

        [DllImport("flyhigh.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern int fh_session_mid(IntPtr session, float t, uint outSlot);

        [DllImport("flyhigh.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern int fh_session_read_rgba(IntPtr session, uint slot, IntPtr buf, UIntPtr cap);

        [DllImport("flyhigh.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern int fh_session_warm_up(IntPtr session);

        public static string GetLastErrorText()
        {
            try
            {
                IntPtr p = fh_last_error();
                if (p == IntPtr.Zero) return "";
                int len = 0;
                while (len < 1024 && Marshal.ReadByte(p, len) != 0) len++;
                if (len == 0) return "";
                byte[] buf = new byte[len];
                Marshal.Copy(p, buf, 0, len);
                return Encoding.UTF8.GetString(buf);
            }
            catch { return ""; }
        }

        public static IntPtr AllocUtf8(string s)
        {
            if (string.IsNullOrEmpty(s)) return IntPtr.Zero;
            byte[] bytes = Encoding.UTF8.GetBytes(s);
            IntPtr p = Marshal.AllocHGlobal(bytes.Length + 1);
            Marshal.Copy(bytes, 0, p, bytes.Length);
            Marshal.WriteByte(p, bytes.Length, 0);
            return p;
        }

        public static bool EnsureLoaded(out string error)
        {
            error = "";
            lock (_sync)
            {
                if (_hDll != IntPtr.Zero) return true;
                if (!IsInstalled())
                {
                    error = "Рантайм FlyHigh v" + RUNTIME_VERSION + " не установлен";
                    return false;
                }
                _hDll = LoadLibraryExW(DllPath, IntPtr.Zero, LOAD_WITH_ALTERED_SEARCH_PATH);
                if (_hDll == IntPtr.Zero)
                {
                    error = "Не удалось загрузить flyhigh.dll (Win32 err=" + Marshal.GetLastWin32Error() + ")";
                    return false;
                }
                return true;
            }
        }

        public static string ReadEngineInfoSummary(IntPtr engine)
        {
            if (engine == IntPtr.Zero) return "";
            try
            {
                byte[] buf = new byte[1024];
                int n = fh_engine_info(engine, buf, (UIntPtr)buf.Length);
                if (n <= 0) return "";
                string raw = Encoding.UTF8.GetString(buf, 0, Math.Min(n, buf.Length));
                string name = ExtractJsonStr(raw, "name");
                string cls = ExtractJsonStr(raw, "class");
                bool tc = raw.IndexOf("\"tensor_cores\":true", StringComparison.OrdinalIgnoreCase) >= 0;
                string summary = string.IsNullOrEmpty(name) ? raw : (name + " • " + cls + (tc ? " (Tensor Cores)" : ""));
                _cachedGpuInfo = summary;
                return summary;
            }
            catch { return ""; }
        }

        private static string ExtractJsonStr(string json, string key)
        {
            string tok = "\"" + key + "\":\"";
            int i = json.IndexOf(tok, StringComparison.OrdinalIgnoreCase);
            if (i < 0) return "";
            i += tok.Length;
            int e = json.IndexOf('"', i);
            return e > i ? json.Substring(i, e - i) : "";
        }

        public static void EnsureDownloadedAsync(Action onProgress, Action<bool, string> onComplete)
        {
            if (IsInstalled())
            {
                if (onComplete != null) onComplete(true, "FlyHigh v" + RUNTIME_VERSION + " готов");
                return;
            }
            lock (_sync)
            {
                if (_downloading) return;
                _downloading = true;
                _downloadPct = 0;
                _downloadStatus = "Подключение к GitHub (FlyHigh v" + RUNTIME_VERSION + ")...";
            }
            if (onProgress != null) onProgress();

            ThreadPool.QueueUserWorkItem(_ =>
            {
                string tmpZip = Path.Combine(Path.GetTempPath(), "desklite_flyhigh_" + RUNTIME_VERSION + ".zip");
                try
                {
                    try { ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12 | (SecurityProtocolType)3072 | (SecurityProtocolType)12288; } catch { }
                    Directory.CreateDirectory(RuntimeDir);
                    Directory.CreateDirectory(ModelsDir);
                    Directory.CreateDirectory(TuneCacheDir);

                    var req = (HttpWebRequest)WebRequest.Create(DownloadUrl);
                    req.UserAgent = "DeskLite/2.3";
                    req.Timeout = 30000;
                    req.ReadWriteTimeout = 30000;

                    using (var resp = (HttpWebResponse)req.GetResponse())
                    {
                        long total = resp.ContentLength;
                        long readTotal = 0;
                        int lastPct = -1;
                        using (var src = resp.GetResponseStream())
                        using (var dst = new FileStream(tmpZip, FileMode.Create, FileAccess.Write, FileShare.None))
                        {
                            byte[] buf = new byte[65536];
                            int n;
                            while ((n = src.Read(buf, 0, buf.Length)) > 0)
                            {
                                dst.Write(buf, 0, n);
                                readTotal += n;
                                int pct = total > 0 ? (int)Math.Min(92, (readTotal * 92L) / total) : 50;
                                if (pct != lastPct)
                                {
                                    lastPct = pct;
                                    _downloadPct = pct;
                                    _downloadStatus = string.Format("Скачивание FlyHigh v{0}: {1:F1} МБ ({2}%)",
                                        RUNTIME_VERSION, readTotal / (1024.0 * 1024.0), pct);
                                    if (onProgress != null) onProgress();
                                }
                            }
                        }
                    }

                    _downloadPct = 94;
                    _downloadStatus = "Распаковка рантайма в AppData\\Local\\DeskLite\\flyhigh...";
                    if (onProgress != null) onProgress();

                    using (var zip = ZipFile.OpenRead(tmpZip))
                    {
                        foreach (var entry in zip.Entries)
                        {
                            if (string.IsNullOrEmpty(entry.Name)) continue;
                            string norm = entry.FullName.Replace('\\', '/');
                            string dstPath = null;
                            if (norm.EndsWith("/lib/flyhigh.dll", StringComparison.OrdinalIgnoreCase))
                                dstPath = Path.Combine(RuntimeDir, "flyhigh.dll");
                            else if (norm.EndsWith("/lib/dxcompiler.dll", StringComparison.OrdinalIgnoreCase))
                                dstPath = Path.Combine(RuntimeDir, "dxcompiler.dll");
                            else if (norm.EndsWith("/lib/dxil.dll", StringComparison.OrdinalIgnoreCase))
                                dstPath = Path.Combine(RuntimeDir, "dxil.dll");
                            else if (norm.EndsWith("/include/flyhigh.h", StringComparison.OrdinalIgnoreCase))
                                dstPath = Path.Combine(RuntimeDir, "flyhigh.h");
                            else if (norm.IndexOf("/models/", StringComparison.OrdinalIgnoreCase) >= 0)
                                dstPath = Path.Combine(ModelsDir, entry.Name);

                            if (dstPath != null)
                                entry.ExtractToFile(dstPath, true);
                        }
                    }

                    try { File.Delete(tmpZip); } catch { }

                    bool ok = IsInstalled();
                    _downloadPct = ok ? 100 : 0;
                    _downloadStatus = ok ? ("FlyHigh v" + RUNTIME_VERSION + " установлен") : "Архив не содержит flyhigh.dll / модели";
                    _downloading = false;
                    if (onProgress != null) onProgress();
                    if (onComplete != null) onComplete(ok, _downloadStatus);
                }
                catch (Exception ex)
                {
                    try { if (File.Exists(tmpZip)) File.Delete(tmpZip); } catch { }
                    _downloadPct = 0;
                    _downloadStatus = "Ошибка загрузки FlyHigh: " + ex.Message;
                    _downloading = false;
                    if (onProgress != null) onProgress();
                    if (onComplete != null) onComplete(false, _downloadStatus);
                }
            });
        }
    }
}