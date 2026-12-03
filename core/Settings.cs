using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;

namespace DeskLite
{
    public enum ClockTheme
    {
        Neon = 0,
        GlassPro = 1,
        Vertical = 2,
        ChronoBar = 3,
        NeonSplit = 4,
        MondClassic = 5,
        CompactMono = 6,
        OrbitRing = 7,
        PosterCard = 8,
        MinimalLine = 9,
        CyberFrame = 10,
        SplitFlip = 11,
        GradientPill = 12,
        DigitalMatrix = 13
    }

    public enum BinTheme
    {
        GlassCapsule = 0,
        NeonCard = 1,
        CompactBadge = 2,
        MinimalText = 3,
        GlassTile = 4,
        OutlinePill = 5,
        CyberBar = 6,
        SoftDock = 7,
        CircleGauge = 8,
        MonoTag = 9
    }

    public enum FontPreset
    {
        Auto = 0,
        HarmonyOS = 1,
        Bahnschrift = 2,
        SegoeUI = 3,
        CascadiaMono = 4,
        Trebuchet = 5,
        Georgia = 6,
        Impact = 7,
        KumbhSans = 8,
        Azonix = 9
    }

    public enum TaskbarMode
    {
        Clear = 0,
        Blur = 1,
        Acrylic = 2,
        Off = 3
    }

    public enum SwitchHotkeyPreset
    {
        AltTilde = 0,
        CtrlAltSpace = 1,
        CtrlShiftM = 2,
        PauseKey = 3
    }

    public enum MinimizeHotkeyPreset
    {
        AltEsc = 0,
        AltM = 1,
        CtrlAltDown = 2,
        Off = 3
    }

    public enum VoiceHotkeyPreset
    {
        F9 = 0,
        F8 = 1,
        F10 = 2,
        AltM = 3,
        CapsLock = 4,
        NumPad0 = 5,
        NumPadMultiply = 6,
        MouseX1 = 7,
        MouseX2 = 8
    }

    public enum VoicePttPreset
    {
        KeyN = 0,
        KeyV = 1,
        KeyB = 2,
        KeyC = 3,
        KeyT = 4,
        KeyX = 5,
        KeyZ = 6,
        Off = 7
    }

    public enum LsfgHotkeyPreset
    {
        CtrlAltS = 0,
        CtrlShiftS = 1,
        AltF11 = 2,
        F11 = 3,
        Off = 4
    }

    public class AppSettings
    {
        public ClockTheme ClockTheme = ClockTheme.Neon;
        public BinTheme BinTheme = BinTheme.GlassCapsule;
        public FontPreset ClockFont = FontPreset.Auto;
        public bool BoldDigits = true;

        public bool ClockRussian = true;
        public bool BinRussian = true;
        public bool ShowSeconds = false;
        public string AccentHex = "#38BDF8";

        public bool ShowClock = true;
        public int ClockX = 1040;
        public int ClockY = 72;
        public float ClockScale = 1.0f;

        public bool ShowBin = true;
        public int BinX = 2310;
        public int BinY = 948;
        public float BinScale = 1.0f;

        public bool ShowMonitorWidget = true;
        public int BarX = 560;
        public int BarY = 1090;
        public float BarScale = 1.0f;
        public bool BarAlwaysOnTop = false;

        public bool WidgetsUnlocked = false;
        public bool PauseOnFullscreen = true;
        public TaskbarMode TaskbarMode = TaskbarMode.Clear;
        public bool ExtendWindowsUnderTaskbar = true;
        public SwitchHotkeyPreset SwitchHotkey = SwitchHotkeyPreset.AltTilde;
        public MinimizeHotkeyPreset MinimizeHotkey = MinimizeHotkeyPreset.AltEsc;
        public bool FocusSecondMonitorWindow = false;

        public bool AioScreenEnabled = true;
        public int AioScreenPage = 0;
        public int AioScreenBrightness = 63;
        public int AioSlot0ThemeId = 0;
        public int AioSlot1ThemeId = 1;
        public string AioSlot0Label = "Неон Маскот (Кот)";
        public string AioSlot1Label = "Минимал Mond";
        public bool AioRotate180 = false;
        public bool AioFlashedRotated180 = false;
        public bool AioOffOnShutdown = true;
        public int AioScreenDataMode = 1; // 1 = CPU/GPU Temps °C
        public int AioSlot4Mode = 1;      // 1 = VRAM %
        public bool AioSwapGpuRam = false;

        // Voice Chat Router (Bluetooth Phone + Physical Mic -> Virtual Cable for GTA 5)
        public bool VoiceRouterEnabled = true;
        public bool VoiceBtAutoConnect = true;
        public string VoiceBtDeviceId = "";
        public string VoiceMicName = "L90";
        public VoiceHotkeyPreset VoiceHotkey = VoiceHotkeyPreset.F9;
        public bool VoiceHotkeyHoldMode = false; // false = toggle, true = hold
        public VoicePttPreset VoicePttKey = VoicePttPreset.KeyN;
        public bool VoiceMixMicWithMusic = false;
        public int VoicePhoneHeadphoneVol = 80;  // 0..100%
        public int VoicePhoneChatVol = 80;       // 0..150%
        public int VoiceMicChatVol = 100;        // 0..200%
        public bool VoiceChatLimiter = true;

        // Wi-Fi Anti-Freeze Guard (native C# port of wifi-autoconfig-guard)
        public bool WifiGuardEnabled = true;
        public string WifiPreferredSsid = "Stocky";

        // Built-in Smart VPN (sing-box + auto best-ping + RU blocked split-tunnel)
        public bool VpnAutoConnect = true;
        public bool VpnRouteAllTraffic = false;  // false = only blocked resources, true = all traffic
        public string VpnSubscriptionUrl = "https://auth.quattro-cloud.ru/kcLcdUt9w4mhSwSm";
        public string VpnSelectedServer = "auto";  // "auto" or specific server tag
        public bool VpnBypassGames = true;       // keep games & Steam direct for 0 ping overhead

        // Built-in Lossless Scaling (LSFG) via direct Lossless.dll or fallback LosslessScaling.exe
        public bool LsfgEnabled = true;
        public string LsfgInstallPath = "";
        public LsfgHotkeyPreset LsfgHotkey = LsfgHotkeyPreset.CtrlAltS;
        public int LsfgFrameGen = 1;             // 0=Off, 1=LSFG3, 2=LSFG2
        public int Lsfg3Mode = 0;                // 0=Fixed, 1=Adaptive
        public int LsfgMultiplier = 2;           // 2..4
        public int LsfgTargetFps = 100;          // 30..240
        public int LsfgFlowScale = 50;           // 25..100
        public bool LsfgPerformance = true;      // PERFORMANCE vs BALANCED
        public int LsfgScalingType = 0;          // 0=Off, 1=LS1, 2=FSR, 3=NIS, ...
        public int LsfgSharpness = 5;            // 0..10
        public int LsfgSyncMode = 0;             // 0=OFF, 1=DEFAULT, 2=VSYNC1...
        public int LsfgMaxFrameLatency = 1;      // 1..10
        public int LsfgCaptureApi = 0;           // 0=DXGI, 1=WGC, 2=GDI
        public int LsfgQueueTarget = 1;          // 0..2
        public int LsfgGpuId = 1;                // 0=Auto, 1..N adapter index
        public int LsfgDisplayId = 1;            // 0=Auto, 1..N display index
        public bool LsfgDrawFps = true;
        public bool LsfgClipCursor = true;
        public bool LsfgHideCursor = false;
        public bool LsfgGsyncSupport = false;
        public bool LsfgHdrSupport = false;
        public bool LsfgMultiDisplay = false;

        // Built-in Autonomous Android 14 Environment (on-demand download + .apk double-click + Quick Boot)
        public string AndroidRootDir = "";
        public int AndroidRamMb = 2048;          // 2048 / 3072 / 4096
        public int AndroidCpuCores = 4;          // 2 / 4 / 6
        public int AndroidScreenPreset = 0;      // 0=720x1280, 1=1080x1920, 2=1280x800
        public int AndroidGpuMode = 0;           // 0=host, 1=angle_indirect, 2=swiftshader_indirect
        public bool AndroidQuickBoot = true;
        public bool AndroidAssocApk = true;
        public bool AndroidAutoShortcut = true;

        // Extra Desktop Widgets (Network Speed, Media Player, Quick Notes)
        public bool ShowNetWidget = false;
        public int NetX = 48;
        public int NetY = 72;
        public float NetScale = 1.0f;

        public bool ShowMediaWidget = false;
        public int MediaX = 48;
        public int MediaY = 176;
        public float MediaScale = 1.0f;

        public bool ShowNotesWidget = false;
        public int NotesX = 48;
        public int NotesY = 270;
        public float NotesScale = 1.0f;
        public string NotesTitle = "ЗАМЕТКИ";
        public string NotesText = "- [ ] Запустить проект\n- [ ] Проверить обновления\n- Заметка на рабочем столе";

        // Custom Free-Form Hotkeys (empty = fallback to legacy preset)
        public string LsfgCustomHotkey = "";
        public string VoiceCustomHotkey = "";
        public string VoiceCustomPtt = "";
        public string SwitchCustomHotkey = "";
        public string MinimizeCustomHotkey = "";
        public string MoveMon1Hotkey = "Alt+1";
        public string MoveMon2Hotkey = "Alt+2";
        public string UnlockCustomHotkey = "Ctrl+Alt+L";

        // App Appearance & Behavior Settings
        public string AppAccentHex = "#76E05C";
        public int AppSurfaceTheme = 0;       // 0=Graphite, 1=OLED Black, 2=Cold Slate
        public int AppUiScale = 100;          // 90 / 100 / 110
        public bool AppCompactMode = false;
        public bool AppShowTitleMetrics = true;
        public bool AppAnimations = true;
        public bool AppCloseToTray = true;
        public bool AppShowToasts = true;
        public bool McpAutoStart = true;

        public static string DataDir
        {
            get
            {
                string dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "DeskLite");
                Directory.CreateDirectory(dir);
                return dir;
            }
        }

        public static string SettingsPath
        {
            get { return Path.Combine(DataDir, "settings.ini"); }
        }

        public Color GetAccentColor()
        {
            try { return ColorTranslator.FromHtml(AccentHex); }
            catch { return Color.FromArgb(56, 189, 248); }
        }

        public void Save()
        {
            try
            {
                var sb = new StringBuilder();
                sb.AppendLine("ClockTheme=" + ClockTheme);
                sb.AppendLine("BinTheme=" + BinTheme);
                sb.AppendLine("ClockFont=" + ClockFont);
                sb.AppendLine("BoldDigits=" + BoldDigits);
                sb.AppendLine("ClockRussian=" + ClockRussian);
                sb.AppendLine("BinRussian=" + BinRussian);
                sb.AppendLine("ShowSeconds=" + ShowSeconds);
                sb.AppendLine("AccentHex=" + AccentHex);
                sb.AppendLine("ShowClock=" + ShowClock);
                sb.AppendLine("ClockX=" + ClockX);
                sb.AppendLine("ClockY=" + ClockY);
                sb.AppendLine("ClockScale=" + ClockScale.ToString(CultureInfo.InvariantCulture));
                sb.AppendLine("ShowBin=" + ShowBin);
                sb.AppendLine("BinX=" + BinX);
                sb.AppendLine("BinY=" + BinY);
                sb.AppendLine("BinScale=" + BinScale.ToString(CultureInfo.InvariantCulture));
                sb.AppendLine("ShowMonitorWidget=" + ShowMonitorWidget);
                sb.AppendLine("BarX=" + BarX);
                sb.AppendLine("BarY=" + BarY);
                sb.AppendLine("BarScale=" + BarScale.ToString(CultureInfo.InvariantCulture));
                sb.AppendLine("BarAlwaysOnTop=" + BarAlwaysOnTop);
                sb.AppendLine("WidgetsUnlocked=" + WidgetsUnlocked);
                sb.AppendLine("PauseOnFullscreen=" + PauseOnFullscreen);
                sb.AppendLine("TaskbarMode=" + TaskbarMode);
                sb.AppendLine("ExtendWindowsUnderTaskbar=" + ExtendWindowsUnderTaskbar);
                sb.AppendLine("SwitchHotkey=" + SwitchHotkey);
                sb.AppendLine("MinimizeHotkey=" + MinimizeHotkey);
                sb.AppendLine("FocusSecondMonitorWindow=" + FocusSecondMonitorWindow);
                sb.AppendLine("AioScreenEnabled=" + AioScreenEnabled);
                sb.AppendLine("AioScreenPage=" + AioScreenPage);
                sb.AppendLine("AioScreenBrightness=" + AioScreenBrightness);
                sb.AppendLine("AioSlot0ThemeId=" + AioSlot0ThemeId);
                sb.AppendLine("AioSlot1ThemeId=" + AioSlot1ThemeId);
                sb.AppendLine("AioSlot0Label=" + (AioSlot0Label ?? "Неон Маскот (Кот)"));
                sb.AppendLine("AioSlot1Label=" + (AioSlot1Label ?? "Минимал Mond"));
                sb.AppendLine("AioRotate180=" + AioRotate180);
                sb.AppendLine("AioFlashedRotated180=" + AioFlashedRotated180);
                sb.AppendLine("AioOffOnShutdown=" + AioOffOnShutdown);
                sb.AppendLine("AioScreenDataMode=" + AioScreenDataMode);
                sb.AppendLine("AioSlot4Mode=" + AioSlot4Mode);
                sb.AppendLine("AioSwapGpuRam=" + AioSwapGpuRam);
                sb.AppendLine("VoiceRouterEnabled=" + VoiceRouterEnabled);
                sb.AppendLine("VoiceBtAutoConnect=" + VoiceBtAutoConnect);
                sb.AppendLine("VoiceBtDeviceId=" + (VoiceBtDeviceId ?? ""));
                sb.AppendLine("VoiceMicName=" + (VoiceMicName ?? "L90"));
                sb.AppendLine("VoiceHotkey=" + VoiceHotkey);
                sb.AppendLine("VoiceHotkeyHoldMode=" + VoiceHotkeyHoldMode);
                sb.AppendLine("VoicePttKey=" + VoicePttKey);
                sb.AppendLine("VoiceMixMicWithMusic=" + VoiceMixMicWithMusic);
                sb.AppendLine("VoicePhoneHeadphoneVol=" + VoicePhoneHeadphoneVol);
                sb.AppendLine("VoicePhoneChatVol=" + VoicePhoneChatVol);
                sb.AppendLine("VoiceMicChatVol=" + VoiceMicChatVol);
                sb.AppendLine("VoiceChatLimiter=" + VoiceChatLimiter);
                sb.AppendLine("WifiGuardEnabled=" + WifiGuardEnabled);
                sb.AppendLine("WifiPreferredSsid=" + (WifiPreferredSsid ?? "Stocky"));
                sb.AppendLine("VpnAutoConnect=" + VpnAutoConnect);
                sb.AppendLine("VpnRouteAllTraffic=" + VpnRouteAllTraffic);
                sb.AppendLine("VpnSubscriptionUrl=" + (VpnSubscriptionUrl ?? ""));
                sb.AppendLine("VpnSelectedServer=" + (VpnSelectedServer ?? "auto"));
                sb.AppendLine("VpnBypassGames=" + VpnBypassGames);
                sb.AppendLine("LsfgEnabled=" + LsfgEnabled);
                sb.AppendLine("LsfgInstallPath=" + (LsfgInstallPath ?? ""));
                sb.AppendLine("LsfgHotkey=" + LsfgHotkey);
                sb.AppendLine("LsfgFrameGen=" + LsfgFrameGen);
                sb.AppendLine("Lsfg3Mode=" + Lsfg3Mode);
                sb.AppendLine("LsfgMultiplier=" + LsfgMultiplier);
                sb.AppendLine("LsfgTargetFps=" + LsfgTargetFps);
                sb.AppendLine("LsfgFlowScale=" + LsfgFlowScale);
                sb.AppendLine("LsfgPerformance=" + LsfgPerformance);
                sb.AppendLine("LsfgScalingType=" + LsfgScalingType);
                sb.AppendLine("LsfgSharpness=" + LsfgSharpness);
                sb.AppendLine("LsfgSyncMode=" + LsfgSyncMode);
                sb.AppendLine("LsfgMaxFrameLatency=" + LsfgMaxFrameLatency);
                sb.AppendLine("LsfgCaptureApi=" + LsfgCaptureApi);
                sb.AppendLine("LsfgQueueTarget=" + LsfgQueueTarget);
                sb.AppendLine("LsfgGpuId=" + LsfgGpuId);
                sb.AppendLine("LsfgDisplayId=" + LsfgDisplayId);
                sb.AppendLine("LsfgDrawFps=" + LsfgDrawFps);
                sb.AppendLine("LsfgClipCursor=" + LsfgClipCursor);
                sb.AppendLine("LsfgHideCursor=" + LsfgHideCursor);
                sb.AppendLine("LsfgGsyncSupport=" + LsfgGsyncSupport);
                sb.AppendLine("LsfgHdrSupport=" + LsfgHdrSupport);
                sb.AppendLine("LsfgMultiDisplay=" + LsfgMultiDisplay);
                sb.AppendLine("AndroidRootDir=" + (AndroidRootDir ?? ""));
                sb.AppendLine("AndroidRamMb=" + AndroidRamMb);
                sb.AppendLine("AndroidCpuCores=" + AndroidCpuCores);
                sb.AppendLine("AndroidScreenPreset=" + AndroidScreenPreset);
                sb.AppendLine("AndroidGpuMode=" + AndroidGpuMode);
                sb.AppendLine("AndroidQuickBoot=" + AndroidQuickBoot);
                sb.AppendLine("AndroidAssocApk=" + AndroidAssocApk);
                sb.AppendLine("AndroidAutoShortcut=" + AndroidAutoShortcut);
                sb.AppendLine("ShowNetWidget=" + ShowNetWidget);
                sb.AppendLine("NetX=" + NetX);
                sb.AppendLine("NetY=" + NetY);
                sb.AppendLine("NetScale=" + NetScale.ToString(CultureInfo.InvariantCulture));
                sb.AppendLine("ShowMediaWidget=" + ShowMediaWidget);
                sb.AppendLine("MediaX=" + MediaX);
                sb.AppendLine("MediaY=" + MediaY);
                sb.AppendLine("MediaScale=" + MediaScale.ToString(CultureInfo.InvariantCulture));
                sb.AppendLine("ShowNotesWidget=" + ShowNotesWidget);
                sb.AppendLine("NotesX=" + NotesX);
                sb.AppendLine("NotesY=" + NotesY);
                sb.AppendLine("NotesScale=" + NotesScale.ToString(CultureInfo.InvariantCulture));
                sb.AppendLine("NotesTitle=" + (NotesTitle ?? "ЗАМЕТКИ").Replace("\r", "").Replace("\n", " "));
                sb.AppendLine("NotesText=" + (NotesText ?? "").Replace("\r", "").Replace("\n", "\\n"));
                sb.AppendLine("LsfgCustomHotkey=" + (LsfgCustomHotkey ?? ""));
                sb.AppendLine("VoiceCustomHotkey=" + (VoiceCustomHotkey ?? ""));
                sb.AppendLine("VoiceCustomPtt=" + (VoiceCustomPtt ?? ""));
                sb.AppendLine("SwitchCustomHotkey=" + (SwitchCustomHotkey ?? ""));
                sb.AppendLine("MinimizeCustomHotkey=" + (MinimizeCustomHotkey ?? ""));
                sb.AppendLine("MoveMon1Hotkey=" + (MoveMon1Hotkey ?? "Alt+1"));
                sb.AppendLine("MoveMon2Hotkey=" + (MoveMon2Hotkey ?? "Alt+2"));
                sb.AppendLine("UnlockCustomHotkey=" + (UnlockCustomHotkey ?? "Ctrl+Alt+L"));
                sb.AppendLine("AppAccentHex=" + (AppAccentHex ?? "#76E05C"));
                sb.AppendLine("AppSurfaceTheme=" + AppSurfaceTheme);
                sb.AppendLine("AppUiScale=" + AppUiScale);
                sb.AppendLine("AppCompactMode=" + AppCompactMode);
                sb.AppendLine("AppShowTitleMetrics=" + AppShowTitleMetrics);
                sb.AppendLine("AppAnimations=" + AppAnimations);
                sb.AppendLine("AppCloseToTray=" + AppCloseToTray);
                sb.AppendLine("AppShowToasts=" + AppShowToasts);
                sb.AppendLine("McpAutoStart=" + McpAutoStart);
                File.WriteAllText(SettingsPath, sb.ToString(), Encoding.UTF8);
            }
            catch { }
        }

        public static AppSettings Load()
        {
            var s = new AppSettings();
            if (!File.Exists(SettingsPath)) return s;
            try
            {
                foreach (var raw in File.ReadAllLines(SettingsPath, Encoding.UTF8))
                {
                    int idx = raw.IndexOf('=');
                    if (idx <= 0) continue;
                    string k = raw.Substring(0, idx).Trim();
                    string v = raw.Substring(idx + 1).Trim();
                    switch (k)
                    {
                        case "ClockTheme":
                            ClockTheme ct;
                            if (Enum.TryParse(v, true, out ct)) s.ClockTheme = ct;
                            else if (v == "RuNeonBold") s.ClockTheme = ClockTheme.Neon;
                            else if (v == "RuGlassPro") s.ClockTheme = ClockTheme.GlassPro;
                            else if (v == "RuVerticalStack") s.ClockTheme = ClockTheme.Vertical;
                            else if (v == "RuChronoBar") s.ClockTheme = ClockTheme.ChronoBar;
                            else if (v == "EnNeonSplit") s.ClockTheme = ClockTheme.NeonSplit;
                            else if (v == "EnMondClassic") s.ClockTheme = ClockTheme.MondClassic;
                            else if (v == "EnCompactMono") s.ClockTheme = ClockTheme.CompactMono;
                            break;
                        case "BinTheme":
                            BinTheme bt;
                            if (Enum.TryParse(v, true, out bt)) s.BinTheme = bt;
                            break;
                        case "ClockFont":
                            FontPreset fp;
                            if (Enum.TryParse(v, true, out fp)) s.ClockFont = fp;
                            else if (v == "SegoeBlack") s.ClockFont = FontPreset.SegoeUI;
                            break;
                        case "BoldDigits": bool.TryParse(v, out s.BoldDigits); break;
                        case "ClockRussian": bool.TryParse(v, out s.ClockRussian); break;
                        case "BinRussian": bool.TryParse(v, out s.BinRussian); break;
                        case "ShowSeconds": bool.TryParse(v, out s.ShowSeconds); break;
                        case "AccentHex": if (v.StartsWith("#")) s.AccentHex = v; break;
                        case "ShowClock": bool.TryParse(v, out s.ShowClock); break;
                        case "ClockX": int.TryParse(v, out s.ClockX); break;
                        case "ClockY": int.TryParse(v, out s.ClockY); break;
                        case "ClockScale": float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out s.ClockScale); break;
                        case "ShowBin": bool.TryParse(v, out s.ShowBin); break;
                        case "BinX": int.TryParse(v, out s.BinX); break;
                        case "BinY": int.TryParse(v, out s.BinY); break;
                        case "BinScale": float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out s.BinScale); break;
                        case "ShowMonitorWidget":
                        case "ShowSecondMonitorBar": bool.TryParse(v, out s.ShowMonitorWidget); break;
                        case "BarX": int.TryParse(v, out s.BarX); break;
                        case "BarY": int.TryParse(v, out s.BarY); break;
                        case "BarScale": float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out s.BarScale); break;
                        case "BarAlwaysOnTop": bool.TryParse(v, out s.BarAlwaysOnTop); break;
                        case "WidgetsUnlocked": bool.TryParse(v, out s.WidgetsUnlocked); break;
                        case "PauseOnFullscreen": bool.TryParse(v, out s.PauseOnFullscreen); break;
                        case "TaskbarMode": Enum.TryParse(v, true, out s.TaskbarMode); break;
                        case "ExtendWindowsUnderTaskbar": bool.TryParse(v, out s.ExtendWindowsUnderTaskbar); break;
                        case "SwitchHotkey": Enum.TryParse(v, true, out s.SwitchHotkey); break;
                        case "MinimizeHotkey": Enum.TryParse(v, true, out s.MinimizeHotkey); break;
                        case "FocusSecondMonitorWindow": bool.TryParse(v, out s.FocusSecondMonitorWindow); break;
                        case "AioScreenEnabled": bool.TryParse(v, out s.AioScreenEnabled); break;
                        case "AioScreenPage": int.TryParse(v, out s.AioScreenPage); break;
                        case "AioScreenBrightness": int.TryParse(v, out s.AioScreenBrightness); break;
                        case "AioSlot0ThemeId": int.TryParse(v, out s.AioSlot0ThemeId); break;
                        case "AioSlot1ThemeId": int.TryParse(v, out s.AioSlot1ThemeId); break;
                        case "AioSlot0Label": if (!string.IsNullOrWhiteSpace(v)) s.AioSlot0Label = v; break;
                        case "AioSlot1Label": if (!string.IsNullOrWhiteSpace(v)) s.AioSlot1Label = v; break;
                        case "AioRotate180": bool.TryParse(v, out s.AioRotate180); break;
                        case "AioFlashedRotated180": bool.TryParse(v, out s.AioFlashedRotated180); break;
                        case "AioOffOnShutdown": bool.TryParse(v, out s.AioOffOnShutdown); break;
                        case "AioScreenDataMode": int.TryParse(v, out s.AioScreenDataMode); break;
                        case "AioSwapGpuRam": bool.TryParse(v, out s.AioSwapGpuRam); break;
                        case "VoiceRouterEnabled": bool.TryParse(v, out s.VoiceRouterEnabled); break;
                        case "VoiceBtAutoConnect": bool.TryParse(v, out s.VoiceBtAutoConnect); break;
                        case "VoiceBtDeviceId": s.VoiceBtDeviceId = v; break;
                        case "VoiceMicName": if (!string.IsNullOrWhiteSpace(v)) s.VoiceMicName = v; break;
                        case "VoiceHotkey": Enum.TryParse(v, true, out s.VoiceHotkey); break;
                        case "VoiceHotkeyHoldMode": bool.TryParse(v, out s.VoiceHotkeyHoldMode); break;
                        case "VoicePttKey": Enum.TryParse(v, true, out s.VoicePttKey); break;
                        case "VoiceMixMicWithMusic": bool.TryParse(v, out s.VoiceMixMicWithMusic); break;
                        case "VoicePhoneHeadphoneVol": int.TryParse(v, out s.VoicePhoneHeadphoneVol); break;
                        case "VoicePhoneChatVol": int.TryParse(v, out s.VoicePhoneChatVol); break;
                        case "VoiceMicChatVol": int.TryParse(v, out s.VoiceMicChatVol); break;
                        case "VoiceChatLimiter": bool.TryParse(v, out s.VoiceChatLimiter); break;
                        case "WifiGuardEnabled": bool.TryParse(v, out s.WifiGuardEnabled); break;
                        case "WifiPreferredSsid": if (!string.IsNullOrWhiteSpace(v)) s.WifiPreferredSsid = v; break;
                        case "VpnAutoConnect": bool.TryParse(v, out s.VpnAutoConnect); break;
                        case "VpnRouteAllTraffic": bool.TryParse(v, out s.VpnRouteAllTraffic); break;
                        case "VpnSubscriptionUrl": s.VpnSubscriptionUrl = v; break;
                        case "VpnSubUrl": if (!string.IsNullOrWhiteSpace(v)) s.VpnSubscriptionUrl = v; break;
                        case "VpnSelectedServer":
                        case "VpnSelectedNode":
                            if (!string.IsNullOrWhiteSpace(v)) s.VpnSelectedServer = v;
                            break;
                        case "VpnBypassGames": bool.TryParse(v, out s.VpnBypassGames); break;
                        case "LsfgEnabled": bool.TryParse(v, out s.LsfgEnabled); break;
                        case "LsfgInstallPath": s.LsfgInstallPath = v; break;
                        case "LsfgHotkey": Enum.TryParse(v, true, out s.LsfgHotkey); break;
                        case "LsfgFrameGen": int.TryParse(v, out s.LsfgFrameGen); break;
                        case "Lsfg3Mode": int.TryParse(v, out s.Lsfg3Mode); break;
                        case "LsfgMultiplier": int.TryParse(v, out s.LsfgMultiplier); break;
                        case "LsfgTargetFps": int.TryParse(v, out s.LsfgTargetFps); break;
                        case "LsfgFlowScale": int.TryParse(v, out s.LsfgFlowScale); break;
                        case "LsfgPerformance": bool.TryParse(v, out s.LsfgPerformance); break;
                        case "LsfgScalingType": int.TryParse(v, out s.LsfgScalingType); break;
                        case "LsfgSharpness": int.TryParse(v, out s.LsfgSharpness); break;
                        case "LsfgSyncMode": int.TryParse(v, out s.LsfgSyncMode); break;
                        case "LsfgMaxFrameLatency": int.TryParse(v, out s.LsfgMaxFrameLatency); break;
                        case "LsfgCaptureApi": int.TryParse(v, out s.LsfgCaptureApi); break;
                        case "LsfgQueueTarget": int.TryParse(v, out s.LsfgQueueTarget); break;
                        case "LsfgGpuId": int.TryParse(v, out s.LsfgGpuId); break;
                        case "LsfgDisplayId": int.TryParse(v, out s.LsfgDisplayId); break;
                        case "LsfgDrawFps": bool.TryParse(v, out s.LsfgDrawFps); break;
                        case "LsfgClipCursor": bool.TryParse(v, out s.LsfgClipCursor); break;
                        case "LsfgHideCursor": bool.TryParse(v, out s.LsfgHideCursor); break;
                        case "LsfgGsyncSupport": bool.TryParse(v, out s.LsfgGsyncSupport); break;
                        case "LsfgHdrSupport": bool.TryParse(v, out s.LsfgHdrSupport); break;
                        case "LsfgMultiDisplay": bool.TryParse(v, out s.LsfgMultiDisplay); break;
                        case "AndroidRootDir": s.AndroidRootDir = v; break;
                        case "AndroidRamMb": int.TryParse(v, out s.AndroidRamMb); break;
                        case "AndroidCpuCores": int.TryParse(v, out s.AndroidCpuCores); break;
                        case "AndroidScreenPreset": int.TryParse(v, out s.AndroidScreenPreset); break;
                        case "AndroidGpuMode": int.TryParse(v, out s.AndroidGpuMode); break;
                        case "AndroidQuickBoot": bool.TryParse(v, out s.AndroidQuickBoot); break;
                        case "AndroidAssocApk": bool.TryParse(v, out s.AndroidAssocApk); break;
                        case "AndroidAutoShortcut": bool.TryParse(v, out s.AndroidAutoShortcut); break;
                        case "ShowNetWidget": bool.TryParse(v, out s.ShowNetWidget); break;
                        case "NetX": int.TryParse(v, out s.NetX); break;
                        case "NetY": int.TryParse(v, out s.NetY); break;
                        case "NetScale": float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out s.NetScale); break;
                        case "ShowMediaWidget": bool.TryParse(v, out s.ShowMediaWidget); break;
                        case "MediaX": int.TryParse(v, out s.MediaX); break;
                        case "MediaY": int.TryParse(v, out s.MediaY); break;
                        case "MediaScale": float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out s.MediaScale); break;
                        case "ShowNotesWidget": bool.TryParse(v, out s.ShowNotesWidget); break;
                        case "NotesX": int.TryParse(v, out s.NotesX); break;
                        case "NotesY": int.TryParse(v, out s.NotesY); break;
                        case "NotesScale": float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out s.NotesScale); break;
                        case "NotesTitle": s.NotesTitle = v; break;
                        case "NotesText": s.NotesText = v.Replace("\\n", "\n"); break;
                        case "LsfgCustomHotkey": s.LsfgCustomHotkey = v; break;
                        case "VoiceCustomHotkey": s.VoiceCustomHotkey = v; break;
                        case "VoiceCustomPtt": s.VoiceCustomPtt = v; break;
                        case "SwitchCustomHotkey": s.SwitchCustomHotkey = v; break;
                        case "MinimizeCustomHotkey": s.MinimizeCustomHotkey = v; break;
                        case "MoveMon1Hotkey": s.MoveMon1Hotkey = v; break;
                        case "MoveMon2Hotkey": s.MoveMon2Hotkey = v; break;
                        case "UnlockCustomHotkey": s.UnlockCustomHotkey = v; break;
                        case "AppAccentHex": if (v.StartsWith("#")) s.AppAccentHex = v; break;
                        case "AppSurfaceTheme": int.TryParse(v, out s.AppSurfaceTheme); break;
                        case "AppUiScale": int.TryParse(v, out s.AppUiScale); break;
                        case "AppCompactMode": bool.TryParse(v, out s.AppCompactMode); break;
                        case "AppShowTitleMetrics": bool.TryParse(v, out s.AppShowTitleMetrics); break;
                        case "AppAnimations": bool.TryParse(v, out s.AppAnimations); break;
                        case "AppCloseToTray": bool.TryParse(v, out s.AppCloseToTray); break;
                        case "AppShowToasts": bool.TryParse(v, out s.AppShowToasts); break;
                        case "McpAutoStart": bool.TryParse(v, out s.McpAutoStart); break;
                    }
                }
            }
            catch { }

            s.ClockScale = Clamp(s.ClockScale, 0.5f, 2.4f);
            s.BinScale = Clamp(s.BinScale, 0.6f, 2.2f);
            s.BarScale = Clamp(s.BarScale, 0.7f, 2.0f);
            s.NetScale = Clamp(s.NetScale, 0.7f, 2.0f);
            s.MediaScale = Clamp(s.MediaScale, 0.7f, 2.0f);
            s.NotesScale = Clamp(s.NotesScale, 0.7f, 2.0f);
            return s;
        }

        public static float Clamp(float v, float min, float max)
        {
            if (v < min) return min;
            if (v > max) return max;
            return v;
        }
    }

    public static class AssetManager
    {
        private static PrivateFontCollection _pfc;
        private static readonly Dictionary<string, FontFamily> _families =
            new Dictionary<string, FontFamily>(StringComparer.OrdinalIgnoreCase);
        private static readonly List<string> _extraAssetDirs = new List<string>();
        private static Icon _appIcon;

        public static void RegisterAssetDir(string dir)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return;
            if (!_extraAssetDirs.Contains(dir)) _extraAssetDirs.Add(dir);
            LoadFontsFromDir(dir);
        }

        private static void LoadFontsFromDir(string dir)
        {
            if (_pfc == null) _pfc = new PrivateFontCollection();
            string[] fontFiles =
            {
                "Anurati.otf", "Quicksand.otf", "Aquatico.otf",
                "HarmonyOS_Sans_Regular.ttf", "HarmonyOS_Sans_Medium.ttf", "HarmonyOS_Sans_Bold.ttf"
            };
            foreach (var name in fontFiles)
            {
                string src = Path.Combine(dir, name);
                if (!File.Exists(src)) continue;
                string dst = Path.Combine(AssetsDir, name);
                try { if (!File.Exists(dst)) File.Copy(src, dst, false); } catch { }
                string usePath = File.Exists(dst) ? dst : src;
                try { _pfc.AddFontFile(usePath); } catch { }
                try { NativeMethods.AddFontResourceEx(usePath, NativeMethods.FR_PRIVATE, IntPtr.Zero); } catch { }
            }
            foreach (var fam in _pfc.Families)
                _families[fam.Name] = fam;
        }

        public static Icon AppIcon
        {
            get
            {
                if (_appIcon == null)
                {
                    try
                    {
                        _appIcon = Icon.ExtractAssociatedIcon(System.Windows.Forms.Application.ExecutablePath);
                    }
                    catch { }
                }
                return _appIcon;
            }
        }

        public static string AssetsDir
        {
            get
            {
                string d = Path.Combine(AppSettings.DataDir, "assets");
                Directory.CreateDirectory(d);
                return d;
            }
        }

        public static string BlurDir
        {
            get
            {
                string d = Path.Combine(AppSettings.DataDir, "blur");
                Directory.CreateDirectory(d);
                return d;
            }
        }

        public static string TapDir
        {
            get
            {
                string d = Path.Combine(AppSettings.DataDir, "tap");
                Directory.CreateDirectory(d);
                return d;
            }
        }

        public static void Initialize()
        {
            _pfc = new PrivateFontCollection();
            string[] fontFiles =
            {
                "Anurati.otf",
                "Quicksand.otf",
                "Aquatico.otf",
                "HarmonyOS_Sans_Regular.ttf",
                "HarmonyOS_Sans_Medium.ttf",
                "HarmonyOS_Sans_Bold.ttf"
            };
            foreach (var name in fontFiles)
            {
                string dst = Path.Combine(AssetsDir, name);
                ExtractResourceIfMissing(name, dst);
                if (File.Exists(dst))
                {
                    try { _pfc.AddFontFile(dst); } catch { }
                    try { NativeMethods.AddFontResourceEx(dst, NativeMethods.FR_PRIVATE, IntPtr.Zero); } catch { }
                }
            }
            foreach (var fam in _pfc.Families)
            {
                _families[fam.Name] = fam;
            }
        }

        public static bool ExtractResourceIfMissing(string resourceName, string targetPath, bool overwrite = false)
        {
            try
            {
                if (!overwrite && File.Exists(targetPath) && new FileInfo(targetPath).Length > 0)
                    return true;

                var asm = Assembly.GetExecutingAssembly();
                using (var stream = asm.GetManifestResourceStream(resourceName))
                {
                    if (stream != null)
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(targetPath));
                        using (var fs = File.Create(targetPath))
                            stream.CopyTo(fs);
                        return true;
                    }
                }
                foreach (var dir in _extraAssetDirs)
                {
                    string cand = Path.Combine(dir, resourceName);
                    if (File.Exists(cand))
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(targetPath));
                        File.Copy(cand, targetPath, true);
                        return true;
                    }
                }
                return false;
            }
            catch { return false; }
        }

        public static Font CreateFont(string preferredFamily, float size, FontStyle style = FontStyle.Regular)
        {
            if (size < 6f) size = 6f;
            if (_families.ContainsKey(preferredFamily))
            {
                try { return new Font(_families[preferredFamily], size, style, GraphicsUnit.Pixel); }
                catch { }
                try { return new Font(_families[preferredFamily], size, FontStyle.Regular, GraphicsUnit.Pixel); }
                catch { }
            }
            try { return new Font(preferredFamily, size, style, GraphicsUnit.Pixel); }
            catch
            {
                try { return new Font(preferredFamily, size, FontStyle.Regular, GraphicsUnit.Pixel); }
                catch { return new Font("Segoe UI", size, style, GraphicsUnit.Pixel); }
            }
        }

        // Applies user font preset to BOTH digits AND text across all themes;
        // safely avoids Latin-only fonts falling back to ugly bitmap glyphs when Russian is active.
        public static Font CreateClockFont(FontPreset preset, string autoRegular, string autoBold, float size, bool bold, bool hasCyrillic)
        {
            FontStyle st = bold ? FontStyle.Bold : FontStyle.Regular;
            switch (preset)
            {
                case FontPreset.HarmonyOS:
                    return CreateFont(bold ? "HarmonyOS Sans Black" : "HarmonyOS Sans", size, FontStyle.Regular);
                case FontPreset.Bahnschrift:
                    return CreateFont(bold ? "Bahnschrift SemiBold" : "Bahnschrift", size, st);
                case FontPreset.SegoeUI:
                    return CreateFont(bold ? "Segoe UI Black" : "Segoe UI Variable Display", size, FontStyle.Regular);
                case FontPreset.CascadiaMono:
                    return CreateFont(bold ? "Cascadia Mono SemiBold" : "Cascadia Mono", size, st);
                case FontPreset.Trebuchet:
                    return CreateFont("Trebuchet MS", size, st);
                case FontPreset.Georgia:
                    return CreateFont("Georgia", size, st);
                case FontPreset.Impact:
                    return CreateFont("Impact", size, FontStyle.Regular);
                case FontPreset.KumbhSans:
                    if (hasCyrillic)
                        return CreateFont(bold ? "HarmonyOS Sans Black" : "HarmonyOS Sans", size, FontStyle.Regular);
                    return CreateFont(bold ? "Kumbh Sans ExtraBold" : "Kumbh Sans", size, FontStyle.Regular);
                case FontPreset.Azonix:
                    if (hasCyrillic)
                        return CreateFont(bold ? "Bahnschrift SemiBold" : "Bahnschrift", size, st);
                    return CreateFont("Azonix", size, FontStyle.Regular);
                case FontPreset.Auto:
                default:
                    string fam = bold ? autoBold : autoRegular;
                    if (fam == "Anurati" || fam == "Kumbh Sans ExtraBold" || fam == "Kumbh Sans" || fam == "Azonix")
                    {
                        if (hasCyrillic)
                            return CreateFont(bold ? "HarmonyOS Sans Black" : "HarmonyOS Sans", size, FontStyle.Regular);
                        return CreateFont(fam, size, FontStyle.Regular);
                    }
                    bool alreadyWeighted = fam.IndexOf("Black", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                           fam.IndexOf("Bold", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                           fam.IndexOf("Medium", StringComparison.OrdinalIgnoreCase) >= 0;
                    return CreateFont(fam, size, alreadyWeighted ? FontStyle.Regular : st);
            }
        }
    }
}
