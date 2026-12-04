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

namespace DeskLite.Modules.Fluxer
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

    public class FluxerModule : IDeskLiteModule
    {
        private const int HK_POPOUT = 3101;
        private const string OFFICIAL_URL = "https://web.fluxer.app";

        public string Id { get { return "fluxer"; } }
        public bool IsBusyPreventingClose { get { return false; } }

        private IModuleHost _host;
        private AppSettings _s;
        private HotkeySink _hkWin;
        private WebView2 _wv;
        private Form _popForm;
        private Panel _popBody;
        private Button _btnPopPin;
        private LocalDpiBypassProxy _dpiProxy;
        private System.Threading.Timer _suspendTimer;

        private bool _initialized;
        private bool _initializing;
        private bool _poppedOut;
        private bool _tabActive;
        private bool _settingsOpen;
        private bool _proxyActuallyUsed;
        private string _statusText = "Готов к запуску (0 МБ ОЗУ)";
        private string _currentUrl = "";

        // Config
        private string _serverUrl = OFFICIAL_URL;
        private string _popHotkey = "Ctrl+Alt+F";
        private bool _themeSync = true;
        private bool _keepAliveInTray = true;
        private bool _alwaysOnTop = false;
        private bool _autoStartBg = false;
        private int _zoomPct = 85;
        private int _proxyMode = 0; // 0=Direct, 1=Auto DeskLite VPN (127.0.0.1:10808), 2=Custom
        private string _customProxy = "";
        private int _winX = -1, _winY = -1, _winW = 1180, _winH = 760;

        // Last reported viewport bounds in CSS coords
        private double _vpX, _vpY, _vpW, _vpH, _vpVw, _vpVh;
        private bool _hasVp;

        public void Initialize(IModuleHost host)
        {
            _host = host;
            _s = host.Settings;
            LoadConfig();

            _host.RunOnUiThread(() =>
            {
                _hkWin = new HotkeySink();
                _hkWin.Pressed += id => { if (id == HK_POPOUT) TogglePopoutHotkey(); };
                RegisterHotkey();
                if (_autoStartBg)
                    EnsureWebViewStartedAsync();
            });
        }

        private void LoadConfig()
        {
            var cfg = _host.LoadModuleConfig(Id);
            if (cfg.ContainsKey("serverUrl")) { var u = Convert.ToString(cfg["serverUrl"]); if (!string.IsNullOrWhiteSpace(u)) _serverUrl = u.Trim(); }
            if (cfg.ContainsKey("popHotkey")) _popHotkey = Convert.ToString(cfg["popHotkey"]) ?? "Ctrl+Alt+F";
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
                { "serverUrl", _serverUrl },
                { "popHotkey", _popHotkey },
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
            if (_hkWin == null || _hkWin.Handle == IntPtr.Zero) return;
            NativeMethods.UnregisterHotKey(_hkWin.Handle, HK_POPOUT);
            uint vk; bool c, a, s; int mx;
            if (!string.IsNullOrWhiteSpace(_popHotkey) &&
                !string.Equals(_popHotkey, "Off", StringComparison.OrdinalIgnoreCase) &&
                HotkeyUtil.TryParse(_popHotkey, out vk, out c, out a, out s, out mx) && mx == 0)
            {
                NativeMethods.RegisterHotKey(_hkWin.Handle, HK_POPOUT, HotkeyUtil.ToWin32Mods(c, a, s), vk);
            }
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
            if (_proxyMode == 0)
            {
                return StartDpiBypass();
            }
            if (_proxyMode == 1)
            {
                if (IsLocalProxyPortOpen(10808))
                {
                    _proxyActuallyUsed = true;
                    return "http://127.0.0.1:10808";
                }
                // Automatic fallback to built-in DPI bypass when DeskLite VPN is off!
                return StartDpiBypass();
            }
            if (_proxyMode == 2 && !string.IsNullOrWhiteSpace(_customProxy))
            {
                _proxyActuallyUsed = true;
                return _customProxy.Trim();
            }
            _proxyActuallyUsed = false;
            return "";
        }

        private string NormalizeServerUrl(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return OFFICIAL_URL;
            string u = raw.Trim();
            if (!u.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !u.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                u = "https://" + u;
            return u;
        }

        private async void EnsureWebViewStartedAsync()
        {
            if (_initialized || _initializing) { UpdatePlacement(); return; }
            _initializing = true;
            _statusText = "Запуск Fluxer...";
            PushState();

            try
            {
                WebViewBootstrap.EnsureNativeLoader();
                string dataDir = Path.Combine(_host.DataDir, "webview_fluxer");
                Directory.CreateDirectory(dataDir);

                // Disable ECH / HTTPS-SVCB / QUIC / PQ-Kyber + strict RAM budget for Chromium WebView2
                var argSb = new StringBuilder(
                    "--autoplay-policy=no-user-gesture-required " +
                    "--disable-quic " +
                    "--js-flags=--max-old-space-size=256 " +
                    "--renderer-process-limit=2 " +
                    "--disable-background-networking " +
                    "--disable-component-update " +
                    "--disable-domain-reliability " +
                    "--disable-gpu-shader-disk-cache " +
                    "--disable-features=EncryptedClientHello,UseDnsHttpsSvcb,UseDnsHttpsSvcbAlpn,UseTls13PostQuantumKeyAgreement,PostQuantumKyber");
                string proxy = ResolveProxyArg();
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
                    // Park initially on always-alive HostForm so handle creation succeeds cleanly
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
                            Uri cur = new Uri(NormalizeServerUrl(_serverUrl));
                            string host = target.Host.ToLowerInvariant();
                            bool isAuthOrCaptcha = host.Contains("google.com") || host.Contains("cloudflare") ||
                                                   host.Contains("hcaptcha") || host.Contains("turnstile") ||
                                                   host.Contains("fluxer") || uri.IndexOf("oauth", StringComparison.OrdinalIgnoreCase) >= 0;
                            if (!string.Equals(host, cur.Host, StringComparison.OrdinalIgnoreCase) && !isAuthOrCaptcha)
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
                        _currentUrl = c.Source ?? _serverUrl;
                        if (_themeSync) InjectDeskLiteCss();
                        _statusText = _proxyActuallyUsed ? "Онлайн (через прокси)" : "Онлайн";
                        PushState();
                    }
                    catch { }
                };

                c.DOMContentLoaded += (s, e) =>
                {
                    if (_themeSync) InjectDeskLiteCss();
                };

                string url = NormalizeServerUrl(_serverUrl);
                _currentUrl = url;
                c.Navigate(url);

                _initialized = true;
                _initializing = false;
                _statusText = _proxyActuallyUsed ? "Онлайн (через прокси)" : "Онлайн";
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

        private void InjectDeskLiteCss()
        {
            if (_wv == null || _wv.IsDisposed || _wv.CoreWebView2 == null) return;
            try
            {
                string accent = string.IsNullOrWhiteSpace(_s.AppAccentHex) ? "#76E05C" : _s.AppAccentHex;
                int theme = _s.AppSurfaceTheme; // 0=Graphite, 1=OLED, 2=Slate
                string bg0 = theme == 1 ? "#050608" : (theme == 2 ? "#0d131c" : "#0b0d11");
                string bg1 = theme == 1 ? "#090b0f" : (theme == 2 ? "#111926" : "#11141a");
                string bg2 = theme == 1 ? "#0f1218" : (theme == 2 ? "#172233" : "#161b23");
                string brd = theme == 1 ? "rgba(255,255,255,0.065)" : "rgba(255,255,255,0.085)";
                string css =
                    ":root,html,body,[data-theme],.theme-dark{" +
                    "--background-primary:" + bg1 + "!important;" +
                    "--background-secondary:" + bg0 + "!important;" +
                    "--background-secondary-alt:" + bg0 + "!important;" +
                    "--background-tertiary:" + bg0 + "!important;" +
                    "--background-floating:" + bg2 + "!important;" +
                    "--channeltextarea-background:" + bg2 + "!important;" +
                    "--bg-primary:" + bg1 + "!important;" +
                    "--bg-secondary:" + bg0 + "!important;" +
                    "--bg-tertiary:" + bg0 + "!important;" +
                    "--surface-primary:" + bg1 + "!important;" +
                    "--surface-secondary:" + bg2 + "!important;" +
                    "--brand-experiment:" + accent + "!important;" +
                    "--accent:" + accent + "!important;" +
                    "--border-subtle:" + brd + "!important;" +
                    "}" +
                    "html,body,#root,#app{background-color:" + bg0 + "!important;}" +
                    "aside,nav,[class*='sidebar'],[class*='Sidebar'],[class*='guilds'],[class*='Guilds']{background-color:" + bg0 + "!important;border-color:" + brd + "!important;}" +
                    "main,[class*='chat'],[class*='Chat'],[class*='content'],[class*='Content']{background-color:" + bg1 + "!important;}" +
                    "header,[class*='header'],[class*='Header'],[class*='panels'],[class*='Panels']{background-color:" + bg0 + "!important;border-color:" + brd + "!important;}" +
                    "::-webkit-scrollbar{width:6px!important;height:6px!important}" +
                    "::-webkit-scrollbar-track{background:transparent!important}" +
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

        private void RemoveDeskLiteCss()
        {
            if (_wv == null || _wv.IsDisposed || _wv.CoreWebView2 == null) return;
            try
            {
                _wv.CoreWebView2.ExecuteScriptAsync("var e=document.getElementById('desklite-theme-sync');if(e)e.remove();");
            }
            catch { }
        }

        private static string JsStr(string s)
        {
            return "\"" + (s ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "").Replace("\n", "") + "\"";
        }

        private void CancelSuspendTimer()
        {
            var t = System.Threading.Interlocked.Exchange(ref _suspendTimer, null);
            if (t != null) { try { t.Dispose(); } catch { } }
        }

        private void WakeWebViewMemory()
        {
            CancelSuspendTimer();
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
                    // Immediately drop Chromium renderer RAM target without breaking voice calls / WebSocket
                    _wv.CoreWebView2.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Low;
                    CancelSuspendTimer();
                    _suspendTimer = new System.Threading.Timer(_ =>
                    {
                        CancelSuspendTimer();
                        _host.RunOnUiThread(async () =>
                        {
                            try
                            {
                                if (_wv == null || _wv.IsDisposed || _wv.Visible || _wv.CoreWebView2 == null) return;
                                // Never suspend if a voice call / audio stream is active!
                                if (_wv.CoreWebView2.IsDocumentPlayingAudio) return;
                                if (!_wv.CoreWebView2.IsSuspended)
                                    await _wv.CoreWebView2.TrySuspendAsync();
                            }
                            catch { }
                        });
                    }, null, 45000, System.Threading.Timeout.Infinite);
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

                _popForm = new Form
                {
                    Text = "Fluxer — DeskLite",
                    Icon = AssetManager.AppIcon,
                    BackColor = Color.FromArgb(11, 13, 17),
                    ForeColor = Color.White,
                    MinimumSize = new Size(560, 420),
                    Size = new Size(_winW, _winH),
                    TopMost = _alwaysOnTop,
                    StartPosition = (_winX >= -3000 && _winY >= -3000 && _winX != -1) ? FormStartPosition.Manual : FormStartPosition.CenterScreen
                };
                if (_popForm.StartPosition == FormStartPosition.Manual)
                    _popForm.Location = new Point(_winX, _winY);

                // Slim DeskLite mini-bar at top of standalone window
                var topBar = new Panel
                {
                    Dock = DockStyle.Top,
                    Height = 32,
                    BackColor = Color.FromArgb(16, 19, 25),
                    Padding = new Padding(8, 3, 8, 3)
                };

                var lbl = new Label
                {
                    Text = "Fluxer  •  " + HotkeyUtil.FormatDisplay(_popHotkey),
                    AutoSize = true,
                    ForeColor = Color.FromArgb(180, 190, 205),
                    Font = new Font("Segoe UI", 8.5f, FontStyle.Bold),
                    Location = new Point(10, 8)
                };
                topBar.Controls.Add(lbl);

                var btnDock = MakeBarBtn("Вернуть в DeskLite", 132);
                btnDock.Click += (s, e) => DockBackFromPopout();

                _btnPopPin = MakeBarBtn(_alwaysOnTop ? "Поверх окон: ВКЛ" : "Поверх окон", 122);
                _btnPopPin.Click += (s, e) =>
                {
                    _alwaysOnTop = !_alwaysOnTop;
                    if (_popForm != null && !_popForm.IsDisposed) _popForm.TopMost = _alwaysOnTop;
                    _btnPopPin.Text = _alwaysOnTop ? "Поверх окон: ВКЛ" : "Поверх окон";
                    SaveConfig();
                    PushState();
                };

                var btnReload = MakeBarBtn("Обновить", 78);
                btnReload.Click += (s, e) => { try { if (_wv != null && _wv.CoreWebView2 != null) _wv.CoreWebView2.Reload(); } catch { } };

                var rightFlow = new FlowLayoutPanel
                {
                    Dock = DockStyle.Right,
                    AutoSize = true,
                    FlowDirection = FlowDirection.RightToLeft,
                    WrapContents = false,
                    BackColor = Color.Transparent,
                    Padding = new Padding(0, 1, 0, 0)
                };
                rightFlow.Controls.Add(btnDock);
                rightFlow.Controls.Add(_btnPopPin);
                rightFlow.Controls.Add(btnReload);
                topBar.Controls.Add(rightFlow);

                _popBody = new Panel { Dock = DockStyle.Fill, BackColor = Color.FromArgb(11, 13, 17) };
                _popForm.Controls.Add(_popBody);
                _popForm.Controls.Add(topBar);

                _popForm.HandleCreated += (s, e) => NativeMethods.ApplyDarkTitleBar(_popForm.Handle);
                _popForm.ResizeEnd += (s, e) => SavePopBounds();
                _popForm.FormClosing += (s, e) =>
                {
                    SavePopBounds();
                    _poppedOut = false;
                    // Detach live WebView2 BEFORE popForm disposes so voice call never drops!
                    ParkWebView();
                    _popForm = null;
                    _popBody = null;
                    _btnPopPin = null;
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

        private static Button MakeBarBtn(string text, int width)
        {
            var b = new Button
            {
                Text = text,
                Width = width,
                Height = 24,
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(28, 33, 44),
                ForeColor = Color.FromArgb(225, 232, 240),
                Font = new Font("Segoe UI", 8.2f),
                Cursor = Cursors.Hand,
                Margin = new Padding(4, 0, 0, 0)
            };
            b.FlatAppearance.BorderColor = Color.FromArgb(52, 60, 76);
            b.FlatAppearance.BorderSize = 1;
            return b;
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
                    var f = _popForm;
                    _popForm = null;
                    _popBody = null;
                    _btnPopPin = null;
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
            CancelSuspendTimer();
            _host.RunOnUiThread(() =>
            {
                if (_popForm != null && !_popForm.IsDisposed)
                {
                    SavePopBounds();
                    _poppedOut = false;
                    ParkWebView();
                    var f = _popForm; _popForm = null; _popBody = null; _btnPopPin = null;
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
                { "serverUrl", _serverUrl },
                { "currentUrl", _currentUrl },
                { "popHotkey", HotkeyUtil.FormatDisplay(_popHotkey) },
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
                    Id = "fluxer",
                    ModuleId = Id,
                    Title = "Fluxer",
                    StateText = _poppedOut ? "ОКНО" : (_initialized ? "ОНЛАЙН" : "ВЫКЛ"),
                    MetaText = _poppedOut ? "В отдельном окне" : (_initialized ? ("Хоткей: " + HotkeyUtil.FormatDisplay(_popHotkey)) : "0 МБ • нажмите для запуска"),
                    StyleClass = _initialized ? "active" : "",
                    IconSvg = "<path d=\"M21 11.5a8.38 8.38 0 0 1-.9 3.8 8.5 8.5 0 0 1-7.6 4.7 8.38 8.38 0 0 1-3.8-.9L3 21l1.9-5.7a8.38 8.38 0 0 1-.9-3.8 8.5 8.5 0 0 1 4.7-7.6 8.38 8.38 0 0 1 3.8-.9h.5a8.48 8.48 0 0 1 8 8v.5z\"/>",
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
            if (string.IsNullOrWhiteSpace(_popHotkey) || string.Equals(_popHotkey, "Off", StringComparison.OrdinalIgnoreCase))
                return new List<HotkeyDisplayInfo>();
            return new List<HotkeyDisplayInfo>
            {
                new HotkeyDisplayInfo { Label = "Fluxer — развернуть / скрыть отдельное окно", HotkeyText = HotkeyUtil.FormatDisplay(_popHotkey) }
            };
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
                    _host.PushToast("Fluxer выгружен из памяти (0 МБ)");
                    break;
                case "reload":
                    _host.RunOnUiThread(() =>
                    {
                        if (!_initialized) EnsureWebViewStartedAsync();
                        else try { _wv.CoreWebView2.Reload(); } catch { }
                    });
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
                case "resetUrl":
                    _serverUrl = OFFICIAL_URL;
                    SaveConfig();
                    _host.RunOnUiThread(() => { if (_initialized && _wv != null && _wv.CoreWebView2 != null) _wv.CoreWebView2.Navigate(OFFICIAL_URL); });
                    PushState();
                    _host.PushToast("Возвращён официальный сервер web.fluxer.app");
                    break;
                case "set":
                    if (data != null && data.ContainsKey("key") && data.ContainsKey("value"))
                    {
                        string k = Convert.ToString(data["key"]);
                        object v = data["value"];
                        bool needRestartWv = false;
                        switch (k)
                        {
                            case "serverUrl":
                                _serverUrl = NormalizeServerUrl(Convert.ToString(v));
                                _host.RunOnUiThread(() => { if (_initialized && _wv != null && _wv.CoreWebView2 != null) _wv.CoreWebView2.Navigate(_serverUrl); });
                                break;
                            case "popHotkey":
                                _popHotkey = Convert.ToString(v) ?? "Off";
                                _host.RunOnUiThread(RegisterHotkey);
                                break;
                            case "themeSync":
                                _themeSync = Convert.ToBoolean(v);
                                _host.RunOnUiThread(() => { if (_themeSync) InjectDeskLiteCss(); else RemoveDeskLiteCss(); });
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
                                    if (_popForm != null && !_popForm.IsDisposed) _popForm.TopMost = _alwaysOnTop;
                                    if (_btnPopPin != null) _btnPopPin.Text = _alwaysOnTop ? "Поверх окон: ВКЛ" : "Поверх окон";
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
                        {
                            UnloadWebView();
                            _host.RunOnUiThread(() => EnsureWebViewStartedAsync());
                            _host.PushToast("Прокси Fluxer применён, переподключение...");
                        }
                    }
                    break;
            }
        }

        public IEnumerable<ToolStripItem> BuildTrayItems()
        {
            string hk = HotkeyUtil.FormatDisplay(_popHotkey);
            var item = new ToolStripMenuItem("Fluxer — отдельное окно (" + hk + ")") { Checked = _poppedOut };
            item.Click += (s, e) => TogglePopoutHotkey();
            return new ToolStripItem[] { item };
        }

        public void OnTelemetryTick(TelemetrySnapshot stats) { }
        public void OnFastTick() { }

        public void OnSystemEvent(string ev)
        {
            if (string.IsNullOrEmpty(ev)) return;
            if (ev == "settingsClosing")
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
                _host.RunOnUiThread(() => { if (_themeSync) InjectDeskLiteCss(); });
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
            _host.RunOnUiThread(() =>
            {
                try { if (_hkWin != null) { NativeMethods.UnregisterHotKey(_hkWin.Handle, HK_POPOUT); _hkWin.Dispose(); _hkWin = null; } } catch { }
                UnloadWebView();
            });
        }
    }
}
