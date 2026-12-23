using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using DeskLite.Contracts;

namespace DeskLite
{
    public class WebSettingsForm : Form
    {
        private const int WM_NCLBUTTONDOWN = 0x00A1;
        private const int HTCAPTION = 2;
        private const int WM_NCHITTEST = 0x0084;
        private const int HTLEFT = 10, HTRIGHT = 11, HTTOP = 12, HTTOPLEFT = 13, HTTOPRIGHT = 14, HTBOTTOM = 15, HTBOTTOMLEFT = 16, HTBOTTOMRIGHT = 17;

        [DllImport("user32.dll")]
        private static extern bool ReleaseCapture();

        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        private readonly AppSettings _s;
        private readonly SystemStatsProvider _stats;
        private readonly ModuleManager _modules;
        private readonly Action _onChanged;
        private readonly Action _onToggleAutostart;
        private readonly Func<bool> _isAutostart;
        private readonly Action _onExit;

        private readonly JavaScriptSerializer _json = new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 };
        private WebView2 _web;
        private bool _webReady;
        private bool _forceClose;
        private string _pendingTab = "overview";
        private string _activeTab = "overview";
        private string _injectedSig = "";
        private readonly System.Windows.Forms.Timer _tickTimer;

        public string ActiveTab { get { return _activeTab; } }

        private Action _onModulesChanged;
        private Action<string, object> _onModuleState;
        private Action<string, string, object> _onModuleEvent;
        private Action<string> _onModuleToast;
        private Action _onFullStateReq;

        public event Action RequestDisposeFromHost;

        public WebSettingsForm(
            AppSettings settings,
            SystemStatsProvider stats,
            ModuleManager modules,
            Action onChanged,
            Action onToggleAutostart,
            Func<bool> isAutostart,
            Action onExit)
        {
            _s = settings;
            _stats = stats;
            _modules = modules;
            _onChanged = onChanged;
            _onToggleAutostart = onToggleAutostart;
            _isAutostart = isAutostart;
            _onExit = onExit;

            Text = "DeskLite";
            Icon = AssetManager.AppIcon;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.CenterScreen;
            Size = new Size(1060, 720);
            MinimumSize = new Size(920, 620);
            BackColor = Color.FromArgb(11, 13, 17);
            DoubleBuffered = true;

            _web = new WebView2
            {
                Dock = DockStyle.Fill,
                DefaultBackgroundColor = Color.FromArgb(11, 13, 17)
            };
            Controls.Add(_web);

            _tickTimer = new System.Windows.Forms.Timer { Interval = 1000 };
            _tickTimer.Tick += (s, e) => { if (Visible && _webReady) PushTelemetry(); };

            _onModulesChanged = () => SafeUi(OnModulesTopologyChanged);
            _onModuleState = (id, payload) => SafeUi(() => PushModuleStateJs(id, payload));
            _onModuleEvent = (id, ev, data) => SafeUi(() => PushModuleEventJs(id, ev, data));
            _onModuleToast = msg => SafeUi(() => PushToast(msg));
            _onFullStateReq = () => SafeUi(PushFullState);

            _modules.ModulesChanged += _onModulesChanged;
            _modules.ModuleStatePushed += _onModuleState;
            _modules.ModuleEventPushed += _onModuleEvent;
            _modules.ToastRequested += _onModuleToast;
            _modules.FullStateRequested += _onFullStateReq;

            HandleCreated += (s, e) => NativeMethods.ApplyDarkTitleBar(Handle);
            SizeChanged += (s, e) => _modules.DispatchSystemEvent("settingsLayout");
            Shown += (s, e) =>
            {
                if (_webReady)
                {
                    PushFullState();
                    PushTelemetry();
                }
                _modules.DispatchSystemEvent("settingsShown");
            };

            InitWebViewAsync();
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.Style |= 0x00040000 | 0x00020000 | 0x00010000;
                return cp;
            }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_NCHITTEST && WindowState == FormWindowState.Normal)
            {
                Point pt = PointToClient(new Point(m.LParam.ToInt32()));
                int g = 7;
                if (pt.X <= g && pt.Y <= g) { m.Result = (IntPtr)HTTOPLEFT; return; }
                if (pt.X >= Width - g && pt.Y <= g) { m.Result = (IntPtr)HTTOPRIGHT; return; }
                if (pt.X <= g && pt.Y >= Height - g) { m.Result = (IntPtr)HTBOTTOMLEFT; return; }
                if (pt.X >= Width - g && pt.Y >= Height - g) { m.Result = (IntPtr)HTBOTTOMRIGHT; return; }
                if (pt.X <= g) { m.Result = (IntPtr)HTLEFT; return; }
                if (pt.X >= Width - g) { m.Result = (IntPtr)HTRIGHT; return; }
                if (pt.Y <= g) { m.Result = (IntPtr)HTTOP; return; }
                if (pt.Y >= Height - g) { m.Result = (IntPtr)HTBOTTOM; return; }
            }
            base.WndProc(ref m);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!_forceClose && e.CloseReason == CloseReason.UserClosing)
            {
                bool busy = _modules.IsInstalling || _modules.AnyModuleBusy();
                if (busy)
                {
                    e.Cancel = true;
                    Hide();
                    return;
                }
                if (!_s.AppCloseToTray && _onExit != null)
                {
                    e.Cancel = true;
                    BeginInvoke(new Action(() => _onExit()));
                    return;
                }
                var cb = RequestDisposeFromHost;
                if (cb != null)
                {
                    e.Cancel = true;
                    BeginInvoke(new Action(() => cb()));
                    return;
                }
            }
            base.OnFormClosing(e);
        }

        public void ForceCloseAndDispose()
        {
            _forceClose = true;
            try { _modules.DispatchSystemEvent("settingsClosing"); } catch { }
            try { _tickTimer.Stop(); _tickTimer.Dispose(); } catch { }
            _modules.ModulesChanged -= _onModulesChanged;
            _modules.ModuleStatePushed -= _onModuleState;
            _modules.ModuleEventPushed -= _onModuleEvent;
            _modules.ToastRequested -= _onModuleToast;
            _modules.FullStateRequested -= _onFullStateReq;
            _webReady = false;
            try { if (_web != null) { _web.Dispose(); _web = null; } } catch { }
            try { Close(); Dispose(); } catch { }
            // Never call GC.WaitForPendingFinalizers() synchronously on the STA UI thread:
            // COM/WebView2/WinRT finalizers marshaling back to STA can deadlock the app.
            System.Threading.ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    GC.Collect(2, GCCollectionMode.Optimized, false);
                    NativeMethods.SetProcessWorkingSetSize(Process.GetCurrentProcess().Handle, (IntPtr)(-1), (IntPtr)(-1));
                }
                catch { }
            });
        }

        private async void InitWebViewAsync()
        {
            try
            {
                WebViewBootstrap.EnsureNativeLoader();
                var envOpts = new CoreWebView2EnvironmentOptions(
                    "--disable-gpu --js-flags=--max-old-space-size=96 --renderer-process-limit=1 " +
                    "--disable-gpu-shader-disk-cache --disable-domain-reliability " +
                    "--disable-background-networking --disable-component-update " +
                    "--disable-sync --disable-extensions --disable-default-apps --no-first-run");
                var env = await CoreWebView2Environment.CreateAsync(null, WebViewBootstrap.WebViewUserDataDir, envOpts);
                if (IsDisposed || _web == null) return;
                await _web.EnsureCoreWebView2Async(env);
                if (IsDisposed || _web == null || _web.CoreWebView2 == null) return;

                var c = _web.CoreWebView2;
                try { c.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Low; } catch { }
                c.Settings.AreDefaultContextMenusEnabled = false;
                c.Settings.AreDevToolsEnabled = false;
                c.Settings.IsStatusBarEnabled = false;
                c.Settings.IsZoomControlEnabled = false;
                c.Settings.AreBrowserAcceleratorKeysEnabled = false;
                c.WebMessageReceived += OnWebMessage;

                NavigateComposedHtml();
            }
            catch { }
        }

        private string ComputeModulesTopologySignature()
        {
            var sb = new StringBuilder();
            foreach (var m in _modules.GetModulesSnapshot())
            {
                if (m.IsLoaded && m.Manifest.Enabled)
                    sb.Append(m.Manifest.Id).Append('@').Append(m.Manifest.Version).Append(';');
            }
            return sb.ToString();
        }

        private void NavigateComposedHtml()
        {
            if (IsDisposed || _web == null || _web.CoreWebView2 == null) return;

            string baseHtml = WebViewBootstrap.LoadEmbeddedHtml();
            if (string.IsNullOrEmpty(baseHtml)) return;

            var navSb = new StringBuilder();
            var pagesSb = new StringBuilder();
            var scriptsSb = new StringBuilder();

            foreach (var m in _modules.GetModulesSnapshot())
            {
                if (!m.IsLoaded || !m.Manifest.Enabled) continue;

                if (m.Manifest.HasTab)
                {
                    navSb.Append("<button class=\"nav-item\" data-tab=\"mod-")
                         .Append(HtmlEsc(m.Manifest.Id))
                         .Append("\"><svg viewBox=\"0 0 24 24\">")
                         .Append(SanitizeSvgMarkup(m.Manifest.IconSvg))
                         .Append("</svg><span>")
                         .Append(HtmlEsc(m.Manifest.Name))
                         .Append("</span><span class=\"nav-dot\" id=\"dotMod-")
                         .Append(HtmlEsc(m.Manifest.Id))
                         .Append("\"></span></button>\n");
                }

                if (!string.IsNullOrEmpty(m.UiHtmlContent))
                {
                    string htmlPart, jsPart;
                    SplitModuleUi(m.UiHtmlContent, out htmlPart, out jsPart);

                    if (m.Manifest.HasTab && !string.IsNullOrWhiteSpace(htmlPart))
                    {
                        pagesSb.Append("<section class=\"tab-page\" id=\"page-mod-")
                               .Append(HtmlEsc(m.Manifest.Id))
                               .Append("\">\n")
                               .Append(htmlPart)
                               .Append("\n</section>\n");
                    }
                    else if (!string.IsNullOrWhiteSpace(htmlPart))
                    {
                        pagesSb.Append(htmlPart).Append("\n");
                    }

                    if (!string.IsNullOrWhiteSpace(jsPart))
                    {
                        scriptsSb.Append("\n<script>\ntry {\n")
                                 .Append(jsPart)
                                 .Append("\n} catch(e) { console.error('Module UI err:', e); }\n</script>\n");
                    }
                }
            }

            string composed = baseHtml
                .Replace("<!--__MODULE_NAV__-->", navSb.ToString())
                .Replace("<!--__MODULE_PAGES__-->", pagesSb.ToString())
                .Replace("<!--__MODULE_SCRIPTS__-->", scriptsSb.ToString());

            _injectedSig = ComputeModulesTopologySignature();
            _webReady = false;
            _web.NavigateToString(composed);
        }

        private static void SplitModuleUi(string raw, out string htmlPart, out string jsPart)
        {
            var js = new StringBuilder();
            string rest = raw;
            while (true)
            {
                int s = rest.IndexOf("<script>", StringComparison.OrdinalIgnoreCase);
                if (s < 0) break;
                int e = rest.IndexOf("</script>", s, StringComparison.OrdinalIgnoreCase);
                if (e < 0) break;
                js.AppendLine(rest.Substring(s + 8, e - s - 8));
                rest = rest.Substring(0, s) + rest.Substring(e + 9);
            }
            htmlPart = rest;
            jsPart = js.ToString();
        }

        private static string SanitizeSvgMarkup(string svg)
        {
            const string fallback = "<circle cx=\"12\" cy=\"12\" r=\"9\"/>";
            if (string.IsNullOrWhiteSpace(svg)) return fallback;
            string low = svg.ToLowerInvariant();
            if (low.Contains("<script") || low.Contains("javascript:") || low.Contains("vbscript:") ||
                low.Contains("foreignobject") || low.Contains("<iframe") || low.Contains("<img") ||
                low.Contains("<object") || low.Contains("<embed") || low.Contains("onload") ||
                low.Contains("onerror") || low.Contains("onclick") || low.Contains("onmouseover"))
                return fallback;
            return svg;
        }

        private static string HtmlEsc(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
        }

        private void OnModulesTopologyChanged()
        {
            if (IsDisposed || _web == null) return;
            string curSig = ComputeModulesTopologySignature();
            if (!string.Equals(curSig, _injectedSig, StringComparison.Ordinal))
            {
                if (!string.IsNullOrWhiteSpace(_activeTab))
                    _pendingTab = _activeTab;
                NavigateComposedHtml();
            }
            else if (_webReady)
                PushFullState();
        }

        public void SelectTab(string tabName)
        {
            if (string.IsNullOrWhiteSpace(tabName)) tabName = "overview";
            _pendingTab = tabName;
            if (_webReady)
                ExecJs("window.__selectTab && window.__selectTab(" + _json.Serialize(tabName) + ");");
        }

        public void SyncExternalState()
        {
            SafeUi(() => { if (_webReady) PushFullState(); });
        }

        private void SafeUi(Action a)
        {
            if (IsDisposed) return;
            try
            {
                if (InvokeRequired) BeginInvoke(a);
                else a();
            }
            catch { }
        }

        private void ExecJs(string js)
        {
            if (!_webReady || IsDisposed || _web == null || _web.CoreWebView2 == null) return;
            try { _web.CoreWebView2.ExecuteScriptAsync(js); } catch { }
        }

        private void PushToast(string msg)
        {
            if (!_s.AppShowToasts) return;
            ExecJs("window.__onToast && window.__onToast(" + _json.Serialize(msg) + ");");
        }

        private void PushModuleStateJs(string moduleId, object payload)
        {
            if (!_webReady) return;
            ExecJs("window.__onModuleState && window.__onModuleState(" + _json.Serialize(moduleId) + "," + _json.Serialize(payload) + ");");
            PushModulesOverviewSummary();
        }

        private void PushModuleEventJs(string moduleId, string eventName, object data)
        {
            if (!_webReady) return;
            ExecJs("window.__onModuleEvent && window.__onModuleEvent(" + _json.Serialize(moduleId) + "," + _json.Serialize(eventName) + "," + _json.Serialize(data) + ");");
        }

        private void PushTelemetry()
        {
            if (_stats == null) return;
            var obj = new Dictionary<string, object>
            {
                { "cpuPct", _stats.CpuPercent },
                { "cpuTemp", _stats.CpuTempC },
                { "gpuPct", _stats.GpuPercent },
                { "gpuTemp", _stats.GpuTempC },
                { "vramPct", _stats.GpuVramPercent },
                { "gpuW", _stats.GpuPowerW },
                { "ramPct", _stats.RamPercent },
                { "ramUsed", Math.Round(_stats.RamUsedGb, 1) },
                { "ramTotal", Math.Round(_stats.RamTotalGb, 1) },
                { "diskPct", _stats.DiskPercent }
            };
            ExecJs("window.__onTick && window.__onTick(" + _json.Serialize(obj) + ");");
        }

        private void PushModulesOverviewSummary()
        {
            if (!_webReady) return;
            var quickTiles = new List<object>();
            var dots = new Dictionary<string, string>();
            var modHotkeys = new List<object>();

            foreach (var m in _modules.GetModulesSnapshot())
            {
                if (!m.IsLoaded || m.Instance == null) continue;
                try
                {
                    dots[m.Manifest.Id] = m.Instance.GetSidebarDotClass() ?? "";
                    var qts = m.Instance.GetQuickTiles();
                    if (qts != null)
                    {
                        foreach (var qt in qts)
                        {
                            quickTiles.Add(new Dictionary<string, object>
                            {
                                { "id", qt.Id ?? "" },
                                { "moduleId", m.Manifest.Id },
                                { "title", qt.Title ?? m.Manifest.Name },
                                { "state", qt.StateText ?? "" },
                                { "meta", qt.MetaText ?? "" },
                                { "cls", qt.StyleClass ?? "" },
                                { "icon", qt.IconSvg ?? m.Manifest.IconSvg },
                                { "cmd", qt.ActionCmd ?? "quickToggle" }
                            });
                        }
                    }
                    var hks = m.Instance.GetHotkeysSummary();
                    if (hks != null)
                    {
                        foreach (var hk in hks)
                            modHotkeys.Add(new Dictionary<string, object> { { "label", hk.Label }, { "hk", hk.HotkeyText } });
                    }
                }
                catch { }
            }

            var ov = new Dictionary<string, object>
            {
                { "tiles", quickTiles },
                { "dots", dots },
                { "hotkeys", modHotkeys }
            };
            ExecJs("window.__onModulesOverview && window.__onModulesOverview(" + _json.Serialize(ov) + ");");
        }

        private void PushFullState()
        {
            if (!_webReady) return;

            var sObj = new Dictionary<string, object>
            {
                { "AppAccentHex", _s.AppAccentHex ?? "#76E05C" },
                { "AppSurfaceTheme", _s.AppSurfaceTheme },
                { "AppUiScale", _s.AppUiScale },
                { "AppCompactMode", _s.AppCompactMode },
                { "AppShowTitleMetrics", _s.AppShowTitleMetrics },
                { "AppAnimations", _s.AppAnimations },
                { "AppCloseToTray", _s.AppCloseToTray },
                { "AppShowToasts", _s.AppShowToasts }
            };

            var installedList = new List<object>();
            var moduleStates = new Dictionary<string, object>();
            foreach (var m in _modules.GetModulesSnapshot())
            {
                installedList.Add(new Dictionary<string, object>
                {
                    { "id", m.Manifest.Id },
                    { "name", m.Manifest.Name },
                    { "version", m.Manifest.Version },
                    { "minCoreVersion", m.Manifest.MinCoreVersion },
                    { "description", m.Manifest.Description },
                    { "author", m.Manifest.Author },
                    { "icon", m.Manifest.IconSvg },
                    { "sourceId", m.Manifest.SourceId },
                    { "enabled", m.Manifest.Enabled },
                    { "loaded", m.IsLoaded },
                    { "error", m.LoadError ?? "" }
                });
                if (m.IsLoaded && m.Instance != null)
                {
                    try { moduleStates[m.Manifest.Id] = m.Instance.GetState(); } catch { }
                }
            }

            var catalogList = new List<object>();
            foreach (var c in _modules.GetCatalogSnapshot())
            {
                catalogList.Add(new Dictionary<string, object>
                {
                    { "id", c.Id },
                    { "name", c.Name },
                    { "version", c.Version },
                    { "minCoreVersion", c.MinCoreVersion },
                    { "description", c.Description },
                    { "icon", c.IconSvg },
                    { "sizeBytes", c.SizeBytes },
                    { "sourceId", c.SourceId },
                    { "sourceName", c.SourceName },
                    { "channel", c.Channel }
                });
            }

            var sourcesList = new List<object>();
            foreach (var src in _modules.GetSourcesSnapshot())
            {
                sourcesList.Add(new Dictionary<string, object>
                {
                    { "id", src.Id },
                    { "name", src.Name },
                    { "registryUrl", src.RegistryUrl },
                    { "hasToken", !string.IsNullOrWhiteSpace(src.Token) },
                    { "enabled", src.Enabled },
                    { "isDefault", src.IsDefault }
                });
            }

            var payload = new Dictionary<string, object>
            {
                { "coreVersion", ModuleManager.CORE_VERSION },
                { "s", sObj },
                { "autostart", _isAutostart != null && _isAutostart() },
                { "dataDir", AppSettings.DataDir },
                { "dashboard", LoadDashboardJson() },
                { "sidebar", LoadSidebarJson() },
                { "mods", new Dictionary<string, object>
                {
                    { "installed", installedList },
                    { "catalog", catalogList },
                    { "sources", sourcesList },
                    { "refreshing", _modules.IsRefreshingCatalog },
                    { "installing", _modules.IsInstalling },
                    { "installStatus", _modules.InstallStatus ?? "" },
                    { "catalogError", _modules.CatalogError ?? "" },
                    { "restartRequired", _modules.RestartRequired },
                    { "dir", _modules.ModulesRootDir }
                } },
                { "modStates", moduleStates }
            };

            ExecJs("window.__onState && window.__onState(" + _json.Serialize(payload) + ");");
            PushModulesOverviewSummary();
        }

        private void OnWebMessage(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            try
            {
                string raw = e.TryGetWebMessageAsString();
                if (string.IsNullOrEmpty(raw)) return;
                var msg = _json.Deserialize<Dictionary<string, object>>(raw);
                if (msg == null || !msg.ContainsKey("cmd")) return;
                string cmd = Convert.ToString(msg["cmd"]);

                switch (cmd)
                {
                    case "ready":
                        _webReady = true;
                        ExecJs("window.__selectTab && window.__selectTab(" + _json.Serialize(_pendingTab) + ");");
                        PushFullState();
                        PushTelemetry();
                        _tickTimer.Start();
                        if (_modules.GetCatalogSnapshot().Count == 0 && !_modules.IsRefreshingCatalog)
                            _modules.RefreshCatalogAsync();
                        break;

                    case "tabChanged":
                        if (msg.ContainsKey("tab"))
                        {
                            _activeTab = Convert.ToString(msg["tab"]) ?? "overview";
                            _modules.DispatchSystemEvent("tab:" + _activeTab);
                        }
                        break;

                    case "winDrag":
                        ReleaseCapture();
                        SendMessage(Handle, WM_NCLBUTTONDOWN, (IntPtr)HTCAPTION, IntPtr.Zero);
                        break;
                    case "winMin": WindowState = FormWindowState.Minimized; break;
                    case "winMax": WindowState = (WindowState == FormWindowState.Maximized) ? FormWindowState.Normal : FormWindowState.Maximized; break;
                    case "winClose": Close(); break;
                    case "exit": if (_onExit != null) _onExit(); break;
                    case "toggleAutostart": if (_onToggleAutostart != null) _onToggleAutostart(); PushFullState(); break;

                    case "set":
                        if (msg.ContainsKey("key") && msg.ContainsKey("value"))
                        {
                            ApplyCoreSetting(Convert.ToString(msg["key"]), msg["value"]);
                            _s.Save();
                            if (_onChanged != null) _onChanged();
                            PushFullState();
                        }
                        break;

                    case "pickAppAccentColor":
                        using (var dlg = new ColorDialog { Color = ColorTranslator.FromHtml(_s.AppAccentHex ?? "#76E05C"), FullOpen = true })
                        {
                            if (dlg.ShowDialog(this) == DialogResult.OK)
                            {
                                _s.AppAccentHex = ColorTranslator.ToHtml(dlg.Color);
                                _s.Save();
                                PushFullState();
                            }
                        }
                        break;

                    case "openDataDir":
                        try { Process.Start("explorer.exe", AppSettings.DataDir); } catch { }
                        break;
                    case "openUrl":
                        if (msg.ContainsKey("url"))
                        {
                            string u = (Convert.ToString(msg["url"]) ?? "").Trim();
                            Uri parsed;
                            if (Uri.TryCreate(u, UriKind.Absolute, out parsed) &&
                                (string.Equals(parsed.Scheme, "https", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(parsed.Scheme, "steam", StringComparison.OrdinalIgnoreCase)))
                            {
                                try { Process.Start(new ProcessStartInfo { FileName = parsed.AbsoluteUri, UseShellExecute = true }); } catch { }
                            }
                        }
                        break;
                    case "resetAllHotkeys":
                        _s.LsfgCustomHotkey = "";
                        _s.VoiceCustomHotkey = "";
                        _s.VoiceCustomPtt = "";
                        _s.SwitchCustomHotkey = "";
                        _s.MinimizeCustomHotkey = "";
                        _s.MoveMon1Hotkey = "Alt+1";
                        _s.MoveMon2Hotkey = "Alt+2";
                        _s.UnlockCustomHotkey = "Ctrl+Alt+L";
                        _s.Save();
                        if (_onChanged != null) _onChanged();
                        PushFullState();
                        PushToast("Все горячие клавиши сброшены по умолчанию");
                        break;

                    // ===== MODULE MANAGEMENT =====
                    case "modCmd":
                        if (msg.ContainsKey("modId") && msg.ContainsKey("subCmd"))
                        {
                            string modId = Convert.ToString(msg["modId"]);
                            string subCmd = Convert.ToString(msg["subCmd"]);
                            var data = msg.ContainsKey("data") ? (msg["data"] as Dictionary<string, object>) : null;
                            _modules.DispatchModuleCommand(modId, subCmd, data);
                        }
                        break;
                    case "modToggle":
                        if (msg.ContainsKey("id") && msg.ContainsKey("enabled"))
                            _modules.SetModuleEnabled(Convert.ToString(msg["id"]), Convert.ToBoolean(msg["enabled"]));
                        break;
                    case "modInstall":
                        if (msg.ContainsKey("id"))
                            _modules.InstallFromCatalogAsync(Convert.ToString(msg["id"]));
                        break;
                    case "modInstallZip":
                        using (var dlg = new OpenFileDialog { Title = "Выберите архив модуля DeskLite (.zip)", Filter = "Модуль DeskLite (*.zip)|*.zip" })
                        {
                            if (dlg.ShowDialog(this) == DialogResult.OK)
                                _modules.InstallFromLocalZipAsync(dlg.FileName);
                        }
                        break;
                    case "modUninstall":
                        if (msg.ContainsKey("id"))
                            _modules.UninstallModule(Convert.ToString(msg["id"]));
                        break;
                    case "modRefreshCatalog":
                        _modules.RefreshCatalogAsync();
                        break;
                    case "modSaveSource":
                        _modules.AddOrUpdateSource(
                            msg.ContainsKey("id") ? Convert.ToString(msg["id"]) : "",
                            msg.ContainsKey("name") ? Convert.ToString(msg["name"]) : "",
                            msg.ContainsKey("url") ? Convert.ToString(msg["url"]) : "",
                            msg.ContainsKey("token") ? Convert.ToString(msg["token"]) : null,
                            !msg.ContainsKey("enabled") || Convert.ToBoolean(msg["enabled"]));
                        PushToast("Источник сохранён");
                        break;
                    case "modRemoveSource":
                        if (msg.ContainsKey("id"))
                        {
                            _modules.RemoveSource(Convert.ToString(msg["id"]));
                            PushToast("Источник удалён");
                        }
                        break;
                    case "modOpenDir":
                        try { Directory.CreateDirectory(_modules.ModulesRootDir); Process.Start("explorer.exe", _modules.ModulesRootDir); } catch { }
                        break;
                    case "modRestartApp":
                        _modules.RequestAppRestart();
                        break;
                    case "saveDashboard":
                        if (msg.ContainsKey("data"))
                            SaveDashboardJson(msg["data"]);
                        break;
                    case "saveSidebar":
                        if (msg.ContainsKey("data"))
                            SaveSidebarJson(msg["data"]);
                        break;
                }
            }
            catch { }
        }

        private string DashboardPath { get { return Path.Combine(AppSettings.DataDir, "dashboard.json"); } }
        private string SidebarPath { get { return Path.Combine(AppSettings.DataDir, "sidebar.json"); } }

        private object LoadSidebarJson()
        {
            try
            {
                if (File.Exists(SidebarPath))
                    return _json.DeserializeObject(File.ReadAllText(SidebarPath, Encoding.UTF8));
            }
            catch { }
            return null;
        }

        private void SaveSidebarJson(object data)
        {
            try
            {
                Directory.CreateDirectory(AppSettings.DataDir);
                File.WriteAllText(SidebarPath, _json.Serialize(data), new UTF8Encoding(false));
            }
            catch { }
        }

        private object LoadDashboardJson()
        {
            try
            {
                if (File.Exists(DashboardPath))
                    return _json.DeserializeObject(File.ReadAllText(DashboardPath, Encoding.UTF8));
            }
            catch { }
            return null;
        }

        private void SaveDashboardJson(object data)
        {
            try
            {
                Directory.CreateDirectory(AppSettings.DataDir);
                File.WriteAllText(DashboardPath, _json.Serialize(data), new UTF8Encoding(false));
            }
            catch { }
        }

        private void ApplyCoreSetting(string key, object val)
        {
            switch (key)
            {
                case "AppAccentHex": _s.AppAccentHex = Convert.ToString(val); break;
                case "AppSurfaceTheme": _s.AppSurfaceTheme = Convert.ToInt32(val); break;
                case "AppUiScale": _s.AppUiScale = Convert.ToInt32(val); break;
                case "AppCompactMode": _s.AppCompactMode = Convert.ToBoolean(val); break;
                case "AppShowTitleMetrics": _s.AppShowTitleMetrics = Convert.ToBoolean(val); break;
                case "AppAnimations": _s.AppAnimations = Convert.ToBoolean(val); break;
                case "AppCloseToTray": _s.AppCloseToTray = Convert.ToBoolean(val); break;
                case "AppShowToasts": _s.AppShowToasts = Convert.ToBoolean(val); break;
            }
        }
    }
}
