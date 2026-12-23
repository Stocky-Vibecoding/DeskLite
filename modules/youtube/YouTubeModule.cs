using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using DeskLite;
using DeskLite.Contracts;

namespace DeskLite.Modules.YouTube
{
    internal sealed class HotkeySink : NativeWindow, IDisposable
    {
        public event Action<int> Pressed;
        public HotkeySink() { CreateHandle(new CreateParams()); }
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == NativeMethods.WM_HOTKEY)
            {
                var h = Pressed;
                if (h != null) h(m.WParam.ToInt32());
            }
            base.WndProc(ref m);
        }
        public void Dispose() { if (Handle != IntPtr.Zero) DestroyHandle(); }
    }

    internal sealed class NativeAppPopoutForm : Form
    {
        private const int SYSMENU_DOCK = 0x1010;
        private const int SYSMENU_TOPMOST = 0x1020;
        private const int SYSMENU_RELOAD = 0x1030;

        private Color _captionColor;
        public event Action DockRequested;
        public event Action ToggleTopMostRequested;
        public event Action ReloadRequested;

        public NativeAppPopoutForm(Color captionColor)
        {
            _captionColor = captionColor;
            KeyPreview = true;
        }

        public void UpdateCaptionColor(Color captionColor)
        {
            _captionColor = captionColor;
            BackColor = captionColor;
            if (IsHandleCreated)
                NativeMethods.ApplyNativeAppTitleBar(Handle, _captionColor);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            NativeMethods.ApplyNativeAppTitleBar(Handle, _captionColor);
            try
            {
                IntPtr hMenu = NativeMethods.GetSystemMenu(Handle, false);
                if (hMenu != IntPtr.Zero)
                {
                    NativeMethods.AppendMenu(hMenu, NativeMethods.MF_SEPARATOR, UIntPtr.Zero, null);
                    NativeMethods.AppendMenu(hMenu, NativeMethods.MF_STRING, (UIntPtr)SYSMENU_DOCK, "Вернуть в DeskLite");
                    NativeMethods.AppendMenu(hMenu, NativeMethods.MF_STRING | (TopMost ? NativeMethods.MF_CHECKED : NativeMethods.MF_UNCHECKED), (UIntPtr)SYSMENU_TOPMOST, "Поверх всех окон");
                    NativeMethods.AppendMenu(hMenu, NativeMethods.MF_STRING, (UIntPtr)SYSMENU_RELOAD, "Обновить (F5)");
                }
            }
            catch { }
        }

        public void SyncTopMostMenu(bool topMost)
        {
            TopMost = topMost;
            try
            {
                if (IsHandleCreated)
                {
                    IntPtr hMenu = NativeMethods.GetSystemMenu(Handle, false);
                    if (hMenu != IntPtr.Zero)
                        NativeMethods.CheckMenuItem(hMenu, SYSMENU_TOPMOST, topMost ? NativeMethods.MF_CHECKED : NativeMethods.MF_UNCHECKED);
                }
            }
            catch { }
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.F5)
            {
                e.Handled = true;
                var cb = ReloadRequested;
                if (cb != null) cb();
                return;
            }
            base.OnKeyDown(e);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == NativeMethods.WM_SYSCOMMAND)
            {
                int cmd = m.WParam.ToInt32() & 0xFFF0;
                if (cmd == SYSMENU_DOCK) { var cb = DockRequested; if (cb != null) cb(); return; }
                if (cmd == SYSMENU_TOPMOST) { var cb = ToggleTopMostRequested; if (cb != null) cb(); return; }
                if (cmd == SYSMENU_RELOAD) { var cb = ReloadRequested; if (cb != null) cb(); return; }
            }
            base.WndProc(ref m);
        }
    }

    public class YouTubeModule : IDeskLiteModule
    {
        private static readonly string YOUTUBE_URL = "https://" + "www.youtube.com/";
        private const int HK_POPOUT = 0x5901;

        public string Id { get { return "youtube"; } }
        public bool IsBusyPreventingClose { get { return false; } }

        private IModuleHost _host;
        private AppSettings _s;
        private HotkeySink _hkSink;
        private WebView2 _wv;
        private NativeAppPopoutForm _popForm;
        private Panel _popBody;
        private Icon _appIcon;
        private LocalDpiBypassProxy _dpiProxy;
        private IsolatedVpnProxy _isoProxy;
        private bool _usingVpnTun;
        private bool _usingIsoProxy;
        private bool _usingZapret;
        private int _vpnMismatchTicks;
        private DateTime _lastAutoSwitchUtc = DateTime.MinValue;
        private int _crashCount;
        private DateTime _crashWindowStart = DateTime.MinValue;

        private bool _initialized;
        private bool _initializing;
        private bool _poppedOut;
        private bool _tabActive;
        private bool _settingsOpen;
        private bool _proxyActuallyUsed;
        private string _statusText = "Готов к запуску (0 МБ ОЗУ)";

        private string _popHotkey = "Ctrl+Alt+Y";
        private bool _themeSync = true;
        private bool _adBlock = true;
        private bool _keepAliveInTray = true;
        private bool _alwaysOnTop = false;
        private bool _autoStartBg = false;
        private int _zoomPct = 90;
        private int _proxyMode = 0;
        private string _customProxy = "";
        private int _winX = -1, _winY = -1, _winW = 1240, _winH = 760;

        private double _vpX, _vpY, _vpW, _vpH, _vpVw, _vpVh;
        private bool _hasVp;

        public void Initialize(IModuleHost host)
        {
            _host = host;
            _s = host.Settings;
            LoadConfig();

            _host.RunOnUiThread(() =>
            {
                _hkSink = new HotkeySink();
                _hkSink.Pressed += id => { if (id == HK_POPOUT) TogglePopoutHotkey(); };
                RegisterHotkey();
                if (_autoStartBg)
                    EnsureWebViewStartedAsync();
            });
        }

        private void LoadConfig()
        {
            var cfg = _host.LoadModuleConfig(Id);
            if (cfg.ContainsKey("popHotkey")) _popHotkey = Convert.ToString(cfg["popHotkey"]) ?? "Ctrl+Alt+Y";
            if (cfg.ContainsKey("themeSync")) try { _themeSync = Convert.ToBoolean(cfg["themeSync"]); } catch { }
            if (cfg.ContainsKey("adBlock")) try { _adBlock = Convert.ToBoolean(cfg["adBlock"]); } catch { }
            if (cfg.ContainsKey("keepAliveInTray")) try { _keepAliveInTray = Convert.ToBoolean(cfg["keepAliveInTray"]); } catch { }
            if (cfg.ContainsKey("alwaysOnTop")) try { _alwaysOnTop = Convert.ToBoolean(cfg["alwaysOnTop"]); } catch { }
            if (cfg.ContainsKey("autoStartBg")) try { _autoStartBg = Convert.ToBoolean(cfg["autoStartBg"]); } catch { }
            if (cfg.ContainsKey("zoomPct")) try { _zoomPct = Math.Max(65, Math.Min(125, Convert.ToInt32(cfg["zoomPct"]))); } catch { }
            if (cfg.ContainsKey("proxyMode")) try { _proxyMode = Math.Max(0, Math.Min(2, Convert.ToInt32(cfg["proxyMode"]))); } catch { }
            if (cfg.ContainsKey("customProxy")) _customProxy = Convert.ToString(cfg["customProxy"]) ?? "";
            if (cfg.ContainsKey("winX")) try { _winX = Convert.ToInt32(cfg["winX"]); } catch { }
            if (cfg.ContainsKey("winY")) try { _winY = Convert.ToInt32(cfg["winY"]); } catch { }
            if (cfg.ContainsKey("winW")) try { _winW = Math.Max(480, Convert.ToInt32(cfg["winW"])); } catch { }
            if (cfg.ContainsKey("winH")) try { _winH = Math.Max(320, Convert.ToInt32(cfg["winH"])); } catch { }
        }

        private void SaveConfig()
        {
            _host.SaveModuleConfig(Id, new Dictionary<string, object>
            {
                { "popHotkey", _popHotkey },
                { "themeSync", _themeSync },
                { "adBlock", _adBlock },
                { "keepAliveInTray", _keepAliveInTray },
                { "alwaysOnTop", _alwaysOnTop },
                { "autoStartBg", _autoStartBg },
                { "zoomPct", _zoomPct },
                { "proxyMode", _proxyMode },
                { "customProxy", _customProxy },
                { "winX", _winX }, { "winY", _winY }, { "winW", _winW }, { "winH", _winH }
            });
        }

        private void RegisterHotkey()
        {
            if (_hkSink == null || _hkSink.Handle == IntPtr.Zero) return;
            try { NativeMethods.UnregisterHotKey(_hkSink.Handle, HK_POPOUT); } catch { }
            uint vk; bool c, a, s; int mx;
            if (!HotkeyUtil.IsOff(_popHotkey) && HotkeyUtil.TryParse(_popHotkey, out vk, out c, out a, out s, out mx) && mx == 0)
                NativeMethods.RegisterHotKey(_hkSink.Handle, HK_POPOUT, HotkeyUtil.ToWin32Mods(c, a, s), vk);
        }

        private static bool IsLocalProxyPortOpen(int port)
        {
            try
            {
                using (var tc = new TcpClient())
                {
                    var ar = tc.BeginConnect("127.0.0.1", port, null, null);
                    if (ar.AsyncWaitHandle.WaitOne(180))
                    {
                        tc.EndConnect(ar);
                        return true;
                    }
                }
            }
            catch { }
            return false;
        }

        private bool IsDeskLiteVpnReady()
        {
            object shared = _host != null ? _host.GetSharedData("vpn.connected") : null;
            if (shared is bool)
                return (bool)shared && IsLocalProxyPortOpen(10808);
            return IsLocalProxyPortOpen(10808);
        }

        private bool IsZapretActive()
        {
            object shared = _host != null ? _host.GetSharedData("zapret.active") : null;
            return (shared is bool) && (bool)shared;
        }

        private string StartDpiBypass()
        {
            if (_dpiProxy == null) _dpiProxy = new LocalDpiBypassProxy();
            if (_dpiProxy.EnsureStarted())
            {
                _proxyActuallyUsed = true;
                return _dpiProxy.ProxyUrl;
            }
            _proxyActuallyUsed = false;
            return "";
        }

        private string ResolveProxyArg()
        {
            _usingVpnTun = false;
            _usingIsoProxy = false;
            _usingZapret = false;
            bool vpnUp = IsDeskLiteVpnReady();
            bool zapUp = !vpnUp && IsZapretActive();

            if (_proxyMode == 0)
            {
                if (vpnUp)
                {
                    try { if (_isoProxy != null) _isoProxy.Stop(); } catch { }
                    _usingVpnTun = true;
                    _proxyActuallyUsed = true;
                    return "";
                }
                if (zapUp)
                {
                    try { if (_isoProxy != null) _isoProxy.Stop(); } catch { }
                    _usingZapret = true;
                    _proxyActuallyUsed = true;
                    return "";
                }
                if (_isoProxy == null) _isoProxy = new IsolatedVpnProxy(_host.DataDir);
                if (_isoProxy.EnsureStarted())
                {
                    _usingIsoProxy = true;
                    _proxyActuallyUsed = true;
                    return _isoProxy.ProxyUrl;
                }
                return StartDpiBypass();
            }

            try { if (_isoProxy != null) _isoProxy.Stop(); } catch { }
            if (_proxyMode == 1 && !string.IsNullOrWhiteSpace(_customProxy))
            {
                _proxyActuallyUsed = true;
                return _customProxy.Trim();
            }
            _proxyActuallyUsed = false;
            return "";
        }

        private static Icon BuildAppIcon()
        {
            try
            {
                using (var bmp = new Bitmap(32, 32))
                using (var g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                    using (var bg = new SolidBrush(Color.FromArgb(225, 29, 36)))
                        g.FillEllipse(bg, 1, 1, 30, 30);
                    using (var tri = new SolidBrush(Color.White))
                        g.FillPolygon(tri, new PointF[] { new PointF(12.5f, 10f), new PointF(12.5f, 22f), new PointF(23f, 16f) });
                    IntPtr hIcon = bmp.GetHicon();
                    try
                    {
                        using (var tmp = Icon.FromHandle(hIcon))
                            return (Icon)tmp.Clone();
                    }
                    finally { NativeMethods.DestroyIcon(hIcon); }
                }
            }
            catch { return AssetManager.AppIcon; }
        }

        private Color GetCaptionColor()
        {
            if (!_themeSync) return Color.FromArgb(15, 15, 15);
            int theme = _s.AppSurfaceTheme;
            if (theme == 1) return Color.FromArgb(5, 6, 8);
            if (theme == 2) return Color.FromArgb(13, 19, 28);
            return Color.FromArgb(11, 13, 17);
        }

        private string GetOnlineStatusText()
        {
            if (_usingVpnTun) return "Онлайн (DeskLite VPN TUN)";
            if (_usingZapret) return "Онлайн (Zapret DPI без VPN)";
            if (_usingIsoProxy) return "Онлайн (авто-прокси YouTube)";
            if (_proxyActuallyUsed) return "Онлайн (встроенный обход DPI)";
            return "Онлайн (прямое соединение)";
        }

        private async void EnsureWebViewStartedAsync()
        {
            if (_initialized || _initializing) { UpdatePlacement(); return; }
            _initializing = true;
            _statusText = "Подбор маршрута и запуск YouTube...";
            PushState();

            try
            {
                WebViewBootstrap.EnsureNativeLoader();
                string dataDir = Path.Combine(_host.DataDir, "webview_youtube");
                Directory.CreateDirectory(dataDir);

                string proxy = await System.Threading.Tasks.Task.Run(() => ResolveProxyArg());

                var argSb = new StringBuilder(
                    "--autoplay-policy=no-user-gesture-required " +
                    "--disable-quic " +
                    "--js-flags=--max-old-space-size=640 " +
                    "--renderer-process-limit=3 " +
                    "--disable-background-timer-throttling " +
                    "--disable-renderer-backgrounding " +
                    "--disable-backgrounding-occluded-windows " +
                    "--disable-background-networking " +
                    "--disable-component-update " +
                    "--disable-domain-reliability " +
                    "--disable-sync " +
                    "--disable-extensions " +
                    "--disable-default-apps " +
                    "--no-first-run " +
                    "--disable-features=EncryptedClientHello,UseDnsHttpsSvcb,UseDnsHttpsSvcbAlpn,UseTls13PostQuantumKeyAgreement,PostQuantumKyber");
                if (!string.IsNullOrEmpty(proxy))
                    argSb.Append(" --proxy-server=\"").Append(proxy).Append("\"");

                var opts = new CoreWebView2EnvironmentOptions(argSb.ToString());
                var env = await CoreWebView2Environment.CreateAsync(null, dataDir, opts);

                if (_wv == null || _wv.IsDisposed)
                {
                    _wv = new WebView2
                    {
                        DefaultBackgroundColor = Color.FromArgb(11, 13, 17),
                        Visible = false
                    };
                    _host.HostForm.Controls.Add(_wv);
                }

                await _wv.EnsureCoreWebView2Async(env);
                var c = _wv.CoreWebView2;
                if (c == null) throw new Exception("CoreWebView2 не инициализирован");

                c.Settings.IsStatusBarEnabled = false;
                c.Settings.AreDefaultContextMenusEnabled = true;
                c.Settings.AreDevToolsEnabled = false;
                c.Settings.IsZoomControlEnabled = true;
                _wv.ZoomFactor = _zoomPct / 100.0;

                c.NewWindowRequested += (s, e) =>
                {
                    try
                    {
                        string uri = e.Uri ?? "";
                        if (uri.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                            uri.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                        {
                            Uri target = new Uri(uri);
                            if (target.Host.EndsWith("youtube.com", StringComparison.OrdinalIgnoreCase) ||
                                target.Host.EndsWith("youtu.be", StringComparison.OrdinalIgnoreCase) ||
                                target.Host.EndsWith("google.com", StringComparison.OrdinalIgnoreCase))
                            {
                                e.Handled = true;
                                c.Navigate(uri);
                            }
                            else
                            {
                                e.Handled = true;
                                Process.Start(new ProcessStartInfo { FileName = uri, UseShellExecute = true });
                            }
                        }
                    }
                    catch { }
                };

                c.NavigationCompleted += (s, e) =>
                {
                    try
                    {
                        InjectScripts();
                        _statusText = GetOnlineStatusText();
                        PushState();
                    }
                    catch { }
                };

                c.DOMContentLoaded += (s, e) => InjectScripts();

                c.ProcessFailed += (s, e) =>
                {
                    if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited ||
                        e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessExited ||
                        e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessUnresponsive)
                    {
                        DateTime now = DateTime.UtcNow;
                        if ((now - _crashWindowStart).TotalSeconds > 60) { _crashWindowStart = now; _crashCount = 0; }
                        _crashCount++;
                        if (_crashCount <= 3)
                            RestartWebViewPreserveWindow("YouTube перезапущен после сбоя WebView2");
                        else
                        {
                            _statusText = "Сбой WebView2 — нажмите ↻ для перезапуска";
                            PushState();
                        }
                    }
                };

                c.Navigate(YOUTUBE_URL);

                _initialized = true;
                _initializing = false;
                _statusText = GetOnlineStatusText();
                UpdatePlacement();
                PushState();
                _host.RequestTrayRefresh();
            }
            catch (Exception ex)
            {
                _initializing = false;
                _statusText = "Ошибка запуска: " + ex.Message;
                PushState();
            }
        }

        private void InjectScripts()
        {
            if (_wv == null || _wv.IsDisposed || _wv.CoreWebView2 == null) return;
            try
            {
                if (_themeSync)
                {
                    string accent = string.IsNullOrWhiteSpace(_s.AppAccentHex) ? "#76E05C" : _s.AppAccentHex;
                    int theme = _s.AppSurfaceTheme;
                    string bg0 = theme == 1 ? "#050608" : (theme == 2 ? "#0d131c" : "#0b0d11");
                    string bg1 = theme == 1 ? "#090b0f" : (theme == 2 ? "#111926" : "#11141a");
                    string css =
                        "html[dark],ytd-app{--yt-spec-base-background:" + bg0 + "!important;--yt-spec-raised-background:" + bg1 + "!important;--yt-spec-menu-background:" + bg1 + "!important;}" +
                        "::-webkit-scrollbar{width:6px!important;height:6px!important}" +
                        "::-webkit-scrollbar-thumb{background:rgba(255,255,255,0.16)!important;border-radius:99px!important}" +
                        "::-webkit-scrollbar-thumb:hover{background:" + accent + "!important}";
                    string js =
                        "(function(){document.documentElement.setAttribute('dark','');" +
                        "var id='desklite-yt-theme';var el=document.getElementById(id);" +
                        "if(!el){el=document.createElement('style');el.id=id;(document.head||document.documentElement).appendChild(el);}" +
                        "el.textContent=" + JsStr(css) + ";})();";
                    _wv.CoreWebView2.ExecuteScriptAsync(js);
                }
                else
                {
                    _wv.CoreWebView2.ExecuteScriptAsync("var e=document.getElementById('desklite-yt-theme');if(e)e.remove();");
                }

                if (_adBlock)
                {
                    string adCss =
                        "#player-ads,#masthead-ad,ytd-ad-slot-renderer,ytd-banner-promo-renderer,ytd-promoted-sparkles-web-renderer," +
                        "ytd-display-ad-renderer,ytd-companion-slot-renderer,.ytp-ad-overlay-container,.ytp-ad-message-container," +
                        "tp-yt-paper-dialog:has(ytd-enforcement-message-view-model){display:none!important;}";
                    string adJs =
                        "(function(){" +
                        "var id='desklite-yt-adcss';var el=document.getElementById(id);" +
                        "if(!el){el=document.createElement('style');el.id=id;(document.head||document.documentElement).appendChild(el);}" +
                        "el.textContent=" + JsStr(adCss) + ";" +
                        "if(!window.__dlYtAdTimer){window.__dlYtAdTimer=setInterval(function(){" +
                        "var skip=document.querySelector('.ytp-ad-skip-button,.ytp-ad-skip-button-modern,.ytp-skip-ad-button');" +
                        "if(skip){skip.click();}" +
                        "var p=document.querySelector('.html5-video-player.ad-showing video');" +
                        "if(p && isFinite(p.duration) && p.duration>0){p.muted=true;p.currentTime=p.duration;}" +
                        "},500);}" +
                        "})();";
                    _wv.CoreWebView2.ExecuteScriptAsync(adJs);
                }
                else
                {
                    _wv.CoreWebView2.ExecuteScriptAsync(
                        "var e=document.getElementById('desklite-yt-adcss');if(e)e.remove();" +
                        "if(window.__dlYtAdTimer){clearInterval(window.__dlYtAdTimer);window.__dlYtAdTimer=null;}");
                }
            }
            catch { }
        }

        private static string JsStr(string s)
        {
            return "\"" + (s ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "").Replace("\n", "") + "\"";
        }

        private void WakeWebViewMemory()
        {
            try
            {
                if (_wv != null && !_wv.IsDisposed && _wv.CoreWebView2 != null)
                {
                    if (_wv.CoreWebView2.IsSuspended) _wv.CoreWebView2.Resume();
                    _wv.CoreWebView2.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Normal;
                }
            }
            catch { }
        }

        private void ParkWebView()
        {
            if (_wv == null || _wv.IsDisposed) return;
            try
            {
                _wv.Visible = false;
                if (_wv.Parent != _host.HostForm)
                {
                    if (_wv.Parent != null) _wv.Parent.Controls.Remove(_wv);
                    _wv.Dock = DockStyle.None;
                    _wv.Bounds = new Rectangle(0, 0, 1, 1);
                    _host.HostForm.Controls.Add(_wv);
                }
                if (_wv.CoreWebView2 != null)
                    _wv.CoreWebView2.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Low;
            }
            catch { }
        }

        private void UpdatePlacement()
        {
            if (_wv == null || _wv.IsDisposed) return;

            if (_poppedOut && _popForm != null && !_popForm.IsDisposed && _popBody != null)
            {
                WakeWebViewMemory();
                if (_wv.Parent != _popBody)
                {
                    if (_wv.Parent != null) _wv.Parent.Controls.Remove(_wv);
                    _wv.Dock = DockStyle.Fill;
                    _popBody.Controls.Add(_wv);
                }
                _wv.Visible = true;
                _wv.BringToFront();
                return;
            }

            Form uiForm = _host.GetSharedData("core.uiForm") as Form;
            if (_tabActive && !_settingsOpen && _hasVp && uiForm != null && !uiForm.IsDisposed && uiForm.Visible && _vpW > 40 && _vpH > 40 && _vpVw > 0 && _vpVh > 0)
            {
                WakeWebViewMemory();
                double sx = (double)uiForm.ClientSize.Width / _vpVw;
                double sy = (double)uiForm.ClientSize.Height / _vpVh;
                int px = (int)Math.Round(_vpX * sx) + 1;
                int py = (int)Math.Round(_vpY * sy) + 1;
                int pw = Math.Max(40, (int)Math.Round(_vpW * sx) - 2);
                int ph = Math.Max(40, (int)Math.Round(_vpH * sy) - 2);

                if (_wv.Parent != uiForm)
                {
                    if (_wv.Parent != null) _wv.Parent.Controls.Remove(_wv);
                    _wv.Dock = DockStyle.None;
                    uiForm.Controls.Add(_wv);
                }
                _wv.Bounds = new Rectangle(px, py, pw, ph);
                _wv.Visible = true;
                _wv.BringToFront();
            }
            else
            {
                ParkWebView();
            }
        }

        private void TogglePopoutHotkey()
        {
            if (_poppedOut && _popForm != null && !_popForm.IsDisposed)
            {
                IntPtr fg = NativeMethods.GetForegroundWindow();
                if (_popForm.Visible && _popForm.WindowState != FormWindowState.Minimized && fg == _popForm.Handle)
                {
                    DockBackFromPopout();
                }
                else
                {
                    if (_popForm.WindowState == FormWindowState.Minimized) _popForm.WindowState = FormWindowState.Normal;
                    _popForm.Show();
                    _popForm.BringToFront();
                    _popForm.Activate();
                    NativeMethods.SetForegroundWindow(_popForm.Handle);
                }
            }
            else
            {
                OpenPopoutWindow();
            }
        }

        private void OpenPopoutWindow()
        {
            _host.RunOnUiThread(() =>
            {
                if (!_initialized && !_initializing)
                    EnsureWebViewStartedAsync();

                if (_popForm != null && !_popForm.IsDisposed)
                {
                    _poppedOut = true;
                    UpdatePlacement();
                    if (_popForm.WindowState == FormWindowState.Minimized) _popForm.WindowState = FormWindowState.Normal;
                    _popForm.Show();
                    _popForm.Activate();
                    NativeMethods.SetForegroundWindow(_popForm.Handle);
                    PushState();
                    return;
                }

                if (_appIcon == null) _appIcon = BuildAppIcon();
                Color capCol = GetCaptionColor();

                _popForm = new NativeAppPopoutForm(capCol)
                {
                    Text = "YouTube",
                    Icon = _appIcon,
                    BackColor = capCol,
                    ForeColor = Color.White,
                    MinimumSize = new Size(420, 260),
                    Size = new Size(_winW, _winH),
                    TopMost = _alwaysOnTop,
                    StartPosition = (_winX >= -3000 && _winY >= -3000 && _winX != -1) ? FormStartPosition.Manual : FormStartPosition.CenterScreen
                };
                if (_popForm.StartPosition == FormStartPosition.Manual)
                    _popForm.Location = new Point(_winX, _winY);

                _popBody = new Panel { Dock = DockStyle.Fill, BackColor = capCol };
                _popForm.Controls.Add(_popBody);

                _popForm.DockRequested += () => DockBackFromPopout();
                _popForm.ToggleTopMostRequested += () =>
                {
                    _alwaysOnTop = !_alwaysOnTop;
                    if (_popForm != null && !_popForm.IsDisposed) _popForm.SyncTopMostMenu(_alwaysOnTop);
                    SaveConfig();
                    PushState();
                };
                _popForm.ReloadRequested += () => ReloadOrSwitchTransport();

                _popForm.ResizeEnd += (s, e) => SavePopBounds();
                _popForm.FormClosing += (s, e) =>
                {
                    SavePopBounds();
                    _poppedOut = false;
                    ParkWebView();
                    _popForm = null;
                    _popBody = null;
                    UpdatePlacement();
                    PushState();
                    _host.RequestTrayRefresh();
                };

                _poppedOut = true;
                _popForm.Show();
                UpdatePlacement();
                _popForm.Activate();
                NativeMethods.SetForegroundWindow(_popForm.Handle);
                PushState();
                _host.RequestTrayRefresh();
            });
        }

        private void SavePopBounds()
        {
            if (_popForm == null || _popForm.IsDisposed || _popForm.WindowState != FormWindowState.Normal) return;
            _winX = _popForm.Location.X;
            _winY = _popForm.Location.Y;
            _winW = _popForm.Size.Width;
            _winH = _popForm.Size.Height;
            SaveConfig();
        }

        private void ReloadOrSwitchTransport()
        {
            _host.RunOnUiThread(() =>
            {
                if (!_initialized)
                {
                    EnsureWebViewStartedAsync();
                    return;
                }
                bool vpnUp = IsDeskLiteVpnReady();
                bool zapUp = !vpnUp && IsZapretActive();
                bool needSwitch = _proxyMode == 0 && (vpnUp != _usingVpnTun || zapUp != _usingZapret);
                if (needSwitch)
                {
                    RestartWebViewPreserveWindow(vpnUp
                        ? "YouTube переключён на DeskLite VPN TUN"
                        : (zapUp ? "YouTube переключён на Zapret DPI (без VPN)" : "YouTube переключён на встроенный авто-обход"));
                }
                else
                {
                    try { if (_wv != null && _wv.CoreWebView2 != null) _wv.CoreWebView2.Reload(); } catch { }
                }
            });
        }

        private void RestartWebViewPreserveWindow(string toastMsg)
        {
            _host.RunOnUiThread(() =>
            {
                if (_wv != null)
                {
                    try
                    {
                        if (_wv.Parent != null) _wv.Parent.Controls.Remove(_wv);
                        _wv.Dispose();
                    }
                    catch { }
                    _wv = null;
                }
                _initialized = false;
                _initializing = false;
                EnsureWebViewStartedAsync();
                if (!string.IsNullOrEmpty(toastMsg))
                    _host.PushToast(toastMsg);
            });
        }

        private void DockBackFromPopout()
        {
            _host.RunOnUiThread(() =>
            {
                if (_popForm != null && !_popForm.IsDisposed)
                {
                    SavePopBounds();
                    _poppedOut = false;
                    ParkWebView();
                    var f = _popForm; _popForm = null; _popBody = null;
                    try { f.Close(); f.Dispose(); } catch { }
                }
                else
                {
                    _poppedOut = false;
                }
                UpdatePlacement();
                PushState();
                _host.RequestTrayRefresh();
            });
        }

        private void UnloadWebView()
        {
            _host.RunOnUiThread(() =>
            {
                if (_popForm != null && !_popForm.IsDisposed)
                {
                    SavePopBounds();
                    _poppedOut = false;
                    ParkWebView();
                    var f = _popForm; _popForm = null; _popBody = null;
                    try { f.Close(); f.Dispose(); } catch { }
                }
                if (_wv != null)
                {
                    try
                    {
                        if (_wv.Parent != null) _wv.Parent.Controls.Remove(_wv);
                        _wv.Dispose();
                    }
                    catch { }
                    _wv = null;
                }
                _initialized = false;
                _initializing = false;
                _usingVpnTun = false;
                _usingIsoProxy = false;
                _usingZapret = false;
                _proxyActuallyUsed = false;
                _vpnMismatchTicks = 0;
                try { if (_dpiProxy != null) { _dpiProxy.Dispose(); _dpiProxy = null; } } catch { }
                try { if (_isoProxy != null) { _isoProxy.Dispose(); _isoProxy = null; } } catch { }
                _statusText = "Выгружен (0 МБ ОЗУ)";
                PushState();
                _host.RequestTrayRefresh();
            });
        }

        private void PushState() { _host.PushModuleState(Id, GetState()); }

        public object GetState()
        {
            return new Dictionary<string, object>
            {
                { "running", _initialized },
                { "starting", _initializing },
                { "poppedOut", _poppedOut },
                { "status", _statusText },
                { "popHotkey", HotkeyUtil.FormatDisplay(_popHotkey) },
                { "themeSync", _themeSync },
                { "adBlock", _adBlock },
                { "keepAliveInTray", _keepAliveInTray },
                { "alwaysOnTop", _alwaysOnTop },
                { "autoStartBg", _autoStartBg },
                { "zoomPct", _zoomPct },
                { "proxyMode", _proxyMode },
                { "customProxy", _customProxy },
                { "vpnConnected", (_host.GetSharedData("vpn.connected") is bool) && (bool)_host.GetSharedData("vpn.connected") },
                { "zapretActive", (_host.GetSharedData("zapret.active") is bool) && (bool)_host.GetSharedData("zapret.active") }
            };
        }

        public List<QuickTileInfo> GetQuickTiles()
        {
            return new List<QuickTileInfo>
            {
                new QuickTileInfo
                {
                    Id = "youtube",
                    ModuleId = Id,
                    Title = "YouTube",
                    StateText = _poppedOut ? "ОКНО" : (_initialized ? "ОНЛАЙН" : "ВЫКЛ"),
                    MetaText = _poppedOut ? "В отдельном окне" : (_initialized ? ("Хоткей: " + HotkeyUtil.FormatDisplay(_popHotkey)) : "0 МБ • нажмите для запуска"),
                    StyleClass = _initialized ? "active" : "",
                    IconSvg = "<rect x=\"2\" y=\"5\" width=\"20\" height=\"14\" rx=\"4\"/><polygon points=\"10 9 16 12 10 15 10 9\"/>",
                    ActionCmd = "quickToggle"
                }
            };
        }

        public string GetSidebarDotClass()
        {
            return (_initialized || _poppedOut) ? "on" : "off";
        }

        public List<HotkeyDisplayInfo> GetHotkeysSummary()
        {
            var list = new List<HotkeyDisplayInfo>();
            if (!HotkeyUtil.IsOff(_popHotkey))
                list.Add(new HotkeyDisplayInfo { Label = "YouTube — отдельное окно", HotkeyText = HotkeyUtil.FormatDisplay(_popHotkey) });
            return list;
        }

        public void OnCommand(string cmd, Dictionary<string, object> data)
        {
            switch (cmd)
            {
                case "quickToggle":
                    _host.OpenModuleTab(Id);
                    _host.RunOnUiThread(() => EnsureWebViewStartedAsync());
                    break;
                case "start":
                    _host.RunOnUiThread(() => EnsureWebViewStartedAsync());
                    break;
                case "unload":
                    UnloadWebView();
                    _host.PushToast("YouTube выгружен из памяти (0 МБ)");
                    break;
                case "reload":
                    ReloadOrSwitchTransport();
                    break;
                case "back":
                    _host.RunOnUiThread(() => { try { if (_wv != null && _wv.CoreWebView2 != null && _wv.CoreWebView2.CanGoBack) _wv.CoreWebView2.GoBack(); } catch { } });
                    break;
                case "home":
                    _host.RunOnUiThread(() => { try { if (_wv != null && _wv.CoreWebView2 != null) _wv.CoreWebView2.Navigate(YOUTUBE_URL); } catch { } });
                    break;
                case "popout":
                    OpenPopoutWindow();
                    break;
                case "dock":
                    DockBackFromPopout();
                    break;
                case "settingsMode":
                    _settingsOpen = data != null && data.ContainsKey("open") && Convert.ToBoolean(data["open"]);
                    _host.RunOnUiThread(UpdatePlacement);
                    break;
                case "bounds":
                    if (data != null)
                    {
                        try
                        {
                            _vpX = Convert.ToDouble(data["x"]);
                            _vpY = Convert.ToDouble(data["y"]);
                            _vpW = Convert.ToDouble(data["w"]);
                            _vpH = Convert.ToDouble(data["h"]);
                            _vpVw = Convert.ToDouble(data["vw"]);
                            _vpVh = Convert.ToDouble(data["vh"]);
                            _hasVp = _vpW > 40 && _vpH > 40;
                            bool active = data.ContainsKey("active") && Convert.ToBoolean(data["active"]);
                            _tabActive = active;
                            _host.RunOnUiThread(() =>
                            {
                                if (_tabActive && !_initialized && !_initializing && !_settingsOpen)
                                    EnsureWebViewStartedAsync();
                                else
                                    UpdatePlacement();
                            });
                        }
                        catch { }
                    }
                    break;
                case "set":
                    if (data != null && data.ContainsKey("key") && data.ContainsKey("value"))
                    {
                        string k = Convert.ToString(data["key"]);
                        object v = data["value"];
                        bool needRestartWv = false;
                        switch (k)
                        {
                            case "popHotkey":
                                _popHotkey = Convert.ToString(v) ?? "Off";
                                _host.RunOnUiThread(RegisterHotkey);
                                break;
                            case "themeSync":
                                _themeSync = Convert.ToBoolean(v);
                                _host.RunOnUiThread(InjectScripts);
                                break;
                            case "adBlock":
                                _adBlock = Convert.ToBoolean(v);
                                _host.RunOnUiThread(InjectScripts);
                                break;
                            case "keepAliveInTray": _keepAliveInTray = Convert.ToBoolean(v); break;
                            case "autoStartBg": _autoStartBg = Convert.ToBoolean(v); break;
                            case "zoomPct":
                                _zoomPct = Math.Max(65, Math.Min(125, Convert.ToInt32(v)));
                                _host.RunOnUiThread(() => { try { if (_wv != null && !_wv.IsDisposed) _wv.ZoomFactor = _zoomPct / 100.0; } catch { } });
                                break;
                            case "alwaysOnTop":
                                _alwaysOnTop = Convert.ToBoolean(v);
                                _host.RunOnUiThread(() =>
                                {
                                    if (_popForm != null && !_popForm.IsDisposed) _popForm.SyncTopMostMenu(_alwaysOnTop);
                                });
                                break;
                            case "proxyMode":
                                _proxyMode = Math.Max(0, Math.Min(2, Convert.ToInt32(v)));
                                needRestartWv = _initialized;
                                break;
                            case "customProxy":
                                _customProxy = Convert.ToString(v) ?? "";
                                if (_proxyMode == 1) needRestartWv = _initialized;
                                break;
                        }
                        SaveConfig();
                        PushState();
                        if (needRestartWv)
                            RestartWebViewPreserveWindow("Маршрут YouTube обновлён, переподключение...");
                    }
                    break;
            }
        }

        public IEnumerable<ToolStripItem> BuildTrayItems()
        {
            string hk = HotkeyUtil.FormatDisplay(_popHotkey);
            var item = new ToolStripMenuItem("YouTube — отдельное окно (" + hk + ")") { Checked = _poppedOut };
            item.Click += (s, e) => TogglePopoutHotkey();
            return new ToolStripItem[] { item };
        }

        public void OnTelemetryTick(TelemetrySnapshot stats)
        {
            if (!_initialized || _initializing || _proxyMode != 0)
            {
                _vpnMismatchTicks = 0;
                return;
            }
            if ((DateTime.UtcNow - _lastAutoSwitchUtc).TotalSeconds < 15)
            {
                _vpnMismatchTicks = 0;
                return;
            }
            bool vpnUp = IsDeskLiteVpnReady();
            bool zapUp = !vpnUp && IsZapretActive();
            if (vpnUp != _usingVpnTun || zapUp != _usingZapret)
            {
                _vpnMismatchTicks++;
                if (_vpnMismatchTicks >= 2)
                {
                    _vpnMismatchTicks = 0;
                    _lastAutoSwitchUtc = DateTime.UtcNow;
                    ReloadOrSwitchTransport();
                }
            }
            else
            {
                _vpnMismatchTicks = 0;
            }
        }

        public void OnFastTick() { }

        public void OnSystemEvent(string ev)
        {
            if (string.IsNullOrEmpty(ev)) return;
            if (ev == "shutdown")
            {
                try { if (_dpiProxy != null) { _dpiProxy.Dispose(); _dpiProxy = null; } } catch { }
                try { if (_isoProxy != null) { _isoProxy.Dispose(); _isoProxy = null; } } catch { }
                return;
            }
            if (ev == "resume" || ev == "unlock")
            {
                _host.RunOnUiThread(RegisterHotkey);
            }
            else if (ev == "settingsClosing")
            {
                _tabActive = false;
                _host.RunOnUiThread(() =>
                {
                    if (_poppedOut) return;
                    if (_keepAliveInTray) ParkWebView();
                    else UnloadWebView();
                });
            }
            else if (ev == "settingsLayout" || ev == "settingsShown")
            {
                _host.RunOnUiThread(UpdatePlacement);
            }
            else if (ev == "settingsChanged")
            {
                _host.RunOnUiThread(() =>
                {
                    InjectScripts();
                    if (_popForm != null && !_popForm.IsDisposed)
                    {
                        Color capCol = GetCaptionColor();
                        if (_popBody != null) _popBody.BackColor = capCol;
                        _popForm.UpdateCaptionColor(capCol);
                    }
                });
            }
            else if (ev.StartsWith("tab:", StringComparison.OrdinalIgnoreCase))
            {
                _tabActive = string.Equals(ev, "tab:mod-" + Id, StringComparison.OrdinalIgnoreCase);
                _host.RunOnUiThread(UpdatePlacement);
            }
        }

        public bool HandleCliArgs(string[] args) { return false; }

        public void Dispose()
        {
            try { if (_dpiProxy != null) { _dpiProxy.Dispose(); _dpiProxy = null; } } catch { }
            try { if (_isoProxy != null) { _isoProxy.Dispose(); _isoProxy = null; } } catch { }
            _host.RunOnUiThread(() =>
            {
                try
                {
                    if (_hkSink != null)
                    {
                        NativeMethods.UnregisterHotKey(_hkSink.Handle, HK_POPOUT);
                        _hkSink.Dispose();
                        _hkSink = null;
                    }
                }
                catch { }
                UnloadWebView();
                try { if (_appIcon != null && _appIcon != AssetManager.AppIcon) { _appIcon.Dispose(); _appIcon = null; } } catch { }
            });
        }
    }
}
