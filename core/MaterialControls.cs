using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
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

    public class DoubleBufferedPanel : Panel
    {
        public DoubleBufferedPanel()
        {
            DoubleBuffered = true;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
            UpdateStyles();
        }
    }

    public class M3Card : Panel
    {
        public int CornerRadius = 14;
        public Color CardFill = M3.Card;
        public Color CardBorderColor = M3.Border;
        public string HeaderTitle;
        public Color HeaderAccent = M3.Primary;

        public M3Card()
        {
            DoubleBuffered = true;
            BackColor = M3.Card;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

            Color parentBg = Parent != null ? Parent.BackColor : M3.Surface;
            g.Clear(parentBg);

            var rect = new Rectangle(0, 0, Width - 1, Height - 1);
            using (var path = M3.RoundedRect(rect, CornerRadius))
            using (var fill = new SolidBrush(CardFill))
            using (var pen = new Pen(CardBorderColor, 1f))
            {
                g.FillPath(fill, path);
                g.DrawPath(pen, path);
            }

            if (!string.IsNullOrEmpty(HeaderTitle))
            {
                TextRenderer.DrawText(g, HeaderTitle, M3.FontSection,
                    new Rectangle(16, 10, Width - 32, 22), HeaderAccent,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            }
        }
    }

    public enum M3ButtonStyle
    {
        Tonal,
        Filled,
        Success,
        Danger,
        Outlined
    }

    public class M3Button : Control
    {
        private bool _hover;
        private bool _pressed;
        public M3ButtonStyle Style = M3ButtonStyle.Tonal;
        public int CornerRadius = 10;
        public Color CustomFill = Color.Empty;

        public M3Button()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            Cursor = Cursors.Hand;
            Font = M3.FontBodyBold;
            Size = new Size(120, 32);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

            Color parentBg = Parent != null ? Parent.BackColor : M3.Card;
            g.Clear(parentBg);

            Color fill, fg, border = Color.Transparent;
            switch (Style)
            {
                case M3ButtonStyle.Filled:
                    fill = CustomFill.IsEmpty ? M3.Primary : CustomFill;
                    fg = Color.FromArgb(10, 16, 26);
                    break;
                case M3ButtonStyle.Success:
                    fill = CustomFill.IsEmpty ? Color.FromArgb(22, 163, 74) : CustomFill;
                    fg = Color.White;
                    break;
                case M3ButtonStyle.Danger:
                    fill = CustomFill.IsEmpty ? Color.FromArgb(153, 38, 48) : CustomFill;
                    fg = Color.White;
                    break;
                case M3ButtonStyle.Outlined:
                    fill = _hover ? M3.CardElevated : Color.Transparent;
                    fg = M3.TextPrimary;
                    border = M3.BorderLight;
                    break;
                case M3ButtonStyle.Tonal:
                default:
                    fill = CustomFill.IsEmpty ? M3.FieldBg : CustomFill;
                    fg = M3.TextPrimary;
                    border = M3.Border;
                    break;
            }

            if (!Enabled)
            {
                fill = M3.Blend(fill, M3.Card, 0.55f);
                fg = M3.TextMuted;
            }
            else if (_pressed)
            {
                fill = M3.Blend(fill, Color.Black, 0.16f);
            }
            else if (_hover)
            {
                fill = M3.Blend(fill, Color.White, 0.10f);
            }

            var r = new Rectangle(0, 0, Width - 1, Height - 1);
            using (var path = M3.RoundedRect(r, CornerRadius))
            {
                if (fill != Color.Transparent)
                {
                    using (var b = new SolidBrush(fill)) g.FillPath(b, path);
                }
                if (border != Color.Transparent)
                {
                    using (var p = new Pen(border, 1f)) g.DrawPath(p, path);
                }
            }

            TextRenderer.DrawText(g, Text ?? "", Font, new Rectangle(4, 0, Width - 8, Height), fg,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; _pressed = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left) { _pressed = true; Invalidate(); } base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { _pressed = false; Invalidate(); base.OnMouseUp(e); }
    }

    public class M3Switch : Control
    {
        private bool _checked;
        private bool _hover;
        private float _anim;
        private readonly Timer _animTimer;
        public string Subtitle;
        public Color ActiveColor = M3.Primary;
        public bool SwitchOnRight = true;
        public event EventHandler CheckedChanged;

        public bool Checked
        {
            get { return _checked; }
            set
            {
                if (_checked == value) return;
                _checked = value;
                if (!IsHandleCreated) { _anim = _checked ? 1f : 0f; }
                else { _animTimer.Start(); }
                Invalidate();
                var cb = CheckedChanged;
                if (cb != null) cb(this, EventArgs.Empty);
            }
        }

        public M3Switch()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            Cursor = Cursors.Hand;
            Font = M3.FontBody;
            Size = new Size(460, 28);
            _animTimer = new Timer { Interval = 14 };
            _animTimer.Tick += (s, e) =>
            {
                float target = _checked ? 1f : 0f;
                float diff = target - _anim;
                if (Math.Abs(diff) < 0.04f)
                {
                    _anim = target;
                    _animTimer.Stop();
                }
                else
                {
                    _anim += diff * 0.34f;
                }
                Invalidate();
            };
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && _animTimer != null) _animTimer.Dispose();
            base.Dispose(disposing);
        }

        protected override void OnClick(EventArgs e)
        {
            if (Enabled) Checked = !Checked;
            base.OnClick(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

            Color bg = Parent != null ? Parent.BackColor : M3.Card;
            g.Clear(bg);

            int tw = 40, th = 22;
            int tx = SwitchOnRight ? (Width - tw - 2) : 0;
            int ty = (Height - th) / 2;

            Color trackOff = _hover ? Color.FromArgb(52, 65, 92) : Color.FromArgb(42, 53, 76);
            Color trackCol = M3.Blend(trackOff, ActiveColor, _anim);
            if (!Enabled) trackCol = M3.Blend(trackCol, M3.Card, 0.5f);

            var trackRect = new Rectangle(tx, ty, tw, th);
            using (var path = M3.RoundedRect(trackRect, th / 2))
            using (var br = new SolidBrush(trackCol))
                g.FillPath(br, path);

            if (_anim < 0.5f)
            {
                using (var path = M3.RoundedRect(trackRect, th / 2))
                using (var pen = new Pen(M3.BorderLight, 1f))
                    g.DrawPath(pen, path);
            }

            int knobSize = (int)Math.Round(14 + 2 * _anim);
            float kx = tx + 4 + _anim * (tw - knobSize - 8);
            float ky = ty + (th - knobSize) / 2f;
            Color knobCol = _anim > 0.5f ? Color.FromArgb(12, 18, 28) : Color.FromArgb(203, 213, 225);
            if (!Enabled) knobCol = M3.TextMuted;
            using (var kb = new SolidBrush(knobCol))
                g.FillEllipse(kb, kx, ky, knobSize, knobSize);

            int textX = SwitchOnRight ? 0 : (tw + 10);
            int textW = Math.Max(10, Width - tw - 12);
            Color titleCol = Enabled ? (_hover ? Color.White : M3.TextPrimary) : M3.TextMuted;

            if (string.IsNullOrEmpty(Subtitle))
            {
                TextRenderer.DrawText(g, Text ?? "", Font, new Rectangle(textX, 0, textW, Height), titleCol,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            }
            else
            {
                TextRenderer.DrawText(g, Text ?? "", M3.FontBodyBold, new Rectangle(textX, 1, textW, Height / 2), titleCol,
                    TextFormatFlags.Left | TextFormatFlags.Bottom | TextFormatFlags.EndEllipsis);
                TextRenderer.DrawText(g, Subtitle, M3.FontCaption, new Rectangle(textX, Height / 2 + 1, textW, Height / 2 - 1), M3.TextSecondary,
                    TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.EndEllipsis);
            }
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }
    }

    public class M3Segmented : Control
    {
        private string[] _items = new string[0];
        private int _selectedIndex;
        private int _hoverIndex = -1;
        public Color ActiveFill = M3.PrimaryContainer;
        public Color ActiveBorder = M3.Primary;
        public event EventHandler SelectedIndexChanged;

        public string[] Items
        {
            get { return _items; }
            set { _items = value ?? new string[0]; Invalidate(); }
        }

        public int SelectedIndex
        {
            get { return _selectedIndex; }
            set
            {
                int c = _items.Length > 0 ? Math.Max(0, Math.Min(_items.Length - 1, value)) : 0;
                if (c != _selectedIndex)
                {
                    _selectedIndex = c;
                    Invalidate();
                    var cb = SelectedIndexChanged;
                    if (cb != null) cb(this, EventArgs.Empty);
                }
            }
        }

        public M3Segmented()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            Cursor = Cursors.Hand;
            Font = M3.FontSmallBold;
            Size = new Size(300, 30);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            g.Clear(Parent != null ? Parent.BackColor : M3.Card);

            var outer = new Rectangle(0, 0, Width - 1, Height - 1);
            using (var p = M3.RoundedRect(outer, 10))
            using (var b = new SolidBrush(M3.FieldBg))
            using (var pen = new Pen(M3.Border, 1f))
            {
                g.FillPath(b, p);
                g.DrawPath(pen, p);
            }

            if (_items.Length == 0) return;
            float segW = (Width - 6f) / _items.Length;
            for (int i = 0; i < _items.Length; i++)
            {
                var r = new Rectangle((int)Math.Round(3 + i * segW), 3, (int)Math.Round(segW), Height - 6);
                bool sel = (i == _selectedIndex);
                bool hov = (i == _hoverIndex && !sel);
                if (sel)
                {
                    using (var sp = M3.RoundedRect(r, 8))
                    using (var sb = new SolidBrush(ActiveFill))
                    using (var spen = new Pen(ActiveBorder, 1f))
                    {
                        g.FillPath(sb, sp);
                        g.DrawPath(spen, sp);
                    }
                }
                else if (hov)
                {
                    using (var sp = M3.RoundedRect(r, 8))
                    using (var sb = new SolidBrush(Color.FromArgb(40, 52, 74)))
                        g.FillPath(sb, sp);
                }

                Color fg = sel ? M3.TextPrimary : (hov ? M3.TextPrimary : M3.TextSecondary);
                TextRenderer.DrawText(g, _items[i], sel ? M3.FontSmallBold : M3.FontSmall, r, fg,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            }
        }

        private int HitIndex(int x)
        {
            if (_items.Length == 0) return -1;
            int idx = (int)((x - 3) / Math.Max(1f, (Width - 6f) / _items.Length));
            return Math.Max(0, Math.Min(_items.Length - 1, idx));
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            int idx = HitIndex(e.X);
            if (idx != _hoverIndex) { _hoverIndex = idx; Invalidate(); }
            base.OnMouseMove(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            _hoverIndex = -1;
            Invalidate();
            base.OnMouseLeave(e);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left && Enabled)
            {
                int idx = HitIndex(e.X);
                if (idx >= 0) SelectedIndex = idx;
            }
            base.OnMouseDown(e);
        }
    }

    public class M3Slider : Control
    {
        private int _min, _max = 100, _val;
        private bool _dragging, _hover;
        public Color ActiveColor = M3.Primary;
        public event EventHandler ValueChanged;

        public int Minimum { get { return _min; } set { _min = value; Invalidate(); } }
        public int Maximum { get { return _max; } set { _max = value; Invalidate(); } }
        public int Value
        {
            get { return _val; }
            set
            {
                int c = Math.Max(_min, Math.Min(_max, value));
                if (c != _val)
                {
                    _val = c;
                    Invalidate();
                    var cb = ValueChanged;
                    if (cb != null) cb(this, EventArgs.Empty);
                }
            }
        }

        public M3Slider()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            Cursor = Cursors.Hand;
            Height = 22;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Parent != null ? Parent.BackColor : M3.Card);

            int pad = 9;
            int trackW = Math.Max(10, Width - pad * 2);
            int cy = Height / 2;
            float frac = (_max > _min) ? (float)(_val - _min) / (_max - _min) : 0f;
            int fillW = (int)Math.Round(trackW * frac);

            using (var tp = M3.RoundedRect(new Rectangle(pad, cy - 3, trackW, 6), 3))
            using (var tb = new SolidBrush(Color.FromArgb(40, 51, 74)))
                g.FillPath(tb, tp);

            if (fillW > 2)
            {
                using (var fp = M3.RoundedRect(new Rectangle(pad, cy - 3, fillW, 6), 3))
                using (var fb = new SolidBrush(ActiveColor))
                    g.FillPath(fb, fp);
            }

            int r = _dragging ? 7 : (_hover ? 6 : 5);
            int kx = pad + fillW;
            if (_dragging || _hover)
            {
                using (var glow = new SolidBrush(Color.FromArgb(45, ActiveColor)))
                    g.FillEllipse(glow, kx - r - 4, cy - r - 4, (r + 4) * 2, (r + 4) * 2);
            }
            using (var kb = new SolidBrush(Color.White))
                g.FillEllipse(kb, kx - r, cy - r, r * 2, r * 2);
            using (var kp = new Pen(ActiveColor, 2f))
                g.DrawEllipse(kp, kx - r, cy - r, r * 2, r * 2);
        }

        private void UpdateFromX(int x)
        {
            int pad = 9;
            int trackW = Math.Max(10, Width - pad * 2);
            float frac = Math.Max(0f, Math.Min(1f, (float)(x - pad) / trackW));
            Value = _min + (int)Math.Round(frac * (_max - _min));
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left) { _dragging = true; Capture = true; UpdateFromX(e.X); Invalidate(); }
            base.OnMouseDown(e);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (_dragging) UpdateFromX(e.X);
            base.OnMouseMove(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (_dragging) { _dragging = false; Capture = false; Invalidate(); }
            base.OnMouseUp(e);
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }
    }

    public class M3ProgressBar : Control
    {
        private float _progress;
        public Color FillColor = M3.Primary;
        public Color TrackColor = Color.FromArgb(34, 43, 62);

        public float Progress
        {
            get { return _progress; }
            set
            {
                float c = Math.Max(0f, Math.Min(1f, value));
                if (Math.Abs(c - _progress) > 0.004f)
                {
                    _progress = c;
                    Invalidate();
                }
            }
        }

        public M3ProgressBar()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            Height = 8;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Parent != null ? Parent.BackColor : M3.Card);

            int rad = Math.Max(2, Height / 2);
            using (var tp = M3.RoundedRect(new Rectangle(0, 0, Width - 1, Height - 1), rad))
            using (var tb = new SolidBrush(TrackColor))
                g.FillPath(tb, tp);

            int fw = (int)Math.Round((Width - 1) * _progress);
            if (fw >= 4)
            {
                using (var fp = M3.RoundedRect(new Rectangle(0, 0, fw, Height - 1), rad))
                using (var fb = new SolidBrush(FillColor))
                    g.FillPath(fb, fp);
            }
        }
    }

    public class M3ComboItemList
    {
        private readonly List<object> _list = new List<object>();
        private readonly Action _onChanged;

        public M3ComboItemList(Action onChanged)
        {
            _onChanged = onChanged;
        }

        public int Count { get { return _list.Count; } }

        public object this[int index]
        {
            get { return _list[index]; }
            set { _list[index] = value; if (_onChanged != null) _onChanged(); }
        }

        public void Add(object item)
        {
            _list.Add(item);
            if (_onChanged != null) _onChanged();
        }

        public void AddRange(object[] items)
        {
            if (items != null) _list.AddRange(items);
            if (_onChanged != null) _onChanged();
        }

        public void Clear()
        {
            _list.Clear();
            if (_onChanged != null) _onChanged();
        }

        public List<string> ToStrings()
        {
            var res = new List<string>(_list.Count);
            for (int i = 0; i < _list.Count; i++)
                res.Add(_list[i] != null ? _list[i].ToString() : "");
            return res;
        }
    }

    public class M3ComboBox : Control
    {
        private readonly M3ComboItemList _items;
        private int _selectedIndex = -1;
        private bool _hover;
        private M3DropdownPopup _popup;
        private int _lastClosedTick;

        public event EventHandler SelectedIndexChanged;

        public M3ComboItemList Items { get { return _items; } }

        public bool DroppedDown
        {
            get { return _popup != null && !_popup.IsDisposed && _popup.Visible; }
        }

        public int SelectedIndex
        {
            get { return _selectedIndex; }
            set
            {
                int clamped = (_items.Count == 0) ? -1 : Math.Max(0, Math.Min(_items.Count - 1, value));
                if (clamped != _selectedIndex)
                {
                    _selectedIndex = clamped;
                    Invalidate();
                    var cb = SelectedIndexChanged;
                    if (cb != null) cb(this, EventArgs.Empty);
                }
                else
                {
                    Invalidate();
                }
            }
        }

        public M3ComboBox()
        {
            _items = new M3ComboItemList(OnItemsModified);
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            Cursor = Cursors.Hand;
            Font = M3.FontBody;
            Size = new Size(220, 30);
        }

        private void OnItemsModified()
        {
            if (_items.Count == 0) _selectedIndex = -1;
            else if (_selectedIndex >= _items.Count) _selectedIndex = _items.Count - 1;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

            Color parentBg = Parent != null ? Parent.BackColor : M3.Card;
            g.Clear(parentBg);

            bool open = DroppedDown;
            Color fill = !Enabled
                ? M3.Blend(M3.FieldBg, M3.Card, 0.5f)
                : (open ? Color.FromArgb(34, 44, 65) : (_hover ? Color.FromArgb(35, 45, 66) : M3.FieldBg));
            Color border = !Enabled
                ? M3.Border
                : (open ? M3.Primary : (_hover ? M3.Blend(M3.BorderLight, M3.Primary, 0.4f) : M3.BorderLight));

            var rect = new Rectangle(0, 0, Width - 1, Height - 1);
            using (var path = M3.RoundedRect(rect, 10))
            using (var br = new SolidBrush(fill))
            using (var pen = new Pen(border, open ? 1.4f : 1f))
            {
                g.FillPath(br, path);
                g.DrawPath(pen, path);
            }

            string text = (_selectedIndex >= 0 && _selectedIndex < _items.Count && _items[_selectedIndex] != null)
                ? _items[_selectedIndex].ToString()
                : "";
            Color fg = Enabled ? M3.TextPrimary : M3.TextMuted;
            var textRect = new Rectangle(11, 0, Math.Max(10, Width - 36), Height);
            TextRenderer.DrawText(g, text, Font, textRect, fg,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);

            // Clean Material 3 vector chevron
            float cx = Width - 17f;
            float cy = Height / 2f;
            Color chevCol = !Enabled ? M3.TextMuted : (open ? M3.Primary : (_hover ? M3.TextPrimary : M3.TextSecondary));
            using (var pen = new Pen(chevCol, 1.7f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
            {
                if (open)
                {
                    g.DrawLine(pen, cx - 4f, cy + 2f, cx, cy - 2.2f);
                    g.DrawLine(pen, cx, cy - 2.2f, cx + 4f, cy + 2f);
                }
                else
                {
                    g.DrawLine(pen, cx - 4f, cy - 2f, cx, cy + 2.2f);
                    g.DrawLine(pen, cx, cy + 2.2f, cx + 4f, cy - 2f);
                }
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left && Enabled && _items.Count > 0)
            {
                if (DroppedDown)
                {
                    ClosePopup();
                }
                else if (unchecked(Environment.TickCount - _lastClosedTick) > 180)
                {
                    OpenPopup();
                }
            }
            base.OnMouseDown(e);
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }

        private void OpenPopup()
        {
            ClosePopup();
            var list = _items.ToStrings();
            if (list.Count == 0) return;

            _popup = new M3DropdownPopup(list, _selectedIndex, Width, Font, idx =>
            {
                SelectedIndex = idx;
                ClosePopup();
            }, () =>
            {
                _lastClosedTick = Environment.TickCount;
                _popup = null;
                Invalidate();
            });

            Point screenPt = PointToScreen(new Point(0, Height + 4));
            Rectangle wa = Screen.FromControl(this).WorkingArea;
            if (screenPt.Y + _popup.Height > wa.Bottom - 8)
            {
                screenPt.Y = PointToScreen(new Point(0, 0)).Y - _popup.Height - 4;
            }
            if (screenPt.X + _popup.Width > wa.Right - 8)
                screenPt.X = wa.Right - _popup.Width - 8;
            if (screenPt.X < wa.Left + 8)
                screenPt.X = wa.Left + 8;

            _popup.Location = screenPt;
            _popup.Show(FindForm());
            Invalidate();
        }

        private void ClosePopup()
        {
            if (_popup != null && !_popup.IsDisposed)
            {
                var p = _popup;
                _popup = null;
                try { p.Close(); p.Dispose(); } catch { }
            }
            Invalidate();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) ClosePopup();
            base.Dispose(disposing);
        }
    }

    internal class M3DropdownPopup : Form
    {
        private readonly List<string> _items;
        private readonly int _selectedIndex;
        private readonly Action<int> _onPick;
        private readonly Action _onClosed;
        private readonly Font _font;
        private int _hoverIndex = -1;
        private int _scrollOffset;
        private readonly int _maxVisible = 9;
        private const int ITEM_H = 32;
        private const int PAD = 6;
        private bool _draggingThumb;
        private int _dragStartY;
        private int _dragStartScroll;

        public M3DropdownPopup(List<string> items, int selectedIndex, int width, Font font, Action<int> onPick, Action onClosed)
        {
            _items = items;
            _selectedIndex = selectedIndex;
            _font = font ?? M3.FontBody;
            _onPick = onPick;
            _onClosed = onClosed;

            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            DoubleBuffered = true;
            BackColor = M3.CardElevated;
            KeyPreview = true;

            int visCount = Math.Min(_maxVisible, Math.Max(1, _items.Count));
            int h = visCount * ITEM_H + PAD * 2;
            ClientSize = new Size(Math.Max(140, width), h);

            if (_selectedIndex >= visCount)
            {
                _scrollOffset = Math.Min(MaxScroll(), _selectedIndex - visCount / 2);
            }
        }

        private int MaxScroll()
        {
            return Math.Max(0, _items.Count - _maxVisible);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            NativeMethods.ApplyDarkTitleBar(Handle);
        }

        protected override void OnDeactivate(EventArgs e)
        {
            base.OnDeactivate(e);
            Close();
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            base.OnFormClosed(e);
            var cb = _onClosed;
            if (cb != null) cb();
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape)
            {
                Close();
                e.Handled = true;
            }
            else if (e.KeyCode == Keys.Down)
            {
                int next = Math.Min(_items.Count - 1, (_hoverIndex < 0 ? _selectedIndex : _hoverIndex) + 1);
                _hoverIndex = next;
                EnsureVisible(_hoverIndex);
                Invalidate();
                e.Handled = true;
            }
            else if (e.KeyCode == Keys.Up)
            {
                int prev = Math.Max(0, (_hoverIndex < 0 ? _selectedIndex : _hoverIndex) - 1);
                _hoverIndex = prev;
                EnsureVisible(_hoverIndex);
                Invalidate();
                e.Handled = true;
            }
            else if (e.KeyCode == Keys.Enter)
            {
                int pick = _hoverIndex >= 0 ? _hoverIndex : _selectedIndex;
                if (pick >= 0 && pick < _items.Count && _onPick != null)
                    _onPick(pick);
                e.Handled = true;
            }
            base.OnKeyDown(e);
        }

        private void EnsureVisible(int idx)
        {
            if (idx < _scrollOffset) _scrollOffset = idx;
            else if (idx >= _scrollOffset + _maxVisible) _scrollOffset = idx - _maxVisible + 1;
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            int maxS = MaxScroll();
            if (maxS > 0)
            {
                int step = e.Delta > 0 ? -2 : 2;
                int next = Math.Max(0, Math.Min(maxS, _scrollOffset + step));
                if (next != _scrollOffset)
                {
                    _scrollOffset = next;
                    Invalidate();
                }
            }
            base.OnMouseWheel(e);
        }

        private Rectangle GetThumbRect()
        {
            int maxS = MaxScroll();
            if (maxS <= 0) return Rectangle.Empty;
            int trackH = Height - PAD * 2;
            int thumbH = Math.Max(26, (int)(trackH * ((float)_maxVisible / _items.Count)));
            int thumbY = PAD + (int)((trackH - thumbH) * ((float)_scrollOffset / maxS));
            return new Rectangle(Width - 9, thumbY, 5, thumbH);
        }

        private int HitTestItem(Point pt)
        {
            if (MaxScroll() > 0 && pt.X >= Width - 14) return -1;
            int relY = pt.Y - PAD;
            if (relY < 0) return -1;
            int idx = _scrollOffset + (relY / ITEM_H);
            if (idx < 0 || idx >= _items.Count) return -1;
            if (idx >= _scrollOffset + _maxVisible) return -1;
            return idx;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (_draggingThumb)
            {
                int maxS = MaxScroll();
                if (maxS > 0)
                {
                    int trackH = Height - PAD * 2;
                    int thumbH = Math.Max(26, (int)(trackH * ((float)_maxVisible / _items.Count)));
                    int avail = Math.Max(1, trackH - thumbH);
                    int delta = e.Y - _dragStartY;
                    int next = _dragStartScroll + (int)Math.Round(delta * ((float)maxS / avail));
                    next = Math.Max(0, Math.Min(maxS, next));
                    if (next != _scrollOffset) { _scrollOffset = next; Invalidate(); }
                }
                return;
            }
            int idx = HitTestItem(e.Location);
            if (idx != _hoverIndex)
            {
                _hoverIndex = idx;
                Cursor = idx >= 0 ? Cursors.Hand : Cursors.Default;
                Invalidate();
            }
            base.OnMouseMove(e);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                var thumb = GetThumbRect();
                if (!thumb.IsEmpty && e.X >= Width - 14)
                {
                    _draggingThumb = true;
                    _dragStartY = e.Y;
                    _dragStartScroll = _scrollOffset;
                    Capture = true;
                    return;
                }
                int idx = HitTestItem(e.Location);
                if (idx >= 0 && _onPick != null)
                {
                    _onPick(idx);
                    return;
                }
            }
            base.OnMouseDown(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (_draggingThumb)
            {
                _draggingThumb = false;
                Capture = false;
            }
            base.OnMouseUp(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            g.Clear(M3.CardElevated);

            using (var borderPen = new Pen(M3.BorderLight, 1f))
                g.DrawRectangle(borderPen, 0, 0, Width - 1, Height - 1);

            bool hasScroll = MaxScroll() > 0;
            int rowW = Width - PAD * 2 - (hasScroll ? 10 : 0);
            int visCount = Math.Min(_maxVisible, _items.Count - _scrollOffset);

            for (int i = 0; i < visCount; i++)
            {
                int idx = _scrollOffset + i;
                bool sel = (idx == _selectedIndex);
                bool hov = (idx == _hoverIndex);
                var rowRect = new Rectangle(PAD, PAD + i * ITEM_H + 1, rowW, ITEM_H - 2);

                if (sel)
                {
                    using (var p = M3.RoundedRect(rowRect, 8))
                    using (var b = new SolidBrush(M3.PrimaryContainer))
                        g.FillPath(b, p);
                }
                else if (hov)
                {
                    using (var p = M3.RoundedRect(rowRect, 8))
                    using (var b = new SolidBrush(Color.FromArgb(40, 51, 74)))
                        g.FillPath(b, p);
                }

                Color fg = sel ? M3.Primary : (hov ? Color.White : M3.TextPrimary);
                var tr = new Rectangle(rowRect.X + 10, rowRect.Y, rowRect.Width - (sel ? 30 : 14), rowRect.Height);
                TextRenderer.DrawText(g, _items[idx], sel ? M3.FontBodyBold : _font, tr, fg,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);

                if (sel)
                {
                    int cx = rowRect.Right - 17;
                    int cy = rowRect.Y + rowRect.Height / 2;
                    using (var pen = new Pen(M3.Primary, 1.8f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                    {
                        g.DrawLine(pen, cx - 3, cy, cx - 0.5f, cy + 3);
                        g.DrawLine(pen, cx - 0.5f, cy + 3, cx + 4.5f, cy - 3);
                    }
                }
            }

            if (hasScroll)
            {
                var thumb = GetThumbRect();
                using (var tp = M3.RoundedRect(thumb, 3))
                using (var tb = new SolidBrush(_draggingThumb ? M3.Primary : Color.FromArgb(72, 88, 118)))
                    g.FillPath(tb, tp);
            }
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

    public enum M3NavIcon
    {
        VpnShield,
        StyleDesktop,
        AioScreen,
        VoiceMic,
        LsfgSpark
    }

    public class M3NavItem : Control
    {
        private bool _active;
        private bool _hover;
        public M3NavIcon IconType;
        public Color DotColor = Color.Transparent;

        public bool Active
        {
            get { return _active; }
            set { if (_active != value) { _active = value; Invalidate(); } }
        }

        public M3NavItem()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            Cursor = Cursors.Hand;
            Size = new Size(156, 40);
            Font = M3.FontBodyBold;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            g.Clear(Parent != null ? Parent.BackColor : M3.NavBg);

            var pill = new Rectangle(2, 2, Width - 5, Height - 5);
            if (_active)
            {
                using (var p = M3.RoundedRect(pill, 12))
                using (var b = new SolidBrush(M3.PrimaryContainer))
                    g.FillPath(b, p);
                using (var ind = new SolidBrush(M3.Primary))
                    g.FillRectangle(ind, 2, 11, 3, Height - 22);
            }
            else if (_hover)
            {
                using (var p = M3.RoundedRect(pill, 12))
                using (var b = new SolidBrush(Color.FromArgb(24, 32, 48)))
                    g.FillPath(b, p);
            }

            Color icCol = _active ? M3.Primary : (_hover ? M3.TextPrimary : M3.TextSecondary);
            DrawVectorIcon(g, IconType, 16, (Height - 16) / 2, icCol);

            Color fg = _active ? Color.White : (_hover ? M3.TextPrimary : M3.TextSecondary);
            TextRenderer.DrawText(g, Text ?? "", _active ? M3.FontBodyBold : M3.FontBody,
                new Rectangle(40, 0, Width - 58, Height), fg,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);

            if (DotColor != Color.Transparent)
            {
                using (var db = new SolidBrush(DotColor))
                    g.FillEllipse(db, Width - 18, (Height - 7) / 2, 7, 7);
            }
        }

        private static void DrawVectorIcon(Graphics g, M3NavIcon kind, int x, int y, Color col)
        {
            using (var pen = new Pen(col, 1.7f) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round })
            {
                switch (kind)
                {
                    case M3NavIcon.VpnShield:
                        g.DrawPolygon(pen, new[]
                        {
                            new Point(x + 8, y + 1),
                            new Point(x + 14, y + 4),
                            new Point(x + 13, y + 10),
                            new Point(x + 8, y + 15),
                            new Point(x + 3, y + 10),
                            new Point(x + 2, y + 4)
                        });
                        g.DrawLine(pen, x + 5, y + 8, x + 7, y + 10);
                        g.DrawLine(pen, x + 7, y + 10, x + 11, y + 6);
                        break;

                    case M3NavIcon.StyleDesktop:
                        g.DrawRectangle(pen, x + 1, y + 2, 14, 10);
                        g.DrawLine(pen, x + 5, y + 15, x + 11, y + 15);
                        g.DrawLine(pen, x + 8, y + 12, x + 8, y + 15);
                        break;

                    case M3NavIcon.AioScreen:
                        g.DrawEllipse(pen, x + 1, y + 1, 14, 14);
                        g.DrawEllipse(pen, x + 5, y + 5, 6, 6);
                        break;

                    case M3NavIcon.VoiceMic:
                        g.DrawRectangle(pen, x + 5, y + 1, 6, 8);
                        g.DrawArc(pen, x + 2, y + 4, 12, 8, 0, 180);
                        g.DrawLine(pen, x + 8, y + 12, x + 8, y + 15);
                        g.DrawLine(pen, x + 5, y + 15, x + 11, y + 15);
                        break;

                    case M3NavIcon.LsfgSpark:
                        g.DrawPolygon(pen, new[]
                        {
                            new Point(x + 9, y + 1),
                            new Point(x + 3, y + 9),
                            new Point(x + 8, y + 9),
                            new Point(x + 7, y + 15),
                            new Point(x + 13, y + 7),
                            new Point(x + 8, y + 7)
                        });
                        break;
                }
            }
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }
    }

    public class M3TextBox : Panel
    {
        private readonly TextBox _inner;
        private bool _focused;

        public override string Text
        {
            get { return _inner.Text; }
            set { _inner.Text = value ?? ""; }
        }

        public bool ReadOnly
        {
            get { return _inner.ReadOnly; }
            set { _inner.ReadOnly = value; }
        }

        public new event EventHandler TextChanged
        {
            add { _inner.TextChanged += value; }
            remove { _inner.TextChanged -= value; }
        }

        public M3TextBox()
        {
            DoubleBuffered = true;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            Size = new Size(300, 32);
            Padding = new Padding(10, 6, 10, 5);
            BackColor = M3.FieldBg;

            _inner = new TextBox
            {
                BorderStyle = BorderStyle.None,
                BackColor = M3.FieldBg,
                ForeColor = M3.TextPrimary,
                Font = M3.FontBody,
                Dock = DockStyle.Fill
            };
            _inner.GotFocus += (s, e) => { _focused = true; Invalidate(); };
            _inner.LostFocus += (s, e) => { _focused = false; Invalidate(); };
            Controls.Add(_inner);
        }

        protected override void OnClick(EventArgs e)
        {
            _inner.Focus();
            base.OnClick(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Parent != null ? Parent.BackColor : M3.Card);

            var r = new Rectangle(0, 0, Width - 1, Height - 1);
            using (var path = M3.RoundedRect(r, 10))
            using (var fill = new SolidBrush(M3.FieldBg))
            using (var pen = new Pen(_focused ? M3.Primary : M3.BorderLight, _focused ? 1.5f : 1f))
            {
                g.FillPath(fill, path);
                g.DrawPath(pen, path);
            }
        }
    }
}
