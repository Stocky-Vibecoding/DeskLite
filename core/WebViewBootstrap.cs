using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;

namespace DeskLite
{
    public static class WebViewBootstrap
    {
        private static bool _initialized;
        private static bool _nativeLoaded;
        private static readonly object _sync = new object();

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibrary(string lpFileName);

        public static string BinDir
        {
            get
            {
                string d = Path.Combine(AppSettings.DataDir, "bin");
                Directory.CreateDirectory(d);
                return d;
            }
        }

        public static string WebViewUserDataDir
        {
            get
            {
                string d = Path.Combine(AppSettings.DataDir, "webview2_data");
                Directory.CreateDirectory(d);
                return d;
            }
        }

        public static void RegisterAssemblyResolver()
        {
            lock (_sync)
            {
                if (_initialized) return;
                _initialized = true;
                AppDomain.CurrentDomain.AssemblyResolve += OnAssemblyResolve;
            }
        }

        private static Assembly OnAssemblyResolve(object sender, ResolveEventArgs args)
        {
            try
            {
                string simpleName = new AssemblyName(args.Name).Name;
                string resName = null;
                if (string.Equals(simpleName, "Microsoft.Web.WebView2.Core", StringComparison.OrdinalIgnoreCase))
                    resName = "Microsoft.Web.WebView2.Core.dll";
                else if (string.Equals(simpleName, "Microsoft.Web.WebView2.WinForms", StringComparison.OrdinalIgnoreCase))
                    resName = "Microsoft.Web.WebView2.WinForms.dll";
                else if (string.Equals(simpleName, "LibreHardwareMonitorLib", StringComparison.OrdinalIgnoreCase))
                    resName = "LibreHardwareMonitorLib.dll";
                else if (string.Equals(simpleName, "HidSharp", StringComparison.OrdinalIgnoreCase))
                    resName = "HidSharp.dll";

                if (resName == null) return null;

                var asm = Assembly.GetExecutingAssembly();
                using (var s = asm.GetManifestResourceStream(resName))
                {
                    if (s == null) return null;
                    byte[] raw = new byte[s.Length];
                    int off = 0;
                    while (off < raw.Length)
                    {
                        int n = s.Read(raw, off, raw.Length - off);
                        if (n <= 0) break;
                        off += n;
                    }
                    return Assembly.Load(raw);
                }
            }
            catch
            {
                return null;
            }
        }

        public static bool EnsureNativeLoader()
        {
            lock (_sync)
            {
                if (_nativeLoaded) return true;
                try
                {
                    string dst = Path.Combine(BinDir, "WebView2Loader.dll");
                    var asm = Assembly.GetExecutingAssembly();
                    using (var s = asm.GetManifestResourceStream("WebView2Loader.dll"))
                    {
                        if (s != null)
                        {
                            bool needWrite = !File.Exists(dst);
                            if (!needWrite)
                            {
                                try { needWrite = (new FileInfo(dst).Length != s.Length); }
                                catch { needWrite = true; }
                            }
                            if (needWrite)
                            {
                                using (var fs = new FileStream(dst, FileMode.Create, FileAccess.Write, FileShare.Read))
                                    s.CopyTo(fs);
                            }
                        }
                    }

                    if (File.Exists(dst))
                    {
                        // Pre-load WebView2Loader.dll by full path so P/Invoke resolves it
                        // without calling SetDllDirectory (which would interfere with Lossless.dll).
                        IntPtr h = LoadLibrary(dst);
                        if (h != IntPtr.Zero)
                        {
                            _nativeLoaded = true;
                            return true;
                        }
                    }
                }
                catch { }
                return false;
            }
        }

        public static string LoadEmbeddedHtml()
        {
            try
            {
                var asm = Assembly.GetExecutingAssembly();
                using (var s = asm.GetManifestResourceStream("webui.html"))
                {
                    if (s == null) return null;
                    using (var sr = new StreamReader(s, System.Text.Encoding.UTF8))
                        return sr.ReadToEnd();
                }
            }
            catch
            {
                return null;
            }
        }
    }
}
