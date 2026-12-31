// Designed & Programmed By Theseus_Xiusi
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace MCDesktop
{
    /// <summary>
    /// 独立 tooltip 小窗：分层、穿透、不抢焦点；沿用 DragIconForm 的 UpdateLayeredWindow 方案。
    /// 文本只用 FontManager.DrawText，不使用系统字体。
    /// </summary>
    public sealed class TooltipForm : Form
    {
        private const int WS_EX_LAYERED = 0x00080000;
        private const int WS_EX_TRANSPARENT = 0x00000020;
        private const int WS_EX_NOACTIVATE = 0x08000000;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WM_MOUSEACTIVATE = 0x0021;
        private const int MA_NOACTIVATE = 3;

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

        private const float PaddingUnits = 4f;
        private const float LineSpacingUnits = 2f;
        private const float MinWidthUnits = 1f;
        private const float MinHeightUnits = 16f;
        // 原版 tooltip 在鼠标右侧留出的水平间距；上边缘与鼠标焦点所在水平线对齐。
        private const float HorizontalGapUnits = 12f;
        private const int LogicalLineHeight = 9;

        private static readonly Color BackgroundColor = Color.FromArgb(240, 16, 0, 16);
        private static readonly Color BorderColor = Color.FromArgb(255, 100, 40, 160);
        private static readonly Color TitleColor = Color.White;
        private static readonly Color LineColor = Color.FromArgb(255, 170, 170, 170);
        private static readonly Color TagColor = Color.FromArgb(255, 85, 85, 255);

        private float _uiScale = 1f;
        private TooltipContent _content;
        private Point _mousePos;
        private int _popupWidth = 1;
        private int _popupHeight = 1;
        private int _measuredWidth = 1;
        private int _measuredHeight = 1;
        private string _measureSignature = string.Empty;
        private string _contentSignature = string.Empty;
        private Bitmap _layerBitmap;
        private Bitmap _measureBitmap;
        private FontManager _fontManager;
        private Func<string, Bitmap> _textureLoader;
        private Func<string, byte[]> _fontDataLoader;
        private bool _isShown;
        private bool _disposed;

        public TooltipForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            Size = new Size(1, 1);
            DoubleBuffered = true;
        }

        protected override bool ShowWithoutActivation => true;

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

        public bool IsShowing => _isShown;

        public IntPtr VisibleHandle =>
            !_disposed && _isShown && IsHandleCreated ? Handle : IntPtr.Zero;

        public void SetUiScale(float scale)
        {
            if (_disposed)
                return;
            scale = WorldLoader.NormalizeUiScale(scale);
            if (Math.Abs(_uiScale - scale) < 0.0001f)
                return;
            _uiScale = scale;
            if (_isShown && _content != null)
                ShowTooltip(_content, _mousePos);
        }

        public void SetResourceLoaders(Func<string, Bitmap> textureLoader,
            Func<string, byte[]> dataLoader)
        {
            _textureLoader = textureLoader;
            _fontDataLoader = dataLoader;
            RebuildFontManager();
        }

        public void RefreshMaterials()
        {
            if (_disposed)
                return;
            RebuildFontManager();
            if (_isShown && _content != null)
                ShowTooltip(_content, _mousePos);
        }

        private void RebuildFontManager()
        {
            FontManager old = _fontManager;
            _fontManager = null;
            _measureSignature = string.Empty;
            try { old?.Dispose(); } catch (Exception) { }
            if (_textureLoader == null || _fontDataLoader == null)
                return;
            try
            {
                _fontManager = new FontManager(_fontDataLoader, _textureLoader);
            }
            catch (Exception ex)
            {
                _fontManager = null;
                Logger.Info("Tooltip", "创建 tooltip FontManager 失败: " + ex.Message);
            }
        }

        public void ShowTooltip(TooltipContent content, Point mousePos)
        {
            if (_disposed || content == null)
            {
                HideTooltip();
                return;
            }
            if (string.IsNullOrWhiteSpace(content.Title) &&
                (content.Lines == null || content.Lines.Count == 0))
            {
                HideTooltip();
                return;
            }

            _content = content;
            _mousePos = mousePos;

            string contentKey = BuildContentKey(content, _uiScale);
            if (!string.Equals(contentKey, _measureSignature, StringComparison.Ordinal))
            {
                ComputeSize(content, out _measuredWidth, out _measuredHeight);
                _measureSignature = contentKey;
            }
            int width = _measuredWidth;
            int height = _measuredHeight;
            GetPopupLocation(mousePos, width, height, out int x, out int y);
            string signature = width + "x" + height + "|" + contentKey;
            bool sizeChanged = width != _popupWidth || height != _popupHeight;
            bool needRedraw = sizeChanged ||
                              !string.Equals(signature, _contentSignature, StringComparison.Ordinal) ||
                              _layerBitmap == null;
            _popupWidth = width;
            _popupHeight = height;

            if (needRedraw)
            {
                RenderLayerBitmap(content, width, height);
                _contentSignature = signature;
            }

            if (!IsHandleCreated)
            {
                IntPtr forceHandle = Handle;
            }
            if (_disposed || !IsHandleCreated)
                return;

            if (!_isShown)
            {
                SetWindowPos(Handle, HWND_TOPMOST, x, y, width, height,
                    SWP_NOACTIVATE | SWP_SHOWWINDOW);
                _isShown = true;
                // 首次显示后再提交分层表面，避免 UpdateLayeredWindow 被 ShowWindow 丢弃。
                PushLayeredWindow();
            }
            else
            {
                // 跟随鼠标只移动窗口，不重复抬 Z 序；内容变化时再重绘。
                SetWindowPos(Handle, IntPtr.Zero, x, y, width, height,
                    SWP_NOZORDER | SWP_NOACTIVATE);
                if (needRedraw)
                    PushLayeredWindow();
            }
        }

        public void HideTooltip()
        {
            _isShown = false;
            _content = null;
            _contentSignature = string.Empty;
            if (IsHandleCreated && !_disposed)
            {
                try { ShowWindow(Handle, SW_HIDE); } catch (Exception) { }
            }
        }

        public void EnsureTopMostAbove()
        {
            if (_disposed || !_isShown || !IsHandleCreated)
                return;
            SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }

        private void ComputeSize(TooltipContent content, out int width, out int height)
        {
            float scale = _uiScale <= 0f ? 1f : _uiScale;
            int padding = Math.Max(1, (int)Math.Round(PaddingUnits * scale));
            int spacing = Math.Max(1, (int)Math.Round(LineSpacingUnits * scale));
            int minWidth = Math.Max(1, (int)Math.Round(MinWidthUnits * scale));
            int minHeight = Math.Max(1, (int)Math.Round(MinHeightUnits * scale));

            var lines = BuildLines(content);
            float maxWidth = 0f;
            float totalHeight = 0f;
            if (_fontManager != null && lines.Count > 0)
            {
                EnsureMeasureBitmap();
                using (Graphics g = Graphics.FromImage(_measureBitmap))
                {
                    for (int i = 0; i < lines.Count; i++)
                    {
                        SizeF size = _fontManager.DrawText(
                            g, lines[i].Text, 0f, 0f, scale, Color.White, LogicalLineHeight);
                        maxWidth = Math.Max(maxWidth, size.Width);
                        float lineHeight = Math.Max(size.Height,
                            (float)Math.Round(LogicalLineHeight * scale));
                        totalHeight += lineHeight;
                        if (i < lines.Count - 1)
                            totalHeight += spacing;
                    }
                }
            }

            width = Math.Max(minWidth, (int)Math.Ceiling(maxWidth) + padding * 2);
            height = Math.Max(minHeight, (int)Math.Ceiling(totalHeight) + padding * 2);
        }

        private void RenderLayerBitmap(TooltipContent content, int width, int height)
        {
            EnsureLayerBitmap(width, height);
            if (_layerBitmap == null)
                return;

            float scale = _uiScale <= 0f ? 1f : _uiScale;
            int padding = Math.Max(1, (int)Math.Round(PaddingUnits * scale));
            int spacing = Math.Max(1, (int)Math.Round(LineSpacingUnits * scale));
            int border = Math.Max(1, (int)Math.Round(1f * scale));

            using (Graphics g = Graphics.FromImage(_layerBitmap))
            {
                g.Clear(Color.Transparent);
                g.SmoothingMode = SmoothingMode.None;
                g.InterpolationMode = InterpolationMode.NearestNeighbor;
                g.PixelOffsetMode = PixelOffsetMode.Half;

                using (var bg = new SolidBrush(BackgroundColor))
                    g.FillRectangle(bg, 0, 0, width, height);
                using (var borderBrush = new SolidBrush(BorderColor))
                {
                    g.FillRectangle(borderBrush, 0, 0, width, border);
                    g.FillRectangle(borderBrush, 0, height - border, width, border);
                    g.FillRectangle(borderBrush, 0, 0, border, height);
                    g.FillRectangle(borderBrush, width - border, 0, border, height);
                }

                if (_fontManager == null)
                    return;
                var lines = BuildLines(content);
                float y = padding;
                for (int i = 0; i < lines.Count; i++)
                {
                    SizeF size = _fontManager.DrawText(
                        g, lines[i].Text, padding, y, scale, lines[i].Color, LogicalLineHeight);
                    float lineHeight = Math.Max(size.Height,
                        (float)Math.Round(LogicalLineHeight * scale));
                    y += lineHeight;
                    if (i < lines.Count - 1)
                        y += spacing;
                }
            }
        }

        private void EnsureLayerBitmap(int width, int height)
        {
            width = Math.Max(1, width);
            height = Math.Max(1, height);
            if (_layerBitmap != null &&
                _layerBitmap.Width == width && _layerBitmap.Height == height)
                return;
            try { _layerBitmap?.Dispose(); } catch (Exception) { }
            _layerBitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        }

        private void EnsureMeasureBitmap()
        {
            if (_measureBitmap != null)
                return;
            _measureBitmap = new Bitmap(1, 1, PixelFormat.Format32bppArgb);
        }

        private static List<(string Text, Color Color)> BuildLines(TooltipContent content)
        {
            var lines = new List<(string Text, Color Color)>();
            if (!string.IsNullOrWhiteSpace(content.Title))
                lines.Add((content.Title, TitleColor));
            if (content.Lines != null)
            {
                foreach (string line in content.Lines)
                {
                    if (!string.IsNullOrWhiteSpace(line))
                        lines.Add((line, LineColor));
                }
            }
            if (content.Tags != null)
            {
                foreach (string tag in content.Tags)
                {
                    if (!string.IsNullOrWhiteSpace(tag))
                        lines.Add((tag, TagColor));
                }
            }
            return lines;
        }

        private static string BuildContentKey(TooltipContent content, float uiScale)
        {
            var sb = new StringBuilder();
            sb.Append(uiScale.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture))
              .Append('|');
            sb.Append(content.Title ?? string.Empty);
            if (content.Lines != null)
            {
                for (int i = 0; i < content.Lines.Count; i++)
                    sb.Append('\u001f').Append(content.Lines[i] ?? string.Empty);
            }
            if (content.Tags != null)
            {
                for (int i = 0; i < content.Tags.Count; i++)
                    sb.Append('\u001e').Append(content.Tags[i] ?? string.Empty);
            }
            return sb.ToString();
        }

        private void GetPopupLocation(Point mousePos, int width, int height,
            out int x, out int y)
        {
            int gap = Math.Max(0, (int)Math.Round(HorizontalGapUnits * _uiScale));
            Rectangle work = Screen.FromPoint(mousePos).WorkingArea;
            x = mousePos.X + gap;
            y = mousePos.Y;
            if (x + width > work.Right)
                x = mousePos.X - gap - width;
            if (y + height > work.Bottom)
                y = mousePos.Y - height;

            int maxX = Math.Max(work.Left, work.Right - width);
            int maxY = Math.Max(work.Top, work.Bottom - height);
            x = Math.Max(work.Left, Math.Min(x, maxX));
            y = Math.Max(work.Top, Math.Min(y, maxY));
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
                _isShown = false;
                try { _layerBitmap?.Dispose(); } catch (Exception) { }
                _layerBitmap = null;
                try { _measureBitmap?.Dispose(); } catch (Exception) { }
                _measureBitmap = null;
                try { _fontManager?.Dispose(); } catch (Exception) { }
                _fontManager = null;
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
