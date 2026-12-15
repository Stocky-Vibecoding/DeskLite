using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace DeskLite
{
    public abstract class LayeredWidgetForm : Form
    {
        protected bool _unlocked;
        protected bool _interactiveWhenLocked;
        protected bool _alwaysOnTop;
        protected bool _isDragging;
        protected bool _isResizing;
        protected Point _dragOffset;
        protected Point _resizeStartScreen;
        protected int _resizeStartWidth;
        protected bool _isHovered;
        protected Color _frameAccent = Color.FromArgb(56, 189, 248);

        public event Action<Point> PositionCommitted;
        public event Action<float> ScaleDeltaRequested;

        protected LayeredWidgetForm(bool interactiveWhenLocked)
        {
            _interactiveWhenLocked = interactiveWhenLocked;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            TopMost = false;
            DoubleBuffered = false;
        }

        protected override bool ShowWithoutActivation { get { return !_unlocked; } }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= NativeMethods.WS_EX_LAYERED | NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE;
                if (!_unlocked && !_interactiveWhenLocked)
                    cp.ExStyle |= NativeMethods.WS_EX_TRANSPARENT;
                return cp;
            }
        }

        public void SetFrameAccent(Color c)
        {
            _frameAccent = c;
        }

        public void SetUnlocked(bool unlocked)
        {
            _unlocked = unlocked;
            UpdateClickThroughStyle();
            RenderNow();
        }

        public void SetAlwaysOnTop(bool top)
        {
            _alwaysOnTop = top;
            if (IsHandleCreated)
            {
                NativeMethods.SetWindowPos(
                    Handle,
                    _alwaysOnTop ? NativeMethods.HWND_TOPMOST : NativeMethods.HWND_BOTTOM,
                    0, 0, 0, 0,
                    NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
            }
        }

        private int _lastDesktopLayerState = -1;
        private DateTime _lastDesktopLayerSync = DateTime.MinValue;

        public void EnsureDesktopLayer(bool desktopIsForeground)
        {
            if (!IsHandleCreated || !Visible) return;
            if (_alwaysOnTop)
            {
                if (_lastDesktopLayerState != 2 || (DateTime.UtcNow - _lastDesktopLayerSync).TotalSeconds >= 2.0)
                {
                    _lastDesktopLayerState = 2;
                    _lastDesktopLayerSync = DateTime.UtcNow;
                    NativeMethods.SetWindowPos(Handle, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0,
                        NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
                }
                return;
            }
            if (_unlocked || _isDragging || _isResizing) return;

            int desired = desktopIsForeground ? 1 : 0;
            if (_lastDesktopLayerState == desired && (DateTime.UtcNow - _lastDesktopLayerSync).TotalSeconds < 2.0)
                return;

            _lastDesktopLayerState = desired;
            _lastDesktopLayerSync = DateTime.UtcNow;
            NativeMethods.SetWindowPos(
                Handle,
                desktopIsForeground ? NativeMethods.HWND_TOP : NativeMethods.HWND_BOTTOM,
                0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        }

        private void UpdateClickThroughStyle()
        {
            if (!IsHandleCreated) return;
            int ex = NativeMethods.GetWindowLong(Handle, NativeMethods.GWL_EXSTYLE);
            bool clickThrough = !_unlocked && !_interactiveWhenLocked;
            if (clickThrough) ex |= NativeMethods.WS_EX_TRANSPARENT;
            else ex &= ~NativeMethods.WS_EX_TRANSPARENT;

            if (_unlocked) ex &= ~NativeMethods.WS_EX_NOACTIVATE;
            else ex |= NativeMethods.WS_EX_NOACTIVATE;

            NativeMethods.SetWindowLong(Handle, NativeMethods.GWL_EXSTYLE, ex);
            IntPtr z = _unlocked ? NativeMethods.HWND_TOPMOST : (_alwaysOnTop ? NativeMethods.HWND_TOPMOST : NativeMethods.HWND_BOTTOM);
            NativeMethods.SetWindowPos(Handle, z, 0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_FRAMECHANGED);
        }

        private bool IsInResizeCorner(Point p)
        {
            return p.X >= Width - 22 && p.Y >= Height - 22;
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == NativeMethods.WM_MOUSEACTIVATE && !_unlocked)
            {
                m.Result = new IntPtr(NativeMethods.MA_NOACTIVATE);
                return;
            }
            if (m.Msg == NativeMethods.WM_WINDOWPOSCHANGING && !_unlocked && !_alwaysOnTop && !_isDragging && !_isResizing)
            {
                var wp = (NativeMethods.WINDOWPOS)Marshal.PtrToStructure(m.LParam, typeof(NativeMethods.WINDOWPOS));
                if (wp.hwndInsertAfter != NativeMethods.HWND_TOP)
                {
                    wp.hwndInsertAfter = NativeMethods.HWND_BOTTOM;
                    Marshal.StructureToPtr(wp, m.LParam, false);
                }
            }
            base.WndProc(ref m);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (_unlocked && e.Button == MouseButtons.Left)
            {
                if (IsInResizeCorner(e.Location))
                {
                    _isResizing = true;
                    _resizeStartScreen = PointToScreen(e.Location);
                    _resizeStartWidth = Math.Max(60, Width);
                    Capture = true;
                    Cursor = Cursors.SizeNWSE;
                }
                else
                {
                    _isDragging = true;
                    _dragOffset = e.Location;
                    Capture = true;
                    Cursor = Cursors.SizeAll;
                }
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (_isResizing)
            {
                Point cur = PointToScreen(e.Location);
                int dx = cur.X - _resizeStartScreen.X;
                int dy = cur.Y - _resizeStartScreen.Y;
                int deltaPx = (Math.Abs(dx) >= Math.Abs(dy)) ? dx : dy;
                if (Math.Abs(deltaPx) >= 8 && ScaleDeltaRequested != null)
                {
                    float step = deltaPx / (float)Math.Max(160, _resizeStartWidth);
                    _resizeStartScreen = cur;
                    ScaleDeltaRequested(step);
                }
            }
            else if (_isDragging)
            {
                Point screen = PointToScreen(e.Location);
                Location = new Point(screen.X - _dragOffset.X, screen.Y - _dragOffset.Y);
            }
            else
            {
                if (_unlocked)
                {
                    Cursor = IsInResizeCorner(e.Location) ? Cursors.SizeNWSE : Cursors.SizeAll;
                }
                else
                {
                    Cursor = _interactiveWhenLocked ? Cursors.Hand : Cursors.Default;
                }

                if (!_isHovered)
                {
                    _isHovered = true;
                    if (_unlocked || _interactiveWhenLocked) RenderNow();
                }
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (_isResizing)
            {
                _isResizing = false;
                Capture = false;
                Cursor = Cursors.Default;
            }
            else if (_isDragging)
            {
                _isDragging = false;
                Capture = false;
                Cursor = Cursors.Default;
                if (PositionCommitted != null) PositionCommitted(Location);
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_isHovered)
            {
                _isHovered = false;
                if (_unlocked || _interactiveWhenLocked) RenderNow();
            }
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (_unlocked && ScaleDeltaRequested != null)
                ScaleDeltaRequested(e.Delta > 0 ? 0.06f : -0.06f);
        }

        protected abstract Bitmap RenderBitmap();

        public void RenderNow()
        {
            if (!IsHandleCreated || IsDisposed || !Visible) return;
            using (Bitmap bmp = RenderBitmap())
            {
                if (bmp == null) return;
                if (_unlocked)
                {
                    using (Graphics g = Graphics.FromImage(bmp))
                    {
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        using (var pen = new Pen(Color.FromArgb(225, _frameAccent), 1.8f))
                        {
                            pen.DashStyle = DashStyle.Dash;
                            using (var path = CreateRoundedRect(new RectangleF(1.5f, 1.5f, bmp.Width - 3, bmp.Height - 3), 12f))
                                g.DrawPath(pen, path);
                        }
                        PointF[] tri = {
                            new PointF(bmp.Width - 3f, bmp.Height - 17f),
                            new PointF(bmp.Width - 3f, bmp.Height - 3f),
                            new PointF(bmp.Width - 17f, bmp.Height - 3f)
                        };
                        using (var gb = new SolidBrush(Color.FromArgb(235, _frameAccent)))
                            g.FillPolygon(gb, tri);
                    }
                }
                ApplyLayeredBitmap(bmp);
            }
        }

        // True 2x supersampled rendering (SSAA): draws into a 2x Hi-Res canvas and downsamples with Bicubic
        // so typography and curves look razor-sharp without jagged GDI+ grid-fit pixels!
        protected static Bitmap RenderSupersampled(int logicalW, int logicalH, Action<Graphics> drawLogical)
        {
            const int ss = 2;
            int w = Math.Max(4, logicalW);
            int h = Math.Max(4, logicalH);

            using (var hi = new Bitmap(w * ss, h * ss, PixelFormat.Format32bppPArgb))
            {
                using (Graphics g = Graphics.FromImage(hi))
                {
                    ConfigureQuality(g);
                    g.ScaleTransform(ss, ss);
                    drawLogical(g);
                }

                var finalBmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
                using (Graphics fg = Graphics.FromImage(finalBmp))
                {
                    fg.CompositingMode = CompositingMode.SourceCopy;
                    fg.CompositingQuality = CompositingQuality.HighQuality;
                    fg.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    fg.SmoothingMode = SmoothingMode.HighQuality;
                    fg.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    fg.DrawImage(hi, new Rectangle(0, 0, w, h), new Rectangle(0, 0, hi.Width, hi.Height), GraphicsUnit.Pixel);
                }
                return finalBmp;
            }
        }

        private void ApplyLayeredBitmap(Bitmap bmp)
        {
            IntPtr screenDc = NativeMethods.GetDC(IntPtr.Zero);
            IntPtr memDc = NativeMethods.CreateCompatibleDC(screenDc);
            IntPtr hBitmap = IntPtr.Zero;
            IntPtr oldBitmap = IntPtr.Zero;
            try
            {
                hBitmap = bmp.GetHbitmap(Color.FromArgb(0));
                oldBitmap = NativeMethods.SelectObject(memDc, hBitmap);

                var size = new NativeMethods.SIZE { Width = bmp.Width, Height = bmp.Height };
                var topPos = new NativeMethods.POINT { X = Left, Y = Top };
                var srcPos = new NativeMethods.POINT { X = 0, Y = 0 };
                var blend = new NativeMethods.BLENDFUNCTION
                {
                    BlendOp = NativeMethods.AC_SRC_OVER,
                    BlendFlags = 0,
                    SourceConstantAlpha = 255,
                    AlphaFormat = NativeMethods.AC_SRC_ALPHA
                };

                Width = bmp.Width;
                Height = bmp.Height;

                NativeMethods.UpdateLayeredWindow(
                    Handle, screenDc, ref topPos, ref size,
                    memDc, ref srcPos, 0, ref blend, NativeMethods.ULW_ALPHA);
            }
            finally
            {
                if (oldBitmap != IntPtr.Zero) NativeMethods.SelectObject(memDc, oldBitmap);
                if (hBitmap != IntPtr.Zero) NativeMethods.DeleteObject(hBitmap);
                NativeMethods.DeleteDC(memDc);
                NativeMethods.ReleaseDC(IntPtr.Zero, screenDc);
            }
        }

        protected static GraphicsPath CreateRoundedRect(RectangleF rect, float radius)
        {
            var path = new GraphicsPath();
            float d = Math.Min(radius * 2f, Math.Min(rect.Width, rect.Height));
            if (d <= 0.5f) { path.AddRectangle(rect); return path; }
            path.AddArc(rect.X, rect.Y, d, d, 180, 90);
            path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
            path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
            path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        // Soft multi-pass shadow instead of harsh pixelated black duplicate
        protected static void DrawShadowText(Graphics g, string text, Font font, Color color, PointF pt, StringFormat sf = null, float shadowAlpha = 120)
        {
            int a1 = Math.Max(0, Math.Min(255, (int)(shadowAlpha * 0.42f)));
            int a2 = Math.Max(0, Math.Min(255, (int)(shadowAlpha * 0.65f)));
            using (var softGlow = new SolidBrush(Color.FromArgb(a1, 0, 0, 0)))
            using (var softDrop = new SolidBrush(Color.FromArgb(a2, 0, 0, 0)))
            using (var textBrush = new SolidBrush(color))
            {
                if (sf != null)
                {
                    g.DrawString(text, font, softGlow, new PointF(pt.X, pt.Y + 2.4f), sf);
                    g.DrawString(text, font, softDrop, new PointF(pt.X + 0.9f, pt.Y + 1.4f), sf);
                    g.DrawString(text, font, textBrush, pt, sf);
                }
                else
                {
                    g.DrawString(text, font, softGlow, pt.X, pt.Y + 2.4f);
                    g.DrawString(text, font, softDrop, pt.X + 0.9f, pt.Y + 1.4f);
                    g.DrawString(text, font, textBrush, pt.X, pt.Y);
                }
            }
        }

        protected static void ConfigureQuality(Graphics g)
        {
            g.SmoothingMode = SmoothingMode.HighQuality;
            g.CompositingQuality = CompositingQuality.HighQuality;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            // Pure AntiAlias (NO GridFit!) eliminates pixelated/jagged stems on transparent bitmaps
            g.TextRenderingHint = TextRenderingHint.AntiAlias;
        }
    }
}
