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
    /// 搜索输入框：仍用原生 TextBox 处理键盘、选区、剪贴板和 IME，
    /// 但接管 WM_PAINT，用 Minecraft 像素字体与 text_field 材质绘制文本和光标。
    /// </summary>
    internal sealed class PixelTextBox : TextBox
    {
        private const int WM_PAINT = 0x000F;
        private const int WM_ERASEBKGND = 0x0014;
        private const int WM_SETFOCUS = 0x0007;
        private const int WM_KILLFOCUS = 0x0008;
        private const int WM_KEYDOWN = 0x0100;
        private const int WM_KEYUP = 0x0101;
        private const int WM_IME_STARTCOMPOSITION = 0x010D;
        private const int WM_IME_ENDCOMPOSITION = 0x010E;
        private const int WM_IME_COMPOSITION = 0x010F;
        private const int WM_IME_SETCONTEXT = 0x0281;
        private const long ISC_SHOWUICOMPOSITIONWINDOW = 0x80000000L;
        private const int SW_HIDE = 0;
        private const string SystemImeCompositionClass = "MSCTFIME Composition";
        private const uint EVENT_OBJECT_SHOW = 0x8002;
        private const uint EVENT_OBJECT_LOCATIONCHANGE = 0x800B;
        private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
        private const int GWL_EXSTYLE = -20;
        private const int WS_EX_LAYERED = 0x00080000;
        private const uint LWA_ALPHA = 0x00000002;
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOZORDER = 0x0004;
        private const uint SWP_NOACTIVATE = 0x0010;
        private const uint SWP_FRAMECHANGED = 0x0020;
        private const int WM_MOUSEMOVE = 0x0200;
        private const int WM_LBUTTONDOWN = 0x0201;
        private const int WM_LBUTTONUP = 0x0202;
        private const int GCS_COMPSTR = 0x0008;
        private const string PanelTexturePath =
            "Texture/UI/container/creative_inventory/tab_items.png";
        private const string PlaceholderTextValue = "搜索...";

        private readonly Timer _caretTimer;
        private readonly Timer _imeSuppressTimer;
        private readonly List<IntPtr> _imeCompositionWindows = new List<IntPtr>();
        private readonly WinEventDelegate _winEventDelegate;
        private IntPtr _imeShowHook;
        private IntPtr _imeMoveHook;
        private bool _imeSuppressionInstalled;
        private int _imeRescanTick;
        private Func<string, Bitmap> _textureLoader;
        private bool _slotColorsLoaded;
        private Color _slotFillColor = Color.FromArgb(139, 139, 139);
        private Color _slotDarkColor = Color.FromArgb(55, 55, 55);
        private Color _slotLightColor = Color.White;
        private string _fieldTexturePath;
        private string _fieldHighlightedTexturePath;
        private string _placeholderText = PlaceholderTextValue;
        private Bitmap _fieldTextureNormal;
        private Bitmap _fieldTextureHighlighted;
        private bool _fieldTexturesLoaded;
        private FontManager _fontManager;
        private float _uiScale = 1f;
        private float _scrollX;
        private string _composition = string.Empty;
        private bool _caretOn = true;
        private Bitmap _backBuffer;
        private bool _disposed;

        public PixelTextBox()
        {
            BorderStyle = BorderStyle.None;
            BackColor = Color.FromArgb(139, 139, 139);
            ForeColor = Color.Black;
            AutoSize = false;
            Multiline = false;
            Dock = DockStyle.Fill;

            _caretTimer = new Timer { Interval = 530 };
            _caretTimer.Tick += (s, e) =>
            {
                if (!Focused)
                    return;
                if (_composition.Length > 0)
                    HideSystemCompositionWindow();
                _caretOn = !_caretOn;
                HideNativeCaret();
                Invalidate();
            };

            _winEventDelegate = OnImeWinEvent;
            _imeSuppressTimer = new Timer { Interval = 15 };
            _imeSuppressTimer.Tick += (s, e) =>
            {
                if (_disposed)
                    return;
                bool forceRescan = ++_imeRescanTick >= 20;
                if (forceRescan)
                    _imeRescanTick = 0;
                SuppressSystemCompositionWindows(forceRescan);
            };
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            InstallImeSuppression();
        }

        public void SetUiScale(float scale)
        {
            scale = scale <= 0f ? 1f : scale;
            if (Math.Abs(_uiScale - scale) < 0.0001f)
                return;
            _uiScale = scale;
            Invalidate();
        }

        public void SetTextureLoader(Func<string, Bitmap> loader)
        {
            _textureLoader = loader;
            _slotColorsLoaded = false;
            DisposeFieldTextures();
            Invalidate();
        }

        public void SetFontManager(FontManager fontManager)
        {
            _fontManager = fontManager;
            Invalidate();
        }

        public void SetPlaceholder(string text)
        {
            _placeholderText = text ?? string.Empty;
            Invalidate();
        }

        /// <summary>为独立输入框指定 MC UI 材质背景；为空时继续使用槽位配色绘制。</summary>
        public void SetFieldTexture(string normalPath, string highlightedPath)
        {
            _fieldTexturePath = normalPath;
            _fieldHighlightedTexturePath = highlightedPath;
            DisposeFieldTextures();
            Invalidate();
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_PAINT)
            {
                PaintCustom();
                m.Result = IntPtr.Zero;
                return;
            }
            if (m.Msg == WM_ERASEBKGND)
            {
                m.Result = (IntPtr)1;
                return;
            }
            if (m.Msg == WM_IME_SETCONTEXT)
            {
                // 系统 IME 自带的候选/组字窗会在原生 EDIT 上再画一层普通字体；
                // 这里只隐藏系统的“组字显示”，候选窗保留，组字文本由像素字体绘制。
                long flags = m.LParam.ToInt64();
                if ((flags & ISC_SHOWUICOMPOSITIONWINDOW) != 0)
                    m.LParam = new IntPtr(flags & ~ISC_SHOWUICOMPOSITIONWINDOW);
                base.WndProc(ref m);
                HideSystemCompositionWindow();
                return;
            }
            if (m.Msg == WM_IME_COMPOSITION)
            {
                base.WndProc(ref m);
                HideSystemCompositionWindow();
                UpdateCompositionString();
                Invalidate();
                return;
            }
            if (m.Msg == WM_IME_STARTCOMPOSITION)
            {
                HideSystemCompositionWindow();
                base.WndProc(ref m);
                HideSystemCompositionWindow();
                Invalidate();
                return;
            }
            if (m.Msg == WM_IME_ENDCOMPOSITION)
            {
                base.WndProc(ref m);
                _composition = string.Empty;
                HideSystemCompositionWindow();
                Invalidate();
                return;
            }

            if (m.Msg == WM_SETFOCUS || m.Msg == WM_KILLFOCUS)
                HideNativeCaret();
            base.WndProc(ref m);

            if (m.Msg == WM_SETFOCUS)
            {
                _caretOn = true;
                HideNativeCaret();
                _caretTimer.Start();
                SuppressSystemCompositionWindows(forceRescan: true);
                _imeSuppressTimer.Start();
                Invalidate();
            }
            else if (m.Msg == WM_KILLFOCUS)
            {
                _caretTimer.Stop();
                _imeSuppressTimer.Stop();
                _composition = string.Empty;
                HideSystemCompositionWindow();
                Invalidate();
            }
            else if (m.Msg == WM_KEYUP ||
                     m.Msg == WM_LBUTTONDOWN || m.Msg == WM_LBUTTONUP ||
                     (m.Msg == WM_MOUSEMOVE && (MouseButtons & MouseButtons.Left) != 0))
            {
                _caretOn = true;
                HideNativeCaret();
                Invalidate();
            }
        }

        protected override void OnTextChanged(EventArgs e)
        {
            base.OnTextChanged(e);
            _caretOn = true;
            Invalidate();
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            Invalidate();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _disposed = true;
                try { _caretTimer?.Stop(); } catch (Exception) { }
                try { _caretTimer?.Dispose(); } catch (Exception) { }
                try { _imeSuppressTimer?.Stop(); } catch (Exception) { }
                try { _imeSuppressTimer?.Dispose(); } catch (Exception) { }
                UninstallImeSuppression();
                try { _backBuffer?.Dispose(); } catch (Exception) { }
                _backBuffer = null;
                DisposeFieldTextures();
            }
            base.Dispose(disposing);
        }

        private void PaintCustom()
        {
            PAINTSTRUCT ps;
            IntPtr hdc = BeginPaint(Handle, out ps);
            if (hdc == IntPtr.Zero)
            {
                EndPaint(Handle, ref ps);
                return;
            }
            try
            {
                int width = Math.Max(1, ClientSize.Width);
                int height = Math.Max(1, ClientSize.Height);
                if (_backBuffer == null || _backBuffer.Width != width ||
                    _backBuffer.Height != height)
                {
                    try { _backBuffer?.Dispose(); } catch (Exception) { }
                    _backBuffer = new Bitmap(width, height, PixelFormat.Format32bppArgb);
                }
                using (Graphics g = Graphics.FromImage(_backBuffer))
                {
                    g.SmoothingMode = SmoothingMode.None;
                    g.InterpolationMode = InterpolationMode.NearestNeighbor;
                    g.PixelOffsetMode = PixelOffsetMode.Half;
                    PaintContent(g);
                }
                using Graphics screen = Graphics.FromHdc(hdc);
                screen.SmoothingMode = SmoothingMode.None;
                screen.InterpolationMode = InterpolationMode.NearestNeighbor;
                screen.PixelOffsetMode = PixelOffsetMode.None;
                screen.DrawImageUnscaled(_backBuffer, 0, 0);
            }
            catch (Exception)
            {
            }
            finally
            {
                EndPaint(Handle, ref ps);
                HideNativeCaret();
            }
        }

        private void PaintContent(Graphics g)
        {
            Rectangle bounds = ClientRectangle;
            if (bounds.Width <= 0 || bounds.Height <= 0)
                return;

            if (!DrawFieldTexture(g, bounds))
                DrawSlotField(g, bounds);

            string text = Text ?? string.Empty;
            float scale = Math.Max(0.1f, _uiScale);
            float glyphHeight = 8f * scale;
            int padX = Math.Max(2, (int)Math.Round(4f * scale));
            int padY = Math.Max(1, (int)Math.Round(1f * scale));
            var clip = new Rectangle(
                padX, padY,
                Math.Max(1, bounds.Width - padX * 2),
                Math.Max(1, bounds.Height - padY * 2));

            int caretIndex = Math.Clamp(SelectionStart, 0, text.Length);
            float caretX = MeasureTextWidth(g, text, caretIndex, scale);
            float totalWidth = MeasureTextWidth(g, text, text.Length, scale);
            float available = clip.Width;
            float maxScroll = Math.Max(0f, totalWidth - available);
            if (caretX - _scrollX > available)
                _scrollX = caretX - available;
            if (caretX < _scrollX)
                _scrollX = caretX;
            _scrollX = Math.Clamp(_scrollX, 0f, maxScroll);

            GraphicsState state = g.Save();
            g.SetClip(clip);
            float drawX = clip.X - _scrollX;
            float drawY = (bounds.Height - glyphHeight) / 2f;

            if (Focused && SelectionLength > 0)
            {
                int selStart = Math.Clamp(SelectionStart, 0, text.Length);
                int selLen = Math.Clamp(SelectionLength, 0, text.Length - selStart);
                float selX1 = MeasureTextWidth(g, text, selStart, scale);
                float selX2 = MeasureTextWidth(g, text, selStart + selLen, scale);
                using var selectionBrush = new SolidBrush(Color.FromArgb(110, 70, 120, 255));
                g.FillRectangle(selectionBrush, drawX + selX1, drawY - scale,
                    Math.Max(1f, selX2 - selX1), glyphHeight + scale * 2f);
            }

            if (text.Length > 0)
            {
                DrawPixelText(g, text, drawX + scale, drawY + scale, scale,
                    Color.FromArgb(64, 64, 64));
                DrawPixelText(g, text, drawX, drawY, scale, Color.White);
            }
            else if (_composition.Length == 0 && !string.IsNullOrEmpty(_placeholderText))
                DrawPixelText(g, _placeholderText, drawX, drawY, scale,
                    Color.FromArgb(64, 64, 64));

            if (_composition.Length > 0)
            {
                float compX = drawX + caretX;
                DrawPixelText(g, _composition, compX + scale, drawY + scale, scale,
                    Color.FromArgb(64, 64, 64));
                DrawPixelText(g, _composition, compX, drawY, scale, Color.White);
                float compWidth = MeasureTextWidth(g, _composition, _composition.Length, scale);
                using var underline = new SolidBrush(Color.White);
                g.FillRectangle(underline, compX, drawY + glyphHeight,
                    Math.Max(1f, compWidth), Math.Max(1f, scale));
            }

            if (Focused && _caretOn && SelectionLength == 0 && _composition.Length == 0)
            {
                int caretWidth = Math.Max(1, (int)Math.Round(scale));
                using var caretBrush = new SolidBrush(Color.White);
                g.FillRectangle(caretBrush, (int)Math.Round(drawX + caretX),
                    drawY, caretWidth, glyphHeight);
            }
            g.Restore(state);
        }

        private void DrawPixelText(Graphics g, string text, float x, float y, float scale, Color color)
        {
            if (_fontManager != null && _fontManager.IsAvailable)
            {
                _fontManager.DrawText(g, text, x, y, scale, color, 8);
                return;
            }
            using var brush = new SolidBrush(color);
            using var format = new StringFormat
            {
                Alignment = StringAlignment.Near,
                LineAlignment = StringAlignment.Center,
                FormatFlags = StringFormatFlags.NoWrap,
            };
            g.DrawString(text, Font, brush, new RectangleF(x, y, 4096f, 8f * scale), format);
        }

        private float MeasureTextWidth(Graphics g, string text, int length, float scale)
        {
            if (string.IsNullOrEmpty(text) || length <= 0)
                return 0f;
            length = Math.Min(length, text.Length);
            string part = length == text.Length ? text : text.Substring(0, length);
            if (_fontManager != null && _fontManager.IsAvailable)
                return _fontManager.MeasureText(part, scale, 8).Width;
            if (g == null)
                return 0f;
            return g.MeasureString(part, Font).Width;
        }

        private bool DrawFieldTexture(Graphics g, Rectangle bounds)
        {
            if (string.IsNullOrEmpty(_fieldTexturePath) || _textureLoader == null)
                return false;
            EnsureFieldTextures();
            Bitmap bitmap = Focused && !string.IsNullOrEmpty(_fieldHighlightedTexturePath)
                ? _fieldTextureHighlighted ?? _fieldTextureNormal
                : _fieldTextureNormal ?? _fieldTextureHighlighted;
            if (bitmap == null)
                return false;
            DrawNineSlice(g, bitmap, bounds, 1);
            return true;
        }

        private void EnsureFieldTextures()
        {
            if (_fieldTexturesLoaded)
                return;
            _fieldTexturesLoaded = true;
            if (_textureLoader == null)
                return;
            try
            {
                if (!string.IsNullOrEmpty(_fieldTexturePath))
                    _fieldTextureNormal = _textureLoader(_fieldTexturePath);
                if (!string.IsNullOrEmpty(_fieldHighlightedTexturePath))
                    _fieldTextureHighlighted = _textureLoader(_fieldHighlightedTexturePath);
            }
            catch (Exception)
            {
                DisposeFieldTextures();
                _fieldTexturesLoaded = true;
            }
        }

        private void DisposeFieldTextures()
        {
            try { _fieldTextureNormal?.Dispose(); } catch (Exception) { }
            try { _fieldTextureHighlighted?.Dispose(); } catch (Exception) { }
            _fieldTextureNormal = null;
            _fieldTextureHighlighted = null;
            _fieldTexturesLoaded = false;
        }

        private void DrawNineSlice(Graphics g, Bitmap source, Rectangle dest, int sourceBorder)
        {
            int sb = Math.Max(1, Math.Min(sourceBorder,
                Math.Min(source.Width, source.Height) / 2));
            int db = Math.Max(1, (int)Math.Round(sb * _uiScale));
            db = Math.Min(db, Math.Min(dest.Width, dest.Height) / 3);
            if (db <= 0 || source.Width <= sb * 2 || source.Height <= sb * 2 ||
                dest.Width <= db * 2 || dest.Height <= db * 2)
            {
                g.DrawImage(source, dest);
                return;
            }

            int[] srcX = { 0, sb, source.Width - sb, source.Width };
            int[] srcY = { 0, sb, source.Height - sb, source.Height };
            int[] dstX = { dest.Left, dest.Left + db, dest.Right - db, dest.Right };
            int[] dstY = { dest.Top, dest.Top + db, dest.Bottom - db, dest.Bottom };
            for (int row = 0; row < 3; row++)
            {
                for (int col = 0; col < 3; col++)
                {
                    Rectangle srcRect = Rectangle.FromLTRB(
                        srcX[col], srcY[row], srcX[col + 1], srcY[row + 1]);
                    Rectangle dstRect = Rectangle.FromLTRB(
                        dstX[col], dstY[row], dstX[col + 1], dstY[row + 1]);
                    if (srcRect.Width > 0 && srcRect.Height > 0 &&
                        dstRect.Width > 0 && dstRect.Height > 0)
                        g.DrawImage(source, dstRect, srcRect, GraphicsUnit.Pixel);
                }
            }
        }

        private void DrawSlotField(Graphics g, Rectangle bounds)
        {
            EnsureSlotColors();
            int border = Math.Max(1, (int)Math.Round(_uiScale));
            border = Math.Min(border, Math.Min(bounds.Width / 3, bounds.Height / 3));
            if (border <= 0)
                border = 1;
            using var fill = new SolidBrush(_slotFillColor);
            using var dark = new SolidBrush(_slotDarkColor);
            using var light = new SolidBrush(_slotLightColor);
            g.FillRectangle(fill, bounds);
            g.FillRectangle(dark, bounds.X, bounds.Y, Math.Max(0, bounds.Width - border), border);
            g.FillRectangle(dark, bounds.X, bounds.Y, border, Math.Max(0, bounds.Height - border));
            g.FillRectangle(light, bounds.X + border, bounds.Bottom - border,
                Math.Max(0, bounds.Width - border), border);
            g.FillRectangle(light, bounds.Right - border, bounds.Y + border,
                border, Math.Max(0, bounds.Height - border));
        }

        private void EnsureSlotColors()
        {
            if (_slotColorsLoaded)
                return;
            _slotColorsLoaded = true;
            _slotFillColor = Color.FromArgb(139, 139, 139);
            _slotDarkColor = Color.FromArgb(55, 55, 55);
            _slotLightColor = Color.White;
            if (_textureLoader == null)
                return;
            Bitmap panel = null;
            try
            {
                panel = _textureLoader(PanelTexturePath);
                if (panel != null && panel.Width > 25 && panel.Height > 34)
                {
                    _slotFillColor = panel.GetPixel(9, 18);
                    _slotDarkColor = panel.GetPixel(8, 17);
                    _slotLightColor = panel.GetPixel(25, 34);
                }
            }
            catch (Exception)
            {
            }
            finally
            {
                try { panel?.Dispose(); } catch (Exception) { }
            }
        }

        private void UpdateCompositionString()
        {
            IntPtr hImc = ImmGetContext(Handle);
            if (hImc == IntPtr.Zero)
            {
                _composition = string.Empty;
                return;
            }
            IntPtr buffer = IntPtr.Zero;
            try
            {
                int bytes = ImmGetCompositionString(hImc, GCS_COMPSTR, IntPtr.Zero, 0);
                if (bytes <= 0)
                {
                    _composition = string.Empty;
                    return;
                }
                buffer = Marshal.AllocHGlobal(bytes + 2);
                int copied = ImmGetCompositionString(hImc, GCS_COMPSTR, buffer, bytes);
                _composition = copied > 0
                    ? Marshal.PtrToStringUni(buffer, copied / 2) ?? string.Empty
                    : string.Empty;
            }
            catch (Exception)
            {
                _composition = string.Empty;
            }
            finally
            {
                if (buffer != IntPtr.Zero)
                {
                    try { Marshal.FreeHGlobal(buffer); } catch (Exception) { }
                }
                ImmReleaseContext(Handle, hImc);
            }
        }

        private void HideNativeCaret()
        {
            if (!_disposed && IsHandleCreated)
            {
                try { HideCaret(Handle); } catch (Exception) { }
            }
        }

        private void InstallImeSuppression()
        {
            if (_imeSuppressionInstalled || _disposed)
                return;
            _imeSuppressionInstalled = true;
            try
            {
                uint pid = GetCurrentProcessId();
                _imeShowHook = SetWinEventHook(EVENT_OBJECT_SHOW, EVENT_OBJECT_SHOW,
                    IntPtr.Zero, _winEventDelegate, pid, 0, WINEVENT_OUTOFCONTEXT);
                _imeMoveHook = SetWinEventHook(EVENT_OBJECT_LOCATIONCHANGE,
                    EVENT_OBJECT_LOCATIONCHANGE, IntPtr.Zero, _winEventDelegate,
                    pid, 0, WINEVENT_OUTOFCONTEXT);
            }
            catch (Exception)
            {
            }
        }

        private void UninstallImeSuppression()
        {
            if (!_imeSuppressionInstalled)
                return;
            _imeSuppressionInstalled = false;
            try
            {
                if (_imeShowHook != IntPtr.Zero)
                    UnhookWinEvent(_imeShowHook);
            }
            catch (Exception)
            {
            }
            try
            {
                if (_imeMoveHook != IntPtr.Zero)
                    UnhookWinEvent(_imeMoveHook);
            }
            catch (Exception)
            {
            }
            _imeShowHook = IntPtr.Zero;
            _imeMoveHook = IntPtr.Zero;
            _imeCompositionWindows.Clear();
        }

        private void OnImeWinEvent(IntPtr hWinEventHook, uint eventType, IntPtr hwnd,
            int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
        {
            if (_disposed || hwnd == IntPtr.Zero || idObject != 0 || idChild != 0)
                return;
            if (!IsSystemCompositionWindow(hwnd))
                return;
            if (!_imeCompositionWindows.Contains(hwnd))
                _imeCompositionWindows.Add(hwnd);
            MakeCompositionWindowInvisible(hwnd);
        }

        private void HideSystemCompositionWindow()
        {
            SuppressSystemCompositionWindows(forceRescan: true);
        }

        private void SuppressSystemCompositionWindows(bool forceRescan)
        {
            if (_disposed)
                return;
            try
            {
                if (forceRescan || _imeCompositionWindows.Count == 0)
                    RescanCompositionWindows();
                for (int i = _imeCompositionWindows.Count - 1; i >= 0; i--)
                {
                    IntPtr hwnd = _imeCompositionWindows[i];
                    if (hwnd == IntPtr.Zero || !IsWindow(hwnd))
                    {
                        _imeCompositionWindows.RemoveAt(i);
                        continue;
                    }
                    MakeCompositionWindowInvisible(hwnd);
                }
            }
            catch (Exception)
            {
            }
        }

        private void RescanCompositionWindows()
        {
            _imeCompositionWindows.Clear();
            uint currentPid = GetCurrentProcessId();
            try
            {
                EnumWindows((hWnd, lParam) =>
                {
                    uint pid;
                    GetWindowThreadProcessId(hWnd, out pid);
                    if (pid != currentPid)
                        return true;
                    if (IsSystemCompositionWindow(hWnd))
                        _imeCompositionWindows.Add(hWnd);
                    return true;
                }, IntPtr.Zero);
            }
            catch (Exception)
            {
            }
        }

        private static bool IsSystemCompositionWindow(IntPtr hWnd)
        {
            if (hWnd == IntPtr.Zero)
                return false;
            try
            {
                var className = new StringBuilder(64);
                return GetClassName(hWnd, className, className.Capacity) > 0 &&
                       string.Equals(className.ToString(), SystemImeCompositionClass,
                           StringComparison.Ordinal);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static void MakeCompositionWindowInvisible(IntPtr hWnd)
        {
            try
            {
                int exStyle = GetWindowLong(hWnd, GWL_EXSTYLE);
                if ((exStyle & WS_EX_LAYERED) == 0)
                {
                    SetWindowLong(hWnd, GWL_EXSTYLE, exStyle | WS_EX_LAYERED);
                    SetWindowPos(hWnd, IntPtr.Zero, 0, 0, 0, 0,
                        SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER |
                        SWP_NOACTIVATE | SWP_FRAMECHANGED);
                }
                SetLayeredWindowAttributes(hWnd, 0, 0, LWA_ALPHA);
                if (IsWindowVisible(hWnd))
                    ShowWindow(hWnd, SW_HIDE);
            }
            catch (Exception)
            {
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PAINTSTRUCT
        {
            public IntPtr hdc;
            public int fErase;
            public RECT rcPaint;
            public int fRestore;
            public int fIncUpdate;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
            public byte[] rgbReserved;
        }

        [DllImport("user32.dll")]
        private static extern IntPtr BeginPaint(IntPtr hWnd, out PAINTSTRUCT lpPaint);

        [DllImport("user32.dll")]
        private static extern bool EndPaint(IntPtr hWnd, ref PAINTSTRUCT lpPaint);

        [DllImport("user32.dll")]
        private static extern bool HideCaret(IntPtr hWnd);

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        private delegate void WinEventDelegate(IntPtr hWinEventHook, uint eventType,
            IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax,
            IntPtr hmodWinEventProc, WinEventDelegate lpfnWinEventProc,
            uint idProcess, uint idThread, uint dwFlags);

        [DllImport("user32.dll")]
        private static extern bool UnhookWinEvent(IntPtr hWinEventHook);

        [DllImport("user32.dll")]
        private static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll")]
        private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

        [DllImport("user32.dll")]
        private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint crKey,
            byte bAlpha, uint dwFlags);

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter,
            int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentProcessId();

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("imm32.dll")]
        private static extern IntPtr ImmGetContext(IntPtr hWnd);

        [DllImport("imm32.dll")]
        private static extern bool ImmReleaseContext(IntPtr hWnd, IntPtr hIMC);

        [DllImport("imm32.dll", CharSet = CharSet.Unicode,
            EntryPoint = "ImmGetCompositionStringW")]
        private static extern int ImmGetCompositionString(IntPtr hIMC, int dwIndex,
            IntPtr lpBuf, int dwBufLen);
    }
}
