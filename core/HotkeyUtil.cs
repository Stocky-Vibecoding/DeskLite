using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace DeskLite
{
    public static class HotkeyUtil
    {
        public static bool IsOff(string spec)
        {
            if (string.IsNullOrWhiteSpace(spec)) return true;
            string s = spec.Trim();
            return string.Equals(s, "Off", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(s, "None", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(s, "Выкл", StringComparison.OrdinalIgnoreCase);
        }

        public static bool TryParse(string spec, out uint vk, out bool ctrl, out bool alt, out bool shift, out int mouseXBtn)
        {
            vk = 0; ctrl = false; alt = false; shift = false; mouseXBtn = 0;
            if (IsOff(spec)) return false;

            string[] parts = spec.Split(new[] { '+' }, StringSplitOptions.RemoveEmptyEntries);
            string keyPart = null;

            foreach (var raw in parts)
            {
                string p = raw.Trim();
                if (string.IsNullOrEmpty(p)) continue;
                string up = p.ToUpperInvariant();
                if (up == "CTRL" || up == "CONTROL") { ctrl = true; continue; }
                if (up == "ALT" || up == "MENU") { alt = true; continue; }
                if (up == "SHIFT") { shift = true; continue; }
                keyPart = p;
            }

            if (string.IsNullOrEmpty(keyPart)) return false;
            string k = keyPart.ToUpperInvariant();

            if (k == "MOUSEX1" || k == "XBUTTON1" || k == "МЫШЬ X1") { mouseXBtn = 1; return true; }
            if (k == "MOUSEX2" || k == "XBUTTON2" || k == "МЫШЬ X2") { mouseXBtn = 2; return true; }

            vk = ParseKeyToken(k);
            return vk != 0;
        }

        private static uint ParseKeyToken(string k)
        {
            if (k.Length == 1)
            {
                char c = k[0];
                if (c >= 'A' && c <= 'Z') return (uint)c;
                if (c >= '0' && c <= '9') return (uint)c;
                switch (c)
                {
                    case '~': case '`': case 'Ё': return 0xC0;
                    case '-': case '_': return 0xBD;
                    case '=': case '+': return 0xBB;
                    case '[': return 0xDB;
                    case ']': return 0xDD;
                    case '\\': return 0xDC;
                    case ';': return 0xBA;
                    case '\'': return 0xDE;
                    case ',': return 0xBC;
                    case '.': return 0xBE;
                    case '/': return 0xBF;
                    case '*': return (uint)Keys.Multiply;
                }
            }

            if (k.StartsWith("F") && k.Length >= 2 && k.Length <= 3)
            {
                int fn;
                if (int.TryParse(k.Substring(1), out fn) && fn >= 1 && fn <= 24)
                    return (uint)(0x70 + (fn - 1));
            }

            switch (k)
            {
                case "ESC": case "ESCAPE": return (uint)Keys.Escape;
                case "SPACE": case "SPACEBAR": return (uint)Keys.Space;
                case "TAB": return (uint)Keys.Tab;
                case "ENTER": case "RETURN": return (uint)Keys.Return;
                case "BACKSPACE": case "BACK": return (uint)Keys.Back;
                case "CAPSLOCK": case "CAPITAL": case "CAPS": return (uint)Keys.CapsLock;
                case "PAUSE": case "BREAK": return (uint)Keys.Pause;
                case "INSERT": case "INS": return (uint)Keys.Insert;
                case "DELETE": case "DEL": return (uint)Keys.Delete;
                case "HOME": return (uint)Keys.Home;
                case "END": return (uint)Keys.End;
                case "PAGEUP": case "PGUP": case "PRIOR": return (uint)Keys.PageUp;
                case "PAGEDOWN": case "PGDN": case "NEXT": return (uint)Keys.PageDown;
                case "UP": case "ARROWUP": case "↑": return (uint)Keys.Up;
                case "DOWN": case "ARROWDOWN": case "↓": return (uint)Keys.Down;
                case "LEFT": case "ARROWLEFT": case "←": return (uint)Keys.Left;
                case "RIGHT": case "ARROWRIGHT": case "→": return (uint)Keys.Right;
                case "OEM3": case "OEMTILDE": case "BACKQUOTE": case "TILDE": return 0xC0;
                case "OEMMINUS": case "MINUS": return 0xBD;
                case "OEMPLUS": case "EQUAL": return 0xBB;
                case "OEMOPENBRACKETS": case "BRACKETLEFT": return 0xDB;
                case "OEMCLOSEBRACKETS": case "BRACKETRIGHT": return 0xDD;
                case "OEM5": case "BACKSLASH": return 0xDC;
                case "OEM1": case "SEMICOLON": return 0xBA;
                case "OEM7": case "QUOTE": return 0xDE;
                case "OEMCOMMA": case "COMMA": return 0xBC;
                case "OEMPERIOD": case "PERIOD": return 0xBE;
                case "OEM2": case "SLASH": return 0xBF;
                case "NUM0": case "NUMPAD0": return (uint)Keys.NumPad0;
                case "NUM1": case "NUMPAD1": return (uint)Keys.NumPad1;
                case "NUM2": case "NUMPAD2": return (uint)Keys.NumPad2;
                case "NUM3": case "NUMPAD3": return (uint)Keys.NumPad3;
                case "NUM4": case "NUMPAD4": return (uint)Keys.NumPad4;
                case "NUM5": case "NUMPAD5": return (uint)Keys.NumPad5;
                case "NUM6": case "NUMPAD6": return (uint)Keys.NumPad6;
                case "NUM7": case "NUMPAD7": return (uint)Keys.NumPad7;
                case "NUM8": case "NUMPAD8": return (uint)Keys.NumPad8;
                case "NUM9": case "NUMPAD9": return (uint)Keys.NumPad9;
                case "NUM*": case "MULTIPLY": case "NUMPADMULTIPLY": return (uint)Keys.Multiply;
                case "NUM+": case "ADD": case "NUMPADADD": return (uint)Keys.Add;
                case "NUM-": case "SUBTRACT": case "NUMPADSUBTRACT": return (uint)Keys.Subtract;
                case "NUM/": case "DIVIDE": case "NUMPADDIVIDE": return (uint)Keys.Divide;
                case "NUM.": case "DECIMAL": case "NUMPADDECIMAL": return (uint)Keys.Decimal;
                case "SCROLL": case "SCROLLLOCK": return (uint)Keys.Scroll;
                case "PRINTSCREEN": case "SNAPSHOT": return (uint)Keys.PrintScreen;
            }

            // Fallback: try Keys enum
            try
            {
                Keys parsed;
                if (Enum.TryParse(k, true, out parsed) && parsed != Keys.None)
                    return (uint)parsed;
            }
            catch { }

            return 0;
        }

        public static uint ToWin32Mods(bool ctrl, bool alt, bool shift)
        {
            uint m = NativeMethods.MOD_NOREPEAT;
            if (ctrl) m |= NativeMethods.MOD_CONTROL;
            if (alt) m |= NativeMethods.MOD_ALT;
            if (shift) m |= NativeMethods.MOD_SHIFT;
            return m;
        }

        public static string FormatDisplay(string spec)
        {
            uint vk; bool c, a, s; int mx;
            if (!TryParse(spec, out vk, out c, out a, out s, out mx))
                return "Выкл";

            if (mx == 1) return "Мышь X1";
            if (mx == 2) return "Мышь X2";

            var sb = new StringBuilder();
            if (c) sb.Append("Ctrl+");
            if (a) sb.Append("Alt+");
            if (s) sb.Append("Shift+");
            sb.Append(FormatVkName(vk));
            return sb.ToString();
        }

        public static string FormatVkName(uint vk)
        {
            if (vk >= 'A' && vk <= 'Z') return ((char)vk).ToString();
            if (vk >= '0' && vk <= '9') return ((char)vk).ToString();
            if (vk >= 0x70 && vk <= 0x87) return "F" + (vk - 0x70 + 1);
            switch (vk)
            {
                case 0xC0: return "Ё";
                case 0x1B: return "Esc";
                case 0x20: return "Space";
                case 0x09: return "Tab";
                case 0x0D: return "Enter";
                case 0x08: return "Backspace";
                case 0x14: return "CapsLock";
                case 0x13: return "Pause";
                case 0x2D: return "Ins";
                case 0x2E: return "Del";
                case 0x24: return "Home";
                case 0x23: return "End";
                case 0x21: return "PgUp";
                case 0x22: return "PgDn";
                case 0x26: return "↑";
                case 0x28: return "↓";
                case 0x25: return "←";
                case 0x27: return "→";
                case 0x60: return "Num 0";
                case 0x61: return "Num 1";
                case 0x62: return "Num 2";
                case 0x63: return "Num 3";
                case 0x64: return "Num 4";
                case 0x65: return "Num 5";
                case 0x66: return "Num 6";
                case 0x67: return "Num 7";
                case 0x68: return "Num 8";
                case 0x69: return "Num 9";
                case 0x6A: return "Num *";
                case 0x6B: return "Num +";
                case 0x6D: return "Num -";
                case 0x6F: return "Num /";
                case 0x6E: return "Num .";
                case 0xBD: return "-";
                case 0xBB: return "=";
                case 0xDB: return "[";
                case 0xDD: return "]";
                case 0xDC: return "\\";
                case 0xBA: return ";";
                case 0xDE: return "'";
                case 0xBC: return ",";
                case 0xBE: return ".";
                case 0xBF: return "/";
                default: return ((Keys)vk).ToString();
            }
        }

        // Preset-to-spec fallback helpers
        public static string ResolveLsfgHotkey(AppSettings s)
        {
            if (!string.IsNullOrWhiteSpace(s.LsfgCustomHotkey)) return s.LsfgCustomHotkey;
            switch (s.LsfgHotkey)
            {
                case LsfgHotkeyPreset.CtrlAltS: return "Ctrl+Alt+S";
                case LsfgHotkeyPreset.CtrlShiftS: return "Ctrl+Shift+S";
                case LsfgHotkeyPreset.AltF11: return "Alt+F11";
                case LsfgHotkeyPreset.F11: return "F11";
                default: return "Off";
            }
        }

        public static string ResolveVoiceHotkey(AppSettings s)
        {
            if (!string.IsNullOrWhiteSpace(s.VoiceCustomHotkey)) return s.VoiceCustomHotkey;
            switch (s.VoiceHotkey)
            {
                case VoiceHotkeyPreset.F8: return "F8";
                case VoiceHotkeyPreset.F10: return "F10";
                case VoiceHotkeyPreset.AltM: return "Alt+M";
                case VoiceHotkeyPreset.CapsLock: return "CapsLock";
                case VoiceHotkeyPreset.NumPad0: return "Num0";
                case VoiceHotkeyPreset.NumPadMultiply: return "Num*";
                case VoiceHotkeyPreset.MouseX1: return "MouseX1";
                case VoiceHotkeyPreset.MouseX2: return "MouseX2";
                default: return "F9";
            }
        }

        public static string ResolveVoicePtt(AppSettings s)
        {
            if (!string.IsNullOrWhiteSpace(s.VoiceCustomPtt)) return s.VoiceCustomPtt;
            switch (s.VoicePttKey)
            {
                case VoicePttPreset.KeyN: return "N";
                case VoicePttPreset.KeyV: return "V";
                case VoicePttPreset.KeyB: return "B";
                case VoicePttPreset.KeyC: return "C";
                case VoicePttPreset.KeyT: return "T";
                case VoicePttPreset.KeyX: return "X";
                case VoicePttPreset.KeyZ: return "Z";
                default: return "Off";
            }
        }

        public static string ResolveSwitchHotkey(AppSettings s)
        {
            if (!string.IsNullOrWhiteSpace(s.SwitchCustomHotkey)) return s.SwitchCustomHotkey;
            switch (s.SwitchHotkey)
            {
                case SwitchHotkeyPreset.CtrlAltSpace: return "Ctrl+Alt+Space";
                case SwitchHotkeyPreset.CtrlShiftM: return "Ctrl+Shift+M";
                case SwitchHotkeyPreset.PauseKey: return "Pause";
                default: return "Alt+Oem3";
            }
        }

        public static string ResolveMinimizeHotkey(AppSettings s)
        {
            if (!string.IsNullOrWhiteSpace(s.MinimizeCustomHotkey)) return s.MinimizeCustomHotkey;
            switch (s.MinimizeHotkey)
            {
                case MinimizeHotkeyPreset.AltEsc: return "Alt+Esc";
                case MinimizeHotkeyPreset.AltM: return "Alt+M";
                case MinimizeHotkeyPreset.CtrlAltDown: return "Ctrl+Alt+Down";
                default: return "Off";
            }
        }
    }

    public class LsfgProfile
    {
        public string Id;
        public string Name;
        public string Tag;
        public int FrameGen;
        public int Mode3;
        public int Multiplier;
        public int TargetFps;
        public int FlowScale;
        public bool Performance;
        public int CaptureApi;
        public int QueueTarget;
        public int MaxFrameLatency;
        public int ScalingType;
    }

    public static class LsfgProfileStore
    {
        private static readonly JavaScriptSerializer _json = new JavaScriptSerializer();

        public static string ProfilesPath
        {
            get { return Path.Combine(AppSettings.DataDir, "lsfg_profiles.json"); }
        }

        public static List<LsfgProfile> GetDefaults()
        {
            return new List<LsfgProfile>
            {
                new LsfgProfile
                {
                    Id = "bal", Name = "Баланс x2", Tag = "x2",
                    FrameGen = 1, Mode3 = 0, Multiplier = 2, TargetFps = 100,
                    FlowScale = 50, Performance = true, CaptureApi = 0, QueueTarget = 1, MaxFrameLatency = 1, ScalingType = 0
                },
                new LsfgProfile
                {
                    Id = "smooth100", Name = "Плавный 100", Tag = "100Hz",
                    FrameGen = 1, Mode3 = 1, Multiplier = 2, TargetFps = 100,
                    FlowScale = 50, Performance = true, CaptureApi = 0, QueueTarget = 1, MaxFrameLatency = 1, ScalingType = 0
                },
                new LsfgProfile
                {
                    Id = "maxhq", Name = "Максимум HQ", Tag = "HQ",
                    FrameGen = 1, Mode3 = 1, Multiplier = 2, TargetFps = 100,
                    FlowScale = 100, Performance = false, CaptureApi = 0, QueueTarget = 1, MaxFrameLatency = 1, ScalingType = 0
                }
            };
        }

        public static List<LsfgProfile> Load()
        {
            try
            {
                if (File.Exists(ProfilesPath))
                {
                    string raw = File.ReadAllText(ProfilesPath, Encoding.UTF8);
                    var list = _json.Deserialize<List<LsfgProfile>>(raw);
                    if (list != null && list.Count > 0) return list;
                }
            }
            catch { }
            var def = GetDefaults();
            Save(def);
            return def;
        }

        public static void Save(List<LsfgProfile> list)
        {
            try
            {
                if (list == null || list.Count == 0) list = GetDefaults();
                File.WriteAllText(ProfilesPath, _json.Serialize(list), Encoding.UTF8);
            }
            catch { }
        }
    }
}
