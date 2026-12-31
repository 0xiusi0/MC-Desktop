// Designed & Programmed By Theseus_Xiusi
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace MCDesktop
{
    /// <summary>
    /// 图层锁定独立小窗口：固定贴在主窗口右上角内侧，不跟随鼠标、不穿透、不抢主窗口焦点。
    /// 未锁定时只显示锁定按钮；锁定后展开左右箭头和图层号输入框。
    /// </summary>
    public sealed class LayerLockForm : Form
    {
        public const string MaterialIdLocked = "ui/widget/locked_button";
        public const string MaterialIdUnlocked = "ui/widget/unlocked_button";
        public const string MaterialIdLockedHighlighted = "ui/widget/locked_button_highlighted";
        public const string MaterialIdUnlockedHighlighted = "ui/widget/unlocked_button_highlighted";
        public const string MaterialIdArrowLeft = "ui/recipe_book/page_backward";
        public const string MaterialIdArrowRight = "ui/recipe_book/page_forward";
        public const string MaterialIdArrowLeftHighlighted = "ui/recipe_book/page_backward_highlighted";
        public const string MaterialIdArrowRightHighlighted = "ui/recipe_book/page_forward_highlighted";
        public const string MaterialIdEditPrefix = "item/";
        public const string DefaultEditButtonMaterial = "diamond_pickaxe";
        private const string EditTooltipEnter = "进入编辑模式";
        private const string EditTooltipExit = "退出编辑模式";
        private const string LockTooltip = "锁定图层编辑";
        private const string TextFieldTexturePath =
            "Texture/UI/sprites/widget/text_field.png";
        private const string TextFieldHighlightedTexturePath =
            "Texture/UI/sprites/widget/text_field_highlighted.png";

        private const int GWL_EXSTYLE = -20;
        private const int WS_EX_NOACTIVATE = 0x08000000;
        private const int WS_EX_TOPMOST = 0x00000008;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WM_MOUSEACTIVATE = 0x0021;
        private const int MA_NOACTIVATE = 3;
        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_NOZORDER = 0x0004;
        private const uint SWP_NOACTIVATE = 0x0010;
        private const uint SWP_FRAMECHANGED = 0x0020;
        private const uint SWP_SHOWWINDOW = 0x0040;
        private const uint WM_SETREDRAW = 0x000B;
        private const int SW_HIDE = 0;
        private const int SW_SHOWNOACTIVATE = 4;
        private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        private static readonly IntPtr HWND_NOTOPMOST = new IntPtr(-2);

        private const double LockButtonLogical = 20.0;
        private const double EditButtonLogical = 20.0;
        private const double ArrowLogicalSize = 20.0;
        private const double InputLogicalWidth = 32.0;
        private const double InputLogicalHeight = 20.0;
        private const double GapLogical = 2.0;
        private const double HostMarginLogical = 4.0;

        private static readonly Color PanelColor = Color.FromArgb(198, 198, 198);
        private static readonly Color SlotColor = Color.FromArgb(139, 139, 139);
        private static readonly Color BorderColor = Color.FromArgb(55, 55, 55);
        private static readonly Color ArrowColor = Color.White;

        private enum HitPart
        {
            None,
            Edit,
            Lock,
            Left,
            Right,
        }

        private readonly PixelTextBox _input;
        private readonly Dictionary<string, Bitmap> _materialCache =
            new Dictionary<string, Bitmap>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _materialFailures =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _loggedOnce =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private Func<string, Bitmap> _materialLoader;
        private Func<string, Bitmap> _textureLoader;
        private Func<string, byte[]> _fontDataLoader;
        private TooltipService _tooltipService;
        private bool _hoverTooltipShown;
        private FontManager _fontManager;
        private Font _uiFont;
        private float _uiScale = 1f;
        private bool _isEditing;
        private bool _isLocked;
        private int _layer;
        private int _layerCount;
        private bool _isShown;
        private bool _disposed;
        private bool _topMost;
        private bool _suppressInputCommit;
        private bool _focusInputOnActivate;
        private bool _redrawBatchInput;
        private Rectangle _hostBounds;
        private bool _hasHostBounds;
        private HitPart _hoverPart = HitPart.None;

        private string _editButtonMaterial = DefaultEditButtonMaterial;
        private bool _hasEditButtonPosition;
        private float _editButtonLogicalX;
        private float _editButtonLogicalY;
        private bool _draggingEditButton;
        private Point _dragStartScreen;
        private Rectangle _dragStartEditRect;

        private Rectangle _barRect;
        private Rectangle _editButtonRect;
        private Rectangle _lockRect;
        private Rectangle _leftRect;
        private Rectangle _inputRect;
        private Rectangle _rightRect;

        public Func<int, int> RequestLayerSelected;
        public Action RequestReturnFocus;
        public Action RequestToggleEditing;
        public Action<float, float> EditButtonPositionChanged;

        public LayerLockForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = false;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            DoubleBuffered = true;
            BackColor = PanelColor;
            Padding = Padding.Empty;
            Margin = Padding.Empty;
            Text = "LayerLock";
            SetStyle(ControlStyles.UserPaint |
                     ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.ResizeRedraw, true);

            _input = new PixelTextBox
            {
                Dock = DockStyle.None,
                MaxLength = 6,
                Visible = false,
                ShortcutsEnabled = false,
                TabStop = true,
            };
            _input.SetFieldTexture(TextFieldTexturePath, TextFieldHighlightedTexturePath);
            _input.SetPlaceholder(string.Empty);
            _input.KeyDown += OnInputKeyDown;
            _input.MouseDown += OnInputMouseDown;
            _input.Leave += OnInputLeave;
            Controls.Add(_input);
            UpdateFont();
        }

        public static string NormalizeEditButtonMaterial(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return null;
            string value = raw.Trim().Replace('\\', '/');
            int colon = value.IndexOf(':');
            if (colon >= 0)
                value = value.Substring(colon + 1);
            int slash = value.LastIndexOf('/');
            if (slash >= 0)
                value = value.Substring(slash + 1);
            if (value.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                value = value.Substring(0, value.Length - 4);
            if (value.Length == 0)
                return null;
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                if (!(char.IsLetterOrDigit(c) || c == '_' || c == '-' || c == '.'))
                    return null;
            }
            if (value == "." || value == "..")
                return null;
            return value;
        }

        public void SetEditButtonMaterial(string material)
        {
            if (_disposed)
                return;
            string normalized = NormalizeEditButtonMaterial(material) ??
                                DefaultEditButtonMaterial;
            if (string.Equals(_editButtonMaterial, normalized,
                    StringComparison.OrdinalIgnoreCase))
                return;
            _editButtonMaterial = normalized;
            DisposeMaterialCache();
            ApplyWindowRegion();
            Invalidate();
        }

        public static bool IsEditButtonPositionUnset(float logicalX, float logicalY)
        {
            if (float.IsNaN(logicalX) || float.IsNaN(logicalY) ||
                float.IsInfinity(logicalX) || float.IsInfinity(logicalY))
                return true;
            return logicalX == -1f && logicalY == -1f;
        }

        public void SetEditButtonPosition(float logicalX, float logicalY)
        {
            if (_disposed)
                return;
            if (IsEditButtonPositionUnset(logicalX, logicalY))
            {
                _hasEditButtonPosition = false;
                _editButtonLogicalX = 0f;
                _editButtonLogicalY = 0f;
            }
            else
            {
                _hasEditButtonPosition = true;
                _editButtonLogicalX = logicalX;
                _editButtonLogicalY = logicalY;
            }
            ApplyLayoutAndPosition(ensureVisible: _isShown);
        }

        public bool IsInputFocused =>
            !_disposed && _isShown && IsHandleCreated &&
            _input != null && !_input.IsDisposed && _input.Focused;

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
            UpdateFont();
            _input?.SetUiScale(scale);
            ApplyLayoutAndPosition(ensureVisible: _isShown);
        }

        public void SetMaterialLoader(Func<string, Bitmap> loader)
        {
            if (_disposed)
                return;
            _materialLoader = loader;
            DisposeMaterialCache();
            Invalidate();
        }

        public void SetTopMost(bool topmost)
        {
            if (_disposed)
                return;
            _topMost = topmost;
            if (!IsHandleCreated)
                return;
            try
            {
                SetWindowPos(Handle, topmost ? HWND_TOPMOST : HWND_NOTOPMOST,
                    0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            }
            catch (Exception) { }
        }

        public void EnsureAboveMain()
        {
            if (_disposed || !_isShown || !IsHandleCreated)
                return;
            try
            {
                if (_topMost)
                    SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0,
                        SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
                else
                    SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0,
                        SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            }
            catch (Exception) { }
        }

        public void SetTooltipService(TooltipService service)
        {
            if (_disposed)
                return;
            _tooltipService = service;
            if (service == null)
                _hoverTooltipShown = false;
            else
                UpdateHoverTooltip();
        }

        public void SetResourceLoaders(Func<string, Bitmap> textureLoader,
            Func<string, byte[]> fontDataLoader)
        {
            if (_disposed)
                return;
            _textureLoader = textureLoader;
            _fontDataLoader = fontDataLoader;
            _input?.SetTextureLoader(textureLoader);
            RebuildFontManager();
            Invalidate();
        }

        public void RefreshMaterials()
        {
            if (_disposed)
                return;
            DisposeMaterialCache();
            _input?.SetTextureLoader(_textureLoader);
            RebuildFontManager();
            ApplyWindowRegion();
            Invalidate();
        }

        private void RebuildFontManager()
        {
            FontManager old = _fontManager;
            _fontManager = null;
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
                Logger.Info("LayerLock", "Create FontManager failed: " + ex.Message);
            }
            _input?.SetFontManager(_fontManager);
        }

        public void UpdateState(bool visible, bool editing, bool locked, int layer,
            int layerCount, Rectangle hostBounds)
        {
            if (_disposed)
                return;

            _layerCount = Math.Max(0, layerCount);
            if (hostBounds.Width > 0 && hostBounds.Height > 0)
            {
                _hostBounds = hostBounds;
                _hasHostBounds = true;
            }

            if (!visible || _layerCount <= 0)
            {
                HideForm();
                return;
            }

            bool wantLocked = editing && locked;
            int effective = wantLocked
                ? Math.Clamp(layer, 0, _layerCount - 1)
                : 0;

            _isEditing = editing;
            _isLocked = wantLocked;
            _layer = effective;
            if (_isLocked)
                SetInputText(_layer.ToString());
            ApplyLayoutAndPosition(ensureVisible: true);
        }

        public void EnsureTopMostAbove()
        {
            if (_disposed || !_isShown || !IsHandleCreated)
                return;
            try
            {
                SetWindowPos(Handle, _topMost ? HWND_TOPMOST : IntPtr.Zero,
                    0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            }
            catch (Exception) { }
        }

        private void UpdateFont()
        {
            Font old = _uiFont;
            try
            {
                _uiFont = new Font("Microsoft YaHei UI",
                    Math.Max(6f, 8f * _uiScale), FontStyle.Regular);
                if (_input != null)
                    _input.Font = _uiFont;
            }
            catch (Exception)
            {
                _uiFont = null;
            }
            try { old?.Dispose(); } catch (Exception) { }
        }

        private int Px(double logical) =>
            Math.Max(1, (int)Math.Round(logical * _uiScale));

        private int PxSigned(double logical) =>
            (int)Math.Round(logical * _uiScale);

        private void UpdateRects(int barOffsetX, int barOffsetY,
            int clientWidth, int clientHeight, int barWidth, int barHeight)
        {
            int button = Px(LockButtonLogical);
            int editSize = Px(EditButtonLogical);
            int gap = Px(GapLogical);
            int arrow = Px(ArrowLogicalSize);
            int inputW = Px(InputLogicalWidth);
            int inputH = Px(InputLogicalHeight);

            _barRect = new Rectangle(barOffsetX, barOffsetY, barWidth, barHeight);
            // 锁定按钮固定在控件栏右端；编辑按钮默认紧贴锁定按钮左侧，
            // 可在控件栏与整个世界范围的并集内拖动。
            _lockRect = new Rectangle(
                barOffsetX + barWidth - button,
                barOffsetY + (barHeight - button) / 2,
                button, button);
            int defaultEditX = _lockRect.Left - gap - editSize;
            // 逻辑坐标以控件栏左上角为原点，允许为负（拖进世界范围），
            // 因此这里不能用 Px()，否则负值会被钳到 1px。
            int editX = _hasEditButtonPosition
                ? barOffsetX + PxSigned(_editButtonLogicalX)
                : defaultEditX;
            int editY = _hasEditButtonPosition
                ? barOffsetY + PxSigned(_editButtonLogicalY)
                : barOffsetY + (barHeight - editSize) / 2;
            _editButtonRect = ClampEditButtonRect(new Rectangle(
                editX, editY, editSize, editSize), clientWidth, clientHeight);

            if (!_isEditing || !_isLocked)
            {
                _leftRect = Rectangle.Empty;
                _inputRect = Rectangle.Empty;
                _rightRect = Rectangle.Empty;
                return;
            }

            int x = barOffsetX;
            int arrowY = barOffsetY + (barHeight - arrow) / 2;
            _leftRect = new Rectangle(x, arrowY, arrow, arrow);
            x += arrow + gap;
            _inputRect = new Rectangle(x,
                barOffsetY + (barHeight - inputH) / 2, inputW, inputH);
            x += inputW + gap;
            _rightRect = new Rectangle(x, arrowY, arrow, arrow);
        }

        private Rectangle ClampEditButtonRect(Rectangle rect, int width, int height,
            Rectangle? anchor = null)
        {
            int maxX = Math.Max(0, width - rect.Width);
            int maxY = Math.Max(0, height - rect.Height);
            Rectangle clamped = new Rectangle(
                Math.Clamp(rect.X, 0, maxX),
                Math.Clamp(rect.Y, 0, maxY),
                rect.Width, rect.Height);
            if (!clamped.IntersectsWith(_lockRect))
                return clamped;

            // 禁止覆盖锁定按钮；拖动经过锁定按钮时沿离上一位置最近的边滑开，
            // 避免从侧边靠近时被瞬间弹到下方。
            Rectangle reference = anchor ?? rect;
            Rectangle best = clamped;
            long bestDist = long.MaxValue;
            void Consider(int x, int y)
            {
                Rectangle candidate = new Rectangle(
                    Math.Clamp(x, 0, maxX),
                    Math.Clamp(y, 0, maxY),
                    rect.Width, rect.Height);
                if (candidate.IntersectsWith(_lockRect))
                    return;
                long dx = candidate.X - reference.X;
                long dy = candidate.Y - reference.Y;
                long dist = dx * dx + dy * dy;
                if (dist < bestDist)
                {
                    bestDist = dist;
                    best = candidate;
                }
            }
            Consider(_lockRect.Left - rect.Width, rect.Y);
            Consider(_lockRect.Right, rect.Y);
            Consider(rect.X, _lockRect.Top - rect.Height);
            Consider(rect.X, _lockRect.Bottom);
            return best;
        }

        private void ApplyLayoutAndPosition(bool ensureVisible)
        {
            if (_disposed)
                return;

            int button = Px(LockButtonLogical);
            int editSize = Px(EditButtonLogical);
            int gap = Px(GapLogical);
            int arrow = Px(ArrowLogicalSize);
            int inputW = Px(InputLogicalWidth);
            int inputH = Px(InputLogicalHeight);
            int barHeight = Math.Max(Math.Max(button, editSize),
                Math.Max(arrow, inputH));
            // 控件栏始终按完整布局固定尺寸，锁定按钮固定在最右端；
            // 未锁定/非编辑状态仅通过 Region 裁剪可见组件。
            int barWidth = arrow + gap + inputW + gap + arrow + gap +
                           editSize + gap + button;

            Rectangle barBounds = CalculateBarBounds(barWidth, barHeight);
            Rectangle bounds = CalculateWindowBounds(barBounds);
            UpdateRects(
                barBounds.Left - bounds.Left, barBounds.Top - bounds.Top,
                bounds.Width, bounds.Height, barWidth, barHeight);

            if (!ensureVisible || _layerCount <= 0)
            {
                UpdateInputControl(show: false);
                ApplyWindowRegion();
                Invalidate();
                return;
            }

            if (!IsHandleCreated)
            {
                IntPtr forceHandle = Handle;
            }

            bool wasVisible = Visible;
            BeginRedrawBatch();
            try
            {
                if (wasVisible)
                {
                    if (Bounds != bounds)
                        MoveResizeNoZOrder(bounds);
                }
                else
                {
                    Bounds = bounds;
                }

                UpdateInputControl(show: _isEditing && _isLocked);
                ApplyWindowRegion();
                if (!wasVisible)
                {
                    Show();
                    _isShown = true;
                    RestoreNoActivate();
                    SetWindowPosShow(bounds);
                }
                else
                {
                    _isShown = true;
                }
            }
            finally
            {
                EndRedrawBatch();
            }

            if (wasVisible)
                RefreshHoverFromCursor();
        }

        private void MoveResizeNoZOrder(Rectangle bounds)
        {
            bool topMostNow = (GetWindowLong(Handle, GWL_EXSTYLE) & WS_EX_TOPMOST) != 0;
            if (_topMost && !topMostNow)
            {
                SetWindowPos(Handle, HWND_TOPMOST,
                    bounds.X, bounds.Y, bounds.Width, bounds.Height,
                    SWP_NOACTIVATE);
            }
            else
            {
                SetWindowPos(Handle, IntPtr.Zero,
                    bounds.X, bounds.Y, bounds.Width, bounds.Height,
                    SWP_NOACTIVATE | SWP_NOZORDER);
            }
        }

        private void SetWindowPosShow(Rectangle bounds)
        {
            bool topMostNow = (GetWindowLong(Handle, GWL_EXSTYLE) & WS_EX_TOPMOST) != 0;
            if (_topMost && !topMostNow)
            {
                SetWindowPos(Handle, HWND_TOPMOST,
                    bounds.X, bounds.Y, bounds.Width, bounds.Height,
                    SWP_NOACTIVATE | SWP_SHOWWINDOW);
            }
            else
            {
                SetWindowPos(Handle, IntPtr.Zero,
                    bounds.X, bounds.Y, bounds.Width, bounds.Height,
                    SWP_NOACTIVATE | SWP_NOZORDER | SWP_SHOWWINDOW);
            }
        }

        private void UpdateInputControl(bool show)
        {
            if (_input == null || _input.IsDisposed)
                return;
            if (show && _isLocked)
            {
                if (_input.Bounds != _inputRect)
                    _input.Bounds = _inputRect;
                if (!_input.Visible)
                    _input.Visible = true;
                if (_input.IsHandleCreated)
                    ShowWindow(_input.Handle, SW_SHOWNOACTIVATE);
                return;
            }
            // WinForms 子控件在父窗口尚未显示时 Visible 恒为 false，必须无条件写入隐藏状态，
            // 否则首次启动未锁定时输入框会按默认位置/尺寸显示在锁定按钮上。
            _suppressInputCommit = true;
            try { _input.Visible = false; }
            finally { _suppressInputCommit = false; }
            if (_input.IsHandleCreated)
                ShowWindow(_input.Handle, SW_HIDE);
            RestoreNoActivate();
        }

        private void BeginRedrawBatch()
        {
            _redrawBatchInput = false;
            if (!IsHandleCreated)
                return;
            SendMessage(Handle, WM_SETREDRAW, IntPtr.Zero, IntPtr.Zero);
            if (_input != null && !_input.IsDisposed && _input.IsHandleCreated)
            {
                SendMessage(_input.Handle, WM_SETREDRAW, IntPtr.Zero, IntPtr.Zero);
                _redrawBatchInput = true;
            }
        }

        private void EndRedrawBatch()
        {
            if (_redrawBatchInput && _input != null && !_input.IsDisposed &&
                _input.IsHandleCreated)
            {
                SendMessage(_input.Handle, WM_SETREDRAW, (IntPtr)1, IntPtr.Zero);
                _input.Invalidate(true);
                _input.Update();
            }
            _redrawBatchInput = false;
            if (!IsHandleCreated)
                return;
            SendMessage(Handle, WM_SETREDRAW, (IntPtr)1, IntPtr.Zero);
            Invalidate(true);
            Update();
        }

        private Rectangle CalculateBarBounds(int width, int height)
        {
            if (!_hasHostBounds)
                return new Rectangle(0, 0, width, height);

            int margin = Px(HostMarginLogical);
            int right = _hostBounds.Right - margin;
            // 控件栏固定在世界范围外的右上方：底边贴在世界顶边之外，整体不遮挡世界。
            int top = _hostBounds.Top - height - margin;
            int left = right - width;

            Rectangle work = Screen.FromRectangle(_hostBounds).WorkingArea;
            left = Math.Max(work.Left + 4, Math.Min(left, work.Right - width - 4));
            top = Math.Max(work.Top + 4, Math.Min(top, work.Bottom - height - 4));
            return new Rectangle(left, top, width, height);
        }

        private Rectangle CalculateWindowBounds(Rectangle barBounds)
        {
            if (!_hasHostBounds)
                return barBounds;
            // 窗口客户区覆盖“控件栏 + 世界范围”的并集，透明区域由 Region 裁剪，
            // 因此编辑按钮可以拖到世界内的任意位置而不影响世界交互。
            int left = Math.Min(barBounds.Left, _hostBounds.Left);
            int top = Math.Min(barBounds.Top, _hostBounds.Top);
            int right = Math.Max(barBounds.Right, _hostBounds.Right);
            int bottom = Math.Max(barBounds.Bottom, _hostBounds.Bottom);
            return new Rectangle(left, top, Math.Max(1, right - left),
                Math.Max(1, bottom - top));
        }

        private void HideForm()
        {
            if (_input != null && _input.Visible)
            {
                _suppressInputCommit = true;
                try { _input.Visible = false; }
                finally { _suppressInputCommit = false; }
            }
            RestoreNoActivate();
            _isShown = false;
            _hoverPart = HitPart.None;
            HideHoverTooltip();
            try
            {
                if (IsHandleCreated || Visible)
                    Hide();
            }
            catch (Exception) { }
        }

        private void SetInputText(string text)
        {
            if (_input == null || _input.IsDisposed)
                return;
            if (!string.Equals(_input.Text, text, StringComparison.Ordinal))
                _input.Text = text ?? string.Empty;
        }

        private void ResetInputText()
        {
            SetInputText(_layer.ToString());
        }

        private void ConfirmInputInternal()
        {
            if (!_isLocked || _layerCount <= 0)
                return;

            int target = _layer;
            string raw = _input.Text == null ? string.Empty : _input.Text.Trim();
            if (int.TryParse(raw, out int parsed))
                target = Math.Clamp(parsed, 0, _layerCount - 1);

            if (target != _layer)
                ApplyRequest(target);
            else
                ResetInputText();
        }

        private void ApplyRequest(int requested)
        {
            if (_disposed || RequestLayerSelected == null)
                return;

            int applied;
            try
            {
                applied = RequestLayerSelected(requested);
            }
            catch (Exception ex)
            {
                LogOnce("request", "LayerLock request failed: " + ex.Message);
                ResetInputText();
                return;
            }

            ApplyAppliedState(applied);
        }

        private void ApplyAppliedState(int applied)
        {
            if (_layerCount <= 0)
                return;
            bool locked = applied >= 0;
            int layer = locked ? Math.Clamp(applied, 0, _layerCount - 1) : 0;
            if (_isLocked == locked && _layer == layer)
                return;
            _isLocked = locked;
            _layer = layer;
            if (_isLocked)
                SetInputText(_layer.ToString());
            ApplyLayoutAndPosition(ensureVisible: _isShown);
        }

        private void ToggleLock()
        {
            if (_isLocked)
                ApplyRequest(-1);
            else
                ApplyRequest(Math.Max(0, _layerCount - 1));
        }

        private void AdjustLayer(int delta)
        {
            if (!_isLocked || _layerCount <= 0)
                return;
            int next = Math.Clamp(_layer + delta, 0, _layerCount - 1);
            if (next == _layer)
                return;
            ApplyRequest(next);
        }

        private bool CanGoLeft => _isLocked && _layer > 0;
        private bool CanGoRight => _isLocked && _layer < _layerCount - 1;

        private void BeginEditButtonDrag(Point clientPoint)
        {
            HideHoverTooltip();
            _draggingEditButton = true;
            _dragStartScreen = Cursor.Position;
            _dragStartEditRect = _editButtonRect;
            _hoverPart = HitPart.None;
            Cursor = Cursors.SizeAll;
            try { Capture = true; } catch (Exception) { }
        }

        private void UpdateEditButtonDrag()
        {
            if (!_draggingEditButton)
                return;
            Point screen = Cursor.Position;
            int dx = screen.X - _dragStartScreen.X;
            int dy = screen.Y - _dragStartScreen.Y;
            Rectangle proposed = new Rectangle(
                _dragStartEditRect.X + dx,
                _dragStartEditRect.Y + dy,
                _dragStartEditRect.Width,
                _dragStartEditRect.Height);
            Rectangle clamped = ClampEditButtonRect(
                proposed, ClientSize.Width, ClientSize.Height, _editButtonRect);
            if (clamped == _editButtonRect)
                return;
            _editButtonRect = clamped;
            _hasEditButtonPosition = true;
            _editButtonLogicalX = (_editButtonRect.X - _barRect.X) / _uiScale;
            _editButtonLogicalY = (_editButtonRect.Y - _barRect.Y) / _uiScale;
            ApplyWindowRegion();
            Invalidate();
        }

        private void EndEditButtonDrag(bool persist)
        {
            if (!_draggingEditButton)
                return;
            _draggingEditButton = false;
            try { Capture = false; } catch (Exception) { }
            Cursor = Cursors.Default;
            if (persist && _hasEditButtonPosition)
            {
                float x = (float)Math.Round(_editButtonLogicalX, 2);
                float y = (float)Math.Round(_editButtonLogicalY, 2);
                try { EditButtonPositionChanged?.Invoke(x, y); }
                catch (Exception ex)
                {
                    LogOnce("editmove", "Persist edit button position failed: " + ex.Message);
                }
            }
            RefreshHoverFromCursor();
        }

        private HitPart HitTest(Point point)
        {
            if (_editButtonRect.Contains(point))
                return HitPart.Edit;
            if (!_isEditing)
                return HitPart.None;
            if (_lockRect.Contains(point))
                return HitPart.Lock;
            if (!_isLocked)
                return HitPart.None;
            if (CanGoLeft && _leftRect.Contains(point))
                return HitPart.Left;
            if (CanGoRight && _rightRect.Contains(point))
                return HitPart.Right;
            return HitPart.None;
        }

        private void RefreshHoverFromCursor()
        {
            if (_disposed || !_isShown || !IsHandleCreated)
                return;
            Point client = PointToClient(Cursor.Position);
            HitPart part = ClientRectangle.Contains(client) ? HitTest(client) : HitPart.None;
            ApplyHover(part);
        }

        private void ApplyHover(HitPart part)
        {
            if (_hoverPart != part)
            {
                _hoverPart = part;
                Cursor = part == HitPart.None ? Cursors.Default : Cursors.Hand;
                Invalidate();
            }
            UpdateHoverTooltip();
        }

        private void UpdateHoverTooltip()
        {
            if (_tooltipService == null)
                return;
            string text = null;
            if (!_draggingEditButton)
            {
                if (_hoverPart == HitPart.Edit)
                    text = _isEditing ? EditTooltipExit : EditTooltipEnter;
                else if (_hoverPart == HitPart.Lock && _isEditing)
                    text = LockTooltip;
            }
            if (text == null)
            {
                HideHoverTooltip();
                return;
            }
            _hoverTooltipShown = true;
            _tooltipService.ShowText(text, Cursor.Position);
        }

        private void HideHoverTooltip()
        {
            if (!_hoverTooltipShown)
                return;
            _hoverTooltipShown = false;
            try { _tooltipService?.Hide(); } catch (Exception) { }
        }

        private void ClearNoActivateAndActivate()
        {
            if (_disposed || !_isLocked || !IsHandleCreated)
                return;
            try
            {
                int ex = GetWindowLong(Handle, GWL_EXSTYLE);
                if ((ex & WS_EX_NOACTIVATE) != 0)
                {
                    SetWindowLong(Handle, GWL_EXSTYLE, ex & ~WS_EX_NOACTIVATE);
                    SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0,
                        SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER |
                        SWP_NOACTIVATE | SWP_FRAMECHANGED);
                }
                if (GetForegroundWindow() != Handle)
                    Activate();
            }
            catch (Exception) { }
        }

        private void RestoreNoActivate()
        {
            if (!IsHandleCreated)
                return;
            try
            {
                int ex = GetWindowLong(Handle, GWL_EXSTYLE);
                if ((ex & WS_EX_NOACTIVATE) == 0)
                {
                    SetWindowLong(Handle, GWL_EXSTYLE, ex | WS_EX_NOACTIVATE);
                    SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0,
                        SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER |
                        SWP_NOACTIVATE | SWP_FRAMECHANGED);
                }
            }
            catch (Exception) { }
        }

        private void OnInputMouseDown(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left || !_isLocked)
                return;
            _focusInputOnActivate = true;
            ClearNoActivateAndActivate();
            if (GetForegroundWindow() == Handle)
                FocusInputNow();
            else
                Activate();
        }

        private void FocusInputNow()
        {
            if (_disposed || !_isLocked || _input == null || _input.IsDisposed)
                return;
            try
            {
                ActiveControl = _input;
                _input.Focus();
                _input.SelectAll();
            }
            catch (Exception) { }
        }

        protected override void OnActivated(EventArgs e)
        {
            base.OnActivated(e);
            if (_focusInputOnActivate)
            {
                _focusInputOnActivate = false;
                FocusInputNow();
            }
        }

        protected override void OnDeactivate(EventArgs e)
        {
            base.OnDeactivate(e);
            _focusInputOnActivate = false;
            if (_suppressInputCommit)
                RestoreNoActivate();
            else
            {
                if (_isLocked && _input != null && _input.Focused)
                    ConfirmInputInternal();
                RestoreNoActivate();
            }
        }

        private void OnInputKeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Enter)
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
                ConfirmInputInternal();
                RestoreNoActivate();
                _suppressInputCommit = true;
                try { RequestReturnFocus?.Invoke(); }
                finally { _suppressInputCommit = false; }
                return;
            }
            if (e.KeyCode == Keys.Escape)
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
                ResetInputText();
            }
        }

        private void OnInputLeave(object sender, EventArgs e)
        {
            if (_suppressInputCommit)
            {
                RestoreNoActivate();
                return;
            }
            ConfirmInputInternal();
            RestoreNoActivate();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (_draggingEditButton)
            {
                UpdateEditButtonDrag();
                return;
            }
            ApplyHover(HitTest(e.Location));
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            HideHoverTooltip();
            if (_draggingEditButton || _hoverPart == HitPart.None)
                return;
            _hoverPart = HitPart.None;
            Cursor = Cursors.Default;
            Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (!_isShown)
                return;

            if (e.Button == MouseButtons.Middle)
            {
                if (_editButtonRect.Contains(e.Location))
                    BeginEditButtonDrag(e.Location);
                return;
            }
            if (e.Button != MouseButtons.Left)
                return;

            HitPart part = HitTest(e.Location);
            if (part == HitPart.Edit)
            {
                try { RequestToggleEditing?.Invoke(); }
                catch (Exception ex)
                {
                    LogOnce("edit", "Toggle editing failed: " + ex.Message);
                }
                return;
            }
            if (part == HitPart.Lock)
            {
                ToggleLock();
                return;
            }
            if (part == HitPart.Left)
            {
                AdjustLayer(-1);
                return;
            }
            if (part == HitPart.Right)
            {
                AdjustLayer(1);
                return;
            }
            if (_isEditing && _isLocked && _inputRect.Contains(e.Location))
            {
                ClearNoActivateAndActivate();
                try { _input.Focus(); _input.SelectAll(); } catch (Exception) { }
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button == MouseButtons.Middle && _draggingEditButton)
                EndEditButtonDrag(persist: true);
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            if (_draggingEditButton && !Capture)
                EndEditButtonDrag(persist: true);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.None;
            g.InterpolationMode = InterpolationMode.NearestNeighbor;
            g.PixelOffsetMode = PixelOffsetMode.Half;

            if (_isEditing)
            {
                DrawLockButton(g);
                if (_isLocked)
                {
                    if (CanGoLeft)
                        DrawArrow(g, _leftRect, left: true,
                            hovered: _hoverPart == HitPart.Left);
                    if (CanGoRight)
                        DrawArrow(g, _rightRect, left: false,
                            hovered: _hoverPart == HitPart.Right);
                }
            }
            DrawEditButton(g);
        }

        private void DrawEditButton(Graphics g)
        {
            if (_editButtonRect.Width <= 0 || _editButtonRect.Height <= 0)
                return;
            if (!TryLoadEditButtonMaterial(out Bitmap material))
            {
                using (var fill = new SolidBrush(SlotColor))
                    g.FillRectangle(fill, _editButtonRect);
                using (var border = new Pen(BorderColor, Math.Max(1, Px(1))))
                    g.DrawRectangle(border, _editButtonRect.X, _editButtonRect.Y,
                        _editButtonRect.Width - 1, _editButtonRect.Height - 1);
                return;
            }

            if (_isEditing)
            {
                g.DrawImage(material, _editButtonRect);
                return;
            }
            DrawBitmapGrayscale(g, material, _editButtonRect, 0.7f);
        }

        private bool TryLoadEditButtonMaterial(out Bitmap bitmap)
        {
            bitmap = null;
            string material = string.IsNullOrEmpty(_editButtonMaterial)
                ? DefaultEditButtonMaterial
                : _editButtonMaterial;
            if (TryLoadMaterial(MaterialIdEditPrefix + material, out bitmap))
                return true;
            if (!string.Equals(material, DefaultEditButtonMaterial,
                    StringComparison.OrdinalIgnoreCase) &&
                TryLoadMaterial(MaterialIdEditPrefix + DefaultEditButtonMaterial,
                    out bitmap))
            {
                return true;
            }
            LogOnce("editmaterial:" + material,
                $"Edit button material '{material}' unavailable; using placeholder.");
            return false;
        }

        private void DrawLockButton(Graphics g)
        {
            bool hovered = _hoverPart == HitPart.Lock;
            string materialId = _isLocked
                ? (hovered ? MaterialIdLockedHighlighted : MaterialIdLocked)
                : (hovered ? MaterialIdUnlockedHighlighted : MaterialIdUnlocked);
            if (!TryLoadMaterial(materialId, out Bitmap material) && hovered)
                TryLoadMaterial(_isLocked ? MaterialIdLocked : MaterialIdUnlocked,
                    out material);
            if (material != null)
            {
                g.DrawImage(material, _lockRect);
                return;
            }

            using (var fill = new SolidBrush(SlotColor))
                g.FillRectangle(fill, _lockRect);
            using (var border = new Pen(BorderColor, Math.Max(1, Px(1))))
                g.DrawRectangle(border, _lockRect.X, _lockRect.Y,
                    _lockRect.Width - 1, _lockRect.Height - 1);
            DrawPadlock(g, _lockRect, _isLocked);
        }

        private void DrawPadlock(Graphics g, Rectangle rect, bool locked)
        {
            float bodyW = rect.Width * 0.5f;
            float bodyH = rect.Height * 0.36f;
            float bodyX = rect.X + (rect.Width - bodyW) / 2f;
            float bodyY = rect.Y + rect.Height * 0.46f;
            using var bodyBrush = new SolidBrush(ArrowColor);
            g.FillRectangle(bodyBrush, bodyX, bodyY, bodyW, bodyH);

            float shackleW = rect.Width * 0.34f;
            float shackleH = rect.Height * 0.36f;
            float shackleX = rect.X + (rect.Width - shackleW) / 2f;
            float shackleY = rect.Y + rect.Height * 0.18f;
            using var pen = new Pen(ArrowColor, Math.Max(1, Px(2)));
            if (locked)
            {
                g.DrawArc(pen, shackleX, shackleY,
                    shackleW, shackleH, 180f, 180f);
                g.DrawLine(pen, shackleX, shackleY + shackleH / 2f,
                    shackleX, shackleY + shackleH * 0.95f);
                g.DrawLine(pen, shackleX + shackleW, shackleY + shackleH / 2f,
                    shackleX + shackleW, shackleY + shackleH * 0.95f);
            }
            else
            {
                g.DrawArc(pen, shackleX + shackleW * 0.35f, shackleY,
                    shackleW, shackleH, 180f, 180f);
                g.DrawLine(pen, shackleX + shackleW * 0.35f,
                    shackleY + shackleH / 2f,
                    shackleX + shackleW * 0.35f,
                    shackleY + shackleH * 0.95f);
                g.DrawLine(pen, shackleX + shackleW * 1.35f,
                    shackleY + shackleH / 2f,
                    shackleX + shackleW * 1.35f,
                    shackleY + shackleH * 0.75f);
            }
        }

        private void DrawArrow(Graphics g, Rectangle rect, bool left, bool hovered)
        {
            if (rect.Width <= 0 || rect.Height <= 0)
                return;

            string arrowId = left ? MaterialIdArrowLeft : MaterialIdArrowRight;
            string highlightedId = left
                ? MaterialIdArrowLeftHighlighted
                : MaterialIdArrowRightHighlighted;
            bool hasArrow = TryLoadMaterial(
                hovered ? highlightedId : arrowId, out Bitmap arrow);
            if (!hasArrow && hovered)
                hasArrow = TryLoadMaterial(arrowId, out arrow);
            if (hasArrow && arrow != null)
            {
                g.DrawImage(arrow, GetArrowGlyphRect(rect, arrow));
                return;
            }

            using (var fill = new SolidBrush(SlotColor))
                g.FillRectangle(fill, rect);
            using (var border = new Pen(BorderColor, Math.Max(1, Px(1))))
                g.DrawRectangle(border, rect.X, rect.Y,
                    rect.Width - 1, rect.Height - 1);
            float cx = rect.X + rect.Width / 2f;
            float cy = rect.Y + rect.Height / 2f;
            float halfW = rect.Width * 0.2f;
            float halfH = rect.Height * 0.3f;
            PointF[] points = left
                ? new[]
                {
                    new PointF(cx - halfW, cy),
                    new PointF(cx + halfW, cy - halfH),
                    new PointF(cx + halfW, cy + halfH),
                }
                : new[]
                {
                    new PointF(cx + halfW, cy),
                    new PointF(cx - halfW, cy - halfH),
                    new PointF(cx - halfW, cy + halfH),
                };
            using var brush = new SolidBrush(ArrowColor);
            g.FillPolygon(brush, points);
        }

        private static Rectangle GetArrowGlyphRect(Rectangle rect, Bitmap arrow)
        {
            int glyphHeight = rect.Height;
            int glyphWidth = Math.Max(1,
                (int)Math.Round(arrow.Width * (glyphHeight / (double)arrow.Height)));
            if (glyphWidth > rect.Width)
            {
                glyphWidth = rect.Width;
                glyphHeight = Math.Max(1,
                    (int)Math.Round(arrow.Height * (glyphWidth / (double)arrow.Width)));
            }
            return new Rectangle(
                rect.X + (rect.Width - glyphWidth) / 2,
                rect.Y + (rect.Height - glyphHeight) / 2,
                glyphWidth, glyphHeight);
        }

        private void ApplyWindowRegion()
        {
            if (_disposed)
                return;
            try
            {
                using var path = new GraphicsPath();
                path.FillMode = FillMode.Winding;
                AddEditButtonRegion(path);
                if (_isEditing)
                {
                    AddRectangleRegion(path, _lockRect);
                    if (_isLocked)
                    {
                        AddRectangleRegion(path, _inputRect);
                        if (CanGoLeft)
                            AddArrowRegion(path, _leftRect, MaterialIdArrowLeft);
                        if (CanGoRight)
                            AddArrowRegion(path, _rightRect, MaterialIdArrowRight);
                    }
                }
                if (path.PointCount == 0)
                {
                    Region = null;
                    return;
                }
                Region old = Region;
                Region = new Region(path);
                try { old?.Dispose(); } catch (Exception) { }
            }
            catch (Exception ex)
            {
                LogOnce("region", "LayerLock region failed: " + ex.Message);
            }
        }

        private static void AddRectangleRegion(GraphicsPath path, Rectangle rect)
        {
            if (rect.Width > 0 && rect.Height > 0)
                path.AddRectangle(rect);
        }

        private void AddEditButtonRegion(GraphicsPath path)
        {
            Rectangle rect = _editButtonRect;
            if (rect.Width <= 0 || rect.Height <= 0)
                return;
            if (!TryLoadEditButtonMaterial(out Bitmap material) || material == null)
            {
                AddRectangleRegion(path, rect);
                return;
            }
            AddBitmapAlphaRegion(path, rect, material);
        }

        private void AddArrowRegion(GraphicsPath path, Rectangle rect, string materialId)
        {
            if (rect.Width <= 0 || rect.Height <= 0)
                return;
            if (!TryLoadMaterial(materialId, out Bitmap arrow) || arrow == null)
            {
                AddRectangleRegion(path, rect);
                return;
            }
            Rectangle glyphRect = GetArrowGlyphRect(rect, arrow);
            AddBitmapAlphaRegion(path, glyphRect, arrow);
        }

        private static void AddBitmapAlphaRegion(GraphicsPath path,
            Rectangle destination, Bitmap bitmap)
        {
            if (path == null || bitmap == null ||
                destination.Width <= 0 || destination.Height <= 0)
                return;

            // 用与 OnPaint 相同的 GDI+ 参数取样，避免手动缩放映射与真实绘制错位。
            using var sampled = new Bitmap(destination.Width, destination.Height,
                PixelFormat.Format32bppArgb);
            using (Graphics graphics = Graphics.FromImage(sampled))
            {
                graphics.Clear(Color.Transparent);
                graphics.SmoothingMode = SmoothingMode.None;
                graphics.InterpolationMode = InterpolationMode.NearestNeighbor;
                graphics.PixelOffsetMode = PixelOffsetMode.Half;
                graphics.DrawImage(bitmap,
                    new Rectangle(0, 0, destination.Width, destination.Height));
            }

            for (int y = 0; y < destination.Height; y++)
            {
                int runStart = -1;
                for (int x = 0; x <= destination.Width; x++)
                {
                    bool opaque = x < destination.Width &&
                        sampled.GetPixel(x, y).A > 0;
                    if (opaque && runStart < 0)
                        runStart = x;
                    else if (!opaque && runStart >= 0)
                    {
                        path.AddRectangle(new Rectangle(
                            destination.X + runStart, destination.Y + y,
                            x - runStart, 1));
                        runStart = -1;
                    }
                }
            }
        }

        private static void DrawBitmapGrayscale(Graphics g, Bitmap bitmap,
            Rectangle destination, float brightness)
        {
            if (bitmap == null)
                return;
            float b = Math.Clamp(brightness, 0f, 1f);
            float r = 0.299f * b;
            float gg = 0.587f * b;
            float bl = 0.114f * b;
            using var attributes = new ImageAttributes();
            var matrix = new ColorMatrix(new[]
            {
                new[] { r, r, r, 0f, 0f },
                new[] { gg, gg, gg, 0f, 0f },
                new[] { bl, bl, bl, 0f, 0f },
                new[] { 0f, 0f, 0f, 1f, 0f },
                new[] { 0f, 0f, 0f, 0f, 1f },
            });
            attributes.SetColorMatrix(matrix);
            g.DrawImage(bitmap, destination,
                0, 0, bitmap.Width, bitmap.Height, GraphicsUnit.Pixel, attributes);
        }

        private bool TryLoadMaterial(string materialId, out Bitmap bitmap)
        {
            bitmap = null;
            if (string.IsNullOrEmpty(materialId))
                return false;
            if (_materialCache.TryGetValue(materialId, out Bitmap cached))
            {
                bitmap = cached;
                return cached != null;
            }
            if (_materialFailures.Contains(materialId))
                return false;

            try
            {
                if (_materialLoader != null)
                    bitmap = _materialLoader(materialId);
            }
            catch (Exception ex)
            {
                LogOnce("material:" + materialId,
                    "LayerLock material failed: " + ex.Message);
            }

            if (bitmap == null)
            {
                _materialFailures.Add(materialId);
                LogOnce("material:" + materialId,
                    "LayerLock material unavailable; using fallback.");
                return false;
            }

            _materialCache[materialId] = bitmap;
            return true;
        }

        private void DisposeMaterialCache()
        {
            foreach (Bitmap bitmap in _materialCache.Values)
            {
                if (bitmap == null) continue;
                try { bitmap.Dispose(); } catch (Exception) { }
            }
            _materialCache.Clear();
            _materialFailures.Clear();
        }

        private void LogOnce(string key, string message)
        {
            if (string.IsNullOrEmpty(key) || !_loggedOnce.Add(key))
                return;
            Logger.Info("LayerLock", message);
        }

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW;
                return cp;
            }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_MOUSEACTIVATE && IsHandleCreated &&
                (GetWindowLong(Handle, GWL_EXSTYLE) & WS_EX_NOACTIVATE) != 0)
            {
                m.Result = (IntPtr)MA_NOACTIVATE;
                return;
            }
            base.WndProc(ref m);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            RestoreNoActivate();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                HideHoverTooltip();
                _disposed = true;
                _isShown = false;
                try { _input?.Dispose(); } catch (Exception) { }
                DisposeMaterialCache();
                try { _fontManager?.Dispose(); } catch (Exception) { }
                _fontManager = null;
                try { _uiFont?.Dispose(); } catch (Exception) { }
                _uiFont = null;
                try
                {
                    if (IsHandleCreated || Visible)
                        Hide();
                }
                catch (Exception) { }
            }
            base.Dispose(disposing);
        }

        [DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll")]
        private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter,
            int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hWnd, uint msg,
            IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();
    }
}
