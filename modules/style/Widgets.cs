using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace DeskLite
{
    public class ClockWidget : LayeredWidgetForm
    {
        private readonly AppSettings _settings;
        private int _lastRenderedMinute = -1;

        public ClockWidget(AppSettings settings) : base(false)
        {
            _settings = settings;
            Location = new Point(settings.ClockX, settings.ClockY);
            PositionCommitted += pt => { _settings.ClockX = pt.X; _settings.ClockY = pt.Y; _settings.Save(); };
            ScaleDeltaRequested += d => { _settings.ClockScale = AppSettings.Clamp(_settings.ClockScale + d, 0.5f, 2.4f); _settings.Save(); RenderNow(); };
        }

        public void RenderTick()
        {
            DateTime now = DateTime.Now;
            bool needPerSecond = _settings.ShowSeconds ||
                                 _settings.ClockTheme == ClockTheme.OrbitRing ||
                                 _settings.ClockTheme == ClockTheme.ChronoBar;
            if (!needPerSecond && now.Minute == _lastRenderedMinute)
                return;
            _lastRenderedMinute = now.Minute;
            RenderNow();
        }

        protected override Bitmap RenderBitmap()
        {
            float sc = _settings.ClockScale;
            DateTime now = DateTime.Now;
            var ci = new CultureInfo(_settings.ClockRussian ? "ru-RU" : "en-US");
            Color accent = _settings.GetAccentColor();
            SetFrameAccent(accent);

            switch (_settings.ClockTheme)
            {
                case ClockTheme.Neon: return RenderNeon(now, ci, accent, sc);
                case ClockTheme.GlassPro: return RenderGlassPro(now, ci, accent, sc);
                case ClockTheme.Vertical: return RenderVertical(now, ci, accent, sc);
                case ClockTheme.ChronoBar: return RenderChronoBar(now, ci, accent, sc);
                case ClockTheme.NeonSplit: return RenderNeonSplit(now, ci, accent, sc);
                case ClockTheme.MondClassic: return RenderMondClassic(now, ci, accent, sc);
                case ClockTheme.CompactMono: return RenderCompactMono(now, ci, accent, sc);
                case ClockTheme.OrbitRing: return RenderOrbitRing(now, ci, accent, sc);
                case ClockTheme.PosterCard: return RenderPosterCard(now, ci, accent, sc);
                case ClockTheme.CyberFrame: return RenderCyberFrame(now, ci, accent, sc);
                case ClockTheme.SplitFlip: return RenderSplitFlip(now, ci, accent, sc);
                case ClockTheme.GradientPill: return RenderGradientPill(now, ci, accent, sc);
                case ClockTheme.DigitalMatrix: return RenderDigitalMatrix(now, ci, accent, sc);
                default: return RenderMinimalLine(now, ci, accent, sc);
            }
        }

        private Font F(float size, string autoReg, string autoBold, bool hasCyrillic)
        {
            return AssetManager.CreateClockFont(_settings.ClockFont, autoReg, autoBold, size, _settings.BoldDigits, hasCyrillic);
        }

        private static string GetRuDateFull(DateTime dt)
        {
            string[] m = { "", "января", "февраля", "марта", "апреля", "мая", "июня", "июля", "августа", "сентября", "октября", "ноября", "декабря" };
            return dt.Day + " " + m[dt.Month];
        }

        private static string GetRuDateShort(DateTime dt)
        {
            string[] m = { "", "ЯНВ", "ФЕВ", "МАР", "АПР", "МАЯ", "ИЮН", "ИЮЛ", "АВГ", "СЕН", "ОКТ", "НОЯ", "ДЕК" };
            return dt.Day + " " + m[dt.Month];
        }

        private static string GetRuDay(DateTime dt, bool shortForm)
        {
            string[] full = { "Воскресенье", "Понедельник", "Вторник", "Среда", "Четверг", "Пятница", "Суббота" };
            string[] sh = { "ВС", "ПН", "ВТ", "СР", "ЧТ", "ПТ", "СБ" };
            int idx = (int)dt.DayOfWeek;
            return shortForm ? sh[idx] : full[idx];
        }

        // 1. Неон
        private Bitmap RenderNeon(DateTime now, CultureInfo ci, Color accent, float sc)
        {
            int w = (int)((_settings.ShowSeconds ? 470 : 390) * sc);
            int h = (int)(152 * sc);
            bool ru = _settings.ClockRussian;

            return RenderSupersampled(w, h, g =>
            {
                string hh = now.ToString("HH");
                string mm = now.ToString("mm");
                string ss = _settings.ShowSeconds ? ":" + now.ToString("ss") : "";
                string pillText = ru
                    ? (GetRuDay(now, true) + "  •  " + GetRuDateShort(now) + "  •  " + now.Year)
                    : now.ToString("ddd  •  dd MMM  •  yyyy", ci).ToUpper(ci);

                using (var fDigits = F(84f * sc, "HarmonyOS Sans", "HarmonyOS Sans Black", false))
                using (var fSec = F(34f * sc, "HarmonyOS Sans", "HarmonyOS Sans Black", false))
                using (var fPill = F(14f * sc, "HarmonyOS Sans", "HarmonyOS Sans Medium", ru))
                {
                    var sfTight = StringFormat.GenericTypographic;
                    SizeF sH = g.MeasureString(hh, fDigits, PointF.Empty, sfTight);
                    SizeF sCol = g.MeasureString(":", fDigits, PointF.Empty, sfTight);
                    SizeF sM = g.MeasureString(mm, fDigits, PointF.Empty, sfTight);
                    SizeF sS = _settings.ShowSeconds ? g.MeasureString(ss, fSec, PointF.Empty, sfTight) : SizeF.Empty;

                    float totalW = sH.Width + sCol.Width + sM.Width + (_settings.ShowSeconds ? sS.Width + 6f * sc : 0);
                    float x = (w - totalW) / 2f;
                    float y = 6f * sc;

                    DrawShadowText(g, hh, fDigits, Color.White, new PointF(x, y), sfTight, 130);
                    x += sH.Width;
                    DrawShadowText(g, ":", fDigits, accent, new PointF(x, y - 4f * sc), sfTight, 115);
                    x += sCol.Width;
                    DrawShadowText(g, mm, fDigits, Color.White, new PointF(x, y), sfTight, 130);
                    if (_settings.ShowSeconds)
                    {
                        x += sM.Width + 4f * sc;
                        DrawShadowText(g, ss, fSec, Color.FromArgb(235, accent), new PointF(x, y + 40f * sc), sfTight, 110);
                    }

                    SizeF ps = g.MeasureString(pillText, fPill);
                    float pw = ps.Width + 32f * sc;
                    float ph = 30f * sc;
                    float px = (w - pw) / 2f;
                    float py = 108f * sc;

                    using (var pPath = CreateRoundedRect(new RectangleF(px, py, pw, ph), 15f * sc))
                    using (var pBg = new SolidBrush(Color.FromArgb(148, 14, 18, 28)))
                    using (var pPen = new Pen(Color.FromArgb(180, accent), 1.4f * sc))
                    {
                        g.FillPath(pBg, pPath);
                        g.DrawPath(pPen, pPath);
                    }

                    var sfC = new StringFormat { Alignment = StringAlignment.Center };
                    DrawShadowText(g, pillText, fPill, Color.White, new PointF(w / 2f, py + (ph - ps.Height) / 2f), sfC, 70);
                }
            });
        }

        // 2. Стекло Про
        private Bitmap RenderGlassPro(DateTime now, CultureInfo ci, Color accent, float sc)
        {
            int w = (int)((_settings.ShowSeconds ? 480 : 415) * sc);
            int h = (int)(118 * sc);
            bool ru = _settings.ClockRussian;

            return RenderSupersampled(w, h, g =>
            {
                var rect = new RectangleF(6 * sc, 6 * sc, w - 12 * sc, h - 12 * sc);
                using (var path = CreateRoundedRect(rect, 20f * sc))
                using (var bg = new LinearGradientBrush(rect,
                    Color.FromArgb(165, 16, 20, 30),
                    Color.FromArgb(135, 10, 14, 22),
                    LinearGradientMode.Vertical))
                using (var border = new Pen(Color.FromArgb(120, accent), 1.35f * sc))
                {
                    g.FillPath(bg, path);
                    g.DrawPath(border, path);
                }

                using (var barBrush = new SolidBrush(accent))
                using (var barPath = CreateRoundedRect(new RectangleF(18 * sc, 28 * sc, 4.5f * sc, h - 56 * sc), 2.2f * sc))
                    g.FillPath(barBrush, barPath);

                string timeStr = _settings.ShowSeconds ? now.ToString("HH:mm:ss") : now.ToString("HH:mm");
                string dayStr = ru ? GetRuDay(now, false) : now.ToString("dddd", ci);
                string dateStr = ru ? GetRuDateFull(now) : now.ToString("dd MMMM", ci);

                using (var fTime = F((_settings.ShowSeconds ? 44f : 56f) * sc, "HarmonyOS Sans", "HarmonyOS Sans Black", false))
                using (var fDay = F(17f * sc, "HarmonyOS Sans", "HarmonyOS Sans Black", ru))
                using (var fDate = F(14.5f * sc, "HarmonyOS Sans", "HarmonyOS Sans Medium", ru))
                {
                    float tx = 34f * sc;
                    SizeF ts = g.MeasureString(timeStr, fTime);
                    DrawShadowText(g, timeStr, fTime, Color.White, new PointF(tx, (h - ts.Height) / 2f + 1f * sc), null, 95);

                    float rx = tx + ts.Width + 14f * sc;
                    DrawShadowText(g, dayStr, fDay, accent, new PointF(rx, 31f * sc), null, 80);
                    DrawShadowText(g, dateStr, fDate, Color.FromArgb(238, 245, 255), new PointF(rx, 57f * sc), null, 75);
                }
            });
        }

        // 3. Вертикаль
        private Bitmap RenderVertical(DateTime now, CultureInfo ci, Color accent, float sc)
        {
            int w = (int)(300 * sc);
            int h = (int)(224 * sc);
            bool ru = _settings.ClockRussian;

            return RenderSupersampled(w, h, g =>
            {
                string hh = now.ToString("HH");
                string mm = now.ToString("mm");
                string dayShort = ru ? GetRuDay(now, true) : now.ToString("ddd", ci).ToUpper(ci);
                string dateShort = ru ? GetRuDateShort(now) : now.ToString("dd MMM", ci).ToUpper(ci);

                using (var fBig = F(94f * sc, "Bahnschrift", "HarmonyOS Sans Black", false))
                using (var fDay = F(21f * sc, "HarmonyOS Sans", "HarmonyOS Sans Black", ru))
                using (var fDate = F(15f * sc, "HarmonyOS Sans", "HarmonyOS Sans Medium", ru))
                {
                    DrawShadowText(g, hh, fBig, Color.White, new PointF(12f * sc, 2f * sc), null, 130);
                    DrawShadowText(g, mm, fBig, accent, new PointF(12f * sc, 94f * sc), null, 130);

                    float lx = 160f * sc;
                    using (var pen = new Pen(Color.FromArgb(205, accent), 3f * sc))
                    {
                        pen.StartCap = LineCap.Round; pen.EndCap = LineCap.Round;
                        g.DrawLine(pen, lx, 28f * sc, lx, 186f * sc);
                    }

                    DrawShadowText(g, dayShort, fDay, Color.White, new PointF(lx + 15f * sc, 64f * sc), null, 115);
                    DrawShadowText(g, dateShort, fDate, Color.FromArgb(235, 240, 250), new PointF(lx + 15f * sc, 96f * sc), null, 105);
                    if (_settings.ShowSeconds)
                        DrawShadowText(g, ":" + now.ToString("ss"), fDate, accent, new PointF(lx + 15f * sc, 122f * sc), null, 105);
                }
            });
        }

        // 4. Хроно Бар
        private Bitmap RenderChronoBar(DateTime now, CultureInfo ci, Color accent, float sc)
        {
            int w = (int)((_settings.ShowSeconds ? 540 : 465) * sc);
            int h = (int)(94 * sc);
            bool ru = _settings.ClockRussian;

            return RenderSupersampled(w, h, g =>
            {
                string timeStr = _settings.ShowSeconds ? now.ToString("HH:mm:ss") : now.ToString("HH:mm");
                string dayShort = ru ? GetRuDay(now, true) : now.ToString("ddd", ci).ToUpper(ci);
                string dateNum = now.ToString("dd.MM.yyyy");

                using (var fTime = F(62f * sc, "Bahnschrift", "HarmonyOS Sans Black", false))
                using (var fDay = F(19f * sc, "HarmonyOS Sans", "HarmonyOS Sans Black", ru))
                using (var fDate = F(15f * sc, "Cascadia Mono", "Cascadia Mono SemiBold", false))
                {
                    float x = 14f * sc;
                    SizeF ts = g.MeasureString(timeStr, fTime);
                    DrawShadowText(g, timeStr, fTime, Color.White, new PointF(x, (h - ts.Height) / 2f), null, 130);

                    float bx = x + ts.Width + 10f * sc;
                    using (var b = new SolidBrush(accent))
                        g.FillRectangle(b, bx, h / 2f - 5f * sc, 10f * sc, 10f * sc);

                    float rx = bx + 22f * sc;
                    DrawShadowText(g, dayShort, fDay, accent, new PointF(rx, 20f * sc), null, 115);
                    DrawShadowText(g, dateNum, fDate, Color.White, new PointF(rx, 48f * sc), null, 110);
                }
            });
        }

        // 5. Неон Сплит
        private Bitmap RenderNeonSplit(DateTime now, CultureInfo ci, Color accent, float sc)
        {
            int w = (int)(560 * sc);
            int h = (int)(122 * sc);
            bool ru = _settings.ClockRussian;

            return RenderSupersampled(w, h, g =>
            {
                string timeStr = _settings.ShowSeconds ? now.ToString("HH:mm:ss") : now.ToString("HH:mm");
                string dayStr = ru ? GetRuDay(now, false).ToUpper() : now.ToString("dddd", ci).ToUpper(ci);
                string dateStr = ru ? GetRuDateShort(now) : now.ToString("dd MMMM", ci).ToUpper(ci);

                using (var fTime = F((_settings.ShowSeconds ? 56f : 72f) * sc, "HarmonyOS Sans", "HarmonyOS Sans Black", false))
                using (var fDay = F(19f * sc, "HarmonyOS Sans", "HarmonyOS Sans Black", ru))
                using (var fDate = F(15f * sc, "HarmonyOS Sans", "HarmonyOS Sans Medium", ru))
                {
                    SizeF ts = g.MeasureString(timeStr, fTime);
                    float leftX = 14f * sc;
                    DrawShadowText(g, timeStr, fTime, Color.White, new PointF(leftX, (h - ts.Height) / 2f), null, 130);

                    float barX = leftX + ts.Width + 10f * sc;
                    using (var glow = new Pen(Color.FromArgb(65, accent), 8f * sc))
                    {
                        glow.StartCap = LineCap.Round; glow.EndCap = LineCap.Round;
                        g.DrawLine(glow, barX, 24f * sc, barX, h - 24f * sc);
                    }
                    using (var pen = new Pen(accent, 3.2f * sc))
                    {
                        pen.StartCap = LineCap.Round; pen.EndCap = LineCap.Round;
                        g.DrawLine(pen, barX, 24f * sc, barX, h - 24f * sc);
                    }

                    float rightX = barX + 16f * sc;
                    DrawShadowText(g, dayStr, fDay, Color.White, new PointF(rightX, 31f * sc), null, 115);
                    DrawShadowText(g, dateStr, fDate, accent, new PointF(rightX, 60f * sc), null, 110);
                }
            });
        }

        // 6. Mond Классика
        private Bitmap RenderMondClassic(DateTime now, CultureInfo ci, Color accent, float sc)
        {
            int w = (int)(740 * sc);
            int h = (int)(178 * sc);
            bool ru = _settings.ClockRussian;

            return RenderSupersampled(w, h, g =>
            {
                var sf = new StringFormat { Alignment = StringAlignment.Center };
                string dayRaw = ru ? GetRuDay(now, false).ToUpper() : now.ToString("dddd", ci).ToUpper(ci);
                string spacedDay = string.Join(" ", dayRaw.ToCharArray());
                string dateStr = ru
                    ? (GetRuDateFull(now).ToUpper() + ", " + now.Year)
                    : now.ToString("dd  MMMM,  yyyy.", ci).ToUpper(ci);
                string timeStr = "-  " + (_settings.ShowSeconds ? now.ToString("HH:mm:ss") : now.ToString("HH:mm")) + "  -";

                string autoDayReg = ru ? "HarmonyOS Sans" : "Anurati";
                string autoDayBold = ru ? "HarmonyOS Sans Black" : "Anurati";

                using (var fDay = F((ru ? 38f : 50f) * sc, autoDayReg, autoDayBold, ru))
                using (var fSub = F(19f * sc, "HarmonyOS Sans", "HarmonyOS Sans Black", ru))
                using (var fTime = F(22f * sc, "HarmonyOS Sans", "HarmonyOS Sans Black", false))
                {
                    DrawShadowText(g, spacedDay, fDay, Color.White, new PointF(w / 2f, 10f * sc), sf, 125);
                    DrawShadowText(g, dateStr, fSub, Color.FromArgb(242, 255, 255, 255), new PointF(w / 2f, 84f * sc), sf, 115);
                    DrawShadowText(g, timeStr, fTime, accent, new PointF(w / 2f, 122f * sc), sf, 115);
                }
            });
        }

        // 7. Компакт Моно
        private Bitmap RenderCompactMono(DateTime now, CultureInfo ci, Color accent, float sc)
        {
            int w = (int)(410 * sc);
            int h = (int)(118 * sc);
            bool ru = _settings.ClockRussian;

            return RenderSupersampled(w, h, g =>
            {
                var sf = new StringFormat { Alignment = StringAlignment.Center };
                string timeStr = _settings.ShowSeconds ? now.ToString("HH:mm:ss") : now.ToString("HH:mm");
                string dayShort = ru ? GetRuDay(now, true) : now.ToString("ddd", ci).ToUpper(ci);
                string meta = dayShort + "  //  " + now.ToString("dd.MM.yyyy");

                using (var fTime = F(54f * sc, "Cascadia Mono", "Cascadia Mono SemiBold", false))
                using (var fMeta = F(15f * sc, "Cascadia Mono", "Cascadia Mono SemiBold", ru))
                {
                    DrawShadowText(g, timeStr, fTime, Color.White, new PointF(w / 2f, 8f * sc), sf, 130);
                    using (var pen = new Pen(accent, 3f * sc))
                    {
                        pen.StartCap = LineCap.Round; pen.EndCap = LineCap.Round;
                        g.DrawLine(pen, 82f * sc, 78f * sc, w - 82f * sc, 78f * sc);
                    }
                    DrawShadowText(g, meta, fMeta, Color.White, new PointF(w / 2f, 87f * sc), sf, 115);
                }
            });
        }

        // 8. Орбита (НОВАЯ) — прогресс-кольцо секунд/минут слева + крупное время и дата справа
        private Bitmap RenderOrbitRing(DateTime now, CultureInfo ci, Color accent, float sc)
        {
            int w = (int)((_settings.ShowSeconds ? 470 : 410) * sc);
            int h = (int)(122 * sc);
            bool ru = _settings.ClockRussian;

            return RenderSupersampled(w, h, g =>
            {
                float ringSize = 84f * sc;
                float rx = 18f * sc;
                float ry = (h - ringSize) / 2f;

                using (var trackPen = new Pen(Color.FromArgb(65, 255, 255, 255), 5.5f * sc))
                    g.DrawEllipse(trackPen, rx, ry, ringSize, ringSize);

                float sweep = _settings.ShowSeconds
                    ? (now.Second / 60f) * 360f
                    : (now.Minute / 60f) * 360f;
                if (sweep < 6f) sweep = 6f;

                using (var arcPen = new Pen(accent, 5.5f * sc))
                {
                    arcPen.StartCap = LineCap.Round;
                    arcPen.EndCap = LineCap.Round;
                    g.DrawArc(arcPen, rx, ry, ringSize, ringSize, -90f, sweep);
                }

                // Day number inside ring
                var sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                using (var fNum = F(26f * sc, "HarmonyOS Sans", "HarmonyOS Sans Black", false))
                using (var fMon = F(11f * sc, "HarmonyOS Sans", "HarmonyOS Sans Black", ru))
                {
                    string monShort = ru ? GetRuDateShort(now).Split(' ')[1] : now.ToString("MMM", ci).ToUpper(ci);
                    DrawShadowText(g, now.ToString("dd"), fNum, Color.White, new PointF(rx + ringSize / 2f, ry + ringSize * 0.40f), sfC, 110);
                    DrawShadowText(g, monShort, fMon, accent, new PointF(rx + ringSize / 2f, ry + ringSize * 0.69f), sfC, 100);
                }

                string timeStr = _settings.ShowSeconds ? now.ToString("HH:mm:ss") : now.ToString("HH:mm");
                string dayStr = ru ? GetRuDay(now, false) : now.ToString("dddd", ci);

                float tx = rx + ringSize + 22f * sc;
                using (var fTime = F((_settings.ShowSeconds ? 48f : 60f) * sc, "HarmonyOS Sans", "HarmonyOS Sans Black", false))
                using (var fDay = F(18f * sc, "HarmonyOS Sans", "HarmonyOS Sans Medium", ru))
                {
                    DrawShadowText(g, timeStr, fTime, Color.White, new PointF(tx, 14f * sc), null, 130);
                    DrawShadowText(g, dayStr, fDay, accent, new PointF(tx + 3f * sc, 80f * sc), null, 110);
                }
            });
        }

        // 9. Постер (НОВАЯ) — крупный акцентный блок с числом дня + время и день/месяц справа
        private Bitmap RenderPosterCard(DateTime now, CultureInfo ci, Color accent, float sc)
        {
            int w = (int)((_settings.ShowSeconds ? 490 : 430) * sc);
            int h = (int)(126 * sc);
            bool ru = _settings.ClockRussian;

            return RenderSupersampled(w, h, g =>
            {
                var card = new RectangleF(6 * sc, 6 * sc, w - 12 * sc, h - 12 * sc);
                using (var cPath = CreateRoundedRect(card, 18f * sc))
                using (var cBg = new SolidBrush(Color.FromArgb(156, 14, 18, 28)))
                using (var cPen = new Pen(Color.FromArgb(80, 255, 255, 255), 1.2f * sc))
                {
                    g.FillPath(cBg, cPath);
                    g.DrawPath(cPen, cPath);
                }

                // Accent calendar square on left
                var badge = new RectangleF(18 * sc, 18 * sc, 86 * sc, h - 36 * sc);
                using (var bPath = CreateRoundedRect(badge, 14f * sc))
                using (var bBg = new SolidBrush(accent))
                    g.FillPath(bBg, bPath);

                // Auto contrast text color on accent square
                double lum = 0.299 * accent.R + 0.587 * accent.G + 0.114 * accent.B;
                Color onAccent = lum > 155 ? Color.FromArgb(18, 22, 32) : Color.White;

                var sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                string dayShort = ru ? GetRuDay(now, true) : now.ToString("ddd", ci).ToUpper(ci);
                using (var fBadgeDay = F(13f * sc, "HarmonyOS Sans", "HarmonyOS Sans Black", ru))
                using (var fBadgeNum = F(36f * sc, "HarmonyOS Sans", "HarmonyOS Sans Black", false))
                using (var bTxt = new SolidBrush(onAccent))
                {
                    g.DrawString(dayShort, fBadgeDay, bTxt, new PointF(badge.X + badge.Width / 2f, badge.Y + 22f * sc), sfC);
                    g.DrawString(now.ToString("dd"), fBadgeNum, bTxt, new PointF(badge.X + badge.Width / 2f, badge.Y + 58f * sc), sfC);
                }

                string timeStr = _settings.ShowSeconds ? now.ToString("HH:mm:ss") : now.ToString("HH:mm");
                string dateLine = ru
                    ? (GetRuDateFull(now) + " " + now.Year)
                    : now.ToString("MMMM dd, yyyy", ci);

                float tx = badge.Right + 18f * sc;
                using (var fTime = F((_settings.ShowSeconds ? 44f : 56f) * sc, "HarmonyOS Sans", "HarmonyOS Sans Black", false))
                using (var fDate = F(15.5f * sc, "HarmonyOS Sans", "HarmonyOS Sans Medium", ru))
                {
                    DrawShadowText(g, timeStr, fTime, Color.White, new PointF(tx, 19f * sc), null, 95);
                    DrawShadowText(g, dateLine, fDate, Color.FromArgb(220, 232, 245), new PointF(tx + 2f * sc, 82f * sc), null, 70);
                }
            });
        }

        // 10. Минимал Линия (НОВАЯ) — ультра-чистая безрамочная типографика с акцентной горизонтальной линией
        private Bitmap RenderMinimalLine(DateTime now, CultureInfo ci, Color accent, float sc)
        {
            int w = (int)(500 * sc);
            int h = (int)(130 * sc);
            bool ru = _settings.ClockRussian;

            return RenderSupersampled(w, h, g =>
            {
                string dayStr = ru ? GetRuDay(now, false).ToUpper() : now.ToString("dddd", ci).ToUpper(ci);
                string timeStr = _settings.ShowSeconds ? now.ToString("HH:mm:ss") : now.ToString("HH:mm");
                string dateStr = ru ? GetRuDateFull(now) : now.ToString("dd MMMM", ci);

                using (var fDay = F(26f * sc, "HarmonyOS Sans", "HarmonyOS Sans Black", ru))
                using (var fTime = F(44f * sc, "HarmonyOS Sans", "HarmonyOS Sans Black", false))
                using (var fDate = F(18f * sc, "HarmonyOS Sans", "HarmonyOS Sans Medium", ru))
                {
                    DrawShadowText(g, dayStr, fDay, Color.White, new PointF(14f * sc, 10f * sc), null, 125);

                    float lineY = 54f * sc;
                    using (var pen = new Pen(accent, 2.8f * sc))
                    {
                        pen.StartCap = LineCap.Round; pen.EndCap = LineCap.Round;
                        g.DrawLine(pen, 14f * sc, lineY, w - 14f * sc, lineY);
                    }

                    DrawShadowText(g, timeStr, fTime, Color.White, new PointF(14f * sc, 62f * sc), null, 130);

                    var sfR = new StringFormat { Alignment = StringAlignment.Far };
                    DrawShadowText(g, dateStr, fDate, accent, new PointF(w - 14f * sc, 78f * sc), sfR, 115);
                }
            });
        }

        // 11. Кибер-рамка (CyberFrame)
        private Bitmap RenderCyberFrame(DateTime now, CultureInfo ci, Color accent, float sc)
        {
            int w = (int)((_settings.ShowSeconds ? 450 : 370) * sc);
            int h = (int)(134 * sc);
            bool ru = _settings.ClockRussian;

            return RenderSupersampled(w, h, g =>
            {
                var rect = new RectangleF(8f * sc, 8f * sc, w - 16f * sc, h - 16f * sc);
                using (var bg = new SolidBrush(Color.FromArgb(165, 9, 12, 18)))
                    g.FillRectangle(bg, rect);

                // Corner HUD brackets
                float br = 18f * sc;
                using (var pen = new Pen(accent, 2.4f * sc))
                {
                    g.DrawLines(pen, new[] { new PointF(rect.Left, rect.Top + br), new PointF(rect.Left, rect.Top), new PointF(rect.Left + br, rect.Top) });
                    g.DrawLines(pen, new[] { new PointF(rect.Right - br, rect.Top), new PointF(rect.Right, rect.Top), new PointF(rect.Right, rect.Top + br) });
                    g.DrawLines(pen, new[] { new PointF(rect.Left, rect.Bottom - br), new PointF(rect.Left, rect.Bottom), new PointF(rect.Left + br, rect.Bottom) });
                    g.DrawLines(pen, new[] { new PointF(rect.Right - br, rect.Bottom), new PointF(rect.Right, rect.Bottom), new PointF(rect.Right, rect.Bottom - br) });
                }

                string timeStr = _settings.ShowSeconds ? now.ToString("HH:mm:ss") : now.ToString("HH:mm");
                string topTag = ru
                    ? (GetRuDay(now, false).ToUpper() + " // " + GetRuDateShort(now))
                    : now.ToString("dddd // dd MMM", ci).ToUpper(ci);

                using (var fTop = F(11.5f * sc, "Cascadia Mono", "Cascadia Mono", ru))
                using (var fTime = F((_settings.ShowSeconds ? 54f : 68f) * sc, "Bahnschrift", "HarmonyOS Sans Black", false))
                {
                    var sfC = new StringFormat { Alignment = StringAlignment.Center };
                    DrawShadowText(g, topTag, fTop, accent, new PointF(w / 2f, 18f * sc), sfC, 90);
                    DrawShadowText(g, timeStr, fTime, Color.White, new PointF(w / 2f, 38f * sc), sfC, 140);
                }
            });
        }

        // 12. Перекидные (SplitFlip)
        private Bitmap RenderSplitFlip(DateTime now, CultureInfo ci, Color accent, float sc)
        {
            int w = (int)((_settings.ShowSeconds ? 450 : 326) * sc);
            int h = (int)(152 * sc);
            bool ru = _settings.ClockRussian;

            return RenderSupersampled(w, h, g =>
            {
                string[] parts = _settings.ShowSeconds
                    ? new[] { now.ToString("HH"), now.ToString("mm"), now.ToString("ss") }
                    : new[] { now.ToString("HH"), now.ToString("mm") };
                float cardW = 132f * sc;
                float cardH = 104f * sc;
                float gap = 14f * sc;
                float totalW = parts.Length * cardW + (parts.Length - 1) * gap;
                float x0 = (w - totalW) / 2f;
                float y0 = 10f * sc;

                using (var fNum = F(58f * sc, "Bahnschrift", "HarmonyOS Sans Black", false))
                using (var fSub = F(12.5f * sc, "HarmonyOS Sans", "HarmonyOS Sans Medium", ru))
                {
                    var sfC = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                    for (int i = 0; i < parts.Length; i++)
                    {
                        var cr = new RectangleF(x0 + i * (cardW + gap), y0, cardW, cardH);
                        using (var p = CreateRoundedRect(cr, 16f * sc))
                        using (var bg = new LinearGradientBrush(cr, Color.FromArgb(235, 22, 26, 35), Color.FromArgb(235, 13, 16, 22), 90f))
                        using (var pen = new Pen(Color.FromArgb(75, 255, 255, 255), 1.2f * sc))
                        {
                            g.FillPath(bg, p);
                            g.DrawPath(pen, p);
                        }
                        Color col = (i == 2) ? accent : Color.White;
                        DrawShadowText(g, parts[i], fNum, col, new PointF(cr.X + cr.Width / 2f, cr.Y + cr.Height / 2f + 2f * sc), sfC, 120);
                        // Center flip hinge line
                        using (var hinge = new Pen(Color.FromArgb(190, 6, 8, 12), 2.2f * sc))
                            g.DrawLine(hinge, cr.Left + 3f * sc, cr.Y + cr.Height / 2f, cr.Right - 3f * sc, cr.Y + cr.Height / 2f);
                    }

                    string dateStr = ru ? (GetRuDay(now, false) + ", " + GetRuDateFull(now)) : now.ToString("dddd, dd MMMM", ci);
                    DrawShadowText(g, dateStr, fSub, Color.FromArgb(225, 203, 213, 225), new PointF(w / 2f, y0 + cardH + 19f * sc), sfC, 90);
                }
            });
        }

        // 13. Градиент-капсула (GradientPill)
        private Bitmap RenderGradientPill(DateTime now, CultureInfo ci, Color accent, float sc)
        {
            int w = (int)((_settings.ShowSeconds ? 430 : 356) * sc);
            int h = (int)(110 * sc);
            bool ru = _settings.ClockRussian;

            return RenderSupersampled(w, h, g =>
            {
                var rect = new RectangleF(6f * sc, 6f * sc, w - 12f * sc, h - 12f * sc);
                using (var path = CreateRoundedRect(rect, 48f * sc))
                using (var bg = new LinearGradientBrush(rect, Color.FromArgb(205, 16, 20, 28), Color.FromArgb(195, 10, 12, 18), 0f))
                using (var pen = new Pen(Color.FromArgb(120, accent), 1.6f * sc))
                {
                    g.FillPath(bg, path);
                    g.DrawPath(pen, path);
                }

                // Glowing accent orb on left
                var orb = new RectangleF(24f * sc, h / 2f - 22f * sc, 44f * sc, 44f * sc);
                using (var b = new SolidBrush(Color.FromArgb(45, accent)))
                    g.FillEllipse(b, orb);
                using (var b2 = new SolidBrush(accent))
                    g.FillEllipse(b2, orb.X + 14f * sc, orb.Y + 14f * sc, 16f * sc, 16f * sc);

                string timeStr = _settings.ShowSeconds ? now.ToString("HH:mm:ss") : now.ToString("HH:mm");
                string sub = ru ? (GetRuDay(now, true) + " • " + GetRuDateFull(now)) : now.ToString("ddd • dd MMM", ci);

                using (var fTime = F((_settings.ShowSeconds ? 42f : 50f) * sc, "HarmonyOS Sans", "HarmonyOS Sans Black", false))
                using (var fSub = F(12.5f * sc, "HarmonyOS Sans", "HarmonyOS Sans Medium", ru))
                {
                    DrawShadowText(g, timeStr, fTime, Color.White, new PointF(84f * sc, 16f * sc), null, 115);
                    DrawShadowText(g, sub, fSub, accent, new PointF(86f * sc, 72f * sc), null, 85);
                }
            });
        }

        // 14. Матрица OLED (DigitalMatrix)
        private Bitmap RenderDigitalMatrix(DateTime now, CultureInfo ci, Color accent, float sc)
        {
            int w = (int)((_settings.ShowSeconds ? 430 : 350) * sc);
            int h = (int)(126 * sc);
            bool ru = _settings.ClockRussian;

            return RenderSupersampled(w, h, g =>
            {
                var rect = new RectangleF(6f * sc, 6f * sc, w - 12f * sc, h - 12f * sc);
                using (var path = CreateRoundedRect(rect, 14f * sc))
                using (var bg = new SolidBrush(Color.FromArgb(228, 6, 8, 11)))
                using (var pen = new Pen(Color.FromArgb(75, 255, 255, 255), 1.2f * sc))
                {
                    g.FillPath(bg, path);
                    g.DrawPath(pen, path);
                }

                string timeStr = _settings.ShowSeconds ? now.ToString("HH:mm:ss") : now.ToString("HH:mm");
                string dateStr = ru ? (GetRuDay(now, true) + " " + now.ToString("dd.MM.yyyy")) : now.ToString("ddd yyyy-MM-dd", ci).ToUpper(ci);

                using (var fTime = F((_settings.ShowSeconds ? 46f : 58f) * sc, "Cascadia Mono", "Cascadia Mono", false))
                using (var fSub = F(11.5f * sc, "Cascadia Mono", "Cascadia Mono", ru))
                {
                    var sfC = new StringFormat { Alignment = StringAlignment.Center };
                    DrawShadowText(g, timeStr, fTime, accent, new PointF(w / 2f, 18f * sc), sfC, 120);
                    DrawShadowText(g, dateStr, fSub, Color.FromArgb(190, 226, 232, 240), new PointF(w / 2f, 82f * sc), sfC, 60);
                }

                // Live progress bar of current minute
                float barX = 22f * sc, barY = h - 18f * sc, barW = w - 44f * sc, barH = 4f * sc;
                using (var track = CreateRoundedRect(new RectangleF(barX, barY, barW, barH), 2f * sc))
                using (var tb = new SolidBrush(Color.FromArgb(40, 255, 255, 255)))
                    g.FillPath(tb, track);
                float fillW = Math.Max(6f * sc, barW * (now.Second / 59f));
                using (var fill = CreateRoundedRect(new RectangleF(barX, barY, fillW, barH), 2f * sc))
                using (var fb = new SolidBrush(accent))
                    g.FillPath(fb, fill);
            });
        }
    }

    public class BinWidget : LayeredWidgetForm
    {
        private readonly AppSettings _settings;
        private long _itemCount;
        private long _totalBytes;

        public BinWidget(AppSettings settings) : base(true)
        {
            _settings = settings;
            Location = new Point(settings.BinX, settings.BinY);
            PositionCommitted += pt => { _settings.BinX = pt.X; _settings.BinY = pt.Y; _settings.Save(); };
            ScaleDeltaRequested += d => { _settings.BinScale = AppSettings.Clamp(_settings.BinScale + d, 0.6f, 2.2f); _settings.Save(); RenderNow(); };
            RefreshData(false);
        }

        public void RefreshData(bool renderIfChanged = true)
        {
            var info = new NativeMethods.SHQUERYRBINFO { cbSize = Marshal.SizeOf(typeof(NativeMethods.SHQUERYRBINFO)) };
            long count = 0;
            long bytes = 0;
            if (NativeMethods.SHQueryRecycleBin(null, ref info) == 0)
            {
                count = info.i64NumItems;
                bytes = info.i64Size;
            }
            bool changed = (count != _itemCount || bytes != _totalBytes);
            _itemCount = count;
            _totalBytes = bytes;
            if (changed && renderIfChanged) RenderNow();
        }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            base.OnMouseClick(e);
            if (_unlocked) return;
            if (e.Button == MouseButtons.Left)
            {
                try { Process.Start("explorer.exe", "shell:RecycleBinFolder"); } catch { }
            }
            else if (e.Button == MouseButtons.Right)
            {
                try
                {
                    if (_itemCount > 0)
                    {
                        NativeMethods.SHEmptyRecycleBin(IntPtr.Zero, null, 0);
                        RefreshData(true);
                    }
                }
                catch { }
            }
        }

        protected override Bitmap RenderBitmap()
        {
            float sc = _settings.BinScale;
            Color accent = _settings.GetAccentColor();
            SetFrameAccent(accent);
            bool hasFiles = _itemCount > 0;
            bool ru = _settings.BinRussian;

            string title = ru ? "КОРЗИНА" : "RECYCLE BIN";
            string sizeStr = FormatSize(_totalBytes, ru);
            string sub = hasFiles
                ? string.Format("{0} {1} • {2}", _itemCount, ru ? "ф." : "it.", sizeStr)
                : (ru ? "Пусто • 0 Б" : "Empty • 0 B");

            switch (_settings.BinTheme)
            {
                case BinTheme.NeonCard: return RenderNeonCard(sc, accent, hasFiles, title, sub, sizeStr);
                case BinTheme.CompactBadge: return RenderCompactBadge(sc, accent, hasFiles, sizeStr, ru);
                case BinTheme.MinimalText: return RenderMinimalText(sc, accent, hasFiles, title, sub);
                case BinTheme.GlassTile: return RenderGlassTile(sc, accent, hasFiles, title, sizeStr, ru);
                case BinTheme.OutlinePill: return RenderOutlinePill(sc, accent, hasFiles, title, sub);
                case BinTheme.CyberBar: return RenderCyberBar(sc, accent, hasFiles, title, sub);
                case BinTheme.SoftDock: return RenderSoftDock(sc, accent, hasFiles, title, sizeStr, ru);
                case BinTheme.CircleGauge: return RenderCircleGauge(sc, accent, hasFiles, sizeStr, ru);
                case BinTheme.MonoTag: return RenderMonoTag(sc, accent, hasFiles, title, sub);
                default: return RenderGlassCapsule(sc, accent, hasFiles, title, sub);
            }
        }

        private Bitmap RenderGlassCapsule(float sc, Color accent, bool hasFiles, string title, string sub)
        {
            int w = (int)(236 * sc);
            int h = (int)(68 * sc);
            return RenderSupersampled(w, h, g =>
            {
                var rect = new RectangleF(4 * sc, 4 * sc, w - 8 * sc, h - 8 * sc);
                int bgAlpha = _isHovered ? 185 : 148;
                Color borderCol = _isHovered ? Color.FromArgb(230, accent) : Color.FromArgb(140, accent);

                using (var path = CreateRoundedRect(rect, 20f * sc))
                using (var bg = new LinearGradientBrush(rect,
                    Color.FromArgb(bgAlpha, 16, 20, 30),
                    Color.FromArgb(bgAlpha - 20, 10, 14, 22),
                    LinearGradientMode.Horizontal))
                using (var border = new Pen(borderCol, 1.45f * sc))
                {
                    g.FillPath(bg, path);
                    g.DrawPath(border, path);
                }

                float box = 40f * sc;
                float ix = 14f * sc;
                float iy = (h - box) / 2f;
                using (var badge = new SolidBrush(Color.FromArgb(hasFiles ? 72 : 40, accent)))
                    g.FillEllipse(badge, ix, iy, box, box);

                DrawModernTrashIcon(g, ix + box / 2f, iy + box / 2f, 19f * sc, accent, hasFiles);

                float tx = ix + box + 12f * sc;
                using (var fTitle = AssetManager.CreateFont("HarmonyOS Sans Black", 13.5f * sc))
                using (var fSub = AssetManager.CreateFont("HarmonyOS Sans Medium", 12.5f * sc))
                {
                    DrawShadowText(g, title, fTitle, Color.White, new PointF(tx, 14f * sc), null, 75);
                    DrawShadowText(g, sub, fSub, hasFiles ? accent : Color.FromArgb(225, 232, 245), new PointF(tx, 35f * sc), null, 70);
                }
            });
        }

        private Bitmap RenderNeonCard(float sc, Color accent, bool hasFiles, string title, string sub, string sizeStr)
        {
            int w = (int)(214 * sc);
            int h = (int)(72 * sc);
            return RenderSupersampled(w, h, g =>
            {
                var rect = new RectangleF(4 * sc, 4 * sc, w - 8 * sc, h - 8 * sc);
                using (var path = CreateRoundedRect(rect, 14f * sc))
                using (var bg = new SolidBrush(Color.FromArgb(_isHovered ? 195 : 162, 14, 18, 28)))
                using (var pen = new Pen(Color.FromArgb(100, accent), 1.25f * sc))
                {
                    g.FillPath(bg, path);
                    g.DrawPath(pen, path);
                }

                using (var barPath = CreateRoundedRect(new RectangleF(10 * sc, 15 * sc, 4.5f * sc, h - 30 * sc), 2.2f * sc))
                using (var b = new SolidBrush(accent))
                    g.FillPath(b, barPath);

                using (var fTitle = AssetManager.CreateFont("HarmonyOS Sans Medium", 11.5f * sc))
                using (var fVal = AssetManager.CreateFont("HarmonyOS Sans Black", 17f * sc))
                {
                    DrawShadowText(g, title, fTitle, accent, new PointF(24f * sc, 14f * sc), null, 65);
                    DrawShadowText(g, hasFiles ? sub : sizeStr, fVal, Color.White, new PointF(24f * sc, 33f * sc), null, 75);
                }

                DrawModernTrashIcon(g, w - 28f * sc, h / 2f, 20f * sc, hasFiles ? accent : Color.FromArgb(200, 225, 235, 250), hasFiles);
            });
        }

        private Bitmap RenderCompactBadge(float sc, Color accent, bool hasFiles, string sizeStr, bool ru)
        {
            int w = (int)(120 * sc);
            int h = (int)(88 * sc);
            return RenderSupersampled(w, h, g =>
            {
                float r = 24f * sc;
                float cx = w / 2f;
                float cy = 30f * sc;
                using (var bg = new SolidBrush(Color.FromArgb(_isHovered ? 195 : 155, 16, 20, 30)))
                using (var ring = new Pen(accent, 2.2f * sc))
                {
                    g.FillEllipse(bg, cx - r, cy - r, r * 2, r * 2);
                    g.DrawEllipse(ring, cx - r, cy - r, r * 2, r * 2);
                }
                DrawModernTrashIcon(g, cx, cy, 20f * sc, hasFiles ? accent : Color.White, hasFiles);

                string pill = hasFiles ? sizeStr : (ru ? "Пусто" : "Empty");
                using (var f = AssetManager.CreateFont("HarmonyOS Sans Black", 12f * sc))
                {
                    SizeF ps = g.MeasureString(pill, f);
                    float pw = Math.Max(66f * sc, ps.Width + 16f * sc);
                    float ph = 23f * sc;
                    using (var pPath = CreateRoundedRect(new RectangleF(cx - pw / 2f, 59f * sc, pw, ph), 11.5f * sc))
                    using (var pBg = new SolidBrush(Color.FromArgb(165, 14, 18, 28)))
                    using (var pPen = new Pen(Color.FromArgb(145, accent), 1.15f * sc))
                    {
                        g.FillPath(pBg, pPath);
                        g.DrawPath(pPen, pPath);
                    }
                    var sf = new StringFormat { Alignment = StringAlignment.Center };
                    DrawShadowText(g, pill, f, Color.White, new PointF(cx, 62f * sc), sf, 65);
                }
            });
        }

        private Bitmap RenderMinimalText(float sc, Color accent, bool hasFiles, string title, string sub)
        {
            int w = (int)(232 * sc);
            int h = (int)(58 * sc);
            return RenderSupersampled(w, h, g =>
            {
                var sfR = new StringFormat { Alignment = StringAlignment.Far };
                using (var fTitle = AssetManager.CreateFont("HarmonyOS Sans Black", 14.5f * sc))
                using (var fSub = AssetManager.CreateFont("HarmonyOS Sans Medium", 13.5f * sc))
                {
                    DrawShadowText(g, title, fTitle, Color.White, new PointF(w - 52f * sc, 7f * sc), sfR, 125);
                    DrawShadowText(g, sub, fSub, accent, new PointF(w - 52f * sc, 28f * sc), sfR, 115);
                }
                DrawModernTrashIcon(g, w - 24f * sc, h / 2f, 24f * sc, accent, hasFiles);
            });
        }

        // 5. Стекло-плитка (НОВАЯ)
        private Bitmap RenderGlassTile(float sc, Color accent, bool hasFiles, string title, string sizeStr, bool ru)
        {
            int w = (int)(124 * sc);
            int h = (int)(116 * sc);
            return RenderSupersampled(w, h, g =>
            {
                var rect = new RectangleF(4 * sc, 4 * sc, w - 8 * sc, h - 8 * sc);
                using (var path = CreateRoundedRect(rect, 18f * sc))
                using (var bg = new LinearGradientBrush(rect,
                    Color.FromArgb(_isHovered ? 190 : 155, 18, 22, 34),
                    Color.FromArgb(_isHovered ? 165 : 132, 10, 14, 22),
                    LinearGradientMode.Vertical))
                using (var border = new Pen(Color.FromArgb(140, accent), 1.4f * sc))
                {
                    g.FillPath(bg, path);
                    g.DrawPath(border, path);
                }

                float cx = w / 2f;
                DrawModernTrashIcon(g, cx, 32f * sc, 24f * sc, accent, hasFiles);

                var sf = new StringFormat { Alignment = StringAlignment.Center };
                string val = hasFiles ? sizeStr : (ru ? "Пусто" : "Empty");
                using (var fVal = AssetManager.CreateFont("HarmonyOS Sans Black", 16f * sc))
                using (var fLbl = AssetManager.CreateFont("HarmonyOS Sans Medium", 10.5f * sc))
                {
                    DrawShadowText(g, val, fVal, Color.White, new PointF(cx, 58f * sc), sf, 75);
                    DrawShadowText(g, title, fLbl, Color.FromArgb(200, accent), new PointF(cx, 84f * sc), sf, 60);
                }
            });
        }

        // 6. Чистый контур (НОВАЯ) — без тёмной заливки, только аккуратная рамка, иконка и текст
        private Bitmap RenderOutlinePill(float sc, Color accent, bool hasFiles, string title, string sub)
        {
            int w = (int)(226 * sc);
            int h = (int)(60 * sc);
            return RenderSupersampled(w, h, g =>
            {
                var rect = new RectangleF(4 * sc, 4 * sc, w - 8 * sc, h - 8 * sc);
                using (var path = CreateRoundedRect(rect, 26f * sc))
                using (var bg = new SolidBrush(Color.FromArgb(_isHovered ? 75 : 32, 10, 14, 22)))
                using (var pen = new Pen(Color.FromArgb(_isHovered ? 245 : 195, accent), 1.8f * sc))
                {
                    g.FillPath(bg, path);
                    g.DrawPath(pen, path);
                }

                DrawModernTrashIcon(g, 30f * sc, h / 2f, 20f * sc, accent, hasFiles);

                using (var fTitle = AssetManager.CreateFont("HarmonyOS Sans Black", 13.5f * sc))
                using (var fSub = AssetManager.CreateFont("HarmonyOS Sans Medium", 12.5f * sc))
                {
                    DrawShadowText(g, title, fTitle, Color.White, new PointF(52f * sc, 11f * sc), null, 125);
                    DrawShadowText(g, sub, fSub, Color.FromArgb(242, 248, 255), new PointF(52f * sc, 31f * sc), null, 115);
                }
            });
        }

        // 7. Кибер-панель (CyberBar)
        private Bitmap RenderCyberBar(float sc, Color accent, bool hasFiles, string title, string sub)
        {
            int w = (int)(228 * sc);
            int h = (int)(62 * sc);
            return RenderSupersampled(w, h, g =>
            {
                var r = new RectangleF(6f * sc, 6f * sc, w - 12f * sc, h - 12f * sc);
                using (var bg = new SolidBrush(Color.FromArgb(_isHovered ? 220 : 185, 10, 13, 20)))
                    g.FillRectangle(bg, r);
                float br = 11f * sc;
                using (var pen = new Pen(accent, 2.0f * sc))
                {
                    g.DrawLines(pen, new[] { new PointF(r.Left, r.Top + br), new PointF(r.Left, r.Top), new PointF(r.Left + br, r.Top) });
                    g.DrawLines(pen, new[] { new PointF(r.Right - br, r.Bottom), new PointF(r.Right, r.Bottom), new PointF(r.Right, r.Bottom - br) });
                }
                DrawModernTrashIcon(g, 28f * sc, h / 2f, 20f * sc, hasFiles ? accent : Color.FromArgb(200, 148, 163, 184), hasFiles);
                using (var fTitle = AssetManager.CreateFont("Cascadia Mono", 11f * sc))
                using (var fSub = AssetManager.CreateFont("HarmonyOS Sans Medium", 10.5f * sc))
                {
                    DrawShadowText(g, title, fTitle, accent, new PointF(50f * sc, 12f * sc), null, 90);
                    DrawShadowText(g, sub, fSub, Color.White, new PointF(50f * sc, 31f * sc), null, 90);
                }
            });
        }

        // 8. Мягкий док (SoftDock)
        private Bitmap RenderSoftDock(float sc, Color accent, bool hasFiles, string title, string sizeStr, bool ru)
        {
            int w = (int)(178 * sc);
            int h = (int)(54 * sc);
            return RenderSupersampled(w, h, g =>
            {
                var r = new RectangleF(4f * sc, 4f * sc, w - 8f * sc, h - 8f * sc);
                using (var p = CreateRoundedRect(r, 23f * sc))
                using (var bg = new SolidBrush(Color.FromArgb(_isHovered ? 235 : 210, 18, 22, 30)))
                using (var pen = new Pen(Color.FromArgb(75, 255, 255, 255), 1.1f * sc))
                {
                    g.FillPath(bg, p);
                    g.DrawPath(pen, p);
                }
                using (var dotB = new SolidBrush(hasFiles ? accent : Color.FromArgb(140, 148, 163, 184)))
                    g.FillEllipse(dotB, 16f * sc, h / 2f - 4f * sc, 8f * sc, 8f * sc);
                DrawModernTrashIcon(g, 42f * sc, h / 2f, 18f * sc, Color.White, hasFiles);
                using (var fVal = AssetManager.CreateFont("HarmonyOS Sans Black", 12f * sc))
                using (var fSm = AssetManager.CreateFont("HarmonyOS Sans Medium", 9.5f * sc))
                {
                    DrawShadowText(g, hasFiles ? sizeStr : (ru ? "Пусто" : "Empty"), fVal, Color.White, new PointF(62f * sc, 11f * sc), null, 85);
                    DrawShadowText(g, title, fSm, Color.FromArgb(175, 148, 163, 184), new PointF(62f * sc, 29f * sc), null, 60);
                }
            });
        }

        // 9. Круговой радар (CircleGauge)
        private Bitmap RenderCircleGauge(float sc, Color accent, bool hasFiles, string sizeStr, bool ru)
        {
            int sz = (int)(92 * sc);
            return RenderSupersampled(sz, sz, g =>
            {
                var r = new RectangleF(5f * sc, 5f * sc, sz - 10f * sc, sz - 10f * sc);
                using (var bg = new SolidBrush(Color.FromArgb(_isHovered ? 235 : 212, 12, 15, 22)))
                    g.FillEllipse(bg, r);
                using (var pen = new Pen(Color.FromArgb(hasFiles ? 225 : 95, accent), 2.5f * sc))
                    g.DrawEllipse(pen, r);

                DrawModernTrashIcon(g, sz / 2f, 33f * sc, 22f * sc, hasFiles ? accent : Color.White, hasFiles);
                using (var fVal = AssetManager.CreateFont("HarmonyOS Sans Black", 10.5f * sc))
                {
                    var sfC = new StringFormat { Alignment = StringAlignment.Center };
                    DrawShadowText(g, hasFiles ? sizeStr : (ru ? "ПУСТО" : "EMPTY"), fVal, Color.White, new PointF(sz / 2f, 54f * sc), sfC, 90);
                }
            });
        }

        // 10. Моно-бейдж (MonoTag)
        private Bitmap RenderMonoTag(float sc, Color accent, bool hasFiles, string title, string sub)
        {
            int w = (int)(220 * sc);
            int h = (int)(46 * sc);
            return RenderSupersampled(w, h, g =>
            {
                var r = new RectangleF(3f * sc, 3f * sc, w - 6f * sc, h - 6f * sc);
                using (var p = CreateRoundedRect(r, 9f * sc))
                using (var bg = new SolidBrush(Color.FromArgb(_isHovered ? 228 : 196, 9, 11, 14)))
                using (var pen = new Pen(Color.FromArgb(110, 255, 255, 255), 1.1f * sc))
                {
                    g.FillPath(bg, p);
                    g.DrawPath(pen, p);
                }
                using (var fM = AssetManager.CreateFont("Cascadia Mono", 10.2f * sc))
                {
                    var sfL = new StringFormat { LineAlignment = StringAlignment.Center };
                    DrawShadowText(g, "[BIN] " + sub, fM, hasFiles ? accent : Color.FromArgb(220, 226, 232, 240), new PointF(14f * sc, h / 2f), sfL, 70);
                }
            });
        }

        private static void DrawModernTrashIcon(Graphics g, float cx, float cy, float size, Color color, bool full)
        {
            float s = size / 20f;
            using (var pen = new Pen(color, 1.9f * s))
            {
                pen.StartCap = LineCap.Round; pen.EndCap = LineCap.Round; pen.LineJoin = LineJoin.Round;

                var state = g.Save();
                if (full)
                {
                    g.TranslateTransform(cx, cy - 5.5f * s);
                    g.RotateTransform(-14f);
                    g.TranslateTransform(-cx, -(cy - 5.5f * s));
                }
                g.DrawLine(pen, cx - 7f * s, cy - 5.5f * s, cx + 7f * s, cy - 5.5f * s);
                g.DrawArc(pen, cx - 2.6f * s, cy - 8.6f * s, 5.2f * s, 4.5f * s, 180, 180);
                g.Restore(state);

                var body = new GraphicsPath();
                body.AddLine(cx - 5.6f * s, cy - 3.2f * s, cx - 4.7f * s, cy + 7.2f * s);
                body.AddLine(cx - 4.7f * s, cy + 7.2f * s, cx + 4.7f * s, cy + 7.2f * s);
                body.AddLine(cx + 4.7f * s, cy + 7.2f * s, cx + 5.6f * s, cy - 3.2f * s);
                g.DrawPath(pen, body);
                body.Dispose();

                using (var thin = new Pen(Color.FromArgb(215, color), 1.4f * s))
                {
                    thin.StartCap = LineCap.Round; thin.EndCap = LineCap.Round;
                    g.DrawLine(thin, cx - 1.9f * s, cy - 0.5f * s, cx - 1.6f * s, cy + 4.5f * s);
                    g.DrawLine(thin, cx + 1.9f * s, cy - 0.5f * s, cx + 1.6f * s, cy + 4.5f * s);
                }
            }
        }

        private static string FormatSize(long bytes, bool ru)
        {
            if (bytes < 1024) return bytes + (ru ? " Б" : " B");
            double kb = bytes / 1024.0;
            if (kb < 1024) return kb.ToString("0.#", CultureInfo.InvariantCulture) + (ru ? " КБ" : " KB");
            double mb = kb / 1024.0;
            if (mb < 1024) return mb.ToString("0.#", CultureInfo.InvariantCulture) + (ru ? " МБ" : " MB");
            double gb = mb / 1024.0;
            return gb.ToString("0.##", CultureInfo.InvariantCulture) + (ru ? " ГБ" : " GB");
        }
    }

    public class PcMonitorWidget : LayeredWidgetForm
    {
        private readonly AppSettings _settings;
        private readonly SystemStatsProvider _stats;
        private readonly Action _onSwitchClick;

        public PcMonitorWidget(AppSettings settings, SystemStatsProvider stats, Action onSwitchClick)
            : base(true)
        {
            _settings = settings;
            _stats = stats;
            _onSwitchClick = onSwitchClick;
            _alwaysOnTop = settings.BarAlwaysOnTop;
            Location = new Point(settings.BarX, settings.BarY);
            PositionCommitted += pt => { _settings.BarX = pt.X; _settings.BarY = pt.Y; _settings.Save(); };
            ScaleDeltaRequested += d => { _settings.BarScale = AppSettings.Clamp(_settings.BarScale + d, 0.7f, 2.0f); _settings.Save(); RenderNow(); };
        }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            base.OnMouseClick(e);
            if (_unlocked) return;
            if (e.Button == MouseButtons.Left && _onSwitchClick != null)
                _onSwitchClick();
        }

        protected override Bitmap RenderBitmap()
        {
            float sc = _settings.BarScale;
            Color accent = _settings.GetAccentColor();
            SetFrameAccent(accent);

            int w = (int)((_stats.HasGpu ? 645 : 500) * sc);
            int h = (int)(46 * sc);

            return RenderSupersampled(w, h, g =>
            {
                var rect = new RectangleF(3 * sc, 3 * sc, w - 6 * sc, h - 6 * sc);
                int alpha = _isHovered ? 196 : 162;
                using (var path = CreateRoundedRect(rect, 15f * sc))
                using (var bg = new SolidBrush(Color.FromArgb(alpha, 14, 18, 28)))
                using (var border = new Pen(_isHovered ? Color.FromArgb(205, accent) : Color.FromArgb(110, accent), 1.3f * sc))
                {
                    g.FillPath(bg, path);
                    g.DrawPath(border, path);
                }

                float x = 14f * sc;
                float cy = h / 2f;

                using (var fLbl = AssetManager.CreateFont("HarmonyOS Sans Black", 11f * sc))
                using (var fVal = AssetManager.CreateFont("Cascadia Mono SemiBold", 14f * sc, FontStyle.Bold))
                {
                    string fpsVal = _stats.Fps > 0 ? _stats.Fps.ToString() : "--";
                    x = DrawMetric(g, "FPS", fpsVal, x, cy, fLbl, fVal, _stats.Fps > 0 ? Color.FromArgb(255, 74, 222, 128) : accent, sc);
                    x = DrawSep(g, x, cy, sc);

                    string cpuTxt = _stats.CpuTempC > 0
                        ? string.Format("{0}% {1}°", _stats.CpuPercent, _stats.CpuTempC)
                        : (_stats.CpuPercent + "%");
                    x = DrawMetric(g, "CPU", cpuTxt, x, cy, fLbl, fVal, accent, sc);
                    x = DrawSep(g, x, cy, sc);

                    if (_stats.HasGpu)
                    {
                        string gpuTxt = string.Format("{0}% {1}°", _stats.GpuPercent, _stats.GpuTempC);
                        Color gpuCol = _stats.GpuTempC >= 80 ? Color.FromArgb(255, 248, 113, 113) : accent;
                        x = DrawMetric(g, "GPU", gpuTxt, x, cy, fLbl, fVal, gpuCol, sc);
                        x = DrawSep(g, x, cy, sc);
                    }

                    string ramTxt = string.Format(CultureInfo.InvariantCulture, "{0:0.0}/{1:0}G", _stats.RamUsedGb, _stats.RamTotalGb);
                    x = DrawMetric(g, "RAM", ramTxt, x, cy, fLbl, fVal, accent, sc);
                    x = DrawSep(g, x, cy, sc);

                    string tStr = DateTime.Now.ToString("HH:mm");
                    using (var bW = new SolidBrush(Color.White))
                        g.DrawString(tStr, fVal, bW, x, cy - 9f * sc);

                    string hk = MonitorSwitcher.GetPresetShortName(_settings.SwitchHotkey);
                    using (var fHk = AssetManager.CreateFont("HarmonyOS Sans Black", 11f * sc))
                    {
                        SizeF hks = g.MeasureString(hk, fHk);
                        float pillW = hks.Width + 14f * sc;
                        float pillH = 24f * sc;
                        float pillX = w - pillW - 11f * sc;
                        float pillY = (h - pillH) / 2f;
                        using (var pPath = CreateRoundedRect(new RectangleF(pillX, pillY, pillW, pillH), 9f * sc))
                        using (var pBg = new SolidBrush(Color.FromArgb(52, accent)))
                        using (var pTxt = new SolidBrush(accent))
                        {
                            g.FillPath(pBg, pPath);
                            g.DrawString(hk, fHk, pTxt, pillX + 7f * sc, pillY + 4.5f * sc);
                        }
                    }
                }
            });
        }

        private static float DrawMetric(Graphics g, string label, string val, float x, float cy, Font fLbl, Font fVal, Color accent, float sc)
        {
            using (var bLbl = new SolidBrush(accent))
            using (var bVal = new SolidBrush(Color.White))
            {
                g.DrawString(label, fLbl, bLbl, x, cy - 7.5f * sc);
                SizeF ls = g.MeasureString(label, fLbl);
                float vx = x + ls.Width + 2f * sc;
                g.DrawString(val, fVal, bVal, vx, cy - 9f * sc);
                SizeF vs = g.MeasureString(val, fVal);
                return vx + vs.Width + 5f * sc;
            }
        }

        private static float DrawSep(Graphics g, float x, float cy, float sc)
        {
            using (var pen = new Pen(Color.FromArgb(50, 255, 255, 255), 1.1f * sc))
                g.DrawLine(pen, x + 2f * sc, cy - 9f * sc, x + 2f * sc, cy + 9f * sc);
            return x + 10f * sc;
        }
    }
}
