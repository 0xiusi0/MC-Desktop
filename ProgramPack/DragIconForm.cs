// Designed & Programmed By Theseus_Xiusi
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace MCDesktop
{
    /// <summary>拖拽时跟随鼠标的单物品图标小窗（分层、穿透、不抢焦点）。</summary>
    public sealed class DragIconForm : Form
    {
        private const int WS_EX_LAYERED = 0x00080000;
        private const int WS_EX_TRANSPARENT = 0x00000020;
        private const int WS_EX_NOACTIVATE = 0x08000000;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WM_MOUSEACTIVATE = 0x0021;
        private const int MA_NOACTIVATE = 3;
        private int _iconSize = 16;

        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_NOZORDER = 0x0004;
        private const uint SWP_NOACTIVATE = 0x0010;
        private const uint SWP_SHOWWINDOW = 0x0040;
        private const uint ULW_ALPHA = 0x00000002;
        private const byte AC_SRC_OVER = 0x00;
        private const byte AC_SRC_ALPHA = 0x01;
        private const int SW_HIDE = 0;
        private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);

        private Bitmap _layerBitmap;
        private Bitmap _icon;
        private bool _isShown;
        private bool _iconDirty = true;
        private bool _disposed;

        public DragIconForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Size = new Size(_iconSize, _iconSize);
            DoubleBuffered = true;
        }

        /// <summary>拖拽图标物理尺寸（= 16 * UiScale，由物品栏窗口设置）。</summary>
        public void SetIconSize(int size)
        {
            size = Math.Max(1, Math.Min(size, 256));
            if (_iconSize == size)
                return;
            _iconSize = size;
            if (!_disposed && IsHandleCreated)
            {
                SetWindowPos(Handle, IntPtr.Zero, 0, 0, _iconSize, _iconSize,
                    SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE);
            }
            _iconDirty = true;
            if (_isShown)
                Redraw();
        }

        protected override bool ShowWithoutActivation => true;

        public bool IsDragShown => _isShown;

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW;
                return cp;
            }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_MOUSEACTIVATE)
            {
                m.Result = (IntPtr)MA_NOACTIVATE;
                return;
            }
            base.WndProc(ref m);
        }

        protected override void OnPaintBackground(PaintEventArgs e) { }
        protected override void OnPaint(PaintEventArgs e) { }

        public void SetIcon(Bitmap icon)
        {
            if (_disposed)
                return;
            _icon = icon;
            _iconDirty = true;
            if (_isShown)
            {
                Redraw();
                _iconDirty = false;
            }
        }

        public void FollowCursor()
        {
            if (_disposed || _icon == null)
                return;
            if (!IsHandleCreated)
            {
                IntPtr forceHandle = Handle;
            }

            Point p = Cursor.Position;
            int x = p.X - _iconSize / 2;
            int y = p.Y - _iconSize / 2;
            bool wasShown = _isShown;
            if (!_isShown)
            {
                SetWindowPos(Handle, HWND_TOPMOST, x, y, _iconSize, _iconSize,
                    SWP_NOACTIVATE | SWP_SHOWWINDOW);
                _isShown = true;
            }
            else
            {
                // 仅移动，不每次重新抬 Z 序：反复 HWND_TOPMOST 会让分层窗口闪动；
                // Z 序由主窗口 EnsureUiTopMostAbove / 物品栏 EnsureTopMostAbove 统一维护。
                SetWindowPos(Handle, IntPtr.Zero, x, y, 0, 0,
                    SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
            }

            // UpdateLayeredWindow 在窗口首次显示前设置的分层表面会被 ShowWindow 丢弃，
            // 所以首次显示后再提交一次图标画面。
            if (_iconDirty || !wasShown)
            {
                Redraw();
                _iconDirty = false;
            }
        }

        public void HideDrag()
        {
            _isShown = false;
            _icon = null;
            if (IsHandleCreated)
                ShowWindow(Handle, SW_HIDE);
        }

        public void EnsureTopMostAbove()
        {
            if (_disposed || !_isShown || !IsHandleCreated)
                return;
            SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }

        private void EnsureLayerBitmap()
        {
            if (_layerBitmap != null &&
                _layerBitmap.Width == _iconSize && _layerBitmap.Height == _iconSize)
                return;
            try { _layerBitmap?.Dispose(); } catch (Exception) { }
            _layerBitmap = new Bitmap(_iconSize, _iconSize, PixelFormat.Format32bppArgb);
        }

        private void Redraw()
        {
            if (_disposed || !IsHandleCreated)
                return;
            EnsureLayerBitmap();
            using (Graphics g = Graphics.FromImage(_layerBitmap))
            {
                g.Clear(Color.Transparent);
                if (_icon != null)
                {
                    g.InterpolationMode = InterpolationMode.NearestNeighbor;
                    g.PixelOffsetMode = PixelOffsetMode.Half;
                    if (_icon.Width == _iconSize && _icon.Height == _iconSize)
                        g.DrawImageUnscaled(_icon, 0, 0);
                    else
                        g.DrawImage(_icon, new Rectangle(0, 0, _iconSize, _iconSize));
                }
            }
            PushLayeredWindow();
        }

        private void PushLayeredWindow()
        {
            if (_disposed || !IsHandleCreated || _layerBitmap == null)
                return;

            IntPtr hBitmap = IntPtr.Zero;
            IntPtr screenDc = IntPtr.Zero;
            IntPtr memDc = IntPtr.Zero;
            IntPtr oldObject = IntPtr.Zero;
            try
            {
                hBitmap = _layerBitmap.GetHbitmap(Color.FromArgb(0));
                if (hBitmap == IntPtr.Zero)
                    return;
                screenDc = GetDC(IntPtr.Zero);
                if (screenDc == IntPtr.Zero)
                    return;
                memDc = CreateCompatibleDC(screenDc);
                if (memDc == IntPtr.Zero)
                    return;
                oldObject = SelectObject(memDc, hBitmap);
                if (oldObject == IntPtr.Zero)
                    return;

                var size = new NativeSize { cx = _layerBitmap.Width, cy = _layerBitmap.Height };
                var source = new NativePoint { x = 0, y = 0 };
                var blend = new BlendFunction
                {
                    BlendOp = AC_SRC_OVER,
                    BlendFlags = 0,
                    SourceConstantAlpha = 255,
                    AlphaFormat = AC_SRC_ALPHA,
                };
                UpdateLayeredWindow(Handle, IntPtr.Zero, IntPtr.Zero, ref size,
                    memDc, ref source, 0, ref blend, ULW_ALPHA);
            }
            catch (Exception)
            {
            }
            finally
            {
                if (oldObject != IntPtr.Zero && memDc != IntPtr.Zero)
                    SelectObject(memDc, oldObject);
                if (memDc != IntPtr.Zero)
                    DeleteDC(memDc);
                if (screenDc != IntPtr.Zero)
                    ReleaseDC(IntPtr.Zero, screenDc);
                if (hBitmap != IntPtr.Zero)
                    DeleteObject(hBitmap);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _disposed = true;
                try { _layerBitmap?.Dispose(); } catch (Exception) { }
                _layerBitmap = null;
                if (IsHandleCreated)
                {
                    try { ShowWindow(Handle, SW_HIDE); } catch (Exception) { }
                }
            }
            base.Dispose(disposing);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativePoint
        {
            public int x;
            public int y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeSize
        {
            public int cx;
            public int cy;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        private struct BlendFunction
        {
            public byte BlendOp;
            public byte BlendFlags;
            public byte SourceConstantAlpha;
            public byte AlphaFormat;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter,
            int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst,
            IntPtr pptDst, ref NativeSize psize, IntPtr hdcSrc, ref NativePoint pptSrc,
            int crKey, ref BlendFunction pblend, uint dwFlags);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern IntPtr GetDC(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

        [DllImport("gdi32.dll")]
        private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hObject);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr hObject);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteDC(IntPtr hdc);
    }
}
