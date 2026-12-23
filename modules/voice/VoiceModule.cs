using System;
using System.Collections.Generic;
using System.Threading;
using System.Windows.Forms;
using DeskLite;
using DeskLite.Contracts;

namespace DeskLite.Modules.Voice
{
    public class VoiceModule : IDeskLiteModule
    {
        public string Id { get { return "voice"; } }
        public bool IsBusyPreventingClose { get { return _voice != null && _voice.IsInstallingCable; } }

        private IModuleHost _host;
        private AppSettings _s;
        private VoiceChatRouter _voice;
        private List<BtDeviceItem> _btDevices = new List<BtDeviceItem>();
        private List<string> _micNames = new List<string>();
        private string _cableMsg = "";
        private volatile bool _loadingLists;
        private int _hookWatchdogSec;
        private bool _bootHookRefreshed;

        public void Initialize(IModuleHost host)
        {
            _host = host;
            _s = host.Settings;
            AssetManager.RegisterAssetDir(System.IO.Path.Combine(host.GetModuleDir(Id), "assets"));
            _voice = new VoiceChatRouter(_s, _host.HostForm);
            var cfg = _host.LoadModuleConfig(Id);
            if (cfg.ContainsKey("talkOverEnabled")) try { _voice.TalkOverEnabled = Convert.ToBoolean(cfg["talkOverEnabled"]); } catch { }
            if (cfg.ContainsKey("talkOverDuckHp")) try { _voice.TalkOverDuckHeadphones = Convert.ToBoolean(cfg["talkOverDuckHp"]); } catch { }
            if (cfg.ContainsKey("phoneNormalize")) try { _voice.PhoneNormalizeEnabled = Convert.ToBoolean(cfg["phoneNormalize"]); } catch { }
            _voice.StateChanged += () =>
            {
                _host.PushModuleState(Id, GetState());
                _host.RequestTrayRefresh();
            };
            RefreshListsAsync();
        }

        private void ReinstallVoiceHooksSafe()
        {
            if (_voice == null) return;
            // Do not reset hold state while user is actively holding the music hotkey
            if (_s.VoiceHotkeyHoldMode && _voice.IsMusicModeActive) return;
            _host.RunOnUiThread(() =>
            {
                try
                {
                    // CRITICAL: call UpdateHooks() ONLY — never OnSettingsChanged() (which restarts WASAPI audio every 10s!)
                    if (_voice != null && !(_s.VoiceHotkeyHoldMode && _voice.IsMusicModeActive))
                        _voice.UpdateHooks();
                }
                catch { }
            });
        }

        private void RefreshListsAsync()
        {
            if (_loadingLists) return;
            _loadingLists = true;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                var bts = new List<BtDeviceItem>();
                var mics = new List<string>();
                try { bts = VoiceChatRouter.ListPairedBluetoothPhones(); } catch { }
                try { mics = VoiceChatRouter.ListCaptureMicNames(); } catch { }
                _btDevices = bts;
                _micNames = mics;
                _loadingLists = false;
                _host.PushModuleState(Id, GetState());
            });
        }

        public object GetState()
        {
            var bts = new List<object>();
            foreach (var b in _btDevices)
                bts.Add(new Dictionary<string, object> { { "id", b.Id }, { "name", b.Name } });

            return new Dictionary<string, object>
            {
                { "VoiceRouterEnabled", _s.VoiceRouterEnabled },
                { "VoiceBtAutoConnect", _s.VoiceBtAutoConnect },
                { "VoiceBtDeviceId", _s.VoiceBtDeviceId ?? "" },
                { "VoiceMicName", _s.VoiceMicName ?? "" },
                { "VoiceHotkeyHoldMode", _s.VoiceHotkeyHoldMode },
                { "VoiceMixMicWithMusic", _s.VoiceMixMicWithMusic },
                { "VoicePhoneHeadphoneVol", _s.VoicePhoneHeadphoneVol },
                { "VoicePhoneChatVol", _s.VoicePhoneChatVol },
                { "VoiceMicChatVol", _s.VoiceMicChatVol },
                { "VoiceChatLimiter", _s.VoiceChatLimiter },
                { "talkOverEnabled", _voice.TalkOverEnabled },
                { "talkOverDuckHp", _voice.TalkOverDuckHeadphones },
                { "phoneNormalize", _voice.PhoneNormalizeEnabled },
                { "talkOverActive", _voice.IsTalkOverActive },
                { "music", _voice.IsMusicModeActive },
                { "btConnected", _voice.IsBtConnected },
                { "btConnecting", _voice.IsBtConnecting },
                { "btStatus", _voice.BtStatusText ?? "" },
                { "cableOk", _voice.IsCableInstalled },
                { "installingCable", _voice.IsInstallingCable },
                { "cableMsg", _cableMsg ?? "" },
                { "hk", HotkeyUtil.FormatDisplay(HotkeyUtil.ResolveVoiceHotkey(_s)) },
                { "ptt", HotkeyUtil.FormatDisplay(HotkeyUtil.ResolveVoicePtt(_s)) },
                { "btDevices", bts },
                { "mics", _micNames }
            };
        }

        public List<QuickTileInfo> GetQuickTiles()
        {
            return new List<QuickTileInfo>
            {
                new QuickTileInfo
                {
                    Id = "voice",
                    ModuleId = Id,
                    Title = "Голосовой чат",
                    StateText = _voice.IsMusicModeActive ? "МУЗЫКА" : (_s.VoiceRouterEnabled ? "МИКРОФОН" : "ВЫКЛ"),
                    MetaText = "BT: " + (_voice.BtStatusText ?? ""),
                    StyleClass = _voice.IsMusicModeActive ? "active-rose" : (_s.VoiceRouterEnabled && _voice.IsCableInstalled ? "active" : ""),
                    IconSvg = "<path d=\"M12 1a3 3 0 0 0-3 3v8a3 3 0 0 0 6 0V4a3 3 0 0 0-3-3z\"/><path d=\"M19 10v2a7 7 0 0 1-14 0v-2\"/>",
                    ActionCmd = "toggle"
                }
            };
        }

        public string GetSidebarDotClass()
        {
            return (_s.VoiceRouterEnabled && _voice.IsCableInstalled) ? "on" : "off";
        }

        public List<HotkeyDisplayInfo> GetHotkeysSummary()
        {
            return new List<HotkeyDisplayInfo>
            {
                new HotkeyDisplayInfo
                {
                    Label = "Музыка с телефона в голосовой чат",
                    HotkeyText = HotkeyUtil.FormatDisplay(HotkeyUtil.ResolveVoiceHotkey(_s))
                }
            };
        }

        public void OnCommand(string cmd, Dictionary<string, object> data)
        {
            switch (cmd)
            {
                case "toggle":
                case "quickToggle":
                    _voice.ToggleMusicModeManual();
                    break;
                case "btConnect":
                    _voice.ConnectBluetoothAsync(data != null && data.ContainsKey("id") ? Convert.ToString(data["id"]) : _s.VoiceBtDeviceId);
                    break;
                case "btDisconnect":
                    _voice.DisconnectBluetooth();
                    break;
                case "refreshLists":
                    RefreshListsAsync();
                    _host.PushToast("Обновление списка устройств...");
                    break;
                case "installCable":
                    if (!_voice.IsInstallingCable)
                    {
                        _cableMsg = "Запуск установщика VB-Cable...";
                        _host.PushModuleState(Id, GetState());
                        _voice.StartInstallEmbeddedCable(
                            m => { _cableMsg = m; _host.PushModuleState(Id, GetState()); },
                            (ok, m) => { _cableMsg = m; RefreshListsAsync(); _host.PushModuleState(Id, GetState()); _host.PushToast(m); });
                    }
                    break;
                case "setVolume":
                    if (data != null && data.ContainsKey("key") && data.ContainsKey("value"))
                    {
                        string k = Convert.ToString(data["key"]);
                        int v = Convert.ToInt32(data["value"]);
                        if (k == "VoicePhoneHeadphoneVol") { _s.VoicePhoneHeadphoneVol = v; _voice.OnVolumeChanged(); }
                        else if (k == "VoicePhoneChatVol") _s.VoicePhoneChatVol = v;
                        else if (k == "VoiceMicChatVol") _s.VoiceMicChatVol = v;
                        _s.Save();
                    }
                    break;
                case "set":
                    if (data != null && data.ContainsKey("key") && data.ContainsKey("value"))
                    {
                        string k = Convert.ToString(data["key"]);
                        object v = data["value"];
                        switch (k)
                        {
                            case "VoiceRouterEnabled": _s.VoiceRouterEnabled = Convert.ToBoolean(v); break;
                            case "VoiceBtAutoConnect": _s.VoiceBtAutoConnect = Convert.ToBoolean(v); break;
                            case "VoiceBtDeviceId": _s.VoiceBtDeviceId = Convert.ToString(v); break;
                            case "VoiceMicName": _s.VoiceMicName = Convert.ToString(v); break;
                            case "VoiceCustomHotkey": _s.VoiceCustomHotkey = Convert.ToString(v); break;
                            case "VoiceCustomPtt": _s.VoiceCustomPtt = Convert.ToString(v); break;
                            case "VoiceHotkeyHoldMode": _s.VoiceHotkeyHoldMode = Convert.ToBoolean(v); break;
                            case "VoiceMixMicWithMusic": _s.VoiceMixMicWithMusic = Convert.ToBoolean(v); break;
                            case "VoiceChatLimiter": _s.VoiceChatLimiter = Convert.ToBoolean(v); break;
                            case "talkOverEnabled":
                                _voice.TalkOverEnabled = Convert.ToBoolean(v);
                                _host.SaveModuleConfig(Id, new Dictionary<string, object> { { "talkOverEnabled", _voice.TalkOverEnabled }, { "talkOverDuckHp", _voice.TalkOverDuckHeadphones }, { "phoneNormalize", _voice.PhoneNormalizeEnabled } });
                                break;
                            case "talkOverDuckHp":
                                _voice.TalkOverDuckHeadphones = Convert.ToBoolean(v);
                                _host.SaveModuleConfig(Id, new Dictionary<string, object> { { "talkOverEnabled", _voice.TalkOverEnabled }, { "talkOverDuckHp", _voice.TalkOverDuckHeadphones }, { "phoneNormalize", _voice.PhoneNormalizeEnabled } });
                                break;
                            case "phoneNormalize":
                                _voice.PhoneNormalizeEnabled = Convert.ToBoolean(v);
                                _host.SaveModuleConfig(Id, new Dictionary<string, object> { { "talkOverEnabled", _voice.TalkOverEnabled }, { "talkOverDuckHp", _voice.TalkOverDuckHeadphones }, { "phoneNormalize", _voice.PhoneNormalizeEnabled } });
                                _host.PushModuleState(Id, GetState());
                                return;
                        }
                        _s.Save();
                        _voice.OnSettingsChanged();
                        _host.PushModuleState(Id, GetState());
                    }
                    break;
            }
        }

        public IEnumerable<ToolStripItem> BuildTrayItems()
        {
            string hk = HotkeyUtil.FormatDisplay(HotkeyUtil.ResolveVoiceHotkey(_s));
            var item = new ToolStripMenuItem("Музыка с телефона в чат (" + hk + ")") { Checked = _voice.IsMusicModeActive };
            item.Click += (s, e) => _voice.ToggleMusicModeManual();
            return new ToolStripItem[] { item };
        }

        public void OnTelemetryTick(TelemetrySnapshot stats)
        {
            if (_voice == null) return;
            _hookWatchdogSec++;
            // Auto-heal WH_KEYBOARD_LL / WH_MOUSE_LL hooks if Windows silently unhooked them under UI/game load
            if ((!_bootHookRefreshed && _hookWatchdogSec >= 3) || _hookWatchdogSec >= 10)
            {
                _bootHookRefreshed = true;
                _hookWatchdogSec = 0;
                ReinstallVoiceHooksSafe();
            }
        }

        public void OnFastTick()
        {
            if (_voice != null)
                _host.PushModuleEvent(Id, "vu", new Dictionary<string, object> { { "level", _voice.LiveLevel }, { "music", _voice.IsMusicModeActive } });
        }

        public void OnSystemEvent(string ev)
        {
            if (ev == "suspend" || ev == "shutdown") _voice.ReleaseAllKeysSafety();
            else if (ev == "settingsChanged") ReinstallVoiceHooksSafe();
            else if (ev == "resume" || ev == "unlock")
            {
                ReinstallVoiceHooksSafe();
                _voice.RefreshBtListenerIfDisconnected();
            }
        }

        public bool HandleCliArgs(string[] args) { return false; }
        public void Dispose() { if (_voice != null) _voice.Dispose(); }
    }
}
