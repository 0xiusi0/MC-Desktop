// Designed & Programmed By Theseus_Xiusi
using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace MCDesktop
{
    /// <summary>
    /// 物品栏搜索标签使用的独立输入窗。物品栏主窗体是 UpdateLayeredWindow 分层窗，
    /// 子控件无法正常显示；搜索框用独立顶层窗体承载原生 TextBox，以支持 IME 与正常焦点。
    /// </summary>
    public sealed class SearchBoxForm : Form
    {
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_NOACTIVATE = 0x0010;
        private const uint SWP_SHOWWINDOW = 0x0040;
        private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);

        private readonly PixelTextBox _textBox;
        private float _uiScale = 0f;
        private bool _isShown;
        private bool _suppressTextChanged;
        private bool _disposed;

        public event Action<string> QueryChanged;

        public SearchBoxForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            DoubleBuffered = true;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            TopMost = true;
            BackColor = Color.FromArgb(139, 139, 139);
            Padding = Padding.Empty;
            Margin = Padding.Empty;
            Text = "搜索";

            _textBox = new PixelTextBox();
            _textBox.TextChanged += (s, e) =>
            {
                if (!_suppressTextChanged)
                    QueryChanged?.Invoke(_textBox.Text ?? string.Empty);
            };
            _textBox.KeyDown += OnTextBoxKeyDown;
            Controls.Add(_textBox);
            SetUiScale(1f);
        }

        public bool IsInputFocused =>
            !_disposed && _isShown && IsHandleCreated && _textBox.Focused;

        public IntPtr VisibleHandle =>
            !_disposed && _isShown && IsHandleCreated ? Handle : IntPtr.Zero;

        public string Query => _textBox.Text ?? string.Empty;

        public void SetTextureLoader(Func<string, Bitmap> loader)
        {
            if (_disposed)
                return;
            _textBox.SetTextureLoader(loader);
        }

        public void SetFontManager(FontManager fontManager)
        {
            if (_disposed)
                return;
            _textBox.SetFontManager(fontManager);
        }

        public void SetUiScale(float scale)
        {
            if (_disposed)
                return;
            scale = scale <= 0f ? 1f : scale;
            if (Math.Abs(_uiScale - scale) < 0.0001f)
                return;
            _uiScale = scale;
            _textBox.SetUiScale(scale);
        }

        public void ShowAt(Rectangle screenBounds, float scale, bool focusInput)
        {
            if (_disposed || screenBounds.Width <= 0 || screenBounds.Height <= 0)
                return;
            SetUiScale(scale);
            if (!IsHandleCreated)
            {
                IntPtr forceHandle = Handle;
            }

            _isShown = true;
            Bounds = screenBounds;
            if (!Visible)
                Show();
            SetWindowPos(Handle, HWND_TOPMOST,
                screenBounds.X, screenBounds.Y, screenBounds.Width, screenBounds.Height,
                SWP_NOACTIVATE | SWP_SHOWWINDOW);
            if (focusInput)
                FocusInput();
        }

        public void FocusInput()
        {
            if (_disposed || !_isShown)
                return;
            try
            {
                if (!Visible)
                    Show();
                if (GetForegroundWindow() != Handle)
                    Activate();
                _textBox.Focus();
                _textBox.SelectionStart = _textBox.TextLength;
            }
            catch (Exception)
            {
            }
        }

        public void HideSearchBox()
        {
            if (_disposed)
                return;
            _isShown = false;
            _suppressTextChanged = true;
            try { _textBox.Text = string.Empty; }
            finally { _suppressTextChanged = false; }
            if (IsHandleCreated || Visible)
            {
                try { Hide(); } catch (Exception) { }
            }
        }

        public void EnsureTopMostAbove()
        {
            if (_disposed || !_isShown || !IsHandleCreated)
                return;
            SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }

        private void OnTextBoxKeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape)
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
            }
        }

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= WS_EX_TOOLWINDOW;
                return cp;
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _disposed = true;
                _isShown = false;
                try { _textBox?.Dispose(); } catch (Exception) { }
                if (IsHandleCreated || Visible)
                {
                    try { Hide(); } catch (Exception) { }
                }
            }
            base.Dispose(disposing);
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter,
            int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();
    }
}
