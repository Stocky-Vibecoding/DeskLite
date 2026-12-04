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
        public override Color MenuBorder { get { return M3.BorderLight; } }
        public override Color MenuItemBorder { get { return Color.Transparent; } }
        public override Color MenuItemSelected { get { return M3.PrimaryContainer; } }
        public override Color ToolStripDropDownBackground { get { return M3.CardElevated; } }
        public override Color ImageMarginGradientBegin { get { return M3.CardElevated; } }
        public override Color ImageMarginGradientMiddle { get { return M3.CardElevated; } }
        public override Color ImageMarginGradientEnd { get { return M3.CardElevated; } }
        public override Color SeparatorDark { get { return M3.Border; } }
        public override Color SeparatorLight { get { return M3.Border; } }
        public override Color CheckBackground { get { return M3.PrimaryContainer; } }
        public override Color CheckSelectedBackground { get { return M3.PrimaryContainer; } }
    }

    public class M3MenuRenderer : ToolStripProfessionalRenderer
    {
        public M3MenuRenderer() : base(new M3MenuColorTable())
        {
            RoundedEdges = false;
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Enabled ? (e.Item.Selected ? Color.White : M3.TextPrimary) : M3.TextMuted;
            base.OnRenderItemText(e);
        }

        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var r = new Rectangle(e.ImageRectangle.X + 2, e.ImageRectangle.Y + 2, 16, 16);
            using (var p = M3.RoundedRect(r, 5))
            using (var b = new SolidBrush(M3.Primary))
                g.FillPath(b, p);
            using (var pen = new Pen(Color.FromArgb(12, 18, 28), 1.8f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            {
                g.DrawLine(pen, r.X + 4, r.Y + 8, r.X + 7, r.Y + 11);
                g.DrawLine(pen, r.X + 7, r.Y + 11, r.X + 12, r.Y + 5);
            }
        }
    }
}
