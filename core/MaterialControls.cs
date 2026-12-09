using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace DeskLite
{
    public static class M3
    {
        public static readonly Color Surface          = Color.FromArgb(13, 17, 24);
        public static readonly Color NavBg            = Color.FromArgb(17, 22, 33);
        public static readonly Color Card             = Color.FromArgb(23, 29, 43);
        public static readonly Color CardElevated     = Color.FromArgb(29, 37, 54);
        public static readonly Color FieldBg          = Color.FromArgb(30, 38, 56);
        public static readonly Color Border           = Color.FromArgb(40, 51, 74);
        public static readonly Color BorderLight      = Color.FromArgb(56, 70, 98);

        public static readonly Color TextPrimary      = Color.FromArgb(240, 244, 252);
        public static readonly Color TextSecondary    = Color.FromArgb(148, 163, 188);
        public static readonly Color TextMuted        = Color.FromArgb(104, 118, 144);

        public static readonly Color Primary          = Color.FromArgb(56, 189, 248);
        public static readonly Color PrimaryHover     = Color.FromArgb(88, 206, 255);
        public static readonly Color PrimaryContainer = Color.FromArgb(22, 49, 72);

        public static readonly Color Success          = Color.FromArgb(74, 222, 128);
        public static readonly Color SuccessContainer = Color.FromArgb(19, 49, 38);

        public static readonly Color Pink             = Color.FromArgb(244, 114, 182);
        public static readonly Color PinkContainer    = Color.FromArgb(56, 24, 44);

        public static readonly Color Warning          = Color.FromArgb(250, 204, 21);
        public static readonly Color Danger           = Color.FromArgb(239, 68, 68);
        public static readonly Color DangerContainer  = Color.FromArgb(62, 24, 30);

        public static readonly Font FontBrand         = MakeFont(14.5f, true, true);
        public static readonly Font FontTitle         = MakeFont(14.0f, true, true);
        public static readonly Font FontHeroTitle     = MakeFont(10.8f, true, true);
        public static readonly Font FontSection       = MakeFont(9.6f, true, false);
        public static readonly Font FontBody          = MakeFont(9.2f, false, false);
        public static readonly Font FontBodyBold      = MakeFont(9.2f, true, false);
        public static readonly Font FontSmall         = MakeFont(8.4f, false, false);
        public static readonly Font FontSmallBold     = MakeFont(8.4f, true, false);
        public static readonly Font FontCaption       = MakeFont(7.9f, false, false);
        public static readonly Font FontBadge         = MakeFont(7.2f, true, false);

        private static Font MakeFont(float sizePt, bool semiBold, bool display)
        {
            string[] candidates = semiBold
                ? (display
                    ? new[] { "HarmonyOS Sans Medium", "Segoe UI Variable Display Semib", "Segoe UI Semibold", "Segoe UI" }
                    : new[] { "HarmonyOS Sans Medium", "Segoe UI Variable Text Semibold", "Segoe UI Semibold", "Segoe UI" })
                : (display
                    ? new[] { "HarmonyOS Sans", "Segoe UI Variable Display", "Segoe UI" }
                    : new[] { "HarmonyOS Sans", "Segoe UI Variable Text", "Segoe UI" });

            foreach (var fam in candidates)
            {
                try
                {
                    var f = new Font(fam, sizePt, FontStyle.Regular);
                    if (string.Equals(f.Name, fam, StringComparison.OrdinalIgnoreCase))
                        return f;
                    f.Dispose();
                }
                catch { }
            }
            return new Font("Segoe UI", sizePt, semiBold ? FontStyle.Bold : FontStyle.Regular);
        }

        public static GraphicsPath RoundedRect(Rectangle r, int radius)
        {
            var path = new GraphicsPath();
            if (radius <= 0)
            {
                path.AddRectangle(r);
                return path;
            }
            int d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
            if (d <= 0) { path.AddRectangle(r); return path; }
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        public static Color Blend(Color a, Color b, float t)
        {
            t = Math.Max(0f, Math.Min(1f, t));
            return Color.FromArgb(
                (int)(a.A + (b.A - a.A) * t),
                (int)(a.R + (b.R - a.R) * t),
                (int)(a.G + (b.G - a.G) * t),
                (int)(a.B + (b.B - a.B) * t));
        }
    }

    public class M3MenuColorTable : ProfessionalColorTable
    {
        private readonly Color _bg;
        private readonly Color _border;
        private readonly Color _hover;
        private readonly Color _sep;

        public M3MenuColorTable()
            : this(Color.FromArgb(17, 20, 26), Color.FromArgb(38, 44, 56), Color.FromArgb(30, 36, 48), Color.FromArgb(32, 37, 48)) { }

        public M3MenuColorTable(Color bg, Color border, Color hover, Color sep)
        {
            _bg = bg;
            _border = border;
            _hover = hover;
            _sep = sep;
        }

        public override Color MenuBorder { get { return _border; } }
        public override Color MenuItemBorder { get { return Color.Transparent; } }
        public override Color MenuItemSelected { get { return _hover; } }
        public override Color ToolStripDropDownBackground { get { return _bg; } }
        public override Color ImageMarginGradientBegin { get { return _bg; } }
        public override Color ImageMarginGradientMiddle { get { return _bg; } }
        public override Color ImageMarginGradientEnd { get { return _bg; } }
        public override Color SeparatorDark { get { return _sep; } }
        public override Color SeparatorLight { get { return Color.Transparent; } }
        public override Color CheckBackground { get { return Color.Transparent; } }
        public override Color CheckSelectedBackground { get { return Color.Transparent; } }
    }

    public class M3MenuRenderer : ToolStripProfessionalRenderer
    {
        private readonly Color _bg;
        private readonly Color _border;
        private readonly Color _hover;
        private readonly Color _sep;
        private readonly Color _accent;
        private readonly Color _textPrimary;
        private readonly Color _textMuted;

        public Color SurfaceBg { get { return _bg; } }
        public Color BorderCol { get { return _border; } }

        public M3MenuRenderer() : this(0, M3.Primary) { }

        public M3MenuRenderer(int surfaceTheme, Color accent)
            : base(BuildColorTable(surfaceTheme))
        {
            RoundedEdges = false;
            _accent = accent.IsEmpty ? Color.FromArgb(118, 224, 92) : accent;
            _textPrimary = Color.FromArgb(236, 240, 248);
            _textMuted = Color.FromArgb(124, 136, 156);
            ResolvePalette(surfaceTheme, out _bg, out _border, out _hover, out _sep);
        }

        public static Color ParseHexAccent(string hex, Color fallback)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(hex))
                    return ColorTranslator.FromHtml(hex.Trim());
            }
            catch { }
            return fallback;
        }

        private static void ResolvePalette(int theme, out Color bg, out Color border, out Color hover, out Color sep)
        {
            if (theme == 1) // OLED Black
            {
                bg = Color.FromArgb(10, 12, 16);
                border = Color.FromArgb(30, 34, 42);
                hover = Color.FromArgb(22, 26, 34);
                sep = Color.FromArgb(24, 28, 36);
            }
            else if (theme == 2) // Cold Slate
            {
                bg = Color.FromArgb(17, 25, 38);
                border = Color.FromArgb(36, 50, 72);
                hover = Color.FromArgb(27, 39, 58);
                sep = Color.FromArgb(31, 44, 65);
            }
            else // Graphite (default)
            {
                bg = Color.FromArgb(17, 20, 26);
                border = Color.FromArgb(38, 44, 56);
                hover = Color.FromArgb(30, 36, 48);
                sep = Color.FromArgb(32, 37, 48);
            }
        }

        private static M3MenuColorTable BuildColorTable(int theme)
        {
            Color bg, border, hover, sep;
            ResolvePalette(theme, out bg, out border, out hover, out sep);
            return new M3MenuColorTable(bg, border, hover, sep);
        }

        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {
            using (var b = new SolidBrush(_bg))
                e.Graphics.FillRectangle(b, e.AffectedBounds);
        }

        protected override void OnRenderImageMargin(ToolStripRenderEventArgs e)
        {
            // Flat modern background — no legacy WinForms side strip
        }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            var r = new Rectangle(0, 0, e.AffectedBounds.Width - 1, e.AffectedBounds.Height - 1);
            using (var p = new Pen(_border, 1f))
                e.Graphics.DrawRectangle(p, r);
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            int y = e.Item.Height / 2;
            using (var p = new Pen(_sep, 1f))
                e.Graphics.DrawLine(p, 10, y, e.Item.Width - 10, y);
        }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            if (!e.Item.Enabled) return;
            if (!e.Item.Selected && !e.Item.Pressed) return;

            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var r = new Rectangle(5, 1, e.Item.Width - 10, e.Item.Height - 2);
            bool isDanger = string.Equals(e.Item.Tag as string, "danger", StringComparison.Ordinal);
            var mi = e.Item as ToolStripMenuItem;
            Color fill = isDanger
                ? Color.FromArgb(62, 24, 30)
                : (mi != null && mi.Checked ? M3.Blend(_hover, _accent, 0.14f) : _hover);

            using (var path = M3.RoundedRect(r, 6))
            using (var b = new SolidBrush(fill))
                g.FillPath(b, path);
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            bool isDanger = string.Equals(e.Item.Tag as string, "danger", StringComparison.Ordinal);
            if (!e.Item.Enabled)
                e.TextColor = _textMuted;
            else if (isDanger)
                e.TextColor = e.Item.Selected ? Color.FromArgb(252, 165, 165) : Color.FromArgb(239, 130, 130);
            else
                e.TextColor = e.Item.Selected ? Color.White : _textPrimary;

            base.OnRenderItemText(e);
        }

        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Color col = e.Item != null && e.Item.Selected ? Color.White : _textMuted;
            int cx = e.ArrowRectangle.X + e.ArrowRectangle.Width / 2;
            int cy = e.ArrowRectangle.Y + e.ArrowRectangle.Height / 2;
            using (var pen = new Pen(col, 1.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
            {
                g.DrawLines(pen, new[]
                {
                    new Point(cx - 2, cy - 4),
                    new Point(cx + 2, cy),
                    new Point(cx - 2, cy + 4)
                });
            }
        }

        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int size = 15;
            int x = e.ImageRectangle.X + (e.ImageRectangle.Width - size) / 2;
            int y = e.ImageRectangle.Y + (e.ImageRectangle.Height - size) / 2;
            var r = new Rectangle(x, y, size, size);

            using (var p = M3.RoundedRect(r, 4))
            using (var b = new SolidBrush(_accent))
                g.FillPath(b, p);

            // Contrast dark checkmark over bright accent
            double lum = 0.299 * _accent.R + 0.587 * _accent.G + 0.114 * _accent.B;
            Color tickCol = lum > 140 ? Color.FromArgb(11, 14, 19) : Color.White;
            using (var pen = new Pen(tickCol, 1.8f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
            {
                g.DrawLines(pen, new[]
                {
                    new PointF(r.X + 3.5f, r.Y + 7.5f),
                    new PointF(r.X + 6.4f, r.Y + 10.4f),
                    new PointF(r.X + 11.4f, r.Y + 4.8f)
                });
            }
        }
    }
}
