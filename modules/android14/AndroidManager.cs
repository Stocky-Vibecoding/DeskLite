using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Xml;
using Microsoft.Win32;

namespace DeskLite
{
    public class AndroidAppEntry
    {
        public string Package;
        public string Label;
        public string IconPath;
    }

    public class AndroidManager : IDisposable
    {
        private const string REPO_XML_URL = "https://dl.google.com/android/repository/repository2-3.xml";
        private const string SYSIMG_XML_URL = "https://dl.google.com/android/repository/sys-img/google_apis_playstore/sys-img2-3.xml";
        private const string FALLBACK_PT_URL = "https://dl.google.com/android/repository/platform-tools_r37.0.3-win.zip";
        private const string FALLBACK_EMU_URL = "https://dl.google.com/android/repository/emulator-windows_x64-16970787.zip";
        private const string FALLBACK_IMG_URL = "https://dl.google.com/android/repository/sys-img/google_apis_playstore/x86_64-34_r14.zip";

        private const string AVD_NAME = "desklite_android14";
        private const int EMU_PORT = 5564;
        private const string ADB_SERIAL = "emulator-5564";
        private const string SCRCPY_WIN64_URL = "https://github.com/Genymobile/scrcpy/releases/download/v5.0.1/scrcpy-win64-v5.0.1.zip";

        [DllImport("WinHvPlatform.dll")]
        private static extern int WHvCreatePartition(out IntPtr partition);

        [DllImport("WinHvPlatform.dll")]
        private static extern int WHvDeletePartition(IntPtr partition);

        [DllImport("shell32.dll")]
        private static extern void SHChangeNotify(uint wEventId, uint uFlags, IntPtr dwItem1, IntPtr dwItem2);

        private readonly AppSettings _s;
        private readonly object _lock = new object();
        private readonly JavaScriptSerializer _json = new JavaScriptSerializer();

        private Process _emuProc;
        private volatile bool _disposed;
        private volatile bool _isInstallingEnv;
        private volatile bool _cancelRequested;
        private volatile bool _isStarting;
        private volatile bool _isRunning;
        private volatile bool _isBooted;
        private volatile bool _isBusyApk;
        private volatile bool _whpxReady;
        private volatile int _progressPct;
        private string _statusText = "Среда Android 14 не установлена";
        private string _lastError = "";
        private List<AndroidAppEntry> _apps = new List<AndroidAppEntry>();

        public event Action StateChanged;
        public event Action<string> ToastRequested;
        public event Action<string> SetupDirRequested;

        public bool IsEnvInstalled { get { return CheckEnvFilesPresent(); } }
        public bool IsInstallingEnv { get { return _isInstallingEnv; } }
        public bool IsStarting { get { return _isStarting; } }
        public bool IsRunning { get { return _isRunning; } }
        public bool IsBooted { get { return _isBooted; } }
        public bool IsBusyApk { get { return _isBusyApk; } }
        public bool IsWhpxReady { get { return _whpxReady; } }
        public int ProgressPct { get { return _progressPct; } }
        public string StatusText { get { return _statusText; } }
        public string LastError { get { return _lastError; } }

        public string RootDir
        {
            get
            {
                if (!string.IsNullOrWhiteSpace(_s.AndroidRootDir))
                    return _s.AndroidRootDir.Trim();
                return GetDefaultRootDir();
            }
        }

        public string EmulatorExe { get { return Path.Combine(RootDir, "emulator", "emulator.exe"); } }
        public string AdbExe { get { return Path.Combine(RootDir, "platform-tools", "adb.exe"); } }
        public string SysImgDir { get { return Path.Combine(RootDir, "system-images", "android-34", "google_apis_playstore", "x86_64"); } }
        public string AvdRootDir { get { return Path.Combine(RootDir, "avd"); } }
        public string AvdDir { get { return Path.Combine(AvdRootDir, AVD_NAME + ".avd"); } }
        public string IconsDir { get { return Path.Combine(RootDir, "icons"); } }
        public string AppsCachePath { get { return Path.Combine(RootDir, "apps.json"); } }

        public string ScrcpyExe { get { return Path.Combine(RootDir, "scrcpy", "scrcpy.exe"); } }
        public bool IsScrcpyInstalled { get { return File.Exists(ScrcpyExe); } }
        public bool NativeWindowMode { get; set; }
        public bool AutoResources { get; set; }
        public bool AutoSleepEnabled { get; set; }
        public int AutoSleepRemainSec { get { return _autoSleepRemainSec; } }

        private System.Threading.Timer _idleTimer;
        private volatile bool _sawScrcpyWindow;
        private long _lastScrcpySeenTicks;
        private volatile int _autoSleepRemainSec;
        private volatile bool _stopping;

        public AndroidManager(AppSettings settings)
        {
            _s = settings;
            NativeWindowMode = true;
            AutoResources = true;
            AutoSleepEnabled = true;
            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12 | (SecurityProtocolType)3072;
            }
            catch { }

            if (string.IsNullOrWhiteSpace(_s.AndroidRootDir))
                _s.AndroidRootDir = GetDefaultRootDir();

            _whpxReady = TestWhpxAvailable();
            LoadAppsCache();
            if (IsEnvInstalled)
            {
                _statusText = _whpxReady
                    ? "Готов к запуску (WHPX • 0 МБ в фоне)"
                    : "Готов (нужен WHPX для полной скорости)";
            }

            if (_s.AndroidAssocApk)
                RegisterApkAssociation(true);

            _idleTimer = new System.Threading.Timer(OnAutoSleepTick, null, 3000, 3000);
        }

        public int GetEffectiveRamMb()
        {
            if (!AutoResources)
                return Math.Max(1536, Math.Min(6144, _s.AndroidRamMb));
            try
            {
                var mem = new NativeMethods.MEMORYSTATUSEX();
                if (NativeMethods.GlobalMemoryStatusEx(mem))
                {
                    double gb = mem.ullTotalPhys / (1024.0 * 1024.0 * 1024.0);
                    if (gb >= 15.0) return 3072;
                    if (gb >= 10.0) return 2560;
                    return 2048;
                }
            }
            catch { }
            return 3072;
        }

        public int GetEffectiveCpuCores()
        {
            if (!AutoResources)
                return Math.Max(2, Math.Min(8, _s.AndroidCpuCores));
            int pc = Environment.ProcessorCount;
            if (pc >= 8) return 4;
            if (pc >= 4) return 3;
            return 2;
        }

        public string GetAutoResourcesLabel()
        {
            return "Авто: потолок " + Math.Round(GetEffectiveRamMb() / 1024.0, 1) + " ГБ / " + GetEffectiveCpuCores() + " ядра (WHPX берёт память по мере нужды)";
        }

        private void OnAutoSleepTick(object state)
        {
            if (_disposed || _stopping || !_isBooted || _isStarting || _isBusyApk || !NativeWindowMode || !AutoSleepEnabled)
            {
                _autoSleepRemainSec = 0;
                return;
            }
            try
            {
                bool anyWindow = Process.GetProcessesByName("scrcpy").Length > 0;
                if (anyWindow)
                {
                    _sawScrcpyWindow = true;
                    Interlocked.Exchange(ref _lastScrcpySeenTicks, DateTime.UtcNow.Ticks);
                    if (_autoSleepRemainSec != 0)
                    {
                        _autoSleepRemainSec = 0;
                        _statusText = "Android 14 запущен и готов";
                        RaiseState();
                    }
                    return;
                }

                if (!_sawScrcpyWindow) return;

                long lastTicks = Interlocked.Read(ref _lastScrcpySeenTicks);
                if (lastTicks <= 0)
                {
                    Interlocked.Exchange(ref _lastScrcpySeenTicks, DateTime.UtcNow.Ticks);
                    return;
                }

                double idleSec = TimeSpan.FromTicks(DateTime.UtcNow.Ticks - lastTicks).TotalSeconds;
                int rem = Math.Max(0, 20 - (int)Math.Floor(idleSec));
                if (rem <= 0)
                {
                    _sawScrcpyWindow = false;
                    _autoSleepRemainSec = 0;
                    StopAndroidAsync();
                }
                else if (rem != _autoSleepRemainSec)
                {
                    _autoSleepRemainSec = rem;
                    _statusText = "Все окна закрыты — авто-сон в 0 МБ через " + rem + " с...";
                    RaiseState();
                }
            }
            catch { }
        }

        public static string GetDefaultRootDir()
        {
            return Path.Combine(AppSettings.DataDir, "android");
        }

        public static bool TestWhpxAvailable()
        {
            try
            {
                IntPtr p;
                int hr = WHvCreatePartition(out p);
                if (hr == 0 && p != IntPtr.Zero)
                {
                    WHvDeletePartition(p);
                    return true;
                }
            }
            catch { }
            return false;
        }

        public bool CheckEnvFilesPresent()
        {
            try
            {
                return File.Exists(EmulatorExe) &&
                       File.Exists(AdbExe) &&
                       File.Exists(Path.Combine(SysImgDir, "system.img"));
            }
            catch { return false; }
        }

        public static bool HasLocalApkStartImage()
        {
            try
            {
                string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                string img = Path.Combine(home, "ApkStart", "data", "system-images", "android-34", "google_apis_playstore", "x86_64", "system.img");
                return File.Exists(img);
            }
            catch { return false; }
        }

        public List<AndroidAppEntry> GetAppsSnapshot()
        {
            lock (_lock)
            {
                return new List<AndroidAppEntry>(_apps);
            }
        }

        public static bool IsApkAssociatedWithDeskLite()
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Classes\.apk", false))
                {
                    if (k == null) return false;
                    string progId = Convert.ToString(k.GetValue("") ?? "");
                    return string.Equals(progId, "DeskLite.ApkFile", StringComparison.OrdinalIgnoreCase);
                }
            }
            catch { return false; }
        }

        public static void RegisterApkAssociation(bool enable)
        {
            try
            {
                if (enable)
                {
                    string exe = System.Windows.Forms.Application.ExecutablePath;
                    using (var kExt = Registry.CurrentUser.CreateSubKey(@"Software\Classes\.apk"))
                    {
                        if (kExt != null) kExt.SetValue("", "DeskLite.ApkFile");
                    }
                    using (var kProg = Registry.CurrentUser.CreateSubKey(@"Software\Classes\DeskLite.ApkFile"))
                    {
                        if (kProg != null) kProg.SetValue("", "Приложение Android (DeskLite)");
                    }
                    using (var kIcon = Registry.CurrentUser.CreateSubKey(@"Software\Classes\DeskLite.ApkFile\DefaultIcon"))
                    {
                        if (kIcon != null) kIcon.SetValue("", "\"" + exe + "\",0");
                    }
                    using (var kCmd = Registry.CurrentUser.CreateSubKey(@"Software\Classes\DeskLite.ApkFile\shell\open\command"))
                    {
                        if (kCmd != null) kCmd.SetValue("", "\"" + exe + "\" --install-apk \"%1\"");
                    }
                }
                else
                {
                    try { Registry.CurrentUser.DeleteSubKeyTree(@"Software\Classes\DeskLite.ApkFile", false); } catch { }
                    using (var kExt = Registry.CurrentUser.OpenSubKey(@"Software\Classes\.apk", true))
                    {
                        if (kExt != null && string.Equals(Convert.ToString(kExt.GetValue("") ?? ""), "DeskLite.ApkFile", StringComparison.OrdinalIgnoreCase))
                            kExt.DeleteValue("", false);
                    }
                }
                SHChangeNotify(0x08000000, 0x0000, IntPtr.Zero, IntPtr.Zero);
            }
            catch { }
        }

        public void OnSettingsChanged()
        {
            RegisterApkAssociation(_s.AndroidAssocApk);
            LoadAppsCache();
            if (!_isInstallingEnv && !_isStarting && !_isRunning)
            {
                if (IsEnvInstalled)
                {
                    EnsureAvdConfigured();
                    _statusText = _whpxReady
                        ? "Готов к запуску (WHPX • 0 МБ в фоне)"
                        : "Готов (нужен WHPX для полной скорости)";
                }
                else
                {
                    _statusText = "Среда Android 14 не установлена";
                }
            }
            RaiseState();
        }

        public void EnableWhpxAsync()
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    _statusText = "Включение Windows Hypervisor Platform (DISM)...";
                    RaiseState();
                    var psi = new ProcessStartInfo
                    {
                        FileName = "dism.exe",
                        Arguments = "/online /enable-feature /featurename:HypervisorPlatform /all /norestart",
                        UseShellExecute = true,
                        Verb = "runas",
                        WindowStyle = ProcessWindowStyle.Hidden
                    };
                    using (var p = Process.Start(psi))
                    {
                        if (p != null) p.WaitForExit(120000);
                    }
                    _whpxReady = TestWhpxAvailable();
                    if (_whpxReady)
                    {
                        _statusText = "WHPX активирован!";
                        RaiseToast("Аппаратное ускорение WHPX включено");
                    }
                    else
                    {
                        _statusText = "WHPX включён — требуется перезагрузка ПК";
                        RaiseToast("WHPX включён! Перезагрузите ПК для аппаратного ускорения.");
                    }
                }
                catch (Exception ex)
                {
                    _lastError = "Не удалось включить WHPX: " + ex.Message;
                }
                RaiseState();
            });
        }

        public void CancelSetup()
        {
            _cancelRequested = true;
        }

        public void StartSetupAsync(string autoInstallApkAfter = null)
        {
            lock (_lock)
            {
                if (_isInstallingEnv) return;
                _isInstallingEnv = true;
                _cancelRequested = false;
                _lastError = "";
                _progressPct = 1;
                _statusText = "Подготовка к загрузке среды Android 14...";
            }
            RaiseState();

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    string root = RootDir;
                    Directory.CreateDirectory(root);
                    Directory.CreateDirectory(AvdRootDir);
                    Directory.CreateDirectory(IconsDir);
                    string tmpDir = Path.Combine(root, "_tmp");
                    Directory.CreateDirectory(tmpDir);

                    // 1. Resolve latest official Google repository URLs
                    SetProgress(2, "Получение ссылок с официального сервера Google...");
                    string ptUrl = ResolveGoogleZipUrl(REPO_XML_URL, "platform-tools", true) ?? FALLBACK_PT_URL;
                    string emuUrl = ResolveGoogleZipUrl(REPO_XML_URL, "emulator", true) ?? FALLBACK_EMU_URL;
                    string imgUrl = ResolveGoogleZipUrl(SYSIMG_XML_URL, "system-images;android-34;google_apis_playstore;x86_64", false) ?? FALLBACK_IMG_URL;

                    CheckCancel();

                    // 2. Platform-Tools (adb)
                    if (!File.Exists(AdbExe))
                    {
                        string ptZip = Path.Combine(tmpDir, "platform-tools.zip");
                        DownloadFileWithProgress(ptUrl, ptZip, 3, 8, "Загрузка ADB (platform-tools)");
                        CheckCancel();
                        SetProgress(9, "Распаковка platform-tools...");
                        ExtractZipClean(ptZip, root);
                        TryDeleteFile(ptZip);
                    }

                    CheckCancel();

                    // 3. Android Emulator
                    if (!File.Exists(EmulatorExe))
                    {
                        string emuZip = Path.Combine(tmpDir, "emulator.zip");
                        DownloadFileWithProgress(emuUrl, emuZip, 10, 42, "Загрузка Android Emulator");
                        CheckCancel();
                        SetProgress(43, "Распаковка Android Emulator...");
                        ExtractZipClean(emuZip, root);
                        TryDeleteFile(emuZip);
                    }

                    CheckCancel();

                    // 4. System Image Android 14 (Google Play x86_64)
                    if (!File.Exists(Path.Combine(SysImgDir, "system.img")))
                    {
                        string localImgDir = Path.Combine(
                            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                            "ApkStart", "data", "system-images", "android-34", "google_apis_playstore", "x86_64");

                        if (File.Exists(Path.Combine(localImgDir, "system.img")))
                        {
                            SetProgress(50, "Импорт уже скачанного образа Android 14 с диска C:...");
                            CopyDirectoryWithProgress(localImgDir, SysImgDir, 50, 92);
                        }
                        else
                        {
                            string imgZip = Path.Combine(tmpDir, "android34_playstore_x86_64.zip");
                            DownloadFileWithProgress(imgUrl, imgZip, 46, 86, "Загрузка образа Android 14 + Google Play");
                            CheckCancel();
                            SetProgress(87, "Распаковка образа Android 14 (~3 ГБ)...");
                            string parentTarget = Path.Combine(root, "system-images", "android-34", "google_apis_playstore");
                            Directory.CreateDirectory(parentTarget);
                            ExtractZipClean(imgZip, parentTarget);
                            TryDeleteFile(imgZip);
                        }
                    }

                    CheckCancel();

                    // 4b. scrcpy for native resizable Windows app windows
                    if (!File.Exists(ScrcpyExe))
                    {
                        try
                        {
                            string scZip = Path.Combine(tmpDir, "scrcpy.zip");
                            DownloadFileWithProgress(SCRCPY_WIN64_URL, scZip, 91, 94, "Загрузка scrcpy (нативные окна Windows)");
                            string scTmp = Path.Combine(tmpDir, "scrcpy_ext");
                            ExtractZipClean(scZip, scTmp);
                            string inner = scTmp;
                            var dirs = Directory.GetDirectories(scTmp);
                            if (dirs.Length == 1) inner = dirs[0];
                            string scDst = Path.Combine(root, "scrcpy");
                            Directory.CreateDirectory(scDst);
                            foreach (var f in Directory.GetFiles(inner, "*", SearchOption.AllDirectories))
                            {
                                string rel = f.Substring(inner.Length).TrimStart('\\', '/');
                                string dstF = Path.Combine(scDst, rel);
                                Directory.CreateDirectory(Path.GetDirectoryName(dstF));
                                File.Copy(f, dstF, true);
                            }
                            TryDeleteFile(scZip);
                            TryDeleteDir(scTmp);
                        }
                        catch { }
                    }

                    // 5. Create AVD & register .apk
                    SetProgress(95, "Настройка профиля Android 14 (ru-RU, WHPX)...");
                    EnsureAvdConfigured();
                    if (_s.AndroidAssocApk)
                        RegisterApkAssociation(true);

                    TryDeleteDir(tmpDir);

                    _whpxReady = TestWhpxAvailable();
                    _progressPct = 100;
                    _statusText = _whpxReady
                        ? "Android 14 готов к запуску (WHPX • 0 МБ в фоне)"
                        : "Android 14 установлен (включите WHPX для ускорения)";
                    _isInstallingEnv = false;
                    RaiseState();
                    RaiseToast("Среда Android 14 готова!");

                    if (!string.IsNullOrEmpty(autoInstallApkAfter) && File.Exists(autoInstallApkAfter))
                        InstallApkAsync(autoInstallApkAfter);
                }
                catch (OperationCanceledException)
                {
                    _isInstallingEnv = false;
                    _progressPct = 0;
                    _statusText = "Установка отменена";
                    RaiseState();
                }
                catch (Exception ex)
                {
                    _isInstallingEnv = false;
                    _lastError = ex.Message;
                    _statusText = "Ошибка установки: " + ex.Message;
                    RaiseState();
                    RaiseToast("Ошибка установки Android: " + ex.Message);
                }
            });
        }

        private void CheckCancel()
        {
            if (_cancelRequested || _disposed)
                throw new OperationCanceledException();
        }

        private void SetProgress(int pct, string msg)
        {
            _progressPct = Math.Max(0, Math.Min(100, pct));
            _statusText = msg;
            RaiseState();
        }

        private static string ResolveGoogleZipUrl(string xmlUrl, string packagePath, bool requireWindowsHost)
        {
            try
            {
                using (var wc = new WebClient())
                {
                    wc.Encoding = Encoding.UTF8;
                    string xmlStr = wc.DownloadString(xmlUrl);
                    var doc = new XmlDocument();
                    doc.LoadXml(xmlStr);

                    string baseUrl = xmlUrl.Substring(0, xmlUrl.LastIndexOf('/') + 1);
                    var nodes = doc.SelectNodes("//remotePackage[@path='" + packagePath + "']");
                    if (nodes == null || nodes.Count == 0) return null;

                    XmlNode best = nodes[nodes.Count - 1];
                    XmlNode urlNode = null;
                    if (requireWindowsHost)
                        urlNode = best.SelectSingleNode(".//archive[host-os='windows']/complete/url");
                    if (urlNode == null)
                        urlNode = best.SelectSingleNode(".//archive[not(host-os) or host-os='windows']/complete/url");
                    if (urlNode == null)
                        urlNode = best.SelectSingleNode(".//archive/complete/url");

                    if (urlNode != null && !string.IsNullOrWhiteSpace(urlNode.InnerText))
                    {
                        string u = urlNode.InnerText.Trim();
                        return u.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? u : (baseUrl + u);
                    }
                }
            }
            catch { }
            return null;
        }

        private void DownloadFileWithProgress(string url, string dstPath, int startPct, int endPct, string label)
        {
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Timeout = 20000;
            req.ReadWriteTimeout = 30000;
            req.UserAgent = "DeskLite/1.0";

            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var src = resp.GetResponseStream())
            using (var dst = new FileStream(dstPath, FileMode.Create, FileAccess.Write, FileShare.None, 256 * 1024))
            {
                long total = resp.ContentLength;
                byte[] buf = new byte[256 * 1024];
                long got = 0;
                int n;
                var sw = Stopwatch.StartNew();
                long lastUiMs = 0;

                while ((n = src.Read(buf, 0, buf.Length)) > 0)
                {
                    CheckCancel();
                    dst.Write(buf, 0, n);
                    got += n;
                    if (sw.ElapsedMilliseconds - lastUiMs >= 250)
                    {
                        lastUiMs = sw.ElapsedMilliseconds;
                        double mb = got / (1024.0 * 1024.0);
                        double totalMb = total > 0 ? total / (1024.0 * 1024.0) : 0;
                        double ratio = total > 0 ? (double)got / total : 0.5;
                        int pct = startPct + (int)Math.Round(ratio * (endPct - startPct));
                        string sz = totalMb > 0
                            ? string.Format(CultureInfo.InvariantCulture, "{0:0.0} / {1:0.0} МБ", mb, totalMb)
                            : string.Format(CultureInfo.InvariantCulture, "{0:0.0} МБ", mb);
                        SetProgress(pct, label + " — " + sz);
                    }
                }
            }
        }

        private void CopyDirectoryWithProgress(string srcDir, string dstDir, int startPct, int endPct)
        {
            Directory.CreateDirectory(dstDir);
            var files = Directory.GetFiles(srcDir, "*", SearchOption.AllDirectories);
            long totalBytes = 0;
            foreach (var f in files) totalBytes += new FileInfo(f).Length;
            if (totalBytes <= 0) totalBytes = 1;

            long copied = 0;
            byte[] buf = new byte[1024 * 1024];
            var sw = Stopwatch.StartNew();
            long lastUi = 0;

            foreach (var f in files)
            {
                CheckCancel();
                string rel = f.Substring(srcDir.Length).TrimStart('\\', '/');
                string outPath = Path.Combine(dstDir, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(outPath));
                using (var s = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.Read, buf.Length))
                using (var d = new FileStream(outPath, FileMode.Create, FileAccess.Write, FileShare.None, buf.Length))
                {
                    int n;
                    while ((n = s.Read(buf, 0, buf.Length)) > 0)
                    {
                        CheckCancel();
                        d.Write(buf, 0, n);
                        copied += n;
                        if (sw.ElapsedMilliseconds - lastUi >= 200)
                        {
                            lastUi = sw.ElapsedMilliseconds;
                            int pct = startPct + (int)Math.Round((double)copied / totalBytes * (endPct - startPct));
                            SetProgress(pct, string.Format(CultureInfo.InvariantCulture, "Копирование образа Android 14 — {0:0.0} / {1:0.0} ГБ",
                                copied / 1073741824.0, totalBytes / 1073741824.0));
                        }
                    }
                }
            }
        }

        private void ExtractZipClean(string zipPath, string destDir)
        {
            Directory.CreateDirectory(destDir);
            string rootFull = Path.GetFullPath(destDir);
            if (!rootFull.EndsWith(Path.DirectorySeparatorChar.ToString()))
                rootFull += Path.DirectorySeparatorChar;

            using (var zip = ZipFile.OpenRead(zipPath))
            {
                foreach (var entry in zip.Entries)
                {
                    CheckCancel();
                    if (string.IsNullOrEmpty(entry.Name)) continue;
                    string fullOut = Path.GetFullPath(Path.Combine(destDir, entry.FullName.Replace('/', Path.DirectorySeparatorChar)));
                    if (!fullOut.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase)) continue;
                    Directory.CreateDirectory(Path.GetDirectoryName(fullOut));
                    entry.ExtractToFile(fullOut, true);
                }
            }
        }

        public void EnsureAvdConfigured()
        {
            Directory.CreateDirectory(AvdRootDir);
            Directory.CreateDirectory(AvdDir);

            // avd ini pointer
            string iniPath = Path.Combine(AvdRootDir, AVD_NAME + ".ini");
            string iniContent =
                "avd.ini.encoding=UTF-8\r\n" +
                "path=" + AvdDir + "\r\n" +
                "path.rel=avd\\" + AVD_NAME + ".avd\r\n" +
                "target=android-34\r\n";
            if (!File.Exists(iniPath) || File.ReadAllText(iniPath, Encoding.UTF8) != iniContent)
                File.WriteAllText(iniPath, iniContent, Encoding.UTF8);

            // Screen profile (compact density so Android UI & APK apps look crisp on desktop, not oversized)
            int w = 720, h = 1280, dpi = 200;
            if (_s.AndroidScreenPreset == 1) { w = 1080; h = 1920; dpi = 240; }
            else if (_s.AndroidScreenPreset == 2) { w = 1280; h = 800; dpi = 160; }

            int ramMb = GetEffectiveRamMb();
            int cores = GetEffectiveCpuCores();
            string gpu = GetGpuArg();
            string sig = ramMb + "|" + cores + "|" + w + "x" + h + "|" + dpi + "|" + gpu + "|" + (_s.AndroidQuickBoot ? "1" : "0");

            string cfgPath = Path.Combine(AvdDir, "config.ini");
            string sigPath = Path.Combine(AvdDir, "desklite_sig.txt");

            // Never overwrite config.ini if signature matches — preserves Quick Boot (3-6s startup)!
            if (File.Exists(cfgPath) && File.Exists(sigPath))
            {
                try
                {
                    if (string.Equals(File.ReadAllText(sigPath, Encoding.UTF8).Trim(), sig, StringComparison.Ordinal))
                        return;
                }
                catch { }
            }

            // Hardware profile changed: drop old incompatible snapshot once so next shutdown saves a matching Quick Boot snapshot
            if (File.Exists(sigPath))
                TryDeleteDir(Path.Combine(AvdDir, "snapshots"));

            var sb = new StringBuilder();
            sb.AppendLine("AvdId=" + AVD_NAME);
            sb.AppendLine("PlayStore.enabled=true");
            sb.AppendLine("abi.type=x86_64");
            sb.AppendLine("avd.ini.displayname=DeskLite Android 14");
            sb.AppendLine("avd.ini.encoding=UTF-8");
            sb.AppendLine("disk.dataPartition.size=8192M");
            sb.AppendLine("fastboot.chosenSnapshotFile=");
            sb.AppendLine("fastboot.forceChosenSnapshotBoot=no");
            sb.AppendLine("fastboot.forceColdBoot=" + (_s.AndroidQuickBoot ? "no" : "yes"));
            sb.AppendLine("fastboot.forceFastBoot=" + (_s.AndroidQuickBoot ? "yes" : "no"));
            sb.AppendLine("hw.accelerometer=yes");
            sb.AppendLine("hw.arc=false");
            sb.AppendLine("hw.audioInput=yes");
            sb.AppendLine("hw.audioOutput=yes");
            sb.AppendLine("hw.battery=yes");
            sb.AppendLine("hw.camera.back=none");
            sb.AppendLine("hw.camera.front=none");
            sb.AppendLine("hw.cpu.arch=x86_64");
            sb.AppendLine("hw.cpu.ncore=" + cores);
            sb.AppendLine("hw.dPad=no");
            sb.AppendLine("hw.device.name=pixel_6");
            sb.AppendLine("hw.gps=no");
            sb.AppendLine("hw.gpu.enabled=yes");
            sb.AppendLine("hw.gpu.mode=" + gpu);
            sb.AppendLine("hw.initialOrientation=" + (_s.AndroidScreenPreset == 2 ? "landscape" : "portrait"));
            sb.AppendLine("hw.keyboard=yes");
            sb.AppendLine("hw.lcd.density=" + dpi);
            sb.AppendLine("hw.lcd.height=" + h);
            sb.AppendLine("hw.lcd.width=" + w);
            sb.AppendLine("hw.mainKeys=no");
            sb.AppendLine("hw.ramSize=" + ramMb);
            sb.AppendLine("hw.sdCard=no");
            sb.AppendLine("hw.sensors.orientation=yes");
            sb.AppendLine("hw.sensors.proximity=yes");
            sb.AppendLine("hw.trackBall=no");
            sb.AppendLine("image.sysdir.1=system-images\\android-34\\google_apis_playstore\\x86_64\\");
            sb.AppendLine("runtime.network.latency=none");
            sb.AppendLine("runtime.network.speed=full");
            sb.AppendLine("showDeviceFrame=no");
            sb.AppendLine("skin.dynamic=yes");
            sb.AppendLine("skin.name=" + w + "x" + h);
            sb.AppendLine("skin.path=_no_skin");
            sb.AppendLine("tag.display=Google Play");
            sb.AppendLine("tag.id=google_apis_playstore");
            sb.AppendLine("vm.heapSize=384");
            File.WriteAllText(cfgPath, sb.ToString(), new UTF8Encoding(false));
            File.WriteAllText(sigPath, sig, new UTF8Encoding(false));
        }

        private string GetGpuArg()
        {
            // 0 = Auto (ANGLE Direct3D11 hardware acceleration — smooth 60 FPS on RTX & stable Quick Boot!)
            if (_s.AndroidGpuMode == 2) return "swiftshader_indirect";
            if (_s.AndroidGpuMode == 3) return "host";
            return "angle_indirect";
        }

        private void ApplyEmulatorEnv(ProcessStartInfo psi)
        {
            psi.EnvironmentVariables["ANDROID_SDK_ROOT"] = RootDir;
            psi.EnvironmentVariables["ANDROID_HOME"] = RootDir;
            psi.EnvironmentVariables["ANDROID_AVD_HOME"] = AvdRootDir;
            // Keep default %USERPROFILE%\.android for adbkey so emulator & adb always share one auth key
        }

        private static bool HasRunningQemuProcess()
        {
            try
            {
                return Process.GetProcessesByName("qemu-system-x86_64").Length > 0 ||
                       Process.GetProcessesByName("qemu-system-x86_64-headless").Length > 0;
            }
            catch { return false; }
        }

        private void CleanStaleAvdLocks()
        {
            if (HasRunningQemuProcess()) return;
            try
            {
                if (!Directory.Exists(AvdDir)) return;
                foreach (var d in Directory.GetDirectories(AvdDir, "*.lock"))
                    TryDeleteDir(d);
                foreach (var f in Directory.GetFiles(AvdDir, "*.lock"))
                    TryDeleteFile(f);
            }
            catch { }
        }

        public void StartAndroidAsync(string launchPackageAfter = null)
        {
            if (!IsEnvInstalled)
            {
                var h = SetupDirRequested;
                if (h != null) h(null);
                else StartSetupAsync();
                return;
            }

            if (_isRunning && _isBooted)
            {
                if (!string.IsNullOrEmpty(launchPackageAfter))
                    LaunchAppAsync(launchPackageAfter);
                return;
            }

            lock (_lock)
            {
                if (_isStarting || _isRunning) return;
                _isStarting = true;
                _isBooted = false;
                _lastError = "";
                _statusText = "Запуск Android 14...";
            }
            RaiseState();

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    StartAndWaitBootBlocking();
                    if (!string.IsNullOrEmpty(launchPackageAfter))
                        LaunchAppBlocking(launchPackageAfter);
                }
                catch (Exception ex)
                {
                    _lastError = ex.Message;
                    _statusText = "Ошибка запуска: " + ex.Message;
                    _isStarting = false;
                    _isRunning = false;
                    _isBooted = false;
                    RaiseState();
                    RaiseToast("Ошибка запуска Android: " + ex.Message);
                }
            });
        }

        public void StartAndroidFullEmulatorAsync()
        {
            bool prev = NativeWindowMode;
            NativeWindowMode = false;
            StartAndroidAsync();
            NativeWindowMode = prev;
        }

        private bool StartAndWaitBootBlocking(bool forceVisibleEmulatorWindow = false)
        {
            if (_isRunning && _isBooted) return true;

            // If emulator is already running externally or from previous session, attach instead of spawning a duplicate (fixes exit code 1)
            string existingBoot = RunAdb("-s " + ADB_SERIAL + " shell getprop sys.boot_completed", 3000).Trim();
            if (existingBoot == "1")
            {
                ApplyDisplayDensityBlocking();
                _isRunning = true;
                _isBooted = true;
                _isStarting = false;
                _statusText = "Android 14 запущен и готов";
                RaiseState();
                RefreshInstalledAppsBlocking();
                return true;
            }

            bool alreadySpawning = HasRunningQemuProcess();
            Process proc = null;
            var errLog = new StringBuilder();

            if (!alreadySpawning)
            {
                CleanStaleAvdLocks();
                EnsureAvdConfigured();
                _whpxReady = TestWhpxAvailable();

                int w = 720, h = 1280;
                if (_s.AndroidScreenPreset == 1) { w = 1080; h = 1920; }
                else if (_s.AndroidScreenPreset == 2) { w = 1280; h = 800; }

                bool headless = NativeWindowMode && !forceVisibleEmulatorWindow && IsScrcpyInstalled;

                var args = new StringBuilder();
                args.Append("-avd ").Append(AVD_NAME);
                args.Append(" -port ").Append(EMU_PORT);
                args.Append(" -no-boot-anim -no-metrics");
                if (headless)
                    args.Append(" -no-window");
                args.Append(" -gpu ").Append(GetGpuArg());
                args.Append(" -memory ").Append(GetEffectiveRamMb());
                args.Append(" -cores ").Append(GetEffectiveCpuCores());
                args.Append(" -netdelay none -netspeed full");
                args.Append(" -dns-server 8.8.8.8,1.1.1.1");
                args.Append(" -change-locale ru-RU");
                args.Append(" -skin ").Append(w).Append('x').Append(h);
                if (!_whpxReady)
                    args.Append(" -accel off");
                if (!_s.AndroidQuickBoot)
                    args.Append(" -no-snapshot");

                var psi = new ProcessStartInfo
                {
                    FileName = EmulatorExe,
                    Arguments = args.ToString(),
                    WorkingDirectory = Path.Combine(RootDir, "emulator"),
                    UseShellExecute = false,
                    CreateNoWindow = headless,
                    WindowStyle = headless ? ProcessWindowStyle.Hidden : ProcessWindowStyle.Normal,
                    RedirectStandardOutput = false,
                    RedirectStandardError = false
                };
                ApplyEmulatorEnv(psi);

                proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
                proc.Exited += (s, e) =>
                {
                    StopAllScrcpyProcesses();
                    _isRunning = false;
                    _isStarting = false;
                    _isBooted = false;
                    _emuProc = null;
                    _statusText = _whpxReady
                        ? "Остановлен (0 МБ ОЗУ в фоне)"
                        : "Остановлен (нужен WHPX для ускорения)";
                    RaiseState();
                    // Kill background adb server so zero processes remain in RAM
                    ThreadPool.QueueUserWorkItem(__ =>
                    {
                        try { RunAdb("kill-server", 4000); } catch { }
                    });
                };

                if (!proc.Start())
                    throw new Exception("Не удалось запустить emulator.exe");

                _emuProc = proc;
            }

            _isRunning = true;
            _statusText = headlessOrStartingText();
            RaiseState();

            // Wait for sys.boot_completed = 1 (up to 180s for first cold boot, 3-5s for Quick Boot)
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed.TotalSeconds < 180)
            {
                if (proc != null && proc.HasExited)
                    throw new Exception("Эмулятор закрылся (код " + proc.ExitCode + ")");

                string boot = RunAdb("-s " + ADB_SERIAL + " shell getprop sys.boot_completed", 4000).Trim();
                if (boot == "1")
                {
                    ApplyDisplayDensityBlocking();
                    _isBooted = true;
                    _isStarting = false;
                    _statusText = "Android 14 запущен и готов";
                    RaiseState();
                    RefreshInstalledAppsBlocking();
                    return true;
                }
                Thread.Sleep(1500);
            }
            throw new Exception("Таймаут загрузки Android 14 (180 с)");
        }

        private string headlessOrStartingText()
        {
            return NativeWindowMode ? "Подготовка среды Android 14 для окон..." : "Загрузка системы Android 14...";
        }

        private int GetTargetDpi()
        {
            if (_s.AndroidScreenPreset == 1) return 160;
            if (_s.AndroidScreenPreset == 2) return 200;
            return 140;
        }

        private void ApplyDisplayDensityBlocking()
        {
            try
            {
                int dpi = GetTargetDpi();
                RunAdb("-s " + ADB_SERIAL + " shell wm density " + dpi, 5000);
                // Keep Android font scale crisp & compact for desktop windows
                RunAdb("-s " + ADB_SERIAL + " shell settings put system font_scale 0.95", 5000);
            }
            catch { }
        }

        private void StopAllScrcpyProcesses()
        {
            try
            {
                foreach (var p in Process.GetProcessesByName("scrcpy"))
                {
                    try { if (!p.HasExited) p.Kill(); } catch { }
                }
            }
            catch { }
        }

        public void LaunchNativeAppWindow(string packageName, string displayLabel = null)
        {
            if (string.IsNullOrWhiteSpace(packageName)) return;
            try
            {
                if (!IsScrcpyInstalled)
                {
                    LaunchAppBlocking(packageName);
                    return;
                }
                int dpi = GetTargetDpi();
                int vw = 1536, vh = 960;
                int winW = 1120, winH = 700;
                if (_s.AndroidScreenPreset == 1) { vw = 1344; vh = 840; }
                else if (_s.AndroidScreenPreset == 2) { vw = 1200; vh = 750; }

                string winTitle = string.IsNullOrWhiteSpace(displayLabel)
                    ? FormatPackageDisplayName(packageName, packageName)
                    : displayLabel.Trim();
                // Sanitize quotes for command line
                winTitle = winTitle.Replace("\"", "").Trim();
                if (string.IsNullOrEmpty(winTitle)) winTitle = "Android App";

                string args = "-s " + ADB_SERIAL +
                              " --new-display=" + vw + "x" + vh + "/" + dpi +
                              " --window-width=" + winW + " --window-height=" + winH +
                              " --max-fps=60 --video-bit-rate=12M" +
                              " --window-title=\"" + winTitle + "\"" +
                              " --start-app=" + packageName +
                              " --no-vd-system-decorations";

                var psi = new ProcessStartInfo
                {
                    FileName = ScrcpyExe,
                    Arguments = args,
                    WorkingDirectory = Path.GetDirectoryName(ScrcpyExe),
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };
                psi.EnvironmentVariables["ADB"] = AdbExe;
                Process.Start(psi);
                _sawScrcpyWindow = true;
                _autoSleepRemainSec = 0;
                Interlocked.Exchange(ref _lastScrcpySeenTicks, DateTime.UtcNow.Ticks);
            }
            catch
            {
                LaunchAppBlocking(packageName);
            }
        }

        public void StopAndroidAsync()
        {
            if (_stopping) return;
            _stopping = true;
            _autoSleepRemainSec = 0;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    _statusText = "Сохранение Quick Boot снимка и выгрузка в 0 МБ...";
                    RaiseState();
                    StopAllScrcpyProcesses();
                    try { RunAdb("-s " + ADB_SERIAL + " emu kill", 8000); } catch { }
                    var p = _emuProc;
                    if (p != null && !p.HasExited)
                    {
                        // Give QEMU up to 22s to cleanly write Quick Boot snapshot so next boot takes 3-6s
                        if (!p.WaitForExit(22000))
                        {
                            try { p.Kill(); } catch { }
                        }
                    }
                    // Also wait for qemu-system-x86_64 child if emulator was started externally
                    var sw = Stopwatch.StartNew();
                    while (sw.Elapsed.TotalSeconds < 20 && HasRunningQemuProcess())
                        Thread.Sleep(500);
                    foreach (var name in new[] { "qemu-system-x86_64", "qemu-system-x86_64-headless", "emulator" })
                    {
                        foreach (var gp in Process.GetProcessesByName(name))
                        {
                            try { if (!gp.WaitForExit(1500)) gp.Kill(); } catch { }
                        }
                    }
                    try { RunAdb("kill-server", 4000); } catch { }
                    CleanStaleAvdLocks();
                }
                catch { }
                _isRunning = false;
                _isStarting = false;
                _isBooted = false;
                _sawScrcpyWindow = false;
                _stopping = false;
                _statusText = "Остановлен (0 МБ ОЗУ в фоне)";
                RaiseState();
            });
        }

        public void InstallApkAsync(string apkPath)
        {
            if (string.IsNullOrWhiteSpace(apkPath) || !File.Exists(apkPath))
            {
                RaiseToast("Файл APK не найден");
                return;
            }

            if (!IsEnvInstalled)
            {
                RaiseToast("Среда Android не установлена — выберите папку для установки...");
                var h = SetupDirRequested;
                if (h != null) h(apkPath);
                else StartSetupAsync(apkPath);
                return;
            }

            ThreadPool.QueueUserWorkItem(_ =>
            {
                lock (_lock)
                {
                    if (_isBusyApk) return;
                    _isBusyApk = true;
                }
                string fileName = Path.GetFileName(apkPath);
                try
                {
                    _statusText = "Запуск Android для установки " + fileName + "...";
                    RaiseState();

                    if (!_isBooted)
                    {
                        _isStarting = true;
                        RaiseState();
                        StartAndWaitBootBlocking();
                    }

                    var beforePkgs = new HashSet<string>(GetThirdPartyPackagesBlocking(), StringComparer.OrdinalIgnoreCase);

                    _statusText = "Установка " + fileName + "...";
                    RaiseState();
                    RaiseToast("Установка " + fileName + "...");

                    string outStr = RunAdb("-s " + ADB_SERIAL + " install -r -g \"" + apkPath + "\"", 120000);
                    if (outStr.IndexOf("Success", StringComparison.OrdinalIgnoreCase) < 0)
                        throw new Exception("ADB install: " + outStr.Trim());

                    var afterPkgs = GetThirdPartyPackagesBlocking();
                    string installedPkg = null;
                    foreach (var p in afterPkgs)
                    {
                        if (!beforePkgs.Contains(p)) { installedPkg = p; break; }
                    }
                    if (string.IsNullOrEmpty(installedPkg))
                        installedPkg = TryExtractPackageFromApk(apkPath);

                    string label = !string.IsNullOrEmpty(installedPkg)
                        ? FormatPackageDisplayName(installedPkg, fileName)
                        : Path.GetFileNameWithoutExtension(apkPath);

                    string icoPath = null;
                    if (!string.IsNullOrEmpty(installedPkg))
                        icoPath = TryExtractApkIconToIco(apkPath, installedPkg);

                    RefreshInstalledAppsBlocking(installedPkg, label, icoPath);

                    if (_s.AndroidAutoShortcut && !string.IsNullOrEmpty(installedPkg))
                        CreateAppShortcut(installedPkg, label, icoPath);

                    _statusText = "Установлено: " + label;
                    RaiseState();
                    RaiseToast("Установлено: " + label);

                    if (!string.IsNullOrEmpty(installedPkg))
                        LaunchAppBlocking(installedPkg);
                }
                catch (Exception ex)
                {
                    _lastError = ex.Message;
                    _statusText = "Ошибка установки APK: " + ex.Message;
                    RaiseState();
                    RaiseToast("Ошибка APK: " + ex.Message);
                }
                finally
                {
                    _isBusyApk = false;
                    RaiseState();
                }
            });
        }

        public void LaunchAppAsync(string packageName)
        {
            if (string.IsNullOrWhiteSpace(packageName)) return;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    if (!IsEnvInstalled)
                    {
                        RaiseToast("Сначала установите среду Android 14");
                        return;
                    }
                    if (!_isBooted)
                    {
                        _isStarting = true;
                        _statusText = "Запуск Android для открытия приложения...";
                        RaiseState();
                        StartAndWaitBootBlocking();
                    }
                    LaunchAppBlocking(packageName);
                }
                catch (Exception ex)
                {
                    RaiseToast("Не удалось открыть приложение: " + ex.Message);
                }
            });
        }

        private void LaunchAppBlocking(string packageName)
        {
            if (NativeWindowMode && IsScrcpyInstalled)
            {
                string lbl = null;
                lock (_lock)
                {
                    var found = _apps.Find(a => string.Equals(a.Package, packageName, StringComparison.OrdinalIgnoreCase));
                    if (found != null) lbl = found.Label;
                }
                LaunchNativeAppWindow(packageName, lbl);
                return;
            }
            RunAdb("-s " + ADB_SERIAL + " shell monkey -p " + packageName + " -c android.intent.category.LAUNCHER 1", 10000);
        }

        public void OpenPlayStoreAsync()
        {
            LaunchAppAsync("com.android.vending");
        }

        public void UninstallAppAsync(string packageName)
        {
            if (string.IsNullOrWhiteSpace(packageName)) return;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    string removedLabel = null;
                    string removedIcon = null;
                    lock (_lock)
                    {
                        var ex = _apps.Find(a => string.Equals(a.Package, packageName, StringComparison.OrdinalIgnoreCase));
                        if (ex != null) { removedLabel = ex.Label; removedIcon = ex.IconPath; }
                    }
                    if (_isBooted)
                        RunAdb("-s " + ADB_SERIAL + " uninstall " + packageName, 30000);

                    RemoveAppShortcuts(removedLabel ?? FormatPackageDisplayName(packageName, packageName));
                    if (!string.IsNullOrEmpty(removedIcon)) TryDeleteFile(removedIcon);

                    lock (_lock)
                    {
                        _apps.RemoveAll(a => string.Equals(a.Package, packageName, StringComparison.OrdinalIgnoreCase));
                    }
                    SaveAppsCache();
                    RaiseState();
                    RaiseToast("Удалено: " + (removedLabel ?? packageName));
                }
                catch (Exception ex)
                {
                    RaiseToast("Ошибка удаления: " + ex.Message);
                }
            });
        }

        public void RefreshAppsAsync()
        {
            if (!_isBooted) return;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                RefreshInstalledAppsBlocking();
                RaiseState();
            });
        }

        private string EnsureAppIconBlocking(string packageName)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(packageName)) return null;
                string targetIco = Path.Combine(IconsDir, SanitizeFileName(packageName) + ".ico");
                if (File.Exists(targetIco) && new FileInfo(targetIco).Length > 100)
                    return targetIco;

                if (!_isBooted) return null;
                string pmOut = RunAdb("-s " + ADB_SERIAL + " shell pm path " + packageName, 6000);
                string remoteApk = null;
                foreach (var line in pmOut.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string t = line.Trim();
                    if (t.StartsWith("package:", StringComparison.OrdinalIgnoreCase))
                    {
                        string p = t.Substring(8).Trim();
                        if (p.EndsWith("base.apk", StringComparison.OrdinalIgnoreCase) || remoteApk == null)
                            remoteApk = p;
                    }
                }
                if (string.IsNullOrEmpty(remoteApk)) return null;

                string tmpApk = Path.Combine(Path.GetTempPath(), "dl_ico_" + Guid.NewGuid().ToString("N") + ".apk");
                try
                {
                    RunAdb("-s " + ADB_SERIAL + " pull \"" + remoteApk + "\" \"" + tmpApk + "\"", 20000);
                    if (File.Exists(tmpApk))
                        return ApkIconExtractor.ExtractToIco(tmpApk, targetIco);
                }
                finally
                {
                    TryDeleteFile(tmpApk);
                }
            }
            catch { }
            return null;
        }

        private static void RemoveAppShortcuts(string label)
        {
            try
            {
                string safeName = SanitizeFileName(label);
                string desktopLnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), safeName + ".lnk");
                string startLnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), safeName + ".lnk");
                TryDeleteFile(desktopLnk);
                TryDeleteFile(startLnk);
                SHChangeNotify(0x08000000, 0x0000, IntPtr.Zero, IntPtr.Zero);
            }
            catch { }
        }

        public bool CreateAppShortcut(string packageName, string label = null, string iconPath = null)
        {
            try
            {
                lock (_lock)
                {
                    var existing = _apps.Find(a => string.Equals(a.Package, packageName, StringComparison.OrdinalIgnoreCase));
                    if (existing != null)
                    {
                        if (string.IsNullOrEmpty(label)) label = existing.Label;
                        if (string.IsNullOrEmpty(iconPath)) iconPath = existing.IconPath;
                    }
                }
                if (string.IsNullOrEmpty(label)) label = FormatPackageDisplayName(packageName, packageName);

                // If icon is missing, try pulling base.apk from Android to extract real PNG/WebP/Vector icon
                if (string.IsNullOrEmpty(iconPath) || !File.Exists(iconPath))
                {
                    string pulled = EnsureAppIconBlocking(packageName);
                    if (!string.IsNullOrEmpty(pulled))
                    {
                        iconPath = pulled;
                        lock (_lock)
                        {
                            var ex = _apps.Find(a => string.Equals(a.Package, packageName, StringComparison.OrdinalIgnoreCase));
                            if (ex != null) ex.IconPath = pulled;
                        }
                        SaveAppsCache();
                    }
                }

                string safeName = SanitizeFileName(label);
                string exe = System.Windows.Forms.Application.ExecutablePath;
                string ico = (!string.IsNullOrEmpty(iconPath) && File.Exists(iconPath)) ? iconPath : (exe + ",0");
                string args = "--launch-app " + packageName;
                string desc = label + " (Android • DeskLite)";

                // 1) Desktop shortcut
                string desktopDir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                if (!string.IsNullOrEmpty(desktopDir))
                    CreateWindowsShortcut(Path.Combine(desktopDir, safeName + ".lnk"), exe, args, ico, desc);

                // 2) Start Menu Programs shortcut (searchable via Windows Start!)
                string startMenuDir = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
                if (!string.IsNullOrEmpty(startMenuDir))
                {
                    Directory.CreateDirectory(startMenuDir);
                    CreateWindowsShortcut(Path.Combine(startMenuDir, safeName + ".lnk"), exe, args, ico, desc);
                }

                SHChangeNotify(0x08000000, 0x0000, IntPtr.Zero, IntPtr.Zero);
                RaiseToast("Ярлыки созданы (Рабочий стол + Пуск): " + label);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static void CreateWindowsShortcut(string lnkPath, string targetExe, string args, string iconLocation, string desc)
        {
            Type shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType == null) return;
            object shell = Activator.CreateInstance(shellType);
            try
            {
                object sc = shellType.InvokeMember("CreateShortcut", System.Reflection.BindingFlags.InvokeMethod, null, shell, new object[] { lnkPath });
                Type scType = sc.GetType();
                scType.InvokeMember("TargetPath", System.Reflection.BindingFlags.SetProperty, null, sc, new object[] { targetExe });
                scType.InvokeMember("Arguments", System.Reflection.BindingFlags.SetProperty, null, sc, new object[] { args });
                scType.InvokeMember("WorkingDirectory", System.Reflection.BindingFlags.SetProperty, null, sc, new object[] { Path.GetDirectoryName(targetExe) });
                scType.InvokeMember("IconLocation", System.Reflection.BindingFlags.SetProperty, null, sc, new object[] { iconLocation });
                scType.InvokeMember("Description", System.Reflection.BindingFlags.SetProperty, null, sc, new object[] { desc });
                scType.InvokeMember("Save", System.Reflection.BindingFlags.InvokeMethod, null, sc, null);
                Marshal.FinalReleaseComObject(sc);
            }
            finally
            {
                Marshal.FinalReleaseComObject(shell);
            }
        }

        private List<string> GetThirdPartyPackagesBlocking()
        {
            var res = new List<string>();
            string output = RunAdb("-s " + ADB_SERIAL + " shell pm list packages -3", 10000);
            foreach (var raw in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (line.StartsWith("package:", StringComparison.OrdinalIgnoreCase))
                {
                    string pkg = line.Substring(8).Trim();
                    if (!string.IsNullOrEmpty(pkg)) res.Add(pkg);
                }
            }
            return res;
        }

        private void RefreshInstalledAppsBlocking(string hintPkg = null, string hintLabel = null, string hintIcon = null)
        {
            try
            {
                var pkgs = GetThirdPartyPackagesBlocking();
                lock (_lock)
                {
                    var byPkg = new Dictionary<string, AndroidAppEntry>(StringComparer.OrdinalIgnoreCase);
                    foreach (var a in _apps) byPkg[a.Package] = a;

                    var updated = new List<AndroidAppEntry>();
                    foreach (var p in pkgs)
                    {
                        AndroidAppEntry entry;
                        if (!byPkg.TryGetValue(p, out entry))
                        {
                            entry = new AndroidAppEntry
                            {
                                Package = p,
                                Label = FormatPackageDisplayName(p, p),
                                IconPath = ""
                            };
                        }
                        if (!string.IsNullOrEmpty(hintPkg) && string.Equals(p, hintPkg, StringComparison.OrdinalIgnoreCase))
                        {
                            if (!string.IsNullOrEmpty(hintLabel)) entry.Label = hintLabel;
                            if (!string.IsNullOrEmpty(hintIcon)) entry.IconPath = hintIcon;
                        }
                        if (string.IsNullOrEmpty(entry.IconPath) || !File.Exists(entry.IconPath))
                        {
                            string pulled = EnsureAppIconBlocking(p);
                            if (!string.IsNullOrEmpty(pulled)) entry.IconPath = pulled;
                        }
                        updated.Add(entry);
                    }
                    updated.Sort((a, b) => string.Compare(a.Label, b.Label, StringComparison.OrdinalIgnoreCase));
                    _apps = updated;
                }
                SaveAppsCache();
            }
            catch { }
        }

        private string RunAdb(string args, int timeoutMs)
        {
            if (!File.Exists(AdbExe)) return "";
            var psi = new ProcessStartInfo
            {
                FileName = AdbExe,
                Arguments = args,
                WorkingDirectory = Path.Combine(RootDir, "platform-tools"),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            ApplyEmulatorEnv(psi);
            using (var p = Process.Start(psi))
            {
                if (p == null) return "";
                var sbOut = new StringBuilder();
                var sbErr = new StringBuilder();
                p.OutputDataReceived += (s, e) => { if (e.Data != null) sbOut.AppendLine(e.Data); };
                p.ErrorDataReceived += (s, e) => { if (e.Data != null) sbErr.AppendLine(e.Data); };
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                if (!p.WaitForExit(timeoutMs))
                {
                    try { p.Kill(); } catch { }
                }
                else
                {
                    p.WaitForExit();
                }
                string o = sbOut.ToString().Trim();
                string err = sbErr.ToString().Trim();
                if (string.IsNullOrEmpty(o)) return err;
                if (string.IsNullOrEmpty(err)) return o;
                return o + "\n" + err;
            }
        }

        private static string FormatPackageDisplayName(string pkg, string fallbackFile)
        {
            if (!string.IsNullOrEmpty(fallbackFile) && fallbackFile.EndsWith(".apk", StringComparison.OrdinalIgnoreCase))
            {
                string fn = Path.GetFileNameWithoutExtension(fallbackFile);
                fn = Regex.Replace(fn, @"[\._\-]v?\d[\d\.\-_a-zA-Z]*$", "").Replace('_', ' ').Trim();
                if (fn.Length >= 2) return fn;
            }
            if (string.IsNullOrEmpty(pkg)) return "Android App";
            var parts = pkg.Split('.');
            string last = parts[parts.Length - 1];
            if ((last == "android" || last == "app" || last == "mobile") && parts.Length >= 2)
                last = parts[parts.Length - 2];
            if (last.Length > 0)
                return char.ToUpperInvariant(last[0]) + last.Substring(1);
            return pkg;
        }

        private static string TryExtractPackageFromApk(string apkPath)
        {
            try
            {
                using (var zip = ZipFile.OpenRead(apkPath))
                {
                    var e = zip.GetEntry("AndroidManifest.xml");
                    if (e == null) return null;
                    using (var ms = new MemoryStream())
                    using (var s = e.Open())
                    {
                        s.CopyTo(ms);
                        byte[] data = ms.ToArray();
                        // Binary AXML string pool contains UTF-16LE or UTF-8 package name matching com.xxx.yyy
                        string utf16 = Encoding.Unicode.GetString(data);
                        var m = Regex.Match(utf16, @"\b([a-z][a-z0-9_]*\.[a-z][a-z0-9_]*\.[a-z0-9_\.]+)\b");
                        if (m.Success)
                        {
                            string v = m.Groups[1].Value;
                            if (!v.StartsWith("android.") && !v.StartsWith("http")) return v;
                        }
                        string utf8 = Encoding.UTF8.GetString(data);
                        var m2 = Regex.Match(utf8, @"\b([a-z][a-z0-9_]*\.[a-z][a-z0-9_]*\.[a-z0-9_\.]+)\b");
                        if (m2.Success)
                        {
                            string v = m2.Groups[1].Value;
                            if (!v.StartsWith("android.") && !v.StartsWith("http")) return v;
                        }
                    }
                }
            }
            catch { }
            return null;
        }

        private string TryExtractApkIconToIco(string apkPath, string pkg)
        {
            try
            {
                Directory.CreateDirectory(IconsDir);
                string icoOut = Path.Combine(IconsDir, SanitizeFileName(pkg) + ".ico");
                return ApkIconExtractor.ExtractToIco(apkPath, icoOut);
            }
            catch { return null; }
        }

        private static void SavePngBitmapAsIco(Bitmap bmp, string outPath)
        {
            using (var pngMs = new MemoryStream())
            {
                bmp.Save(pngMs, ImageFormat.Png);
                byte[] png = pngMs.ToArray();
                using (var fs = new FileStream(outPath, FileMode.Create, FileAccess.Write))
                using (var bw = new BinaryWriter(fs))
                {
                    bw.Write((short)0);  // reserved
                    bw.Write((short)1);  // ICO type
                    bw.Write((short)1);  // 1 image
                    bw.Write((byte)(bmp.Width >= 256 ? 0 : bmp.Width));
                    bw.Write((byte)(bmp.Height >= 256 ? 0 : bmp.Height));
                    bw.Write((byte)0);   // colors
                    bw.Write((byte)0);   // reserved
                    bw.Write((short)1);  // planes
                    bw.Write((short)32); // bpp
                    bw.Write(png.Length);
                    bw.Write(22);        // header (6) + entry (16)
                    bw.Write(png);
                }
            }
        }

        private static string SanitizeFileName(string name)
        {
            foreach (char c in Path.GetInvalidFileNameChars())
                name = name.Replace(c, '_');
            return name.Trim();
        }

        private void LoadAppsCache()
        {
            try
            {
                if (!File.Exists(AppsCachePath))
                {
                    lock (_lock) { _apps = new List<AndroidAppEntry>(); }
                    return;
                }
                string raw = File.ReadAllText(AppsCachePath, Encoding.UTF8);
                var list = _json.Deserialize<List<AndroidAppEntry>>(raw);
                if (list != null)
                {
                    foreach (var a in list)
                    {
                        if (a != null && !string.IsNullOrEmpty(a.IconPath) && !File.Exists(a.IconPath))
                        {
                            string alt = Path.Combine(IconsDir, Path.GetFileName(a.IconPath));
                            if (File.Exists(alt)) a.IconPath = alt;
                        }
                    }
                    lock (_lock) { _apps = list; }
                }
            }
            catch { }
        }

        private void SaveAppsCache()
        {
            try
            {
                Directory.CreateDirectory(RootDir);
                List<AndroidAppEntry> snap;
                lock (_lock) { snap = new List<AndroidAppEntry>(_apps); }
                File.WriteAllText(AppsCachePath, _json.Serialize(snap), Encoding.UTF8);
            }
            catch { }
        }

        private static void TryDeleteFile(string p)
        {
            try { if (File.Exists(p)) File.Delete(p); } catch { }
        }

        private static void TryDeleteDir(string p)
        {
            try { if (Directory.Exists(p)) Directory.Delete(p, true); } catch { }
        }

        private void RaiseState()
        {
            var h = StateChanged;
            if (h != null) { try { h(); } catch { } }
        }

        private void RaiseToast(string msg)
        {
            var h = ToastRequested;
            if (h != null) { try { h(msg); } catch { } }
        }

        public void StopForShutdown()
        {
            _disposed = true;
            _cancelRequested = true;
            var it = Interlocked.Exchange(ref _idleTimer, null);
            if (it != null) { try { it.Dispose(); } catch { } }
            try
            {
                StopAllScrcpyProcesses();
                if (_emuProc != null && !_emuProc.HasExited)
                {
                    try { _emuProc.Kill(); } catch { }
                }
            }
            catch { }
        }

        public void Dispose()
        {
            _disposed = true;
            _cancelRequested = true;
            var it = Interlocked.Exchange(ref _idleTimer, null);
            if (it != null) { try { it.Dispose(); } catch { } }
            try
            {
                StopAllScrcpyProcesses();
                if (_emuProc != null && !_emuProc.HasExited)
                {
                    try { RunAdb("-s " + ADB_SERIAL + " emu kill", 5000); } catch { }
                    if (!_emuProc.WaitForExit(10000))
                    {
                        try { _emuProc.Kill(); } catch { }
                    }
                }
            }
            catch { }
        }
    }
}
