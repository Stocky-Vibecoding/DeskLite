using System;
using System.Windows.Forms;
using Microsoft.Web.WebView2.WinForms;
using DeskLite;

namespace DeskLite.Modules.Discord
{
    /// <summary>
    /// Dorion-style native global hotkey & voice controller for Discord WebView2:
    /// - Works globally in background, tray, and fullscreen games (zero focus steal)
    /// - Supports keyboard combos (RegisterHotKey) + Mouse X1 / X2 + Push-to-Talk (hold to speak, 150ms release tail)
    /// - 0% CPU when no mouse/PTT hotkey is active
    /// </summary>
    internal sealed class GlobalVoiceLayer : IDisposable
    {
        private const int HK_POPOUT = 3201;
        private const int HK_MUTE = 3202;
        private const int HK_DEAFEN = 3203;
        private const int VK_XBUTTON1 = 0x05;
        private const int VK_XBUTTON2 = 0x06;
        private const int PTT_RELEASE_TICKS = 6; // 6 * 25ms = 150ms anti-clip tail

        private struct ParsedKey
        {
            public bool Valid;
            public uint Vk;
            public bool Ctrl;
            public bool Alt;
            public bool Shift;
            public int MouseX;
        }

        private readonly HotkeySink _sink;
        private readonly System.Windows.Forms.Timer _pollTimer;
        private readonly Func<WebView2> _getWv;
        private readonly Action _onPopout;

        private ParsedKey _kPop, _kMute, _kDeafen, _kPtt;
        private bool _prevPop, _prevMute, _prevDeafen;
        private bool _pttHeld;
        private int _pttReleaseCountdown;

        public GlobalVoiceLayer(Func<WebView2> getWebView, Action onPopout)
        {
            _getWv = getWebView;
            _onPopout = onPopout;
            _sink = new HotkeySink();
            _sink.Pressed += OnWin32Hotkey;

            _pollTimer = new System.Windows.Forms.Timer { Interval = 25 };
            _pollTimer.Tick += OnPollTick;
        }

        private static ParsedKey Parse(string spec)
        {
            var pk = new ParsedKey();
            uint vk; bool c, a, s; int mx;
            if (!string.IsNullOrWhiteSpace(spec) &&
                !HotkeyUtil.IsOff(spec) &&
                HotkeyUtil.TryParse(spec, out vk, out c, out a, out s, out mx))
            {
                pk.Valid = true;
                pk.Vk = vk;
                pk.Ctrl = c;
                pk.Alt = a;
                pk.Shift = s;
                pk.MouseX = mx;
            }
            return pk;
        }

        public void ApplyHotkeys(string popSpec, string muteSpec, string deafenSpec, string pttSpec)
        {
            if (_sink == null || _sink.Handle == IntPtr.Zero) return;

            NativeMethods.UnregisterHotKey(_sink.Handle, HK_POPOUT);
            NativeMethods.UnregisterHotKey(_sink.Handle, HK_MUTE);
            NativeMethods.UnregisterHotKey(_sink.Handle, HK_DEAFEN);

            _kPop = Parse(popSpec);
            _kMute = Parse(muteSpec);
            _kDeafen = Parse(deafenSpec);
            _kPtt = Parse(pttSpec);

            if (_kPop.Valid && _kPop.MouseX == 0)
                NativeMethods.RegisterHotKey(_sink.Handle, HK_POPOUT, HotkeyUtil.ToWin32Mods(_kPop.Ctrl, _kPop.Alt, _kPop.Shift), _kPop.Vk);
            if (_kMute.Valid && _kMute.MouseX == 0)
                NativeMethods.RegisterHotKey(_sink.Handle, HK_MUTE, HotkeyUtil.ToWin32Mods(_kMute.Ctrl, _kMute.Alt, _kMute.Shift), _kMute.Vk);
            if (_kDeafen.Valid && _kDeafen.MouseX == 0)
                NativeMethods.RegisterHotKey(_sink.Handle, HK_DEAFEN, HotkeyUtil.ToWin32Mods(_kDeafen.Ctrl, _kDeafen.Alt, _kDeafen.Shift), _kDeafen.Vk);

            _prevPop = _prevMute = _prevDeafen = false;
            _pttHeld = false;
            _pttReleaseCountdown = 0;

            bool needPoll = (_kPop.Valid && _kPop.MouseX > 0) ||
                            (_kMute.Valid && _kMute.MouseX > 0) ||
                            (_kDeafen.Valid && _kDeafen.MouseX > 0) ||
                            _kPtt.Valid;
            if (needPoll) _pollTimer.Start();
            else _pollTimer.Stop();
        }

        private void OnWin32Hotkey(int id)
        {
            if (id == HK_POPOUT) { if (_onPopout != null) _onPopout(); }
            else if (id == HK_MUTE) { ToggleMute(); }
            else if (id == HK_DEAFEN) { ToggleDeafen(); }
        }

        private static bool IsKeyDown(ParsedKey pk)
        {
            if (!pk.Valid) return false;
            int vk = pk.MouseX == 1 ? VK_XBUTTON1 : (pk.MouseX == 2 ? VK_XBUTTON2 : (int)pk.Vk);
            if ((NativeMethods.GetAsyncKeyState(vk) & 0x8000) == 0) return false;
            if (pk.MouseX == 0)
            {
                bool ctrl = (NativeMethods.GetAsyncKeyState(NativeMethods.VK_CONTROL) & 0x8000) != 0;
                bool alt = (NativeMethods.GetAsyncKeyState(NativeMethods.VK_MENU) & 0x8000) != 0;
                bool shift = (NativeMethods.GetAsyncKeyState(NativeMethods.VK_SHIFT) & 0x8000) != 0;
                if (ctrl != pk.Ctrl || alt != pk.Alt || shift != pk.Shift) return false;
            }
            return true;
        }

        private void OnPollTick(object sender, EventArgs e)
        {
            if (_kPop.Valid && _kPop.MouseX > 0)
            {
                bool down = IsKeyDown(_kPop);
                if (down && !_prevPop && _onPopout != null) _onPopout();
                _prevPop = down;
            }
            if (_kMute.Valid && _kMute.MouseX > 0)
            {
                bool down = IsKeyDown(_kMute);
                if (down && !_prevMute) ToggleMute();
                _prevMute = down;
            }
            if (_kDeafen.Valid && _kDeafen.MouseX > 0)
            {
                bool down = IsKeyDown(_kDeafen);
                if (down && !_prevDeafen) ToggleDeafen();
                _prevDeafen = down;
            }
            if (_kPtt.Valid)
            {
                bool down = IsKeyDown(_kPtt);
                if (down)
                {
                    _pttReleaseCountdown = 0;
                    if (!_pttHeld)
                    {
                        _pttHeld = true;
                        SetMuted(false);
                    }
                }
                else if (_pttHeld)
                {
                    _pttHeld = false;
                    _pttReleaseCountdown = PTT_RELEASE_TICKS;
                }
                else if (_pttReleaseCountdown > 0)
                {
                    _pttReleaseCountdown--;
                    if (_pttReleaseCountdown == 0)
                        SetMuted(true);
                }
            }
        }

        private void RunVoiceJs(string action, string arg)
        {
            var wv = _getWv != null ? _getWv() : null;
            if (wv == null || wv.IsDisposed || wv.CoreWebView2 == null) return;
            try { if (wv.CoreWebView2.IsSuspended) wv.CoreWebView2.Resume(); } catch { }

            string js = "(function(act,want){" +
                "function findBtn(kind){" +
                  "var btns=Array.prototype.slice.call(document.querySelectorAll('button,[role=\"button\"],[role=\"switch\"]'));" +
                  "var reMute=/(mute|unmute|mic|microphone|микрофон)/i;" +
                  "var reDeaf=/(deafen|undeafen|headphone|наушник|откл\\.?\\s*звук|вкл\\.?\\s*звук|выкл\\.?\\s*звук)/i;" +
                  "var reSkip=/settings|настройк|stream|screen|демонстр|video|видео|camera|камер|volume|громк|disconnect|leave|выйти|отключ|input|выбор|device|устройств|noise|шум|krisp/i;" +
                  "var fallback=null;" +
                  "for(var i=0;i<btns.length;i++){" +
                    "var b=btns[i];" +
                    "var lbl=(b.getAttribute('aria-label')||b.getAttribute('title')||b.getAttribute('data-testid')||'').trim();" +
                    "if(!lbl||reSkip.test(lbl))continue;" +
                    "var match=(kind==='mute'&&reMute.test(lbl)&&!reDeaf.test(lbl))||(kind==='deafen'&&reDeaf.test(lbl)&&!reMute.test(lbl));" +
                    "if(!match)continue;" +
                    "if(b.getAttribute('role')==='switch'||b.hasAttribute('aria-checked')||b.hasAttribute('aria-pressed'))return b;" +
                    "if(!fallback)fallback=b;" +
                  "}" +
                  "if(fallback)return fallback;" +
                  "var sw=btns.filter(function(b){" +
                    "return b.getAttribute('role')==='switch'||b.hasAttribute('aria-pressed')||b.hasAttribute('aria-checked');" +
                  "});" +
                  "if(kind==='mute'&&sw.length>=1)return sw[0];" +
                  "if(kind==='deafen'&&sw.length>=2)return sw[1];" +
                  "return null;" +
                "}" +
                "var b=findBtn(act==='deafen'?'deafen':'mute');" +
                "if(!b)return;" +
                "if(act==='setMute'){" +
                  "var lbl=(b.getAttribute('aria-label')||b.getAttribute('title')||'').toLowerCase();" +
                  "var ac=b.getAttribute('aria-checked');" +
                  "var ap=b.getAttribute('aria-pressed');" +
                  "var isMuted=(ac==='true')||(ap==='true')||((ac===null&&ap===null)&&(/unmute|вкл/.test(lbl)));" +
                  "if(isMuted!==want)b.click();" +
                "}else{b.click();}" +
                "})('" + action + "'," + arg + ");";
            try { wv.CoreWebView2.ExecuteScriptAsync(js); } catch { }
        }

        public void ToggleMute() { RunVoiceJs("mute", "false"); }
        public void ToggleDeafen() { RunVoiceJs("deafen", "false"); }
        public void SetMuted(bool muted) { RunVoiceJs("setMute", muted ? "true" : "false"); }

        public void Dispose()
        {
            try { _pollTimer.Stop(); _pollTimer.Dispose(); } catch { }
            try
            {
                if (_sink != null && _sink.Handle != IntPtr.Zero)
                {
                    NativeMethods.UnregisterHotKey(_sink.Handle, HK_POPOUT);
                    NativeMethods.UnregisterHotKey(_sink.Handle, HK_MUTE);
                    NativeMethods.UnregisterHotKey(_sink.Handle, HK_DEAFEN);
                    _sink.Dispose();
                }
            }
            catch { }
        }
    }
}
