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

namespace DeskLite.Modules.Discord
{
    internal class HotkeySink : NativeWindow, IDisposable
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
        // WM_SYSCOMMAND masks low 4 bits (& 0xFFF0), so custom IDs MUST be multiples of 0x10!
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

    public class DiscordModule : IDeskLiteModule
    {
        private const string DISCORD_URL = "https://discord.com/app";

        public string Id { get { return "discord"; } }
        public bool IsBusyPreventingClose { get { return false; } }

        private IModuleHost _host;
        private AppSettings _s;
        private GlobalVoiceLayer _voiceLayer;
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

        // Config
        private string _popHotkey = "Ctrl+Alt+D";
        private string _muteHotkey = "Off";
        private string _deafenHotkey = "Off";
        private string _pttHotkey = "Off";
        private bool _themeSync = true;
        private bool _keepAliveInTray = true;
        private bool _alwaysOnTop = false;
        private bool _autoStartBg = false;
        private int _zoomPct = 85;
        private int _proxyMode = 1; // 0=DPI Bypass (auto-TUN if VPN on), 1=Auto DeskLite VPN TUN -> DPI Bypass, 2=Custom, 3=Direct
        private string _customProxy = "";
        private int _winX = -1, _winY = -1, _winW = 1200, _winH = 780;

        private double _vpX, _vpY, _vpW, _vpH, _vpVw, _vpVh;
        private bool _hasVp;

        public void Initialize(IModuleHost host)
        {
            _host = host;
            _s = host.Settings;
            LoadConfig();

            _host.RunOnUiThread(() =>
            {
                _voiceLayer = new GlobalVoiceLayer(() => _wv, TogglePopoutHotkey);
                RegisterHotkey();
                if (_autoStartBg)
                    EnsureWebViewStartedAsync();
            });
        }

        private void LoadConfig()
        {
            var cfg = _host.LoadModuleConfig(Id);
            if (cfg.ContainsKey("popHotkey")) _popHotkey = Convert.ToString(cfg["popHotkey"]) ?? "Ctrl+Alt+D";
            if (cfg.ContainsKey("muteHotkey")) _muteHotkey = Convert.ToString(cfg["muteHotkey"]) ?? "Off";
            if (cfg.ContainsKey("deafenHotkey")) _deafenHotkey = Convert.ToString(cfg["deafenHotkey"]) ?? "Off";
            if (cfg.ContainsKey("pttHotkey")) _pttHotkey = Convert.ToString(cfg["pttHotkey"]) ?? "Off";
            if (cfg.ContainsKey("themeSync")) try { _themeSync = Convert.ToBoolean(cfg["themeSync"]); } catch { }
            if (cfg.ContainsKey("keepAliveInTray")) try { _keepAliveInTray = Convert.ToBoolean(cfg["keepAliveInTray"]); } catch { }
            if (cfg.ContainsKey("alwaysOnTop")) try { _alwaysOnTop = Convert.ToBoolean(cfg["alwaysOnTop"]); } catch { }
            if (cfg.ContainsKey("autoStartBg")) try { _autoStartBg = Convert.ToBoolean(cfg["autoStartBg"]); } catch { }
            if (cfg.ContainsKey("zoomPct")) try { _zoomPct = Math.Max(65, Math.Min(120, Convert.ToInt32(cfg["zoomPct"]))); } catch { }
            if (cfg.ContainsKey("proxyMode")) try { _proxyMode = Convert.ToInt32(cfg["proxyMode"]); } catch { }
            if (cfg.ContainsKey("customProxy")) _customProxy = Convert.ToString(cfg["customProxy"]) ?? "";
            if (cfg.ContainsKey("winX")) try { _winX = Convert.ToInt32(cfg["winX"]); } catch { }
            if (cfg.ContainsKey("winY")) try { _winY = Convert.ToInt32(cfg["winY"]); } catch { }
            if (cfg.ContainsKey("winW")) try { _winW = Math.Max(640, Convert.ToInt32(cfg["winW"])); } catch { }
            if (cfg.ContainsKey("winH")) try { _winH = Math.Max(480, Convert.ToInt32(cfg["winH"])); } catch { }
        }

        private void SaveConfig()
        {
            _host.SaveModuleConfig(Id, new Dictionary<string, object>
            {
                { "popHotkey", _popHotkey },
                { "muteHotkey", _muteHotkey },
                { "deafenHotkey", _deafenHotkey },
                { "pttHotkey", _pttHotkey },
                { "themeSync", _themeSync },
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
            if (_voiceLayer == null) return;
            _voiceLayer.ApplyHotkeys(_popHotkey, _muteHotkey, _deafenHotkey, _pttHotkey);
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

            // CRITICAL for Discord Voice (WebRTC UDP + Voice WSS):
            // 1) When DeskLite Smart VPN (sing-box TUN) is active, stop isolated proxy and let msedgewebview2.exe
            //    route BOTH TCP (chat + Voice WSS) and WebRTC UDP through desklite-tun -> zero IP mismatch!
            if ((_proxyMode == 0 || _proxyMode == 1) && vpnUp)
            {
                try { if (_isoProxy != null) _isoProxy.Stop(); } catch { }
                _usingVpnTun = true;
                _proxyActuallyUsed = true;
                return ""; // Direct into sing-box TUN (TCP + WebRTC UDP)
            }
            // 2) When Zapret (winws + WinDivert) is active, go direct so winws handles BOTH TCP/WSS and WebRTC UDP voice!
            if ((_proxyMode == 0 || _proxyMode == 1) && zapUp)
            {
                try { if (_isoProxy != null) _isoProxy.Stop(); } catch { }
                _usingZapret = true;
                _proxyActuallyUsed = true;
                return ""; // Direct into Zapret WinDivert (TCP + WebRTC UDP, zero VPN!)
            }
            // 3) When both Smart VPN and Zapret are OFF, prefer isolated no-TUN sing-box micro-proxy
            //    (opens discord.com / gateway.discord.gg with 0 impact on game ping), fallback to DPI Bypass.
            if (_proxyMode == 0 || _proxyMode == 1)
            {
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
            if (_proxyMode == 2 && !string.IsNullOrWhiteSpace(_customProxy))
            {
                _proxyActuallyUsed = true;
                return _customProxy.Trim();
            }
            _proxyActuallyUsed = false;
            return "";
        }

        private static Icon BuildDiscordAppIcon()
        {
            try
            {
                using (var bmp = new Bitmap(32, 32))
                using (var g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                    using (var bg = new SolidBrush(Color.FromArgb(88, 101, 242)))
                        g.FillEllipse(bg, 1, 1, 30, 30);
                    using (var pen = new Pen(Color.White, 2.2f))
                    {
                        g.DrawArc(pen, 7, 8, 18, 15, 200, 140);
                        g.DrawLine(pen, 8, 16, 10, 22);
                        g.DrawLine(pen, 24, 16, 22, 22);
                        g.DrawArc(pen, 9, 17, 14, 7, 15, 150);
                    }
                    using (var eye = new SolidBrush(Color.White))
                    {
                        g.FillEllipse(eye, 11.5f, 14.5f, 3.2f, 3.2f);
                        g.FillEllipse(eye, 17.3f, 14.5f, 3.2f, 3.2f);
                    }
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
            if (!_themeSync) return Color.FromArgb(30, 31, 34);
            int theme = _s.AppSurfaceTheme; // 0=Graphite, 1=OLED, 2=Slate
            if (theme == 1) return Color.FromArgb(5, 6, 8);
            if (theme == 2) return Color.FromArgb(13, 19, 28);
            return Color.FromArgb(11, 13, 17);
        }

        private string GetOnlineStatusText()
        {
            if (_usingVpnTun) return "Онлайн (DeskLite VPN TUN • чат + голос)";
            if (_usingZapret) return "Онлайн (Zapret DPI • чат + голос без VPN)";
            if (_usingIsoProxy) return "Онлайн (авто-прокси Discord • для голоса включите Zapret или VPN)";
            if (_proxyActuallyUsed) return "Чат онлайн (DPI Bypass • для голоса включите Zapret или VPN)";
            return "Онлайн";
        }

        private async void EnsureWebViewStartedAsync()
        {
            if (_initialized || _initializing) { UpdatePlacement(); return; }
            _initializing = true;
            _statusText = "Подбор маршрута и запуск Discord...";
            PushState();

            try
            {
                WebViewBootstrap.EnsureNativeLoader();
                string dataDir = Path.Combine(_host.DataDir, "webview_discord");
                Directory.CreateDirectory(dataDir);

                // Resolve proxy OFF the UI thread so IsolatedVpnProxy warmup never blocks UI or hooks
                string proxy = await System.Threading.Tasks.Task.Run(() => ResolveProxyArg());

                // Disable ECH / HTTPS-SVCB / QUIC / PQ-Kyber + keep WebSocket/WebRTC alive when minimized to tray
                var argSb = new StringBuilder(
                    "--autoplay-policy=no-user-gesture-required " +
                    "--force-webrtc-ip-handling-policy=default " +
                    "--disable-quic " +
                    "--js-flags=--max-old-space-size=512 " +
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
                    "--disable-gpu-shader-disk-cache " +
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

                c.PermissionRequested += (s, e) =>
                {
                    if (e.PermissionKind == CoreWebView2PermissionKind.Microphone ||
                        e.PermissionKind == CoreWebView2PermissionKind.Camera ||
                        e.PermissionKind == CoreWebView2PermissionKind.Notifications ||
                        e.PermissionKind == CoreWebView2PermissionKind.ClipboardRead ||
                        e.PermissionKind == CoreWebView2PermissionKind.UnknownPermission)
                    {
                        e.State = CoreWebView2PermissionState.Allow;
                    }
                };

                c.NewWindowRequested += (s, e) =>
                {
                    try
                    {
                        string uri = e.Uri ?? "";
                        if (uri.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                            uri.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                        {
                            Uri target = new Uri(uri);
                            if (!target.Host.EndsWith("discord.com", StringComparison.OrdinalIgnoreCase) &&
                                !target.Host.EndsWith("discord.gg", StringComparison.OrdinalIgnoreCase))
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
                        if (_themeSync) InjectCosmeticCss();
                        _statusText = GetOnlineStatusText();
                        PushState();
                    }
                    catch { }
                };

                c.DOMContentLoaded += (s, e) =>
                {
                    if (_themeSync) InjectCosmeticCss();
                };

                c.ProcessFailed += (s, e) =>
                {
                    // Auto-recover if Chromium renderer or browser process crashes (avoid infinite crash loops)
                    if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited ||
                        e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessExited ||
                        e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessUnresponsive)
                    {
                        DateTime now = DateTime.UtcNow;
                        if ((now - _crashWindowStart).TotalSeconds > 60)
                        {
                            _crashWindowStart = now;
                            _crashCount = 0;
                        }
                        _crashCount++;
                        if (_crashCount <= 3)
                        {
                            RestartWebViewPreserveWindow("Discord перезапущен после сбоя WebView2");
                        }
                        else
                        {
                            _statusText = "Сбой WebView2 — нажмите ↻ для перезапуска";
                            PushState();
                        }
                    }
                };

                c.Navigate(DISCORD_URL);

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

        // Strictly cosmetic CSS only — never touches Discord JS, API, or tokens (100% account-safe)
        private void InjectCosmeticCss()
        {
            if (_wv == null || _wv.IsDisposed || _wv.CoreWebView2 == null) return;
            try
            {
                string accent = string.IsNullOrWhiteSpace(_s.AppAccentHex) ? "#76E05C" : _s.AppAccentHex;
                int theme = _s.AppSurfaceTheme; // 0=Graphite, 1=OLED, 2=Slate
                string bg0 = theme == 1 ? "#050608" : (theme == 2 ? "#0d131c" : "#0b0d11");
                string bg1 = theme == 1 ? "#090b0f" : (theme == 2 ? "#111926" : "#11141a");
                string bg2 = theme == 1 ? "#0f1218" : (theme == 2 ? "#172233" : "#161b23");
                string css =
                    ".theme-dark,.visual-refresh.theme-dark,:root{" +
                    "--background-primary:" + bg1 + "!important;" +
                    "--background-secondary:" + bg0 + "!important;" +
                    "--background-secondary-alt:" + bg0 + "!important;" +
                    "--background-tertiary:" + bg0 + "!important;" +
                    "--background-floating:" + bg2 + "!important;" +
                    "--bg-overlay-2:" + bg1 + "!important;" +
                    "--bg-base-primary:" + bg1 + "!important;" +
                    "--bg-base-secondary:" + bg0 + "!important;" +
                    "--bg-base-tertiary:" + bg0 + "!important;" +
                    "--channeltextarea-background:" + bg2 + "!important;" +
                    "--brand-500:" + accent + "!important;" +
                    "--brand-experiment:" + accent + "!important;" +
                    "}" +
                    "::-webkit-scrollbar{width:6px!important;height:6px!important}" +
                    "::-webkit-scrollbar-thumb{background:rgba(255,255,255,0.14)!important;border-radius:99px!important}" +
                    "::-webkit-scrollbar-thumb:hover{background:" + accent + "!important}" +
                    "::selection{background:" + accent + "44!important}";
                string js =
                    "(function(){var id='desklite-theme-sync';var el=document.getElementById(id);" +
                    "if(!el){el=document.createElement('style');el.id=id;(document.head||document.documentElement).appendChild(el);}" +
                    "el.textContent=" + JsStr(css) + ";})();";
                _wv.CoreWebView2.ExecuteScriptAsync(js);
            }
            catch { }
        }

        private void RemoveCosmeticCss()
        {
            if (_wv == null || _wv.IsDisposed || _wv.CoreWebView2 == null) return;
            try { _wv.CoreWebView2.ExecuteScriptAsync("var e=document.getElementById('desklite-theme-sync');if(e)e.remove();"); } catch { }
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
                {
                    // Gentle memory trim only — NEVER call TrySuspendAsync() on Discord because suspending
                    // freezes gateway heartbeats/WebRTC when channel is quiet and drops/crashes the session!
                    _wv.CoreWebView2.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Low;
                }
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

                if (_appIcon == null) _appIcon = BuildDiscordAppIcon();
                Color capCol = GetCaptionColor();

                _popForm = new NativeAppPopoutForm(capCol)
                {
                    Text = "Discord",
                    Icon = _appIcon,
                    BackColor = capCol,
                    ForeColor = Color.White,
                    MinimumSize = new Size(560, 420),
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
                bool needSwitch = (_proxyMode == 0 || _proxyMode == 1) && (vpnUp != _usingVpnTun || zapUp != _usingZapret);
                if (needSwitch)
                {
                    RestartWebViewPreserveWindow(vpnUp
                        ? "Discord переключён на DeskLite VPN TUN (чат + голос)"
                        : (zapUp ? "Discord переключён на Zapret DPI (чат + голос без VPN)" : "Discord переключён на встроенный авто-прокси"));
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
                { "muteHotkey", HotkeyUtil.FormatDisplay(_muteHotkey) },
                { "deafenHotkey", HotkeyUtil.FormatDisplay(_deafenHotkey) },
                { "pttHotkey", HotkeyUtil.FormatDisplay(_pttHotkey) },
                { "themeSync", _themeSync },
                { "keepAliveInTray", _keepAliveInTray },
                { "alwaysOnTop", _alwaysOnTop },
                { "autoStartBg", _autoStartBg },
                { "zoomPct", _zoomPct },
                { "proxyMode", _proxyMode },
                { "customProxy", _customProxy },
                { "proxyActive", _proxyActuallyUsed },
                { "vpnConnected", (_host.GetSharedData("vpn.connected") is bool) && (bool)_host.GetSharedData("vpn.connected") }
            };
        }

        public List<QuickTileInfo> GetQuickTiles()
        {
            return new List<QuickTileInfo>
            {
                new QuickTileInfo
                {
                    Id = "discord",
                    ModuleId = Id,
                    Title = "Discord",
                    StateText = _poppedOut ? "ОКНО" : (_initialized ? "ОНЛАЙН" : "ВЫКЛ"),
                    MetaText = _poppedOut ? "В отдельном окне" : (_initialized ? ("Хоткей: " + HotkeyUtil.FormatDisplay(_popHotkey)) : "0 МБ • нажмите для запуска"),
                    StyleClass = _initialized ? "active" : "",
                    IconSvg = "<path d=\"M9 12h.01M15 12h.01M7.5 4.2c1.4-.5 2.9-.7 4.5-.7s3.1.2 4.5.7c1.6 1.8 2.6 4.4 2.8 7.3-.9 1.3-2.2 2.3-3.7 2.9l-.9-1.5c.6-.2 1.1-.5 1.6-.9-1.3.7-2.8 1-4.3 1s-3-.3-4.3-1c.5.4 1 .7 1.6.9l-.9 1.5c-1.5-.6-2.8-1.6-3.7-2.9.2-2.9 1.2-5.5 2.8-7.3z\"/>",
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
                list.Add(new HotkeyDisplayInfo { Label = "Discord — отдельное окно", HotkeyText = HotkeyUtil.FormatDisplay(_popHotkey) });
            if (!HotkeyUtil.IsOff(_muteHotkey))
                list.Add(new HotkeyDisplayInfo { Label = "Discord — глобальный Mute", HotkeyText = HotkeyUtil.FormatDisplay(_muteHotkey) });
            if (!HotkeyUtil.IsOff(_deafenHotkey))
                list.Add(new HotkeyDisplayInfo { Label = "Discord — глобальный Deafen", HotkeyText = HotkeyUtil.FormatDisplay(_deafenHotkey) });
            if (!HotkeyUtil.IsOff(_pttHotkey))
                list.Add(new HotkeyDisplayInfo { Label = "Discord — Push-to-Talk", HotkeyText = HotkeyUtil.FormatDisplay(_pttHotkey) });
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
                    _host.PushToast("Discord выгружен из памяти (0 МБ)");
                    break;
                case "reload":
                    ReloadOrSwitchTransport();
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
                            case "muteHotkey":
                                _muteHotkey = Convert.ToString(v) ?? "Off";
                                _host.RunOnUiThread(RegisterHotkey);
                                break;
                            case "deafenHotkey":
                                _deafenHotkey = Convert.ToString(v) ?? "Off";
                                _host.RunOnUiThread(RegisterHotkey);
                                break;
                            case "pttHotkey":
                                _pttHotkey = Convert.ToString(v) ?? "Off";
                                _host.RunOnUiThread(RegisterHotkey);
                                break;
                            case "themeSync":
                                _themeSync = Convert.ToBoolean(v);
                                _host.RunOnUiThread(() => { if (_themeSync) InjectCosmeticCss(); else RemoveCosmeticCss(); });
                                break;
                            case "keepAliveInTray": _keepAliveInTray = Convert.ToBoolean(v); break;
                            case "autoStartBg": _autoStartBg = Convert.ToBoolean(v); break;
                            case "zoomPct":
                                _zoomPct = Math.Max(65, Math.Min(120, Convert.ToInt32(v)));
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
                                _proxyMode = Convert.ToInt32(v);
                                needRestartWv = _initialized;
                                break;
                            case "customProxy":
                                _customProxy = Convert.ToString(v) ?? "";
                                if (_proxyMode == 2) needRestartWv = _initialized;
                                break;
                        }
                        SaveConfig();
                        PushState();
                        if (needRestartWv)
                            RestartWebViewPreserveWindow("Прокси Discord применён, переподключение...");
                    }
                    break;
            }
        }

        public IEnumerable<ToolStripItem> BuildTrayItems()
        {
            string hk = HotkeyUtil.FormatDisplay(_popHotkey);
            var item = new ToolStripMenuItem("Discord — отдельное окно (" + hk + ")") { Checked = _poppedOut };
            item.Click += (s, e) => TogglePopoutHotkey();
            return new ToolStripItem[] { item };
        }

        public void OnTelemetryTick(TelemetrySnapshot stats)
        {
            // Auto-switch Discord WebView2 transport when DeskLite VPN turns ON/OFF so TCP and WebRTC UDP
            // ALWAYS share the same exit IP (eliminates "Проверка маршрута" / "Аутентификация" after enabling VPN!).
            if (!_initialized || _initializing || (_proxyMode != 0 && _proxyMode != 1))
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
                    if (_themeSync) InjectCosmeticCss();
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
                try { if (_voiceLayer != null) { _voiceLayer.Dispose(); _voiceLayer = null; } } catch { }
                UnloadWebView();
                try { if (_appIcon != null && _appIcon != AssetManager.AppIcon) { _appIcon.Dispose(); _appIcon = null; } } catch { }
            });
        }
    }
}
