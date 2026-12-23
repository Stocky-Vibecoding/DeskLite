using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Windows.Devices.Enumeration;
using Windows.Foundation;
using Windows.Media.Audio;

namespace DeskLite
{
    public class BtDeviceItem
    {
        public string Id;
        public string Name;
        public override string ToString() { return Name; }
    }

    // All-in-one Voice Chat Router for GTA 5 & Steam isolation:
    // - Built-in Windows 10/11 Bluetooth A2DP Sink receiver (phone audio -> default headphones)
    // - Isolated Windows 11 Process Loopback capture of the Audiosrv Bluetooth stream (zero game/Steam leak)
    // - Shared-mode WASAPI capture of physical mic -> Render to VB-Audio Virtual Cable (GTA 5 input)
    // - Instant Hotkey switching (Toggle or Hold) + Hardware-Scancode Auto-PTT for GTA 5
    // - Embedded VB-Cable driver pack installer inside DeskLite.exe (preserves default audio endpoints)
    public class VoiceChatRouter : IDisposable
    {
        private const string VBCABLE_RES_NAME = "VBCABLE_Driver_Pack45.zip";
        private const string VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK = "VAD\\Process_Loopback";

        #region CoreAudio & Service COM Interop

        [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
        private class MMDeviceEnumeratorClass { }

        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceEnumerator
        {
            int EnumAudioEndpoints(int dataFlow, int dwStateMask, out IMMDeviceCollection ppDevices);
            int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);
            int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string pwstrId, out IMMDevice ppDevice);
        }

        [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceCollection
        {
            int GetCount(out uint pcDevices);
            int Item(uint nDevice, out IMMDevice ppDevice);
        }

        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDevice
        {
            int Activate(ref Guid iid, int dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
            int OpenPropertyStore(int stgmAccess, out IPropertyStore ppProperties);
            int GetId([MarshalAs(UnmanagedType.LPWStr)] out string ppstrId);
            int GetState(out int pdwState);
        }

        [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IPropertyStore
        {
            int GetCount(out uint cProps);
            int GetAt(uint iProp, out PROPERTYKEY pkey);
            int GetValue(ref PROPERTYKEY key, out PROPVARIANT pv);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PROPERTYKEY { public Guid fmtid; public uint pid; }

        [StructLayout(LayoutKind.Sequential)]
        private struct PROPVARIANT { public ushort vt, r1, r2, r3; public IntPtr p1, p2; }

        [StructLayout(LayoutKind.Sequential)]
        private struct WAVEFORMATEX
        {
            public ushort wFormatTag, nChannels;
            public uint nSamplesPerSec, nAvgBytesPerSec;
            public ushort nBlockAlign, wBitsPerSample, cbSize;
        }

        [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioClient
        {
            int Initialize(int ShareMode, uint StreamFlags, long hnsBufferDuration, long hnsPeriodicity, ref WAVEFORMATEX pFormat, IntPtr AudioSessionGuid);
            int GetBufferSize(out uint pNumBufferFrames);
            int GetStreamLatency(out long phnsLatency);
            int GetCurrentPadding(out uint pNumPaddingFrames);
            int IsFormatSupported(int ShareMode, ref WAVEFORMATEX pFormat, IntPtr ppClosestMatch);
            int GetMixFormat(out IntPtr ppDeviceFormat);
            int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);
            int Start();
            int Stop();
            int Reset();
            int SetEventHandle(IntPtr eventHandle);
            int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
        }

        [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioCaptureClient
        {
            int GetBuffer(out IntPtr ppData, out uint pNumFramesToRead, out uint pdwFlags, out ulong pu64DevicePosition, out ulong pu64QPCPosition);
            int ReleaseBuffer(uint NumFramesRead);
            int GetNextPacketSize(out uint pNumFramesInNextPacket);
        }

        [ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioRenderClient
        {
            int GetBuffer(uint NumFramesRequested, out IntPtr ppData);
            int ReleaseBuffer(uint NumFramesWritten, uint dwFlags);
        }

        [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioEndpointVolume
        {
            int RegisterControlChangeNotify(IntPtr pNotify);
            int UnregisterControlChangeNotify(IntPtr pNotify);
            int GetChannelCount(out uint pnChannelCount);
            int SetMasterVolumeLevel(float fLevelDB, ref Guid pguidEventContext);
            int SetMasterVolumeLevelScalar(float fLevel, ref Guid pguidEventContext);
            int GetMasterVolumeLevel(out float pfLevelDB);
            int GetMasterVolumeLevelScalar(out float pfLevel);
            int SetChannelVolumeLevel(uint nChannel, float fLevelDB, ref Guid pguidEventContext);
            int SetChannelVolumeLevelScalar(uint nChannel, float fLevel, ref Guid pguidEventContext);
            int GetChannelVolumeLevel(uint nChannel, out float pfLevelDB);
            int GetChannelVolumeLevelScalar(uint nChannel, out float pfLevel);
            int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, ref Guid pguidEventContext);
            int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
        }

        [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionManager2
        {
            int GetAudioSessionControl(IntPtr guid, uint flags, [MarshalAs(UnmanagedType.IUnknown)] out object ctrl);
            int GetSimpleAudioVolume(IntPtr guid, uint flags, [MarshalAs(UnmanagedType.IUnknown)] out object vol);
            int GetSessionEnumerator(out IAudioSessionEnumerator ppSessionEnumerator);
        }

        [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionEnumerator
        {
            int GetCount(out int SessionCount);
            int GetSession(int SessionIndex, out IAudioSessionControl2 Session);
        }

        [ComImport, Guid("bfb7ff88-7239-4fc9-8fa2-07c950be9c6d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionControl2
        {
            int GetState(out int pRetVal);
            int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
            int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string Value, ref Guid EventContext);
            int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
            int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string Value, ref Guid EventContext);
            int GetGroupingParam(out Guid pRetVal);
            int SetGroupingParam(ref Guid Override, ref Guid EventContext);
            int RegisterAudioSessionNotification(IntPtr NewNotifications);
            int UnregisterAudioSessionNotification(IntPtr NewNotifications);
            int GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
            int GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
            int GetProcessId(out uint pRetVal);
            int IsSystemSoundsSession();
            int SetDuckingPreference(bool optOut);
        }

        [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface ISimpleAudioVolume
        {
            int SetMasterVolume(float fLevel, ref Guid EventContext);
            int GetMasterVolume(out float pfLevel);
            int SetMute(bool bMute, ref Guid EventContext);
            int GetMute(out bool pbMute);
        }

        [ComImport, Guid("870af99c-171d-4f9e-af0d-e63df40c2bc9")]
        private class PolicyConfigClient { }

        [ComImport, Guid("f8679f50-850a-41cf-9c72-430f290290c8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IPolicyConfig
        {
            int GetMixFormat(string id, IntPtr fmt);
            int GetDeviceFormat(string id, int def, IntPtr fmt);
            int ResetDeviceFormat(string id);
            int SetDeviceFormat(string id, IntPtr ep, IntPtr mix);
            int GetProcessingPeriod(string id, int def, IntPtr defP, IntPtr minP);
            int SetProcessingPeriod(string id, IntPtr p);
            int GetShareMode(string id, IntPtr mode);
            int SetShareMode(string id, IntPtr mode);
            int GetPropertyValue(string id, IntPtr key, IntPtr val);
            int SetPropertyValue(string id, IntPtr key, IntPtr val);
            int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string wszDeviceId, int eRole);
            int SetEndpointVisibility([MarshalAs(UnmanagedType.LPWStr)] string wszDeviceId, int bVisible);
        }

        [ComImport, Guid("94EA2B94-E9CC-49E0-C0FF-EE64CA8F5B90"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAgileObject { }

        [ComImport, Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IActivateAudioInterfaceCompletionHandler
        {
            void ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation);
        }

        [ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IActivateAudioInterfaceAsyncOperation
        {
            int GetActivateResult(out int activateResult, [MarshalAs(UnmanagedType.IUnknown)] out object activatedInterface);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS { public uint TargetProcessId, ProcessLoopbackMode; }

        [StructLayout(LayoutKind.Sequential)]
        private struct AUDIOCLIENT_ACTIVATION_PARAMS { public uint ActivationType; public AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS P; }

        [StructLayout(LayoutKind.Sequential)]
        private struct BLOB { public uint cbSize; public IntPtr pBlobData; }

        [StructLayout(LayoutKind.Sequential)]
        private struct PROPVARIANT_BLOB { public ushort vt, r1, r2, r3; public BLOB blob; }

        [DllImport("Mmdevapi.dll", ExactSpelling = true, PreserveSig = true)]
        private static extern int ActivateAudioInterfaceAsync(
            [MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath,
            ref Guid riid,
            IntPtr activationParams,
            IActivateAudioInterfaceCompletionHandler completionHandler,
            out IActivateAudioInterfaceAsyncOperation activationOperation);

        private class LoopbackHandler : IActivateAudioInterfaceCompletionHandler, IAgileObject
        {
            public readonly ManualResetEvent Done = new ManualResetEvent(false);
            public int Hr;
            public object Obj;
            public void ActivateCompleted(IActivateAudioInterfaceAsyncOperation op)
            {
                try { op.GetActivateResult(out Hr, out Obj); } catch { Hr = -1; }
                Done.Set();
            }
        }

        [DllImport("winmm.dll")]
        private static extern uint timeBeginPeriod(uint uPeriod);

        [DllImport("winmm.dll")]
        private static extern uint timeEndPeriod(uint uPeriod);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        private static extern IntPtr OpenSCManager(string machineName, string databaseName, uint dwAccess);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        private static extern IntPtr OpenService(IntPtr hSCManager, string lpServiceName, uint dwDesiredAccess);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool QueryServiceStatusEx(IntPtr hService, int infoLevel, IntPtr lpBuffer, uint cbBufSize, out uint pcbBytesNeeded);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool ControlService(IntPtr hService, uint dwControl, out SERVICE_STATUS lpServiceStatus);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool StartService(IntPtr hService, uint dwNumServiceArgs, IntPtr lpServiceArgVectors);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool CloseServiceHandle(IntPtr hSCObject);

        [StructLayout(LayoutKind.Sequential)]
        private struct SERVICE_STATUS
        {
            public uint dwServiceType, dwCurrentState, dwControlsAccepted, dwWin32ExitCode, dwServiceSpecificExitCode, dwCheckPoint, dwWaitHint;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SERVICE_STATUS_PROCESS
        {
            public uint dwServiceType, dwCurrentState, dwControlsAccepted, dwWin32ExitCode, dwServiceSpecificExitCode, dwCheckPoint, dwWaitHint, dwProcessId, dwServiceFlags;
        }

        #endregion

        #region Float Ring Buffer

        private class FloatRing
        {
            private readonly float[] _buf;
            private int _r, _w, _count;
            public FloatRing(int capacitySamples) { _buf = new float[capacitySamples]; }
            public int Count { get { return _count; } }
            public void Clear() { _r = _w = _count = 0; }
            public void Write(float[] data, int len)
            {
                if (len <= 0) return;
                int cap = _buf.Length;
                if (len >= cap)
                {
                    Array.Copy(data, len - cap, _buf, 0, cap);
                    _r = 0; _w = 0; _count = cap;
                    return;
                }
                int overflow = (_count + len) - cap;
                if (overflow > 0)
                {
                    _r = (_r + overflow) % cap;
                    _count -= overflow;
                }
                int first = Math.Min(len, cap - _w);
                Array.Copy(data, 0, _buf, _w, first);
                if (len > first) Array.Copy(data, first, _buf, 0, len - first);
                _w = (_w + len) % cap;
                _count += len;
            }
            public int Read(float[] dst, int len)
            {
                int take = Math.Min(len, _count);
                if (take <= 0) return 0;
                int cap = _buf.Length;
                int first = Math.Min(take, cap - _r);
                Array.Copy(_buf, _r, dst, 0, first);
                if (take > first) Array.Copy(_buf, 0, dst, first, take - first);
                _r = (_r + take) % cap;
                _count -= take;
                return take;
            }
        }

        #endregion

        private readonly AppSettings _s;
        private readonly Control _uiHost;
        private readonly object _btLock = new object();

        private Thread _audioThread;
        private Thread _btThread;
        private volatile bool _stopRequested;
        private volatile bool _restartAudio;
        private volatile bool _musicModeActive;
        private volatile bool _talkOverActive;
        private volatile bool _talkOverEnabled = true;
        private volatile bool _talkOverDuckHp = true;
        private volatile bool _phoneNormalizeEnabled = true;
        private volatile bool _pttCurrentlyHeld;
        private volatile bool _btConnected;
        private volatile bool _btConnecting;
        private volatile bool _audioRunning;
        private volatile bool _cableInstalled;
        private volatile bool _installingCable;
        private volatile float _liveLevel;
        private volatile float _btLiveLevel;
        private volatile bool _usingDirectA2dp;
        private volatile float _lastAppliedPhoneSessVol = 0.8f;
        private volatile string _btDeviceName = "";
        private volatile string _btStatusText = "Телефон не подключён";
        private volatile string _routerStatusText = "Ожидание запуска...";
        private volatile int _lastAppliedHeadphoneVol = -1;

        private AudioPlaybackConnection _btConn;
        private string _btActiveId;
        private DateTime _lastBtAutoTry = DateTime.MinValue;
        private DateTime _lastBtDropUtc = DateTime.MinValue;
        private DateTime _lastBtSvcHealUtc = DateTime.MinValue;
        private int _btAutoFailCount;
        private int _btStateGen;

        private IntPtr _kbdHook = IntPtr.Zero;
        private IntPtr _mouseHook = IntPtr.Zero;
        private NativeMethods.LowLevelKeyboardProc _kbdProc;
        private NativeMethods.LowLevelMouseProc _mouseProc;
        private bool _hotkeyHeldDown;

        public event Action StateChanged;

        public bool IsMusicModeActive { get { return _musicModeActive; } }
        public bool IsTalkOverActive { get { return _talkOverActive; } }
        public bool TalkOverEnabled { get { return _talkOverEnabled; } set { _talkOverEnabled = value; if (!value) _talkOverActive = false; UpdateHooks(); } }
        public bool TalkOverDuckHeadphones { get { return _talkOverDuckHp; } set { _talkOverDuckHp = value; } }
        public bool PhoneNormalizeEnabled { get { return _phoneNormalizeEnabled; } set { _phoneNormalizeEnabled = value; } }
        public bool IsBtConnected { get { return _btConnected; } }
        public bool IsBtConnecting { get { return _btConnecting; } }
        public bool IsCableInstalled { get { return _cableInstalled; } }
        public bool IsInstallingCable { get { return _installingCable; } }
        public bool IsAudioRunning { get { return _audioRunning; } }
        public float LiveLevel { get { return _liveLevel; } }
        public float BtLiveLevel { get { return _btLiveLevel; } }
        public string BtStatusText { get { return _btStatusText; } }
        public string RouterStatusText { get { return _routerStatusText; } }
        public string BtDeviceName { get { return _btDeviceName; } }

        public VoiceChatRouter(AppSettings settings, Control uiHost)
        {
            _s = settings;
            _uiHost = uiHost;
            _kbdProc = OnKeyboardHook;
            _mouseProc = OnMouseHook;

            _cableInstalled = CheckVirtualCableInstalled();

            _audioThread = new Thread(AudioLoop) { IsBackground = true, Name = "DeskLite-VoiceAudio", Priority = ThreadPriority.AboveNormal };
            _audioThread.SetApartmentState(ApartmentState.MTA);
            _audioThread.Start();

            _btThread = new Thread(BluetoothWatchLoop) { IsBackground = true, Name = "DeskLite-BtA2dp" };
            _btThread.SetApartmentState(ApartmentState.MTA);
            _btThread.Start();

            UpdateHooks();
        }

        public static string DriversDir { get { return Path.Combine(AppSettings.DataDir, "drivers", "vbcable"); } }

        public void OnSettingsChanged()
        {
            _lastAppliedHeadphoneVol = -1;
            _restartAudio = true;
            if (!_s.VoiceRouterEnabled && _musicModeActive)
                SetMusicMode(false);
            UpdateHooks();
            ThreadPool.QueueUserWorkItem(_ => ApplyPhoneSessionVolumeNow());
            NotifyState();
        }

        // Fast volume-only update: NEVER restarts audio streams or blocks UI thread!
        public void OnVolumeChanged()
        {
            if (!_usingDirectA2dp)
            {
                _lastAppliedHeadphoneVol = -1;
                ThreadPool.QueueUserWorkItem(_ => ApplyPhoneSessionVolumeNow());
            }
        }

        public void ToggleMusicModeManual()
        {
            if (!_s.VoiceRouterEnabled) return;
            SetMusicMode(!_musicModeActive);
        }

        public void SetMusicMode(bool active)
        {
            if (active && (!_s.VoiceRouterEnabled || !_cableInstalled)) active = false;
            if (_musicModeActive == active) return;
            _musicModeActive = active;
            UpdateAutoPtt(active);
            NotifyState();
        }

        public void ReleaseAllKeysSafety()
        {
            _musicModeActive = false;
            _talkOverActive = false;
            UpdateAutoPtt(false);
        }

        // ==================== EMBEDDED VB-CABLE INSTALLER ====================

        public static bool HasEmbeddedVirtualCable()
        {
            try
            {
                var asm = Assembly.GetExecutingAssembly();
                using (var st = asm.GetManifestResourceStream(VBCABLE_RES_NAME))
                    return st != null;
            }
            catch { return false; }
        }

        public static bool CheckVirtualCableInstalled()
        {
            return FindVbCableRenderDevice() != null && FindEndpointBySubstring(1, "CABLE Output", null) != null;
        }

        public bool StartInstallEmbeddedCable(Action<string> onProgress, Action<bool, string> onDone)
        {
            if (_installingCable) return false;
            _installingCable = true;
            NotifyState();

            var t = new Thread(() =>
            {
                try
                {
                    if (onProgress != null) onProgress("Распаковка встроенного драйвера VB-Cable...");
                    string zipDst = Path.Combine(DriversDir, VBCABLE_RES_NAME);
                    Directory.CreateDirectory(DriversDir);

                    if (!AssetManager.ExtractResourceIfMissing(VBCABLE_RES_NAME, zipDst, true))
                        throw new Exception("Встроенный архив VB-Cable не найден внутри DeskLite.exe");

                    string setupExe = Path.Combine(DriversDir, "VBCABLE_Setup_x64.exe");
                    if (!File.Exists(setupExe))
                    {
                        string rootFull = Path.GetFullPath(DriversDir);
                        if (!rootFull.EndsWith(Path.DirectorySeparatorChar.ToString()))
                            rootFull += Path.DirectorySeparatorChar;
                        using (var za = ZipFile.OpenRead(zipDst))
                        {
                            foreach (var entry in za.Entries)
                            {
                                if (string.IsNullOrEmpty(entry.Name)) continue;
                                string outPath = Path.GetFullPath(Path.Combine(DriversDir, entry.FullName.Replace('/', Path.DirectorySeparatorChar)));
                                if (!outPath.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase)) continue;
                                Directory.CreateDirectory(Path.GetDirectoryName(outPath));
                                entry.ExtractToFile(outPath, true);
                            }
                        }
                    }

                    if (!File.Exists(setupExe))
                        throw new Exception("Не найден VBCABLE_Setup_x64.exe после распаковки");

                    string origRender = GetDefaultEndpointId(0);
                    string origCapture = GetDefaultEndpointId(1);

                    if (onProgress != null) onProgress("Установка виртуального аудиокабеля (подтверди UAC)...");
                    var psi = new ProcessStartInfo
                    {
                        FileName = setupExe,
                        Arguments = "-i -h",
                        WorkingDirectory = DriversDir,
                        UseShellExecute = true,
                        Verb = "runas"
                    };
                    using (var p = Process.Start(psi))
                    {
                        if (p == null) throw new Exception("Не удалось запустить установщик драйвера");
                        p.WaitForExit(45000);
                    }

                    if (onProgress != null) onProgress("Восстановление наушников и микрофона по умолчанию...");
                    Thread.Sleep(2600);
                    ApplyLowLatencyVbCableRegistry();
                    if (!string.IsNullOrEmpty(origRender)) SetDefaultEndpoint(origRender);
                    if (!string.IsNullOrEmpty(origCapture)) SetDefaultEndpoint(origCapture);
                    EnsureVbCableEndpointUnmuted();

                    _cableInstalled = CheckVirtualCableInstalled();
                    _restartAudio = true;
                    _installingCable = false;
                    NotifyState();

                    if (_cableInstalled)
                    {
                        if (onDone != null) onDone(true, "VB-Cable установлен! Ваши основные наушники и микрофон сохранены.");
                    }
                    else
                    {
                        if (onDone != null) onDone(false, "Драйвер установился, но Windows может потребовать перезагрузку ПК.");
                    }
                }
                catch (Exception ex)
                {
                    _installingCable = false;
                    NotifyState();
                    if (onDone != null) onDone(false, "Ошибка установки: " + ex.Message);
                }
            }) { IsBackground = true, Name = "DeskLite-InstallCable" };
            t.SetApartmentState(ApartmentState.MTA);
            t.Start();
            return true;
        }

        // ==================== BLUETOOTH A2DP SINK RECEIVER ====================

        public static List<BtDeviceItem> ListPairedBluetoothPhones()
        {
            var list = new List<BtDeviceItem>();
            try
            {
                string sel = AudioPlaybackConnection.GetDeviceSelector();
                var devs = WaitOp(DeviceInformation.FindAllAsync(sel), 6000);
                if (devs != null)
                {
                    foreach (var d in devs)
                        list.Add(new BtDeviceItem { Id = d.Id, Name = d.Name });
                }
            }
            catch { }
            return list;
        }

        public static List<string> ListCaptureMicNames()
        {
            var list = new List<string>();
            try
            {
                var en = (IMMDeviceEnumerator)new MMDeviceEnumeratorClass();
                IMMDeviceCollection col;
                if (en.EnumAudioEndpoints(1, 1, out col) == 0 && col != null)
                {
                    uint cnt; col.GetCount(out cnt);
                    for (uint i = 0; i < cnt; i++)
                    {
                        IMMDevice dev;
                        if (col.Item(i, out dev) == 0 && dev != null)
                        {
                            string name = GetDeviceFriendlyName(dev);
                            if (!string.IsNullOrEmpty(name) &&
                                name.IndexOf("CABLE Output", StringComparison.OrdinalIgnoreCase) < 0 &&
                                name.IndexOf("VB-Audio", StringComparison.OrdinalIgnoreCase) < 0)
                            {
                                list.Add(name);
                            }
                        }
                    }
                }
            }
            catch { }
            return list;
        }

        public void ConnectBluetoothAsync(string preferredId = null)
        {
            if (_btConnecting) return;
            var t = new Thread(() => ConnectBluetoothSync(preferredId, true)) { IsBackground = true, Name = "DeskLite-BtConn" };
            t.SetApartmentState(ApartmentState.MTA);
            t.Start();
        }

        public void DisconnectBluetooth()
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                lock (_btLock)
                {
                    CloseBtInternal();
                    _btStatusText = "Отключён вручную (жми «Подкл.»)";
                }
                NotifyState();
            });
        }

        // Ensures Windows stays registered as an active A2DP Sink listener (StartAsync),
        // so connecting FROM the phone never fails with a Bluetooth error!
        private void EnsureBtListenerStarted(string preferredId, out BtDeviceItem picked, bool forceRecreate = false)
        {
            picked = null;
            var devs = ListPairedBluetoothPhones();
            if (devs.Count == 0) return;

            string targetId = !string.IsNullOrEmpty(preferredId) ? preferredId : _s.VoiceBtDeviceId;
            if (!string.IsNullOrEmpty(targetId))
                picked = devs.Find(d => string.Equals(d.Id, targetId, StringComparison.OrdinalIgnoreCase));
            if (picked == null) picked = devs[0];

            lock (_btLock)
            {
                // Reuse existing listener if already created for the same phone (unless forced after adapter reset/manual click)
                if (!forceRecreate && _btConn != null && string.Equals(_btActiveId, picked.Id, StringComparison.OrdinalIgnoreCase))
                    return;

                CloseBtInternal();
                var conn = AudioPlaybackConnection.TryCreateFromId(picked.Id);
                if (conn == null) return;

                conn.StateChanged += OnBtStateChanged;
                WaitAct(conn.StartAsync(), 8000);
                _btConn = conn;
                _btActiveId = picked.Id;
                _btDeviceName = picked.Name;
                _btConnected = (conn.State == AudioPlaybackConnectionState.Opened);

                if (string.IsNullOrEmpty(_s.VoiceBtDeviceId))
                {
                    _s.VoiceBtDeviceId = picked.Id;
                    _s.Save();
                }
            }
        }

        public void RefreshBtListenerIfDisconnected()
        {
            if (!_s.VoiceRouterEnabled || _btConnected || _btConnecting) return;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    if (_stopRequested || _btConnected || _btConnecting) return;
                    BtDeviceItem pick;
                    EnsureBtListenerStarted(_s.VoiceBtDeviceId, out pick, true);
                    if (pick != null && !_btConnected)
                    {
                        _btStatusText = "Готов к приёму " + pick.Name + " (подключи с телефона или «Подкл.»)";
                        NotifyState();
                    }
                }
                catch { }
            });
        }

        private void ConnectBluetoothSync(string preferredId, bool userInitiated)
        {
            lock (_btLock)
            {
                if (_btConnecting) return;
                _btConnecting = true;
                if (userInitiated) _btStatusText = "Подключение телефона по Bluetooth...";
            }
            if (userInitiated) NotifyState();

            try
            {
                BtDeviceItem pick;
                bool recreate = userInitiated || (_btAutoFailCount >= 2);
                // On explicit user connect or repeated background failures, recreate stale WinRT handle
                EnsureBtListenerStarted(preferredId, out pick, recreate);
                if (pick == null)
                {
                    lock (_btLock)
                    {
                        _btConnecting = false;
                        _btConnected = false;
                        _btStatusText = "Сопряжённый телефон не найден";
                    }
                    NotifyState();
                    return;
                }

                AudioPlaybackConnection connRef;
                lock (_btLock) { connRef = _btConn; }
                if (connRef == null)
                {
                    lock (_btLock)
                    {
                        _btConnecting = false;
                        _btConnected = false;
                        _btStatusText = "Не удалось запустить A2DP-приёмник";
                    }
                    NotifyState();
                    return;
                }

                bool openTimedOut = false;
                if (connRef.State != AudioPlaybackConnectionState.Opened)
                {
                    bool allowAutoOpen = !userInitiated && _s.VoiceBtAutoConnect &&
                                         (_lastBtDropUtc == DateTime.MinValue || (DateTime.UtcNow - _lastBtDropUtc).TotalSeconds >= 20.0);
                    if (userInitiated || allowAutoOpen)
                    {
                        int timeout = userInitiated ? 4500 : 3200;
                        AudioPlaybackConnectionOpenResult openRes = null;
                        try { openRes = WaitOp(connRef.OpenAsync(), timeout); } catch { }
                        if (openRes == null && connRef.State != AudioPlaybackConnectionState.Opened)
                            openTimedOut = true;
                    }
                }

                // Self-heal hung Windows Bluetooth A2DP services (bthavctpsvc / BTAGService) if OpenAsync timed out
                if (openTimedOut && connRef.State != AudioPlaybackConnectionState.Opened)
                {
                    _btAutoFailCount++;
                    bool canHeal = (DateTime.UtcNow - _lastBtSvcHealUtc).TotalSeconds >= 45.0;
                    if (canHeal && (userInitiated || _btAutoFailCount >= 3))
                    {
                        _lastBtSvcHealUtc = DateTime.UtcNow;
                        _btAutoFailCount = 0;
                        if (userInitiated)
                        {
                            _btStatusText = "Перезапуск служб Bluetooth A2DP...";
                            NotifyState();
                        }
                        if (RestartBluetoothAudioServices())
                        {
                            Thread.Sleep(700);
                            EnsureBtListenerStarted(preferredId, out pick, true);
                            lock (_btLock) { connRef = _btConn; }
                            if (connRef != null && connRef.State != AudioPlaybackConnectionState.Opened)
                            {
                                try { WaitOp(connRef.OpenAsync(), 5000); } catch { }
                            }
                        }
                    }
                }

                if (connRef != null && connRef.State == AudioPlaybackConnectionState.Opened)
                {
                    _btAutoFailCount = 0;
                    _btConnected = true;
                    _btStatusText = "Подключён: " + pick.Name + " (звук в наушниках)";
                    _lastAppliedHeadphoneVol = -1;
                }
                else
                {
                    _btConnected = (connRef != null && connRef.State == AudioPlaybackConnectionState.Opened);
                    if (!_btConnected)
                        _btStatusText = "Готов к приёму " + pick.Name + " (подключи с телефона или «Подкл.»)";
                }

                lock (_btLock) { _btConnecting = false; }

                if (_btConnected)
                {
                    _restartAudio = true;
                    Thread.Sleep(500);
                    ApplyPhoneSessionVolumeNow();
                }
            }
            catch (Exception ex)
            {
                lock (_btLock)
                {
                    _btConnecting = false;
                    _btConnected = (_btConn != null && _btConn.State == AudioPlaybackConnectionState.Opened);
                    if (!_btConnected) _btStatusText = "Ошибка Bluetooth: " + ex.Message;
                }
            }
            NotifyState();
        }

        private void OnBtStateChanged(AudioPlaybackConnection sender, object args)
        {
            // Debounce HFP <-> A2DP rapid flaps (e.g., incoming/rejected phone call) off the callback/UI thread
            int gen = Interlocked.Increment(ref _btStateGen);
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    Thread.Sleep(600);
                    if (gen != Volatile.Read(ref _btStateGen) || _stopRequested) return;

                    bool open = false;
                    try { open = (sender != null && sender.State == AudioPlaybackConnectionState.Opened); } catch { }
                    bool wasOpen = _btConnected;
                    _btConnected = open;
                    if (open)
                    {
                        _btStatusText = "Подключён: " + _btDeviceName + " (звук в наушниках)";
                        _lastAppliedHeadphoneVol = -1;
                        _restartAudio = true;
                        Thread.Sleep(350);
                        if (gen == Volatile.Read(ref _btStateGen) && !_stopRequested)
                            ApplyPhoneSessionVolumeNow();
                    }
                    else if (wasOpen)
                    {
                        // Call/HFP or A2DP drop happened: restart audio session cleanly without blocking UI/hooks
                        _lastBtDropUtc = DateTime.UtcNow;
                        _btStatusText = "Ожидание подключения " + _btDeviceName + " (можно подключать с телефона)";
                        _restartAudio = true;
                    }
                    else
                    {
                        _btStatusText = "Ожидание подключения " + _btDeviceName + " (можно подключать с телефона)";
                    }
                    NotifyState();
                }
                catch { }
            });
        }

        private void CloseBtInternal()
        {
            if (_btConn != null)
            {
                try { _btConn.StateChanged -= OnBtStateChanged; } catch { }
                try { _btConn.Dispose(); } catch { }
                _btConn = null;
            }
            _btConnected = false;
            _btActiveId = null;
        }

        private void BluetoothWatchLoop()
        {
            Thread.Sleep(1200);
            while (!_stopRequested)
            {
                try
                {
                    // Always keep A2DP Sink listener registered so connecting from phone works even when AutoConnect is off
                    if (_s.VoiceRouterEnabled && _btConn == null && !_btConnecting)
                    {
                        BtDeviceItem dummy;
                        EnsureBtListenerStarted(_s.VoiceBtDeviceId, out dummy);
                        if (_btConn != null && !_btConnected)
                        {
                            _btStatusText = "Готов к приёму " + _btDeviceName + " (подключи с телефона или «Подкл.»)";
                            NotifyState();
                        }
                    }

                    if (_s.VoiceRouterEnabled && _s.VoiceBtAutoConnect && !_btConnected && !_btConnecting)
                    {
                        if ((DateTime.UtcNow - _lastBtAutoTry).TotalSeconds >= 18.0)
                        {
                            _lastBtAutoTry = DateTime.UtcNow;
                            ConnectBluetoothSync(_s.VoiceBtDeviceId, false);
                        }
                    }

                    if (_btConnected && !_usingDirectA2dp && _lastAppliedHeadphoneVol != _s.VoicePhoneHeadphoneVol)
                    {
                        ApplyPhoneSessionVolumeNow();
                    }
                }
                catch { }
                Thread.Sleep(800);
            }
        }

        private void ApplyPhoneSessionVolumeNow()
        {
            try
            {
                int targetPct = Math.Max(0, Math.Min(100, _s.VoicePhoneHeadphoneVol));
                // Keep minimum 0.04 when music mode can capture post-volume loopback, or mute if 0
                float vol = targetPct <= 0 ? 0.0f : (targetPct / 100.0f);

                uint audPid = GetAudiosrvPid();
                var en = (IMMDeviceEnumerator)new MMDeviceEnumeratorClass();
                IMMDevice defRender;
                if (en.GetDefaultAudioEndpoint(0, 0, out defRender) != 0 || defRender == null) return;

                Guid mgrId = typeof(IAudioSessionManager2).GUID;
                object mgrObj;
                if (defRender.Activate(ref mgrId, 23, IntPtr.Zero, out mgrObj) != 0 || mgrObj == null) return;
                var mgr = (IAudioSessionManager2)mgrObj;
                IAudioSessionEnumerator se;
                if (mgr.GetSessionEnumerator(out se) != 0 || se == null) return;
                int cnt; se.GetCount(out cnt);
                for (int i = 0; i < cnt; i++)
                {
                    IAudioSessionControl2 sc;
                    if (se.GetSession(i, out sc) != 0 || sc == null) continue;
                    string dn; uint pid;
                    sc.GetDisplayName(out dn);
                    sc.GetProcessId(out pid);
                    bool isBtSession = (!string.IsNullOrEmpty(dn) &&
                        (dn.IndexOf("A2DP", StringComparison.OrdinalIgnoreCase) >= 0 ||
                         (!string.IsNullOrEmpty(_btDeviceName) && dn.IndexOf(_btDeviceName, StringComparison.OrdinalIgnoreCase) >= 0))) ||
                        (audPid > 0 && pid == audPid);
                    if (isBtSession)
                    {
                        var sav = sc as ISimpleAudioVolume;
                        if (sav != null)
                        {
                            Guid ctx = Guid.Empty;
                            if (_usingDirectA2dp)
                            {
                                // DeskLite renders A2DP directly to headphones with clean stereo->8ch upmix & independent volume;
                                // mute Windows' built-in Audiosrv A2DP session to prevent echo/double playback.
                                sav.SetMute(true, ref ctx);
                                _lastAppliedPhoneSessVol = 1.0f;
                                _lastAppliedHeadphoneVol = targetPct;
                            }
                            else
                            {
                                float effective = vol < 0.02f ? 0.0f : vol;
                                sav.SetMute(effective <= 0.001f && !_musicModeActive, ref ctx);
                                sav.SetMasterVolume(effective > 0.001f ? effective : 0.04f, ref ctx);
                                _lastAppliedPhoneSessVol = effective > 0.001f ? effective : 0.04f;
                                _lastAppliedHeadphoneVol = targetPct;
                            }
                        }
                    }
                }

                // Also ensure the underlying Windows A2DP SNK capture endpoint itself is unmuted and at 0.0 dB (NOT scalar 1.0 which is +30 dB!)
                IMMDevice a2dpEp = FindA2dpCaptureDevice();
                if (a2dpEp != null)
                {
                    Guid evId = typeof(IAudioEndpointVolume).GUID;
                    object evObj;
                    if (a2dpEp.Activate(ref evId, 23, IntPtr.Zero, out evObj) == 0 && evObj != null)
                    {
                        var ev = (IAudioEndpointVolume)evObj;
                        Guid g = Guid.Empty;
                        ev.SetMute(false, ref g);
                        ev.SetMasterVolumeLevel(0.0f, ref g);
                    }
                }
            }
            catch { }
        }

        // ==================== WASAPI REAL-TIME AUDIO ROUTER ====================

        private void AudioLoop()
        {
            while (!_stopRequested)
            {
                if (!_s.VoiceRouterEnabled || _installingCable)
                {
                    _audioRunning = false;
                    _liveLevel = 0;
                    _routerStatusText = _installingCable ? "Установка VB-Cable..." : "Маршрутизатор выключен";
                    Thread.Sleep(400);
                    continue;
                }

                _cableInstalled = CheckVirtualCableInstalled();
                if (!_cableInstalled)
                {
                    _audioRunning = false;
                    _liveLevel = 0;
                    _routerStatusText = "Нужен драйвер VB-Cable (нажми «Установить кабель»)";
                    Thread.Sleep(1500);
                    continue;
                }

                _restartAudio = false;
                RunAudioSession();
                if (!_stopRequested) Thread.Sleep(900);
            }
        }

        private static void ApplyLowLatencyVbCableRegistry()
        {
            try
            {
                using (var rk = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\VB-Audio\Cable", true))
                {
                    if (rk != null)
                    {
                        rk.SetValue("VBAudioCableWDM_Latency", 1024, Microsoft.Win32.RegistryValueKind.DWord);
                        rk.SetValue("VBAudioCableWDM_SR", 48000, Microsoft.Win32.RegistryValueKind.DWord);
                    }
                }
            }
            catch { }
        }

        private void RunAudioSession()
        {
            IAudioClient micClient = null, cableClient = null, phoneClient = null, hpClient = null;
            IAudioCaptureClient micCap = null, phoneCap = null;
            IAudioRenderClient cableRen = null, hpRen = null;
            bool timerBoosted = false;

            try
            {
                timeBeginPeriod(1);
                timerBoosted = true;

                var fmt = new WAVEFORMATEX
                {
                    wFormatTag = 3, // IEEE_FLOAT
                    nChannels = 2,
                    nSamplesPerSec = 48000,
                    wBitsPerSample = 32,
                    nBlockAlign = 8,
                    nAvgBytesPerSec = 48000 * 8,
                    cbSize = 0
                };
                Guid acId = typeof(IAudioClient).GUID;
                Guid ccId = typeof(IAudioCaptureClient).GUID;
                Guid rcId = typeof(IAudioRenderClient).GUID;

                IMMDevice cableDev = FindVbCableRenderDevice();
                if (cableDev == null)
                {
                    _routerStatusText = "Не найден вход VB-Cable";
                    return;
                }
                EnsureVbCableEndpointUnmuted();

                // 1. Open VB-Cable Render (48kHz stereo float32, 40ms ring capacity for glitch-free scheduling; latency controlled by targetFillFrames)
                object cObj;
                if (cableDev.Activate(ref acId, 23, IntPtr.Zero, out cObj) != 0) return;
                cableClient = (IAudioClient)cObj;
                if (cableClient.Initialize(0, 0x80000000 | 0x08000000, 400000, 0, ref fmt, IntPtr.Zero) != 0)
                {
                    _routerStatusText = "Сбой инициализации VB-Cable";
                    return;
                }
                object rObj;
                if (cableClient.GetService(ref rcId, out rObj) != 0) return;
                cableRen = (IAudioRenderClient)rObj;
                uint cableBufFrames;
                cableClient.GetBufferSize(out cableBufFrames);

                // 2. Open Physical Mic Capture (selected or default non-CABLE mic, 40ms buffer)
                IMMDevice micDev = !string.IsNullOrWhiteSpace(_s.VoiceMicName)
                    ? FindEndpointBySubstring(1, _s.VoiceMicName, "CABLE")
                    : null;
                if (micDev == null) micDev = FindEndpointBySubstring(1, "", "CABLE");
                string micLabel = micDev != null ? GetDeviceFriendlyName(micDev) : "не найден";
                if (micDev != null)
                {
                    object mObj;
                    if (micDev.Activate(ref acId, 23, IntPtr.Zero, out mObj) == 0)
                    {
                        micClient = (IAudioClient)mObj;
                        if (micClient.Initialize(0, 0x80000000 | 0x08000000, 400000, 0, ref fmt, IntPtr.Zero) == 0)
                        {
                            object mcObj;
                            if (micClient.GetService(ref ccId, out mcObj) == 0)
                                micCap = (IAudioCaptureClient)mcObj;
                        }
                    }
                }

                // 3. Direct Bluetooth A2DP SNK Capture + Direct WASAPI Render to Headphones (fixes multi-channel headset silence & decouples volumes)
                uint hpBufFrames = 0;
                _usingDirectA2dp = false;
                if (_btConnected)
                {
                    IMMDevice a2dpDev = FindA2dpCaptureDevice();
                    if (a2dpDev != null)
                    {
                        try
                        {
                            Guid evId = typeof(IAudioEndpointVolume).GUID;
                            object evObj;
                            if (a2dpDev.Activate(ref evId, 23, IntPtr.Zero, out evObj) == 0 && evObj != null)
                            {
                                var ev = (IAudioEndpointVolume)evObj;
                                Guid g = Guid.Empty;
                                ev.SetMute(false, ref g);
                                ev.SetMasterVolumeLevel(0.0f, ref g);
                            }

                            object aObj;
                            if (a2dpDev.Activate(ref acId, 23, IntPtr.Zero, out aObj) == 0 && aObj != null)
                            {
                                phoneClient = (IAudioClient)aObj;
                                if (phoneClient.Initialize(0, 0x80000000 | 0x08000000, 200000, 0, ref fmt, IntPtr.Zero) == 0)
                                {
                                    object pcObj;
                                    if (phoneClient.GetService(ref ccId, out pcObj) == 0 && pcObj != null)
                                        phoneCap = (IAudioCaptureClient)pcObj;
                                }
                            }

                            // Open default render headphones (default headphones, NOT VB-Cable)
                            if (phoneCap != null)
                            {
                                var en = (IMMDeviceEnumerator)new MMDeviceEnumeratorClass();
                                IMMDevice hpDev;
                                if (en.GetDefaultAudioEndpoint(0, 0, out hpDev) == 0 && hpDev != null)
                                {
                                    string hpName = GetDeviceFriendlyName(hpDev);
                                    if (string.IsNullOrEmpty(hpName) || hpName.IndexOf("VB-Audio", StringComparison.OrdinalIgnoreCase) < 0)
                                    {
                                        object hObj;
                                        if (hpDev.Activate(ref acId, 23, IntPtr.Zero, out hObj) == 0 && hObj != null)
                                        {
                                            hpClient = (IAudioClient)hObj;
                                            if (hpClient.Initialize(0, 0x80000000 | 0x08000000, 400000, 0, ref fmt, IntPtr.Zero) == 0)
                                            {
                                                object hrObj;
                                                if (hpClient.GetService(ref rcId, out hrObj) == 0 && hrObj != null)
                                                {
                                                    hpRen = (IAudioRenderClient)hrObj;
                                                    hpClient.GetBufferSize(out hpBufFrames);
                                                    _usingDirectA2dp = true;
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                        }
                        catch { _usingDirectA2dp = false; }

                        if (!_usingDirectA2dp)
                        {
                            try { if (hpRen != null) Marshal.ReleaseComObject(hpRen); } catch { }
                            try { if (hpClient != null) Marshal.ReleaseComObject(hpClient); } catch { }
                            try { if (phoneCap != null) Marshal.ReleaseComObject(phoneCap); } catch { }
                            try { if (phoneClient != null) Marshal.ReleaseComObject(phoneClient); } catch { }
                            hpRen = null; hpClient = null; phoneCap = null; phoneClient = null;
                        }
                    }
                }

                // Fallback: Isolated Process Loopback on Audiosrv if direct A2DP wasn't active yet
                if (!_usingDirectA2dp)
                {
                    uint audPid = GetAudiosrvPid();
                    if (audPid > 0)
                    {
                        phoneClient = TryOpenProcessLoopback(audPid, ref fmt);
                        if (phoneClient != null)
                        {
                            object pcObj;
                            if (phoneClient.GetService(ref ccId, out pcObj) == 0)
                                phoneCap = (IAudioCaptureClient)pcObj;
                        }
                    }
                }

                // Sync Windows Audiosrv session mute/volume according to _usingDirectA2dp
                ApplyPhoneSessionVolumeNow();

                if (micClient != null && micCap != null) micClient.Start();
                if (phoneClient != null && phoneCap != null) phoneClient.Start();
                if (hpClient != null && hpRen != null) hpClient.Start();
                cableClient.Start();

                _audioRunning = true;
                _routerStatusText = "Активен: " + micLabel + " → VB-Cable (GTA 5)";
                NotifyState();

                var micRing = new FloatRing(48000 * 2 / 4);     // 250ms capacity
                var phoneRing = new FloatRing(48000 * 2 / 4);   // 250ms capacity (to GTA chat)
                var phoneHpRing = new FloatRing(48000 * 2 / 4); // 250ms capacity (to default headphones)
                float[] tmpCap = new float[16384];
                float[] micChunk = new float[8192];
                float[] phChunk = new float[8192];
                float[] hpChunk = new float[8192];
                float[] outChunk = new float[8192];

                int targetFillFrames = 960; // 20ms (2x WASAPI periods) -> zero underrun crackle, still imperceptible latency
                if (targetFillFrames > (int)cableBufFrames / 2) targetFillFrames = (int)cableBufFrames / 2;
                int hpTargetFill = (hpBufFrames > 0) ? Math.Min(1440, (int)hpBufFrames / 2) : 0; // 30ms smooth headphone buffer

                float curHpGain = (float)Math.Pow(Math.Max(0f, Math.Min(1f, _s.VoicePhoneHeadphoneVol / 100.0f)), 2.0);
                float curMicGain = Math.Max(0f, Math.Min(2.5f, _s.VoiceMicChatVol / 100.0f));
                float curPhoneGain = (float)Math.Pow(Math.Max(0f, Math.Min(1.5f, _s.VoicePhoneChatVol / 100.0f)), 2.0) * 0.50f;
                float curMusicFade = 0f;
                float curMicFade = 1f;
                float phoneAgcGain = 1.0f;
                int a2dpProbeCounter = 0;

                while (!_stopRequested && !_restartAudio && _s.VoiceRouterEnabled && !_installingCable)
                {
                    // Drain mic capture
                    if (micCap != null)
                        DrainCapture(micCap, micRing, null, ref tmpCap);

                    // Drain Bluetooth phone capture (direct A2DP -> both chat & headphones; loopback -> chat only)
                    if (phoneCap != null)
                    {
                        float btPk = DrainPhoneCapture(phoneCap, phoneRing, _usingDirectA2dp ? phoneHpRing : null, ref tmpCap, ref phoneAgcGain, _phoneNormalizeEnabled);
                        _btLiveLevel = _btLiveLevel * 0.65f + Math.Min(1.0f, btPk * 1.35f) * 0.35f;
                    }
                    else
                    {
                        _btLiveLevel = 0f;
                        phoneAgcGain = 1.0f;
                    }

                    // Keep rings safely above 2x WASAPI packet size (never trim below 20ms, so no missing-sample crackle!)
                    int maxMicSamples = 48000 * 2 * 55 / 1000;
                    int trimMicTo     = 48000 * 2 * 20 / 1000;
                    if (micRing.Count > maxMicSamples)
                        micRing.Read(micChunk, Math.Min(micChunk.Length, micRing.Count - trimMicTo));

                    int maxPhSamples = 48000 * 2 * 80 / 1000;
                    int trimPhTo     = 48000 * 2 * 25 / 1000;
                    if (phoneRing.Count > maxPhSamples)
                        phoneRing.Read(phChunk, Math.Min(phChunk.Length, phoneRing.Count - trimPhTo));
                    if (phoneHpRing.Count > maxPhSamples)
                        phoneHpRing.Read(hpChunk, Math.Min(hpChunk.Length, phoneHpRing.Count - trimPhTo));

                    // If BT connected while running in loopback fallback, upgrade cleanly to Direct A2DP
                    if (!_usingDirectA2dp && _btConnected && (++a2dpProbeCounter >= 600))
                    {
                        a2dpProbeCounter = 0;
                        if (FindA2dpCaptureDevice() != null)
                        {
                            _restartAudio = true;
                            break;
                        }
                    }

                    // 1) Feed Direct Bluetooth Phone -> Headphones, data-driven so no zero-gaps!
                    if (_usingDirectA2dp && hpClient != null && hpRen != null)
                    {
                        uint hpPad;
                        if (hpClient.GetCurrentPadding(out hpPad) == 0)
                        {
                            int hpNeed = hpTargetFill - (int)hpPad;
                            int hpAvailSrcFrames = phoneHpRing.Count / 2;
                            int hpWriteFrames = 0;
                            if (hpNeed > 0 && hpAvailSrcFrames > 0)
                                hpWriteFrames = Math.Min(hpNeed, hpAvailSrcFrames);
                            else if ((int)hpPad < 240 && hpNeed > 0)
                                hpWriteFrames = Math.Min(hpNeed, 240); // emergency silence only if <5ms left

                            if (hpWriteFrames >= 48)
                            {
                                uint hpAvailBuf = hpBufFrames - hpPad;
                                uint hpWrite = (uint)Math.Min(hpWriteFrames, (int)hpAvailBuf);
                                int hpSamples = (int)hpWrite * 2;
                                if (hpSamples > hpChunk.Length) hpChunk = new float[hpSamples];

                                int hRead = phoneHpRing.Read(hpChunk, hpSamples);
                                float hpNorm = Math.Max(0f, Math.Min(1.0f, _s.VoicePhoneHeadphoneVol / 100.0f));
                                float targetHpGain = hpNorm * hpNorm;
                                if (_musicModeActive && _talkOverActive && _talkOverEnabled && _talkOverDuckHp)
                                    targetHpGain *= 0.25f;
                                for (int i = 0; i < hRead; i++)
                                {
                                    curHpGain += (targetHpGain - curHpGain) * 0.004f;
                                    float v = hpChunk[i] * curHpGain;
                                    if (v > 0.99f) v = 0.99f;
                                    else if (v < -0.99f) v = -0.99f;
                                    hpChunk[i] = v;
                                }
                                if (hRead < hpSamples) Array.Clear(hpChunk, hRead, hpSamples - hRead);

                                IntPtr pHpDst;
                                if (hpRen.GetBuffer(hpWrite, out pHpDst) == 0 && pHpDst != IntPtr.Zero)
                                {
                                    Marshal.Copy(hpChunk, 0, pHpDst, hpSamples);
                                    hpRen.ReleaseBuffer(hpWrite, 0);
                                }
                            }
                        }
                        else
                        {
                            _restartAudio = true;
                            break;
                        }
                    }

                    // 2) Feed VB-Cable render buffer (GTA 5 Voice Input) — DATA-DRIVEN to eliminate underrun crackle!
                    uint padding;
                    if (cableClient.GetCurrentPadding(out padding) != 0) break;

                    bool musicOn = _musicModeActive;
                    bool talkOver = musicOn && _talkOverActive && _talkOverEnabled;
                    bool effectiveMusic = musicOn && !talkOver;
                    bool mixMic = _s.VoiceMixMicWithMusic;
                    if (!musicOn) phoneRing.Clear();
                    else if (!mixMic && !talkOver) micRing.Clear();

                    int needFrames = targetFillFrames - (int)padding;
                    int srcFrames = !effectiveMusic
                        ? (micRing.Count / 2)
                        : (mixMic ? Math.Max(phoneRing.Count / 2, micRing.Count / 2) : (phoneRing.Count / 2));

                    int wantWrite = 0;
                    if (needFrames > 0 && srcFrames > 0)
                    {
                        // Write only frames we actually have ready -> zero artificial zero-holes between 10ms mic packets!
                        wantWrite = Math.Min(needFrames, srcFrames);
                    }
                    else if ((int)padding < 240 && needFrames > 0)
                    {
                        // Only pad silence if VB-Cable has <5ms left (e.g., source paused or not producing yet)
                        wantWrite = Math.Min(needFrames, 240);
                    }

                    if (wantWrite >= 48)
                    {
                        uint avail = cableBufFrames - padding;
                        uint writeFrames = (uint)Math.Min(wantWrite, (int)avail);
                        int samples = (int)writeFrames * 2;
                        if (samples > outChunk.Length)
                        {
                            outChunk = new float[samples];
                            micChunk = new float[samples];
                            phChunk = new float[samples];
                        }

                        bool limiter = _s.VoiceChatLimiter;

                        float targetMicGain = Math.Max(0f, Math.Min(2.5f, _s.VoiceMicChatVol / 100.0f));
                        float targetPhoneGain;
                        float phNorm = Math.Max(0f, Math.Min(1.5f, _s.VoicePhoneChatVol / 100.0f));
                        if (_usingDirectA2dp)
                        {
                            targetPhoneGain = phNorm * phNorm * 0.50f;
                        }
                        else
                        {
                            float sessVol = Math.Max(0.12f, _lastAppliedPhoneSessVol);
                            float chatComp = Math.Min(5.0f, 1.0f / sessVol);
                            targetPhoneGain = phNorm * phNorm * 0.50f * chatComp;
                        }

                        int mRead = 0, pRead = 0;
                        if (!effectiveMusic || mixMic)
                            mRead = micRing.Read(micChunk, samples);
                        if (musicOn)
                            pRead = phoneRing.Read(phChunk, samples);

                        float targetMusicFade = effectiveMusic ? 1f : 0f;
                        float targetMicFade = (!effectiveMusic || mixMic) ? 1f : 0f;

                        float peak = 0f;
                        for (int i = 0; i < samples; i++)
                        {
                            curMicGain += (targetMicGain - curMicGain) * 0.004f;
                            curPhoneGain += (targetPhoneGain - curPhoneGain) * 0.004f;
                            curMusicFade += (targetMusicFade - curMusicFade) * 0.012f;
                            curMicFade += (targetMicFade - curMicFade) * 0.012f;

                            float v = 0f;
                            if (i < pRead && curMusicFade > 0.001f)
                                v += phChunk[i] * curPhoneGain * curMusicFade;
                            if (i < mRead && curMicFade > 0.001f)
                                v += micChunk[i] * curMicGain * curMicFade;

                            if (limiter)
                            {
                                if (v > 0.7f || v < -0.7f)
                                    v = (float)Math.Tanh(v * 1.15) * 0.94f;
                            }
                            else
                            {
                                if (v > 0.98f) v = 0.98f;
                                else if (v < -0.98f) v = -0.98f;
                            }

                            outChunk[i] = v;
                            float av = Math.Abs(v);
                            if (av > peak) peak = av;
                        }

                        IntPtr pDst;
                        if (cableRen.GetBuffer(writeFrames, out pDst) == 0 && pDst != IntPtr.Zero)
                        {
                            Marshal.Copy(outChunk, 0, pDst, samples);
                            cableRen.ReleaseBuffer(writeFrames, 0);
                        }

                        _liveLevel = _liveLevel * 0.55f + Math.Min(1.0f, peak * 1.35f) * 0.45f;
                    }

                    Thread.Sleep(1);
                }
            }
            catch (Exception ex)
            {
                _routerStatusText = "Перезапуск аудио: " + ex.Message;
            }
            finally
            {
                if (timerBoosted) { try { timeEndPeriod(1); } catch { } }
                _audioRunning = false;
                _usingDirectA2dp = false;
                _liveLevel = 0;
                _btLiveLevel = 0;
                try { if (micClient != null) micClient.Stop(); } catch { }
                try { if (phoneClient != null) phoneClient.Stop(); } catch { }
                try { if (hpClient != null) hpClient.Stop(); } catch { }
                try { if (cableClient != null) cableClient.Stop(); } catch { }
                try { if (micCap != null) Marshal.ReleaseComObject(micCap); } catch { }
                try { if (phoneCap != null) Marshal.ReleaseComObject(phoneCap); } catch { }
                try { if (hpRen != null) Marshal.ReleaseComObject(hpRen); } catch { }
                try { if (cableRen != null) Marshal.ReleaseComObject(cableRen); } catch { }
                try { if (micClient != null) Marshal.ReleaseComObject(micClient); } catch { }
                try { if (phoneClient != null) Marshal.ReleaseComObject(phoneClient); } catch { }
                try { if (hpClient != null) Marshal.ReleaseComObject(hpClient); } catch { }
                try { if (cableClient != null) Marshal.ReleaseComObject(cableClient); } catch { }
            }
        }

        private static float DrainCapture(IAudioCaptureClient cap, FloatRing ringA, FloatRing ringB, ref float[] tmp)
        {
            float peak = 0f;
            uint nextFrames;
            while (cap.GetNextPacketSize(out nextFrames) == 0 && nextFrames > 0)
            {
                IntPtr pData;
                uint nRead, flags;
                ulong pos, qpc;
                if (cap.GetBuffer(out pData, out nRead, out flags, out pos, out qpc) != 0) break;
                int samples = (int)nRead * 2;
                if (samples > 0)
                {
                    if (samples > tmp.Length) tmp = new float[samples];
                    if ((flags & 2) != 0 || pData == IntPtr.Zero)
                    {
                        Array.Clear(tmp, 0, samples);
                    }
                    else
                    {
                        Marshal.Copy(pData, tmp, 0, samples);
                        for (int i = 0; i < samples; i += 4)
                        {
                            float av = Math.Abs(tmp[i]);
                            if (av > peak) peak = av;
                        }
                    }
                    if (ringA != null) ringA.Write(tmp, samples);
                    if (ringB != null) ringB.Write(tmp, samples);
                }
                cap.ReleaseBuffer(nRead);
            }
            return peak;
        }

        // Real-time RMS loudness normalizer (AGC + soft-knee limiter) for Bluetooth phone audio:
        // Evens out loud mastered music (-7 LUFS, Yandex Music) and quiet speech/videos (-20 LUFS, YouTube)
        // with a noise gate so pauses never pump background hiss and linear per-sample ramp for zero clicks.
        private static float DrainPhoneCapture(
            IAudioCaptureClient cap, FloatRing ringA, FloatRing ringB,
            ref float[] tmp, ref float agcGain, bool normalizeEnabled)
        {
            float peak = 0f;
            uint nextFrames;
            while (cap.GetNextPacketSize(out nextFrames) == 0 && nextFrames > 0)
            {
                IntPtr pData;
                uint nRead, flags;
                ulong pos, qpc;
                if (cap.GetBuffer(out pData, out nRead, out flags, out pos, out qpc) != 0) break;
                int samples = (int)nRead * 2;
                if (samples > 0)
                {
                    if (samples > tmp.Length) tmp = new float[samples];
                    if ((flags & 2) != 0 || pData == IntPtr.Zero)
                    {
                        Array.Clear(tmp, 0, samples);
                        agcGain += (1.0f - agcGain) * 0.005f;
                    }
                    else
                    {
                        Marshal.Copy(pData, tmp, 0, samples);

                        if (normalizeEnabled)
                        {
                            double sumSq = 0.0;
                            for (int i = 0; i < samples; i++)
                            {
                                float s = tmp[i];
                                sumSq += s * s;
                            }
                            float rms = (float)Math.Sqrt(sumSq / samples);
                            float prevGain = agcGain;
                            float dtSec = (float)nRead / 48000.0f;

                            if (rms < 0.008f)
                            {
                                // Silence / pause gate: gently drift toward unity instead of boosting noise floor
                                float relax = 1.0f - (float)Math.Exp(-dtSec / 3.0f);
                                agcGain += (1.0f - agcGain) * relax;
                            }
                            else
                            {
                                const float targetRms = 0.20f; // ~ -14 dBFS RMS
                                float desired = targetRms / rms;
                                if (desired < 0.45f) desired = 0.45f;      // -7 dB floor (tame brickwalled tracks)
                                else if (desired > 3.2f) desired = 3.2f;   // +10 dB ceiling (lift quiet YouTube videos)

                                // Fast attack (70ms) on loud bursts, smooth release (650ms) on quiet speech
                                float tau = (desired < agcGain) ? 0.07f : 0.65f;
                                float alpha = 1.0f - (float)Math.Exp(-dtSec / tau);
                                agcGain += (desired - agcGain) * alpha;
                            }

                            float invN = 1.0f / samples;
                            float deltaG = agcGain - prevGain;
                            for (int i = 0; i < samples; i++)
                            {
                                float g = prevGain + deltaG * (i * invN);
                                float v = tmp[i] * g;
                                if (v > 0.78f || v < -0.78f)
                                    v = (float)Math.Tanh(v * 1.12) * 0.95f;
                                tmp[i] = v;
                                float av = Math.Abs(v);
                                if (av > peak) peak = av;
                            }
                        }
                        else
                        {
                            agcGain = 1.0f;
                            for (int i = 0; i < samples; i += 4)
                            {
                                float av = Math.Abs(tmp[i]);
                                if (av > peak) peak = av;
                            }
                        }
                    }
                    if (ringA != null) ringA.Write(tmp, samples);
                    if (ringB != null) ringB.Write(tmp, samples);
                }
                cap.ReleaseBuffer(nRead);
            }
            return peak;
        }

        private static IAudioClient TryOpenProcessLoopback(uint pid, ref WAVEFORMATEX fmt)
        {
            IntPtr pAp = IntPtr.Zero, pPv = IntPtr.Zero;
            try
            {
                var ap = new AUDIOCLIENT_ACTIVATION_PARAMS
                {
                    ActivationType = 1,
                    P = new AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS { TargetProcessId = pid, ProcessLoopbackMode = 0 }
                };
                pAp = Marshal.AllocHGlobal(Marshal.SizeOf(ap));
                Marshal.StructureToPtr(ap, pAp, false);
                var pv = new PROPVARIANT_BLOB
                {
                    vt = 65,
                    blob = new BLOB { cbSize = (uint)Marshal.SizeOf(ap), pBlobData = pAp }
                };
                pPv = Marshal.AllocHGlobal(Marshal.SizeOf(pv));
                Marshal.StructureToPtr(pv, pPv, false);

                var h = new LoopbackHandler();
                Guid acId = typeof(IAudioClient).GUID;
                IActivateAudioInterfaceAsyncOperation op;
                int hr = ActivateAudioInterfaceAsync(VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK, ref acId, pPv, h, out op);
                if (hr == 0 && h.Done.WaitOne(4000) && h.Hr == 0 && h.Obj != null)
                {
                    var client = (IAudioClient)h.Obj;
                    if (client.Initialize(0, 0x00020000 | 0x80000000 | 0x08000000, 400000, 0, ref fmt, IntPtr.Zero) == 0)
                        return client;
                    try { Marshal.ReleaseComObject(client); } catch { }
                }
            }
            catch { }
            finally
            {
                if (pPv != IntPtr.Zero) Marshal.FreeHGlobal(pPv);
                if (pAp != IntPtr.Zero) Marshal.FreeHGlobal(pAp);
            }
            return null;
        }

        // ==================== HOTKEY HOOK & AUTO-PTT (HARDWARE SCANCODE) ====================

        public void UpdateHooks()
        {
            if (_uiHost != null && _uiHost.IsHandleCreated && _uiHost.InvokeRequired)
            {
                _uiHost.BeginInvoke(new Action(UpdateHooks));
                return;
            }

            UnhookAll();
            if (!_s.VoiceRouterEnabled) return;

            IntPtr hMod = NativeMethods.GetModuleHandle(null);
            uint hVk; bool hCtrl, hAlt, hShift; int hMouseX;
            bool hasHk = HotkeyUtil.TryParse(HotkeyUtil.ResolveVoiceHotkey(_s), out hVk, out hCtrl, out hAlt, out hShift, out hMouseX);

            uint pVk; bool pC, pA, pS; int pMx;
            bool hasPttKey = _talkOverEnabled && HotkeyUtil.TryParse(HotkeyUtil.ResolveVoicePtt(_s), out pVk, out pC, out pA, out pS, out pMx) && pMx == 0 && pVk != 0;

            if (hasHk && hMouseX > 0)
                _mouseHook = NativeMethods.SetWindowsHookEx(NativeMethods.WH_MOUSE_LL, _mouseProc, hMod, 0);
            if ((hasHk && hMouseX == 0) || hasPttKey)
                _kbdHook = NativeMethods.SetWindowsHookEx(NativeMethods.WH_KEYBOARD_LL, _kbdProc, hMod, 0);
        }

        private void UnhookAll()
        {
            if (_kbdHook != IntPtr.Zero) { NativeMethods.UnhookWindowsHookEx(_kbdHook); _kbdHook = IntPtr.Zero; }
            if (_mouseHook != IntPtr.Zero) { NativeMethods.UnhookWindowsHookEx(_mouseHook); _mouseHook = IntPtr.Zero; }
            _hotkeyHeldDown = false;
            _talkOverActive = false;
        }

        private static bool IsModifierVk(uint vk)
        {
            return vk == 0x5B || vk == 0x5C || // VK_LWIN, VK_RWIN
                   vk == 0x10 || vk == 0xA0 || vk == 0xA1 || // SHIFT
                   vk == 0x11 || vk == 0xA2 || vk == 0xA3 || // CTRL
                   vk == 0x12 || vk == 0xA4 || vk == 0xA5;   // ALT
        }

        private IntPtr OnKeyboardHook(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0 && _s.VoiceRouterEnabled)
            {
                int msg = wParam.ToInt32();
                bool isDown = (msg == NativeMethods.WM_KEYDOWN || msg == NativeMethods.WM_SYSKEYDOWN);
                bool isUp = (msg == NativeMethods.WM_KEYUP || msg == NativeMethods.WM_SYSKEYUP);
                if (isDown || isUp)
                {
                    var ks = (NativeMethods.KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(NativeMethods.KBDLLHOOKSTRUCT));
                    // Never intercept or delay modifier keys (prevents stuck Win/Ctrl/Alt on BT/audio transitions)
                    if (!IsModifierVk(ks.vkCode) && (ks.flags & NativeMethods.LLKHF_INJECTED) == 0)
                    {
                        if (MatchesKeyboardHotkey(ks.vkCode, ks.flags, isDown))
                        {
                            bool downCopy = isDown;
                            ThreadPool.QueueUserWorkItem(_ => { try { HandleHotkeyEdge(downCopy); } catch { } });
                            if (isDown && ks.vkCode != (uint)Keys.CapsLock)
                                return (IntPtr)1;
                        }
                        else if (_musicModeActive && _talkOverEnabled)
                        {
                            uint pVk; bool pC, pA, pS; int pMx;
                            if (HotkeyUtil.TryParse(HotkeyUtil.ResolveVoicePtt(_s), out pVk, out pC, out pA, out pS, out pMx) &&
                                pMx == 0 && pVk != 0 && ks.vkCode == pVk)
                            {
                                if (isDown && !_talkOverActive)
                                {
                                    _talkOverActive = true;
                                    ThreadPool.QueueUserWorkItem(_ => NotifyState());
                                }
                                else if (isUp && _talkOverActive)
                                {
                                    _talkOverActive = false;
                                    ThreadPool.QueueUserWorkItem(_ => NotifyState());
                                    // Swallow physical KEYUP when Auto-PTT is holding the chat key so game keeps mic open for music!
                                    if (_pttCurrentlyHeld)
                                        return (IntPtr)1;
                                }
                            }
                        }
                    }
                }
            }
            return NativeMethods.CallNextHookEx(_kbdHook, nCode, wParam, lParam);
        }

        private IntPtr OnMouseHook(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0 && _s.VoiceRouterEnabled)
            {
                int msg = wParam.ToInt32();
                bool isDown = (msg == NativeMethods.WM_XBUTTONDOWN);
                bool isUp = (msg == NativeMethods.WM_XBUTTONUP);
                if (isDown || isUp)
                {
                    var ms = (NativeMethods.MSLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(NativeMethods.MSLLHOOKSTRUCT));
                    int btn = (int)((ms.mouseData >> 16) & 0xFFFF);
                    uint dummyVk; bool dc, da, ds; int mx;
                    bool match = HotkeyUtil.TryParse(HotkeyUtil.ResolveVoiceHotkey(_s), out dummyVk, out dc, out da, out ds, out mx) && mx == btn;
                    if (match)
                    {
                        bool downCopy = isDown;
                        ThreadPool.QueueUserWorkItem(_ => { try { HandleHotkeyEdge(downCopy); } catch { } });
                    }
                }
            }
            return NativeMethods.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
        }

        private bool MatchesKeyboardHotkey(uint vk, uint flags, bool isDown)
        {
            uint targetVk; bool needCtrl, needAlt, needShift; int mx;
            if (!HotkeyUtil.TryParse(HotkeyUtil.ResolveVoiceHotkey(_s), out targetVk, out needCtrl, out needAlt, out needShift, out mx))
                return false;
            if (mx > 0 || vk != targetVk) return false;
            if (!isDown && _hotkeyHeldDown) return true;

            bool ctrl = (NativeMethods.GetAsyncKeyState(NativeMethods.VK_CONTROL) & 0x8000) != 0;
            bool alt = (flags & NativeMethods.LLKHF_ALTDOWN) != 0 || (NativeMethods.GetAsyncKeyState(NativeMethods.VK_MENU) & 0x8000) != 0;
            bool shift = (NativeMethods.GetAsyncKeyState(NativeMethods.VK_SHIFT) & 0x8000) != 0;
            return ctrl == needCtrl && alt == needAlt && shift == needShift;
        }

        private void HandleHotkeyEdge(bool isDown)
        {
            if (_s.VoiceHotkeyHoldMode)
            {
                if (isDown && !_hotkeyHeldDown)
                {
                    _hotkeyHeldDown = true;
                    SetMusicMode(true);
                }
                else if (!isDown && _hotkeyHeldDown)
                {
                    _hotkeyHeldDown = false;
                    SetMusicMode(false);
                }
            }
            else
            {
                if (isDown && !_hotkeyHeldDown)
                {
                    _hotkeyHeldDown = true;
                    SetMusicMode(!_musicModeActive);
                }
                else if (!isDown)
                {
                    _hotkeyHeldDown = false;
                }
            }
        }

        private void UpdateAutoPtt(bool hold)
        {
            uint pttVk; bool c, a, s; int mx;
            ushort vk = (HotkeyUtil.TryParse(HotkeyUtil.ResolveVoicePtt(_s), out pttVk, out c, out a, out s, out mx) && mx == 0)
                ? (ushort)pttVk
                : (ushort)0;
            if (vk == 0)
            {
                if (_pttCurrentlyHeld) { _pttCurrentlyHeld = false; }
                return;
            }
            if (hold == _pttCurrentlyHeld) return;
            _pttCurrentlyHeld = hold;
            SendHardwareKey(vk, !hold);
        }

        private static ushort GetPttVk(VoicePttPreset preset)
        {
            switch (preset)
            {
                case VoicePttPreset.KeyN: return (ushort)Keys.N;
                case VoicePttPreset.KeyV: return (ushort)Keys.V;
                case VoicePttPreset.KeyB: return (ushort)Keys.B;
                case VoicePttPreset.KeyC: return (ushort)Keys.C;
                case VoicePttPreset.KeyT: return (ushort)Keys.T;
                case VoicePttPreset.KeyX: return (ushort)Keys.X;
                case VoicePttPreset.KeyZ: return (ushort)Keys.Z;
                default: return 0;
            }
        }

        public static string GetPttShortName(VoicePttPreset p)
        {
            switch (p)
            {
                case VoicePttPreset.KeyN: return "N";
                case VoicePttPreset.KeyV: return "V";
                case VoicePttPreset.KeyB: return "B";
                case VoicePttPreset.KeyC: return "C";
                case VoicePttPreset.KeyT: return "T";
                case VoicePttPreset.KeyX: return "X";
                case VoicePttPreset.KeyZ: return "Z";
                default: return "Выкл";
            }
        }

        public static string GetHotkeyShortName(VoiceHotkeyPreset p)
        {
            switch (p)
            {
                case VoiceHotkeyPreset.F9: return "F9";
                case VoiceHotkeyPreset.F8: return "F8";
                case VoiceHotkeyPreset.F10: return "F10";
                case VoiceHotkeyPreset.AltM: return "Alt+M";
                case VoiceHotkeyPreset.CapsLock: return "CapsLock";
                case VoiceHotkeyPreset.NumPad0: return "Num 0";
                case VoiceHotkeyPreset.NumPadMultiply: return "Num *";
                case VoiceHotkeyPreset.MouseX1: return "Мышь X1";
                case VoiceHotkeyPreset.MouseX2: return "Мышь X2";
                default: return "F9";
            }
        }

        private static void SendHardwareKey(ushort vk, bool keyUp)
        {
            try
            {
                ushort scan = (ushort)NativeMethods.MapVirtualKey(vk, 0);
                var inp = new NativeMethods.INPUT[1];
                inp[0].type = 1; // INPUT_KEYBOARD
                inp[0].u.ki.wVk = 0;
                inp[0].u.ki.wScan = scan;
                inp[0].u.ki.dwFlags = NativeMethods.KEYEVENTF_SCANCODE | (keyUp ? NativeMethods.KEYEVENTF_KEYUP : 0);
                NativeMethods.SendInput(1, inp, Marshal.SizeOf(typeof(NativeMethods.INPUT)));
            }
            catch { }
        }

        // ==================== HELPERS ====================

        // Finds the hidden Windows Bluetooth A2DP SNK capture endpoint directly via MMDevices registry + IMMDeviceEnumerator.GetDevice
        private IMMDevice FindA2dpCaptureDevice()
        {
            try
            {
                var en = (IMMDeviceEnumerator)new MMDeviceEnumeratorClass();
                string bestGuid = null;
                using (var capRoot = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Capture", false))
                {
                    if (capRoot != null)
                    {
                        foreach (string sub in capRoot.GetSubKeyNames())
                        {
                            try
                            {
                                using (var devKey = capRoot.OpenSubKey(sub, false))
                                {
                                    if (devKey == null) continue;
                                    object stObj = devKey.GetValue("DeviceState");
                                    if (stObj == null || Convert.ToInt32(stObj) != 1) continue; // Active only
                                    using (var props = devKey.OpenSubKey("Properties", false))
                                    {
                                        if (props == null) continue;
                                        string desc = props.GetValue("{b3f8fa53-0004-438e-9003-51a46e139bfc},6") as string;
                                        if (string.IsNullOrEmpty(desc)) continue;
                                        if (desc.IndexOf("A2DP SNK", StringComparison.OrdinalIgnoreCase) >= 0)
                                        {
                                            bestGuid = sub;
                                            if (!string.IsNullOrEmpty(_btDeviceName) &&
                                                desc.IndexOf(_btDeviceName, StringComparison.OrdinalIgnoreCase) >= 0)
                                                break;
                                        }
                                    }
                                }
                            }
                            catch { }
                        }
                    }
                }

                if (!string.IsNullOrEmpty(bestGuid))
                {
                    IMMDevice dev;
                    if (en.GetDevice("{0.0.1.00000000}." + bestGuid, out dev) == 0 && dev != null)
                    {
                        int st;
                        if (dev.GetState(out st) == 0 && st == 1)
                            return dev;
                    }
                }
            }
            catch { }

            return FindEndpointBySubstring(1, "A2DP SNK", null);
        }

        private static IMMDevice FindVbCableRenderDevice()
        {
            // Prefer standard 2-ch VB-Cable input ("Динамики (VB-Audio Virtual Cable)" or "CABLE Input"), NOT "CABLE In 16ch"!
            IMMDevice dev = FindEndpointBySubstring(0, "VB-Audio Virtual Cable", "16ch");
            if (dev == null) dev = FindEndpointBySubstring(0, "CABLE Input", "16ch");
            if (dev == null) dev = FindEndpointBySubstring(0, "VB-Audio", "16");
            return dev;
        }

        private static void EnsureVbCableEndpointUnmuted()
        {
            try
            {
                var dev = FindVbCableRenderDevice();
                if (dev == null) return;
                Guid iid = typeof(IAudioEndpointVolume).GUID;
                object obj;
                if (dev.Activate(ref iid, 23, IntPtr.Zero, out obj) == 0 && obj != null)
                {
                    var vol = (IAudioEndpointVolume)obj;
                    Guid g = Guid.Empty;
                    vol.SetMute(false, ref g);
                    vol.SetMasterVolumeLevelScalar(1.0f, ref g);
                }
            }
            catch { }
        }

        private static IMMDevice FindEndpointBySubstring(int dataFlow, string matchSub, string excludeSub)
        {
            try
            {
                var en = (IMMDeviceEnumerator)new MMDeviceEnumeratorClass();
                IMMDeviceCollection col;
                if (en.EnumAudioEndpoints(dataFlow, 1, out col) != 0 || col == null) return null;
                uint cnt; col.GetCount(out cnt);
                for (uint i = 0; i < cnt; i++)
                {
                    IMMDevice dev;
                    if (col.Item(i, out dev) != 0 || dev == null) continue;
                    string name = GetDeviceFriendlyName(dev);
                    if (string.IsNullOrEmpty(name)) continue;
                    if (!string.IsNullOrEmpty(excludeSub) && name.IndexOf(excludeSub, StringComparison.OrdinalIgnoreCase) >= 0)
                        continue;
                    if (string.IsNullOrEmpty(matchSub) || name.IndexOf(matchSub, StringComparison.OrdinalIgnoreCase) >= 0)
                        return dev;
                }
            }
            catch { }
            return null;
        }

        private static string GetDeviceFriendlyName(IMMDevice dev)
        {
            try
            {
                IPropertyStore ps;
                if (dev.OpenPropertyStore(0, out ps) != 0 || ps == null) return "";
                var pk = new PROPERTYKEY { fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), pid = 14 };
                PROPVARIANT pv;
                if (ps.GetValue(ref pk, out pv) == 0 && pv.vt == 31 && pv.p1 != IntPtr.Zero)
                    return Marshal.PtrToStringUni(pv.p1) ?? "";
            }
            catch { }
            return "";
        }

        private static string GetDefaultEndpointId(int dataFlow)
        {
            try
            {
                var en = (IMMDeviceEnumerator)new MMDeviceEnumeratorClass();
                IMMDevice dev;
                if (en.GetDefaultAudioEndpoint(dataFlow, 0, out dev) == 0 && dev != null)
                {
                    string id;
                    if (dev.GetId(out id) == 0) return id;
                }
            }
            catch { }
            return null;
        }

        private static void SetDefaultEndpoint(string deviceId)
        {
            try
            {
                var pc = (IPolicyConfig)new PolicyConfigClient();
                pc.SetDefaultEndpoint(deviceId, 0);
                pc.SetDefaultEndpoint(deviceId, 1);
                pc.SetDefaultEndpoint(deviceId, 2);
            }
            catch { }
        }

        private static uint GetAudiosrvPid()
        {
            IntPtr scm = IntPtr.Zero, svc = IntPtr.Zero, buf = IntPtr.Zero;
            try
            {
                scm = OpenSCManager(null, null, 0x0001); // SC_MANAGER_CONNECT
                if (scm == IntPtr.Zero) return 0;
                svc = OpenService(scm, "Audiosrv", 0x0004); // SERVICE_QUERY_STATUS
                if (svc == IntPtr.Zero) return 0;
                uint size = (uint)Marshal.SizeOf(typeof(SERVICE_STATUS_PROCESS));
                buf = Marshal.AllocHGlobal((int)size);
                uint needed;
                if (QueryServiceStatusEx(svc, 0, buf, size, out needed))
                {
                    var st = (SERVICE_STATUS_PROCESS)Marshal.PtrToStructure(buf, typeof(SERVICE_STATUS_PROCESS));
                    return st.dwProcessId;
                }
            }
            catch { }
            finally
            {
                if (buf != IntPtr.Zero) Marshal.FreeHGlobal(buf);
                if (svc != IntPtr.Zero) CloseServiceHandle(svc);
                if (scm != IntPtr.Zero) CloseServiceHandle(scm);
            }
            return 0;
        }

        private static bool RestartBluetoothAudioServices()
        {
            // Pure Win32 SCM restart (zero powershell/sc.exe spawning) to unfreeze stuck Windows A2DP Sink services
            bool anyRestarted = false;
            string[] names = new[] { "bthavctpsvc", "BTAGService" };
            IntPtr scm = IntPtr.Zero;
            try
            {
                scm = OpenSCManager(null, null, 0x0001); // SC_MANAGER_CONNECT
                if (scm == IntPtr.Zero) return false;

                foreach (string name in names)
                {
                    IntPtr svc = IntPtr.Zero;
                    try
                    {
                        // SERVICE_QUERY_STATUS (0x04) | SERVICE_START (0x10) | SERVICE_STOP (0x20)
                        svc = OpenService(scm, name, 0x0034);
                        if (svc == IntPtr.Zero) continue;

                        SERVICE_STATUS st;
                        ControlService(svc, 1, out st); // SERVICE_CONTROL_STOP
                        for (int i = 0; i < 15; i++)
                        {
                            Thread.Sleep(100);
                            if (IsServiceInState(svc, 1)) break; // SERVICE_STOPPED
                        }

                        if (StartService(svc, 0, IntPtr.Zero))
                        {
                            for (int i = 0; i < 15; i++)
                            {
                                Thread.Sleep(100);
                                if (IsServiceInState(svc, 4)) { anyRestarted = true; break; } // SERVICE_RUNNING
                            }
                        }
                    }
                    catch { }
                    finally { if (svc != IntPtr.Zero) CloseServiceHandle(svc); }
                }
            }
            catch { }
            finally { if (scm != IntPtr.Zero) CloseServiceHandle(scm); }
            return anyRestarted;
        }

        private static bool IsServiceInState(IntPtr svc, uint desiredState)
        {
            IntPtr buf = IntPtr.Zero;
            try
            {
                uint size = (uint)Marshal.SizeOf(typeof(SERVICE_STATUS_PROCESS));
                buf = Marshal.AllocHGlobal((int)size);
                uint needed;
                if (QueryServiceStatusEx(svc, 0, buf, size, out needed))
                {
                    var st = (SERVICE_STATUS_PROCESS)Marshal.PtrToStructure(buf, typeof(SERVICE_STATUS_PROCESS));
                    return st.dwCurrentState == desiredState;
                }
            }
            catch { }
            finally { if (buf != IntPtr.Zero) Marshal.FreeHGlobal(buf); }
            return false;
        }

        private static T WaitOp<T>(IAsyncOperation<T> op, int timeoutMs)
        {
            if (op == null) return default(T);
            using (var ev = new ManualResetEvent(false))
            {
                op.Completed = (info, st) => { try { ev.Set(); } catch { } };
                if (op.Status == AsyncStatus.Started && !ev.WaitOne(timeoutMs))
                {
                    try { op.Cancel(); } catch { }
                    return default(T);
                }
                return op.Status == AsyncStatus.Completed ? op.GetResults() : default(T);
            }
        }

        private static void WaitAct(IAsyncAction op, int timeoutMs)
        {
            if (op == null) return;
            using (var ev = new ManualResetEvent(false))
            {
                op.Completed = (info, st) => { try { ev.Set(); } catch { } };
                if (op.Status == AsyncStatus.Started && !ev.WaitOne(timeoutMs))
                {
                    try { op.Cancel(); } catch { }
                    return;
                }
                if (op.Status == AsyncStatus.Completed) op.GetResults();
            }
        }

        private void NotifyState()
        {
            var cb = StateChanged;
            if (cb != null) { try { cb(); } catch { } }
        }

        public void Dispose()
        {
            _stopRequested = true;
            ReleaseAllKeysSafety();
            UnhookAll();
            bool gotBtLock = false;
            try
            {
                gotBtLock = Monitor.TryEnter(_btLock, 400);
                if (gotBtLock) CloseBtInternal();
            }
            catch { }
            finally
            {
                if (gotBtLock) Monitor.Exit(_btLock);
            }
            try { if (_audioThread != null) _audioThread.Join(500); } catch { }
            try { if (_btThread != null) _btThread.Join(400); } catch { }
        }
    }
}
