using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Windows.Media.Control;

namespace DeskLite
{
    // ==================== 1. NETWORK SPEED & VPN WIDGET ====================
    public class NetSpeedWidget : LayeredWidgetForm
    {
        private readonly AppSettings _settings;
        private readonly Func<string> _getVpnTag;
        private readonly Func<bool> _getVpnOn;
        private readonly Func<bool> _getWifiOn;

        private long _prevRx, _prevTx;
        private DateTime _prevSample = DateTime.MinValue;
        private double _downBps, _upBps;

        public NetSpeedWidget(AppSettings settings, Func<bool> getVpnOn, Func<string> getVpnTag, Func<bool> getWifiOn) : base(false)
        {
            _settings = settings;
            _getVpnOn = getVpnOn;
            _getVpnTag = getVpnTag;
            _getWifiOn = getWifiOn;
            Location = new Point(settings.NetX, settings.NetY);
            PositionCommitted += pt => { _settings.NetX = pt.X; _settings.NetY = pt.Y; _settings.Save(); };
            ScaleDeltaRequested += d => { _settings.NetScale = AppSettings.Clamp(_settings.NetScale + d, 0.7f, 2.0f); _settings.Save(); RenderNow(); };
            SampleCounters();
        }

        public void SampleAndRender()
        {
            SampleCounters();
            if (Visible) RenderNow();
        }

        private void SampleCounters()
        {
            try
            {
                long rx = 0, tx = 0;
                foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up) continue;
                    if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                        nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                    string nm = (nic.Description ?? "").ToLowerInvariant();
                    if (nm.Contains("wintun") || nm.Contains("virtual") || nm.Contains("pseudo")) continue;
                    var st = nic.GetIPStatistics();
                    rx += st.BytesReceived;
                    tx += st.BytesSent;
                }
                DateTime now = DateTime.UtcNow;
                if (_prevSample != DateTime.MinValue)
                {
                    double dt = (now - _prevSample).TotalSeconds;
                    if (dt > 0.25)
                    {
                        _downBps = Math.Max(0, (rx - _prevRx) / dt);
                        _upBps = Math.Max(0, (tx - _prevTx) / dt);
                    }
                }
                _prevRx = rx;
                _prevTx = tx;
                _prevSample = now;
            }
            catch { }
        }

        private static string FormatRate(double bps)
        {
            if (bps < 1024) return Math.Round(bps) + " Б/с";
            double kb = bps / 1024.0;
            if (kb < 1024) return kb.ToString("0.0", CultureInfo.InvariantCulture) + " КБ/с";
            double mb = kb / 1024.0;
            return mb.ToString("0.0", CultureInfo.InvariantCulture) + " МБ/с";
        }

        protected override Bitmap RenderBitmap()
        {
            float sc = _settings.NetScale;
            int w = (int)(264 * sc);
            int h = (int)(86 * sc);
            Color accent = _settings.GetAccentColor();
            SetFrameAccent(accent);

            bool vpnOn = _getVpnOn != null && _getVpnOn();
            bool wifiOk = _getWifiOn != null && _getWifiOn();
            string vpnTag = _getVpnTag != null ? _getVpnTag() : "VPN: —";

            return RenderSupersampled(w, h, g =>
            {
                var rect = new RectangleF(4 * sc, 4 * sc, w - 8 * sc, h - 8 * sc);
                using (var path = CreateRoundedRect(rect, 15 * sc))
                using (var bg = new LinearGradientBrush(rect, Color.FromArgb(215, 13, 16, 22), Color.FromArgb(205, 10, 12, 17), 90f))
                using (var pen = new Pen(Color.FromArgb(85, accent), 1.3f * sc))
                {
                    g.FillPath(bg, path);
                    g.DrawPath(pen, path);
                }

                // Accent left bar
                using (var bar = CreateRoundedRect(new RectangleF(10 * sc, 16 * sc, 3.5f * sc, h - 32 * sc), 2 * sc))
                using (var b = new SolidBrush(vpnOn ? Color.FromArgb(255, 118, 224, 92) : accent))
                    g.FillPath(b, bar);

                using (var fLbl = AssetManager.CreateFont("HarmonyOS Sans Medium", 9.5f * sc))
                using (var fVal = AssetManager.CreateFont("HarmonyOS Sans Black", 13.5f * sc))
                using (var fTag = AssetManager.CreateFont("HarmonyOS Sans Medium", 8.8f * sc))
                {
                    DrawShadowText(g, "↓ ВХОД", fLbl, Color.FromArgb(170, 148, 163, 184), new PointF(22 * sc, 13 * sc), null, 70);
                    DrawShadowText(g, FormatRate(_downBps), fVal, Color.White, new PointF(22 * sc, 29 * sc), null, 110);

                    DrawShadowText(g, "↑ ИСХОД", fLbl, Color.FromArgb(170, 148, 163, 184), new PointF(142 * sc, 13 * sc), null, 70);
                    DrawShadowText(g, FormatRate(_upBps), fVal, accent, new PointF(142 * sc, 29 * sc), null, 110);

                    // Bottom status line
                    using (var bDot = new SolidBrush(vpnOn ? Color.FromArgb(255, 118, 224, 92) : Color.FromArgb(140, 148, 163, 184)))
                        g.FillEllipse(bDot, 22 * sc, 60 * sc, 6.5f * sc, 6.5f * sc);
                    DrawShadowText(g, vpnTag, fTag, vpnOn ? Color.FromArgb(255, 118, 224, 92) : Color.FromArgb(180, 148, 163, 184), new PointF(33 * sc, 56 * sc), null, 60);

                    string wf = wifiOk ? "Wi-Fi Guard ✓" : "Wi-Fi сток";
                    var sfR = new StringFormat { Alignment = StringAlignment.Far };
                    DrawShadowText(g, wf, fTag, wifiOk ? Color.FromArgb(220, 56, 189, 248) : Color.FromArgb(140, 148, 163, 184), new PointF(w - 16 * sc, 56 * sc), sfR, 60);
                }
            });
        }
    }

    // ==================== 2. MEDIA NOW-PLAYING WIDGET ====================
    public class MediaWidget : LayeredWidgetForm
    {
        private const byte VK_MEDIA_NEXT_TRACK = 0xB0;
        private const byte VK_MEDIA_PREV_TRACK = 0xB1;
        private const byte VK_MEDIA_PLAY_PAUSE = 0xB3;
        private const uint KEYEVENTF_KEYUP = 0x0002;

        [DllImport("user32.dll")]
        private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

        private readonly AppSettings _settings;
        private volatile string _title = "Нет активного трека";
        private volatile string _artist = "Запустите музыку или видео";
        private volatile bool _playing;
        private volatile bool _polling;
        private string _lastSig = "";

        public MediaWidget(AppSettings settings) : base(true)
        {
            _settings = settings;
            Location = new Point(settings.MediaX, settings.MediaY);
            PositionCommitted += pt => { _settings.MediaX = pt.X; _settings.MediaY = pt.Y; _settings.Save(); };
            ScaleDeltaRequested += d => { _settings.MediaScale = AppSettings.Clamp(_settings.MediaScale + d, 0.7f, 2.0f); _settings.Save(); RenderNow(); };
        }

        public void PollMediaAsync()
        {
            if (_polling || !Visible) return;
            _polling = true;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    var mgrOp = GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
                    var mgr = AwaitWinRt(mgrOp, 1500);
                    string t = "Нет активного трека";
                    string a = "Медиа на паузе";
                    bool play = false;

                    if (mgr != null)
                    {
                        var sess = mgr.GetCurrentSession();
                        if (sess != null)
                        {
                            var pb = sess.GetPlaybackInfo();
                            if (pb != null)
                                play = (pb.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing);

                            var propOp = sess.TryGetMediaPropertiesAsync();
                            var props = AwaitWinRt(propOp, 1200);
                            if (props != null)
                            {
                                if (!string.IsNullOrWhiteSpace(props.Title)) t = props.Title.Trim();
                                if (!string.IsNullOrWhiteSpace(props.Artist)) a = props.Artist.Trim();
                                else if (!string.IsNullOrWhiteSpace(props.AlbumTitle)) a = props.AlbumTitle.Trim();
                                else a = play ? "Воспроизведение" : "Пауза";
                            }
                        }
                    }

                    string sig = t + "|" + a + "|" + play;
                    if (sig != _lastSig)
                    {
                        _lastSig = sig;
                        _title = t;
                        _artist = a;
                        _playing = play;
                        if (IsHandleCreated && !IsDisposed)
                        {
                            try { BeginInvoke(new Action(RenderNow)); } catch { }
                        }
                    }
                }
                catch { }
                finally { _polling = false; }
            });
        }

        private static T AwaitWinRt<T>(Windows.Foundation.IAsyncOperation<T> op, int timeoutMs) where T : class
        {
            using (var ev = new ManualResetEvent(false))
            {
                T res = null;
                op.Completed = (info, status) =>
                {
                    try { if (status == Windows.Foundation.AsyncStatus.Completed) res = info.GetResults(); }
                    catch { }
                    try { ev.Set(); } catch { }
                };
                ev.WaitOne(timeoutMs);
                return res;
            }
        }

        private static void SendMediaKey(byte vk)
        {
            try
            {
                keybd_event(vk, 0, 0, UIntPtr.Zero);
                keybd_event(vk, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
            }
            catch { }
        }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            base.OnMouseClick(e);
            if (_unlocked || e.Button != MouseButtons.Left) return;

            float sc = _settings.MediaScale;
            float rx = e.X / sc;
            // Right-side 3 buttons: Prev [194..224], Play [226..260], Next [262..292]
            if (rx >= 190 && rx < 226)
                SendMediaKey(VK_MEDIA_PREV_TRACK);
            else if (rx >= 226 && rx < 262)
                SendMediaKey(VK_MEDIA_PLAY_PAUSE);
            else if (rx >= 262)
                SendMediaKey(VK_MEDIA_NEXT_TRACK);
            else
                SendMediaKey(VK_MEDIA_PLAY_PAUSE);

            ThreadPool.QueueUserWorkItem(_ => { Thread.Sleep(220); PollMediaAsync(); });
        }

        protected override Bitmap RenderBitmap()
        {
            float sc = _settings.MediaScale;
            int w = (int)(304 * sc);
            int h = (int)(74 * sc);
            Color accent = _settings.GetAccentColor();
            SetFrameAccent(accent);

            string title = _title ?? "Нет трека";
            string artist = _artist ?? "";
            if (title.Length > 22) title = title.Substring(0, 21) + "…";
            if (artist.Length > 26) artist = artist.Substring(0, 25) + "…";

            return RenderSupersampled(w, h, g =>
            {
                var rect = new RectangleF(4 * sc, 4 * sc, w - 8 * sc, h - 8 * sc);
                using (var path = CreateRoundedRect(rect, 16 * sc))
                using (var bg = new LinearGradientBrush(rect, Color.FromArgb(218, 14, 17, 24), Color.FromArgb(210, 10, 12, 18), 90f))
                using (var pen = new Pen(Color.FromArgb(_playing ? 120 : 65, accent), 1.3f * sc))
                {
                    g.FillPath(bg, path);
                    g.DrawPath(pen, path);
                }

                // Music icon badge
                var icoRect = new RectangleF(14 * sc, 17 * sc, 40 * sc, 40 * sc);
                using (var p = CreateRoundedRect(icoRect, 11 * sc))
                using (var b = new SolidBrush(Color.FromArgb(_playing ? 55 : 28, accent)))
                using (var pen = new Pen(Color.FromArgb(_playing ? 160 : 80, accent), 1.2f * sc))
                {
                    g.FillPath(b, p);
                    g.DrawPath(pen, p);
                }
                using (var fNote = AssetManager.CreateFont("Segoe UI Symbol", 16f * sc))
                {
                    var sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                    DrawShadowText(g, "♫", fNote, _playing ? accent : Color.FromArgb(200, 226, 232, 240), new PointF(34 * sc, 37 * sc), sfC, 60);
                }

                // Track title & artist
                using (var fT = AssetManager.CreateFont("HarmonyOS Sans Black", 11.2f * sc))
                using (var fA = AssetManager.CreateFont("HarmonyOS Sans Medium", 9.2f * sc))
                {
                    DrawShadowText(g, title, fT, Color.White, new PointF(63 * sc, 17 * sc), null, 95);
                    DrawShadowText(g, artist, fA, Color.FromArgb(185, 148, 163, 184), new PointF(63 * sc, 38 * sc), null, 70);
                }

                // Control buttons (Prev / Play-Pause / Next)
                using (var fBtn = AssetManager.CreateFont("Segoe UI Symbol", 11f * sc))
                {
                    var sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                    DrawShadowText(g, "⏮", fBtn, Color.FromArgb(210, 203, 213, 225), new PointF(208 * sc, 37 * sc), sfC, 60);

                    var playRect = new RectangleF(228 * sc, 21 * sc, 32 * sc, 32 * sc);
                    using (var pb = new SolidBrush(Color.FromArgb(235, accent)))
                        g.FillEllipse(pb, playRect);
                    DrawShadowText(g, _playing ? "❚❚" : "▶", fBtn, Color.FromArgb(255, 8, 12, 16), new PointF(244 * sc, 37 * sc), sfC, 0);

                    DrawShadowText(g, "⏭", fBtn, Color.FromArgb(210, 203, 213, 225), new PointF(278 * sc, 37 * sc), sfC, 60);
                }
            });
        }
    }

    // ==================== 3. QUICK NOTES / STICKER WIDGET ====================
    public class NotesWidget : LayeredWidgetForm
    {
        private readonly AppSettings _settings;

        public NotesWidget(AppSettings settings) : base(false)
        {
            _settings = settings;
            Location = new Point(settings.NotesX, settings.NotesY);
            PositionCommitted += pt => { _settings.NotesX = pt.X; _settings.NotesY = pt.Y; _settings.Save(); };
            ScaleDeltaRequested += d => { _settings.NotesScale = AppSettings.Clamp(_settings.NotesScale + d, 0.7f, 2.0f); _settings.Save(); RenderNow(); };
        }

        protected override Bitmap RenderBitmap()
        {
            float sc = _settings.NotesScale;
            Color accent = _settings.GetAccentColor();
            SetFrameAccent(accent);

            string title = string.IsNullOrWhiteSpace(_settings.NotesTitle) ? "ЗАМЕТКИ" : _settings.NotesTitle.Trim();
            string body = _settings.NotesText ?? "";
            string[] lines = body.Split(new[] { '\r', '\n' }, StringSplitOptions.None);
            int lineCount = Math.Max(2, Math.Min(10, lines.Length));

            int w = (int)(260 * sc);
            int h = (int)((54 + lineCount * 20) * sc);

            return RenderSupersampled(w, h, g =>
            {
                var rect = new RectangleF(4 * sc, 4 * sc, w - 8 * sc, h - 8 * sc);
                using (var path = CreateRoundedRect(rect, 15 * sc))
                using (var bg = new LinearGradientBrush(rect, Color.FromArgb(212, 14, 17, 23), Color.FromArgb(202, 10, 12, 17), 90f))
                using (var pen = new Pen(Color.FromArgb(80, accent), 1.25f * sc))
                {
                    g.FillPath(bg, path);
                    g.DrawPath(pen, path);
                }

                // Header accent underline
                using (var fH = AssetManager.CreateFont("HarmonyOS Sans Black", 10.2f * sc))
                using (var fB = AssetManager.CreateFont("HarmonyOS Sans Medium", 10.0f * sc))
                {
                    DrawShadowText(g, title.ToUpperInvariant(), fH, accent, new PointF(16 * sc, 13 * sc), null, 80);
                    using (var penSep = new Pen(Color.FromArgb(45, 255, 255, 255), 1f * sc))
                        g.DrawLine(penSep, 16 * sc, 34 * sc, w - 16 * sc, 34 * sc);

                    float y = 41 * sc;
                    for (int i = 0; i < Math.Min(10, lines.Length); i++)
                    {
                        string ln = lines[i].Trim();
                        if (ln.Length > 30) ln = ln.Substring(0, 29) + "…";
                        bool done = ln.StartsWith("[x]", StringComparison.OrdinalIgnoreCase) || ln.StartsWith("- [x]", StringComparison.OrdinalIgnoreCase);
                        Color col = done ? Color.FromArgb(135, 148, 163, 184) : Color.FromArgb(235, 241, 245, 249);
                        if (ln.StartsWith("- [ ] ")) ln = "○  " + ln.Substring(6);
                        else if (ln.StartsWith("[ ] ")) ln = "○  " + ln.Substring(4);
                        else if (ln.StartsWith("- [x] ", StringComparison.OrdinalIgnoreCase)) ln = "✓  " + ln.Substring(6);
                        else if (ln.StartsWith("[x] ", StringComparison.OrdinalIgnoreCase)) ln = "✓  " + ln.Substring(4);
                        else if (ln.StartsWith("- ")) ln = "•  " + ln.Substring(2);
                        DrawShadowText(g, ln, fB, col, new PointF(16 * sc, y), null, 75);
                        y += 20 * sc;
                    }
                }
            });
        }
    }
}
