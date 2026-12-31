// Designed & Programmed By Theseus_Xiusi
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace MCDesktop
{
    /// <summary>
    /// 编辑模式下跟随鼠标的快捷栏占位悬浮窗（第一版只画纯色占位图形）。
    /// 独立无 Owner 窗口：不抢焦点、不显示在任务栏、点击穿透、置顶。
    /// </summary>
    public sealed class HotbarOverlayForm : Form
    {
        private const int WS_EX_TRANSPARENT = 0x00000020;
        private const int WS_EX_LAYERED = 0x00080000;
        private const int WS_EX_NOACTIVATE = 0x08000000;

        public const string MaterialIdHotbar = "ui/hud/hotbar";
        public const string MaterialIdSelection = "ui/hud/hotbar_selection";

        public const int DefaultFollowIntervalMs = 8;
        private const int MinimumFollowIntervalMs = 8;
        private const int MaximumFollowIntervalMs = 250;
        private const double FollowLerpFactor = 0.5;

        private const double WidthRatio = 0.15;
        private const double HeightRatio = 0.05;
        private const int MinWidth = 240;
        private const int MinHeight = 48;
        private const int MouseGapPixels = 12;

        private const double IdleThresholdSeconds = 5.0;
        private const double IdleOpacity = 0.5;
        private const double FadeDurationSeconds = 0.3;

        private const double HotbarWidthRatio = 0.8;
        private const double ElementHeightRatio = 0.8;
        private const int SlotCount = HotbarManager.SlotCount;
        private const double SlotSlideTimeConstantSeconds = 0.035;
        private const double SlotSnapThreshold = 0.01;

        // 原版 HUD 逻辑像素尺寸：hotbar.png 182×22（1px 边框 + 9 个 20×20 槽位），
        // hotbar_selection.png 24×23，叠加在 20×20 槽位上方，相对快捷栏原点偏移 (-1 + 20*slot, -1)。
        private const double HotbarLogicalWidth = 182.0;
        private const double HotbarLogicalHeight = 22.0;
        private const double SlotPitchLogical = 20.0;
        private const double SelectionLogicalWidth = 24.0;
        private const double SelectionLogicalHeight = 23.0;
        private const double SelectionOffsetXLogical = -1.0;
        private const double SelectionOffsetYLogical = -1.0;
        private const double SlotCellOffsetLogical = 1.0;
        private const double SlotCellLogicalSize = 20.0;

        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_NOZORDER = 0x0004;
        private const uint SWP_NOACTIVATE = 0x0010;
        private const uint ULW_ALPHA = 0x00000002;
        private const byte AC_SRC_OVER = 0x00;
        private const byte AC_SRC_ALPHA = 0x01;
        private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);

        private static readonly Color HotbarFallbackColor = Color.FromArgb(72, 72, 72);
        private static readonly Color CheckboxFallbackColor = Color.White;
        private static readonly Color SlotDividerColor = Color.FromArgb(96, 255, 255, 255);

        private sealed class OverlayElement
        {
            public string MaterialId;
            public Color FallbackColor;
            public Rectangle Bounds;
        }

        private readonly OverlayElement _hotbarElement = new OverlayElement
        {
            MaterialId = MaterialIdHotbar,
            FallbackColor = HotbarFallbackColor,
        };
        private readonly OverlayElement _checkboxElement = new OverlayElement
        {
            MaterialId = MaterialIdSelection,
            FallbackColor = CheckboxFallbackColor,
        };

        private readonly Stopwatch _idleStopwatch = new Stopwatch();
        private readonly HashSet<string> _loggedOnce = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Bitmap> _materialCache =
            new Dictionary<string, Bitmap>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _materialFailures =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private Func<string, Bitmap> _materialLoader;
        private Bitmap _staticOverlayBitmap;
        private bool _staticOverlayDirty = true;
        private HotbarIconResolver _iconResolver;
        private readonly List<HotbarSlot> _slots = new List<HotbarSlot>();
        private string _slotsSignature = string.Empty;
        private Bitmap _layerBitmap;
        private IntPtr _layerHBitmap = IntPtr.Zero;
        private bool _layerHBitmapStale = true;
        private double _windowOpacity = 1.0;
        private double _hotbarScaleX = 1.0;
        private double _hotbarScaleY = 1.0;
        private System.Threading.Timer _followTimer;
        private volatile bool _hotbarVisible;
        private volatile bool _disposed;
        private int _tickQueued;
        private int _followIntervalMs = DefaultFollowIntervalMs;
        private int _followTickCount;
        private int _selectedSlot;
        private double _displayedSlot;
        private double _targetDisplayedSlot;
        private Point _lastMousePos;
        private string _layoutScreenDevice = string.Empty;
        private double _targetX;
        private double _targetY;
        private double _currentX;
        private double _currentY;
        private int _lastCommittedX = int.MinValue;
        private int _lastCommittedY = int.MinValue;
        private bool _positionInitialized;
        private bool _pinned;
        private float _uiScale = 1f;

        /// <summary>预留：未来“世界内按钮触发”显隐时感知状态变化；第一版不调用。</summary>
        public Action<bool> OnVisibilityChanged;

        public HotbarOverlayForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            DoubleBuffered = true;
            SetStyle(ControlStyles.UserPaint |
                     ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer, true);

            _followTimer = new System.Threading.Timer(
                OnTimerCallback, null, Timeout.Infinite, Timeout.Infinite);

            RecalculateMetrics();
        }

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= WS_EX_LAYERED | WS_EX_NOACTIVATE | WS_EX_TRANSPARENT;
                return cp;
            }
        }

        public bool IsHotbarVisible => _hotbarVisible;

        public int SelectedSlot => _selectedSlot;

        /// <summary>快捷栏主体在屏幕坐标系中的矩形（供物品栏对齐到其上方）。</summary>
        public Rectangle HotbarScreenBounds
        {
            get
            {
                if (!IsHandleCreated || IsDisposed)
                    return Rectangle.Empty;
                Rectangle bounds = _hotbarElement.Bounds;
                if (bounds.Width <= 0 || bounds.Height <= 0)
                    return Rectangle.Empty;
                return new Rectangle(Left + bounds.X, Top + bounds.Y, bounds.Width, bounds.Height);
            }
        }

        public void SetSelectedSlot(int index)
        {
            if (_disposed || IsDisposed)
                return;
            int clamped = Math.Clamp(index, 0, SlotCount - 1);
            if (_selectedSlot == clamped)
                return;

            if (!_hotbarVisible || !IsHandleCreated)
            {
                _selectedSlot = clamped;
                _displayedSlot = clamped;
                _targetDisplayedSlot = clamped;
                _windowOpacity = 1.0;
                _idleStopwatch.Reset();
                UpdateCheckboxBounds();
                return;
            }

            // 切换槽位属于用户操作：退出空闲半透明并重新开始空闲计时。
            _idleStopwatch.Restart();
            bool opacityRestored = false;
            if (_windowOpacity < 1.0)
            {
                _windowOpacity = 1.0;
                opacityRestored = true;
            }

            int rawDelta = clamped - _selectedSlot;
            _selectedSlot = clamped;

            // 0↔8 跨首尾直接落到目标槽位，避免选中框先出现在栏外/另一端造成“闪一下”。
            if (Math.Abs(rawDelta) == SlotCount - 1)
            {
                _displayedSlot = clamped;
                _targetDisplayedSlot = clamped;
                UpdateCheckboxBounds();
                if (_hotbarVisible && IsHandleCreated)
                    RenderAndPushLayered();
                return;
            }

            // 非跨首尾用连续槽位坐标做最短循环步进，快速滚轮时选中框沿同一方向跟踪。
            int delta = rawDelta;
            if (delta > SlotCount / 2)
                delta -= SlotCount;
            else if (delta < -(SlotCount / 2))
                delta += SlotCount;
            _targetDisplayedSlot += delta;

            if (opacityRestored)
                PushLayeredWindow();
        }

        /// <summary>注入 UI 贴图加载回调（materialId → Bitmap，调用方拥有返回的 Bitmap 由本窗体缓存/释放）。</summary>
        public void SetMaterialLoader(Func<string, Bitmap> loader)
        {
            _materialLoader = loader;
            RefreshMaterials();
        }

        /// <summary>注入快捷栏图标解析器（本窗体不直接持有 HotbarManager，槽位数据走 SetHotbarState 推送）。</summary>
        public void SetIconResolver(HotbarIconResolver resolver)
        {
            if (_disposed || IsDisposed)
            {
                try { resolver?.Dispose(); } catch (Exception) { }
                return;
            }
            if (ReferenceEquals(_iconResolver, resolver))
                return;

            try { _iconResolver?.Dispose(); } catch (Exception) { }
            _iconResolver = resolver;
            _staticOverlayDirty = true;
            if (_hotbarVisible && IsHandleCreated)
                RenderAndPushLayered();
        }

        /// <summary>贴图包切换后清空图标缓存（不立即重绘；由紧随其后的 RefreshMaterials 或下一帧重绘）。</summary>
        public void ClearIcons()
        {
            if (_disposed || IsDisposed)
                return;
            _iconResolver?.Clear();
            _staticOverlayDirty = true;
        }

        /// <summary>主窗口推送快捷栏槽位与选中槽位（深拷贝，避免持有 HotbarManager 引用）。</summary>
        public void SetHotbarState(IReadOnlyList<HotbarSlot> slots, int selectedSlot)
        {
            if (_disposed || IsDisposed)
                return;

            bool slotsChanged = UpdateSlotsSnapshot(slots);
            if (slotsChanged)
                _staticOverlayDirty = true;

            if (selectedSlot != _selectedSlot)
            {
                SetSelectedSlot(selectedSlot);
                return;
            }

            if (slotsChanged && _hotbarVisible && IsHandleCreated)
                RenderAndPushLayered();
        }

        /// <summary>材质包/世界切换后丢弃已加载的 UI 贴图并重绘。</summary>
        public void RefreshMaterials()
        {
            if (_disposed || IsDisposed)
                return;
            DisposeMaterialCache();
            _iconResolver?.Clear();
            _staticOverlayDirty = true;
            if (_hotbarVisible && IsHandleCreated)
                RenderAndPushLayered();
        }

        public int FollowIntervalMs => _followIntervalMs;

        public static int NormalizeFollowInterval(int intervalMs)
        {
            if (intervalMs <= 0)
                return DefaultFollowIntervalMs;
            return Math.Clamp(intervalMs, MinimumFollowIntervalMs, MaximumFollowIntervalMs);
        }

        public void SetFollowInterval(int intervalMs)
        {
            int normalized = NormalizeFollowInterval(intervalMs);
            if (_followIntervalMs == normalized)
                return;
            _followIntervalMs = normalized;
            if (_hotbarVisible && _followTimer != null)
            {
                try { _followTimer.Change(0, normalized); }
                catch (ObjectDisposedException) { }
            }
        }

        /// <summary>UI 缩放（运行时生效）：窗口尺寸按 UiScale 等比放大/缩小。</summary>
        public void SetUiScale(float scale)
        {
            if (_disposed || IsDisposed)
                return;
            scale = WorldLoader.NormalizeUiScale(scale);
            if (Math.Abs(_uiScale - scale) < 0.0001f)
                return;
            _uiScale = scale;
            try
            {
                Screen screen = _hotbarVisible ? GetScreenForPoint(Cursor.Position) : null;
                RecalculateMetrics(screen);
                if (_hotbarVisible && !_pinned)
                    ComputeTargetPosition(Cursor.Position, screen);
            }
            catch (Exception ex)
            {
                LogOnce("uiscale", "Hotbar overlay UI scale update failed: " + ex.Message);
            }
        }

        public bool IsPinned => _pinned;

        /// <summary>
        /// 静止模式：物品栏打开期间固定悬浮窗位置（屏幕坐标），暂停跟随、保持不透明、禁用空闲渐变。
        /// </summary>
        public void SetHotbarPinned(Point position)
        {
            if (_disposed || IsDisposed)
                return;
            _pinned = true;
            _targetX = position.X;
            _targetY = position.Y;
            _currentX = position.X;
            _currentY = position.Y;
            _positionInitialized = true;
            _windowOpacity = 1.0;
            _idleStopwatch.Reset();
            CommitCurrentPosition(force: true);
            if (_hotbarVisible && IsHandleCreated)
                PushLayeredWindow();
        }

        /// <summary>退出静止模式：恢复跟随鼠标（沿用原有插值，从当前位置追向鼠标）。</summary>
        public void ClearHotbarPinned()
        {
            if (_disposed || IsDisposed)
                return;
            if (!_pinned)
                return;
            _pinned = false;
            _lastMousePos = Cursor.Position;
            _idleStopwatch.Restart();
            if (_hotbarVisible && IsHandleCreated)
            {
                Screen screen = GetScreenForPoint(Cursor.Position);
                ComputeTargetPosition(Cursor.Position, screen);
            }
        }

        /// <summary>
        /// 统一的显隐入口：第一版由编辑模式驱动，未来可改为世界内按钮触发。
        /// </summary>
        public void SetHotbarVisible(bool visible)
        {
            if (_disposed || IsDisposed)
                return;
            if (_hotbarVisible == visible)
                return;

            _hotbarVisible = visible;
            try
            {
                if (visible)
                {
                    _pinned = false;
                    _displayedSlot = _selectedSlot;
                    _targetDisplayedSlot = _selectedSlot;
                    _windowOpacity = 1.0;
                    RecalculateMetrics();
                    _lastMousePos = Cursor.Position;
                    _idleStopwatch.Restart();
                    SnapToTarget(_lastMousePos);
                    Visible = true;
                    CommitCurrentPosition(force: true);
                    RenderAndPushLayered();
                    EnsureTopMostAbove();
                    if (_followTimer != null)
                        _followTimer.Change(0, _followIntervalMs);
                }
                else
                {
                    _pinned = false;
                    if (_followTimer != null)
                        _followTimer.Change(Timeout.Infinite, Timeout.Infinite);
                    Visible = false;
                    _windowOpacity = 1.0;
                    _idleStopwatch.Reset();
                    _currentX = _targetX;
                    _currentY = _targetY;
                    _displayedSlot = _selectedSlot;
                    _targetDisplayedSlot = _selectedSlot;
                    UpdateCheckboxBounds();
                }
            }
            catch (Exception ex)
            {
                if (_followTimer != null)
                {
                    try { _followTimer.Change(Timeout.Infinite, Timeout.Infinite); }
                    catch (ObjectDisposedException) { }
                }
                _idleStopwatch.Reset();
                try { Visible = false; } catch (Exception) { }
                _hotbarVisible = false;
                _windowOpacity = 1.0;
                LogOnce("visibility", "Hotbar overlay visibility change failed: " + ex.Message);
            }
        }

        /// <summary>分辨率/显示器变化后重算尺寸与位置。</summary>
        public void RefreshLayout()
        {
            if (IsDisposed)
                return;
            try
            {
                Point mouse = Cursor.Position;
                Screen screen = GetScreenForPoint(mouse);
                RecalculateMetrics(screen);
                if (_hotbarVisible)
                {
                    if (_pinned)
                    {
                        _targetX = _currentX;
                        _targetY = _currentY;
                        CommitCurrentPosition(force: true);
                    }
                    else
                    {
                        ComputeTargetPosition(mouse, screen);
                    }
                }
            }
            catch (Exception ex)
            {
                LogOnce("layout", "Hotbar overlay layout refresh failed: " + ex.Message);
            }
        }

        private void OnTimerCallback(object state)
        {
            if (_disposed || !_hotbarVisible || IsDisposed)
                return;
            if (Interlocked.CompareExchange(ref _tickQueued, 1, 0) != 0)
                return;

            try
            {
                if (_disposed || !_hotbarVisible || IsDisposed || !IsHandleCreated)
                {
                    Interlocked.Exchange(ref _tickQueued, 0);
                    return;
                }
                BeginInvoke(new Action(OnUiTick));
            }
            catch (Exception)
            {
                Interlocked.Exchange(ref _tickQueued, 0);
            }
        }

        private void OnUiTick()
        {
            try
            {
                if (_disposed || !_hotbarVisible || IsDisposed)
                    return;
                OnFollowTick();
            }
            catch (Exception ex)
            {
                LogOnce("tick", "Hotbar overlay follow tick failed: " + ex.Message);
            }
            finally
            {
                Interlocked.Exchange(ref _tickQueued, 0);
            }
        }

        private void OnFollowTick()
        {
            if (_pinned)
            {
                bool opacityNeedPush = false;
                if (_windowOpacity < 1.0)
                {
                    _windowOpacity = 1.0;
                    opacityNeedPush = true;
                }
                CommitCurrentPosition();
                // 静止模式不做周期性 HWND_TOPMOST 重提：会频繁重排置顶组，导致物品栏/拖拽图标闪动；
                // Z 序由主窗口 EnsureTopMost / EnsureUiTopMostAbove 统一维护。
                bool pinnedSelectionChanged = UpdateSlotAnimation();
                if (pinnedSelectionChanged)
                    RenderLayerBitmap();
                if (pinnedSelectionChanged || opacityNeedPush)
                    PushLayeredWindow();
                return;
            }

            Point mouse = Cursor.Position;
            Screen screen = GetScreenForPoint(mouse);
            if (screen != null &&
                !string.Equals(screen.DeviceName, _layoutScreenDevice,
                    StringComparison.OrdinalIgnoreCase))
            {
                RecalculateMetrics(screen);
            }

            bool needsOpacityPush = false;
            if (mouse != _lastMousePos)
            {
                _lastMousePos = mouse;
                _idleStopwatch.Restart();
                if (_windowOpacity < 1.0)
                {
                    _windowOpacity = 1.0;
                    needsOpacityPush = true;
                }
            }

            ComputeTargetPosition(mouse, screen);
            if (!_positionInitialized)
            {
                _currentX = _targetX;
                _currentY = _targetY;
                _positionInitialized = true;
            }
            else
            {
                _currentX += (_targetX - _currentX) * FollowLerpFactor;
                _currentY += (_targetY - _currentY) * FollowLerpFactor;
                if (Math.Abs(_targetX - _currentX) < 0.5 &&
                    Math.Abs(_targetY - _currentY) < 0.5)
                {
                    _currentX = _targetX;
                    _currentY = _targetY;
                }
            }

            CommitCurrentPosition();
            if ((_followTickCount++ % 30) == 0)
                EnsureTopMostAbove();

            bool selectionChanged = UpdateSlotAnimation();

            if (_idleStopwatch.IsRunning &&
                _idleStopwatch.Elapsed.TotalSeconds >= IdleThresholdSeconds &&
                _windowOpacity > IdleOpacity)
            {
                double step = (1.0 - IdleOpacity) *
                              (_followIntervalMs / 1000.0) /
                              FadeDurationSeconds;
                double next = Math.Clamp(Math.Max(IdleOpacity, _windowOpacity - step), 0.0, 1.0);
                if (Math.Abs(next - _windowOpacity) > 0.0001)
                {
                    _windowOpacity = next;
                    needsOpacityPush = true;
                }
            }

            // 每个跟随 Tick 最多只提交一次分层内容，避免先推旧选中框再推新选中框导致闪一下。
            if (selectionChanged)
                RenderLayerBitmap();
            if (selectionChanged || needsOpacityPush)
                PushLayeredWindow();
        }

        private static Screen GetScreenForPoint(Point point)
        {
            try
            {
                Screen screen = Screen.FromPoint(point);
                if (screen != null)
                    return screen;
            }
            catch (Exception) { }

            if (Screen.PrimaryScreen != null)
                return Screen.PrimaryScreen;
            Screen[] all = Screen.AllScreens;
            return all != null && all.Length > 0 ? all[0] : null;
        }

        private void RecalculateMetrics(Screen screen = null)
        {
            screen ??= GetScreenForPoint(Cursor.Position);
            Rectangle work = screen != null
                ? screen.WorkingArea
                : new Rectangle(0, 0, 1920, 1080);

            int baseWidth = Math.Max(MinWidth, (int)Math.Round(work.Width * WidthRatio));
            int baseHeight = Math.Max(MinHeight, (int)Math.Round(work.Height * HeightRatio));
            int width = Math.Max(1, (int)Math.Round(baseWidth * _uiScale));
            int height = Math.Max(1, (int)Math.Round(baseHeight * _uiScale));
            if (Width != width || Height != height)
                Size = new Size(width, height);

            int availableWidth = Math.Max(1, (int)Math.Round(width * HotbarWidthRatio));
            int availableHeight = Math.Max(1, (int)Math.Round(height * ElementHeightRatio));
            // 按原版 182×22 逻辑尺寸等比缩放：每格 20×20 仍保持正方形。
            double scale = Math.Min(
                availableWidth / HotbarLogicalWidth,
                availableHeight / HotbarLogicalHeight);
            if (scale <= 0)
                scale = 1.0;
            int hotbarWidth = Math.Max(1, (int)Math.Round(HotbarLogicalWidth * scale));
            int hotbarHeight = Math.Max(1, (int)Math.Round(HotbarLogicalHeight * scale));
            int startX = Math.Max(0, (width - hotbarWidth) / 2);
            int top = Math.Max(0, (height - hotbarHeight) / 2);

            _hotbarElement.Bounds = new Rectangle(startX, top, hotbarWidth, hotbarHeight);
            _hotbarScaleX = hotbarWidth / HotbarLogicalWidth;
            _hotbarScaleY = hotbarHeight / HotbarLogicalHeight;
            _staticOverlayDirty = true;
            UpdateCheckboxBounds();
            _layoutScreenDevice = screen?.DeviceName ?? string.Empty;
            if (_hotbarVisible && IsHandleCreated)
                RenderAndPushLayered();
        }

        /// <summary>把连续动画坐标折回 0..8 的可见槽位位置（跨首尾时从另一端进入，不横扫整条栏）。</summary>
        private double VisualDisplayedSlot
        {
            get
            {
                double value = _displayedSlot % SlotCount;
                if (value < 0)
                    value += SlotCount;
                return value;
            }
        }

        private void UpdateCheckboxBounds()
        {
            Rectangle hotbar = _hotbarElement.Bounds;
            if (hotbar.Width <= 0 || hotbar.Height <= 0)
                return;

            int selectionWidth = Math.Max(1,
                (int)Math.Round(SelectionLogicalWidth * _hotbarScaleX));
            int selectionHeight = Math.Max(1,
                (int)Math.Round(SelectionLogicalHeight * _hotbarScaleY));
            double slot = VisualDisplayedSlot;
            double left = hotbar.X +
                (SelectionOffsetXLogical + slot * SlotPitchLogical) * _hotbarScaleX;
            double top = hotbar.Y + SelectionOffsetYLogical * _hotbarScaleY;
            _checkboxElement.Bounds = new Rectangle(
                (int)Math.Round(left), (int)Math.Round(top),
                selectionWidth, selectionHeight);
        }

        private bool UpdateSlotAnimation()
        {
            double diff = _targetDisplayedSlot - _displayedSlot;
            if (Math.Abs(diff) < 0.0001)
                return false;

            double dtSeconds = Math.Max(0.001, _followIntervalMs / 1000.0);
            double alpha = 1.0 - Math.Exp(-dtSeconds / SlotSlideTimeConstantSeconds);
            Rectangle oldBounds = _checkboxElement.Bounds;
            _displayedSlot += diff * alpha;
            if (Math.Abs(_targetDisplayedSlot - _displayedSlot) < SlotSnapThreshold)
            {
                _displayedSlot = _targetDisplayedSlot;
                double normalized = _displayedSlot % SlotCount;
                if (normalized < 0)
                    normalized += SlotCount;
                _displayedSlot = normalized;
                _targetDisplayedSlot = normalized;
            }
            UpdateCheckboxBounds();
            return oldBounds != _checkboxElement.Bounds;
        }

        /// <summary>把悬浮窗重新提回置顶组最前，避免被同样置顶的主窗口盖住。</summary>
        public void EnsureTopMostAbove()
        {
            if (IsDisposed || !_hotbarVisible || !IsHandleCreated)
                return;
            try
            {
                SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0,
                    SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            }
            catch (Exception) { }
        }

        private void ComputeTargetPosition(Point mouse, Screen screen = null)
        {
            screen ??= GetScreenForPoint(mouse);
            Rectangle work = screen != null ? screen.WorkingArea : Rectangle.Empty;

            double x = mouse.X - Width / 2.0;
            double y = mouse.Y - Height - MouseGapPixels * _uiScale;
            if (work.Width > 0 && work.Height > 0)
            {
                double maxX = work.Right - Width;
                double maxY = work.Bottom - Height;
                x = Math.Max(work.Left, Math.Min(x, maxX));
                y = Math.Max(work.Top, Math.Min(y, maxY));
            }
            _targetX = x;
            _targetY = y;
        }

        private void SnapToTarget(Point mouse, Screen screen = null)
        {
            ComputeTargetPosition(mouse, screen);
            _currentX = _targetX;
            _currentY = _targetY;
            _positionInitialized = true;
            CommitCurrentPosition(force: true);
        }

        private void CommitCurrentPosition(bool force = false)
        {
            int x = (int)Math.Round(_currentX);
            int y = (int)Math.Round(_currentY);
            if (!force && x == _lastCommittedX && y == _lastCommittedY)
                return;

            _lastCommittedX = x;
            _lastCommittedY = y;
            if (IsHandleCreated)
            {
                SetWindowPos(Handle, IntPtr.Zero, x, y, 0, 0,
                    SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
            }
            else if (Location.X != x || Location.Y != y)
            {
                Location = new Point(x, y);
            }
        }

        // UpdateLayeredWindow 负责窗口内容，OnPaint 不参与绘制（保留空实现避免 WinForms 覆盖分层表面）。
        protected override void OnPaintBackground(PaintEventArgs e) { }

        protected override void OnPaint(PaintEventArgs e) { }

        private void RenderAndPushLayered()
        {
            if (_disposed || !IsHandleCreated)
                return;
            RenderLayerBitmap();
            PushLayeredWindow();
        }

        private void RenderLayerBitmap()
        {
            int width = Math.Max(1, ClientSize.Width);
            int height = Math.Max(1, ClientSize.Height);
            if (_layerBitmap == null ||
                _layerBitmap.Width != width || _layerBitmap.Height != height)
            {
                try { _layerBitmap?.Dispose(); } catch (Exception) { }
                _layerBitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            }

            EnsureStaticOverlayBitmap(width, height);

            using (Graphics graphics = Graphics.FromImage(_layerBitmap))
            {
                // 静态快捷栏底板（材质/占位）缓存一次；每帧只把动态选中框叠上去。
                graphics.CompositingMode = CompositingMode.SourceCopy;
                graphics.Clear(Color.Transparent);
                graphics.DrawImage(
                    _staticOverlayBitmap,
                    new Rectangle(0, 0, width, height),
                    0, 0, width, height, GraphicsUnit.Pixel);
                graphics.CompositingMode = CompositingMode.SourceOver;
                graphics.SmoothingMode = SmoothingMode.None;
                graphics.PixelOffsetMode = PixelOffsetMode.None;
                DrawSelectionOverlay(graphics);
            }
            _layerHBitmapStale = true;
        }

        private void EnsureStaticOverlayBitmap(int width, int height)
        {
            if (_staticOverlayBitmap == null ||
                _staticOverlayBitmap.Width != width ||
                _staticOverlayBitmap.Height != height)
            {
                try { _staticOverlayBitmap?.Dispose(); } catch (Exception) { }
                _staticOverlayBitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
                _staticOverlayDirty = true;
            }
            if (!_staticOverlayDirty)
                return;

            using (Graphics graphics = Graphics.FromImage(_staticOverlayBitmap))
            {
                graphics.Clear(Color.Transparent);
                graphics.SmoothingMode = SmoothingMode.None;
                graphics.PixelOffsetMode = PixelOffsetMode.None;
                DrawHotbarBackdrop(graphics);
                DrawHotbarIcons(graphics);
            }
            _staticOverlayDirty = false;
        }

        private void DrawHotbarIcons(Graphics graphics)
        {
            if (_iconResolver == null || _slots.Count == 0)
                return;

            Rectangle hotbar = _hotbarElement.Bounds;
            if (hotbar.Width <= 0 || hotbar.Height <= 0)
                return;

            graphics.SmoothingMode = SmoothingMode.None;
            graphics.InterpolationMode = InterpolationMode.NearestNeighbor;
            graphics.PixelOffsetMode = PixelOffsetMode.None;

            // hotbar.png 内每个槽位的 16×16 内区（逻辑坐标 x=3+20i、y=3），
            // 这里按贴图实际的最近邻映射求渲染后的内区像素矩形，
            // 再以该矩形的几何中心为锚点放置图标，避免逻辑坐标小数造成半像素偏右下。
            const double interiorOffset = 3.0;
            const double interiorSize = 16.0;
            TryLoadMaterial(_hotbarElement.MaterialId, out Bitmap hotbarMaterial);
            double textureWidth = hotbarMaterial != null && hotbarMaterial.Width > 0
                ? hotbarMaterial.Width : HotbarLogicalWidth;
            double textureHeight = hotbarMaterial != null && hotbarMaterial.Height > 0
                ? hotbarMaterial.Height : HotbarLogicalHeight;
            double interiorTopSource = interiorOffset * textureHeight / HotbarLogicalHeight;
            double interiorBottomSource =
                (interiorOffset + interiorSize) * textureHeight / HotbarLogicalHeight;
            int interiorTop = MapTextureBoundary(
                hotbar.Y, hotbar.Height, interiorTopSource, textureHeight);
            int interiorBottom = MapTextureBoundary(
                hotbar.Y, hotbar.Height, interiorBottomSource, textureHeight);
            int interiorHeight = Math.Max(1, interiorBottom - interiorTop);
            double slotCenterY = (interiorTop + interiorBottom) / 2.0;

            for (int i = 0; i < SlotCount; i++)
            {
                HotbarSlot slot = i < _slots.Count ? _slots[i] : null;
                if (slot == null || string.IsNullOrWhiteSpace(slot.Id) ||
                    string.Equals(slot.Type, "Empty", StringComparison.OrdinalIgnoreCase))
                    continue;

                double interiorX0 = interiorOffset + i * SlotPitchLogical;
                double interiorX0Source = interiorX0 * textureWidth / HotbarLogicalWidth;
                double interiorX1Source =
                    (interiorX0 + interiorSize) * textureWidth / HotbarLogicalWidth;
                int interiorLeft = MapTextureBoundary(
                    hotbar.X, hotbar.Width, interiorX0Source, textureWidth);
                int interiorRight = MapTextureBoundary(
                    hotbar.X, hotbar.Width, interiorX1Source, textureWidth);
                int interiorWidth = Math.Max(1, interiorRight - interiorLeft);
                double slotCenterX = (interiorLeft + interiorRight) / 2.0;

                int iconSize = Math.Max(1, Math.Min(interiorWidth, interiorHeight));
                Bitmap icon = null;
                try
                {
                    icon = _iconResolver.Resolve(slot.Type, slot.Id, slot.State, iconSize);
                }
                catch (Exception)
                {
                    icon = null;
                }
                if (icon == null)
                    continue;

                int iconWidth = interiorWidth;
                int iconHeight = interiorHeight;
                int x = (int)Math.Round(slotCenterX - iconWidth / 2.0);
                int y = (int)Math.Round(slotCenterY - iconHeight / 2.0);
                graphics.DrawImage(icon, new Rectangle(x, y, iconWidth, iconHeight));
            }
        }

        /// <summary>
        /// GDI+ NearestNeighbor 把目标像素映射回源贴图时使用的是四舍五入（源像素中心最近），
        /// 因此源边界 s 的第一个目标像素是 ceil(origin + (s - 0.5) * destSize / sourceSize)。
        /// </summary>
        private static int MapTextureBoundary(
            int destinationOrigin, int destinationSize,
            double sourceBoundary, double sourceSize)
        {
            if (destinationSize <= 0 || sourceSize <= 0)
                return destinationOrigin;
            return (int)Math.Ceiling(
                destinationOrigin + (sourceBoundary - 0.5) * destinationSize / sourceSize);
        }

        private bool UpdateSlotsSnapshot(IReadOnlyList<HotbarSlot> slots)
        {
            string signature = BuildSlotsSignature(slots);
            if (string.Equals(signature, _slotsSignature, StringComparison.Ordinal))
                return false;

            _slotsSignature = signature;
            _slots.Clear();
            if (slots != null)
            {
                int count = Math.Min(slots.Count, SlotCount);
                for (int i = 0; i < count; i++)
                {
                    HotbarSlot src = slots[i];
                    if (src == null)
                    {
                        _slots.Add(new HotbarSlot());
                        continue;
                    }
                    var copy = new HotbarSlot
                    {
                        Type = src.Type ?? "Empty",
                        Id = src.Id ?? string.Empty,
                    };
                    if (src.State != null && src.State.Count > 0)
                        copy.State = new Dictionary<string, string>(src.State, StringComparer.OrdinalIgnoreCase);
                    _slots.Add(copy);
                }
            }
            while (_slots.Count < SlotCount)
                _slots.Add(new HotbarSlot());
            return true;
        }

        private static string BuildSlotsSignature(IReadOnlyList<HotbarSlot> slots)
        {
            var sb = new StringBuilder();
            if (slots != null)
            {
                int count = Math.Min(slots.Count, SlotCount);
                for (int i = 0; i < count; i++)
                {
                    HotbarSlot slot = slots[i];
                    sb.Append(i).Append('=')
                      .Append(slot?.Type ?? "Empty").Append(':')
                      .Append(slot?.Id ?? string.Empty).Append(':');
                    if (slot?.State != null && slot.State.Count > 0)
                    {
                        foreach (KeyValuePair<string, string> pair in
                            slot.State.OrderBy(p => p.Key, StringComparer.Ordinal))
                            sb.Append(pair.Key).Append('=').Append(pair.Value).Append(';');
                    }
                    sb.Append('|');
                }
            }
            return sb.ToString();
        }

        private void DrawHotbarBackdrop(Graphics graphics)
        {
            OverlayElement element = _hotbarElement;
            if (element == null ||
                element.Bounds.Width <= 0 || element.Bounds.Height <= 0)
                return;

            if (TryLoadMaterial(element.MaterialId, out Bitmap material) &&
                material != null)
            {
                DrawMaterial(graphics, material, element.Bounds);
                return;
            }

            using var brush = new SolidBrush(element.FallbackColor);
            graphics.FillRectangle(brush, element.Bounds);
            DrawSlotDividers(graphics, element.Bounds);
        }

        private void DrawSelectionOverlay(Graphics graphics)
        {
            OverlayElement element = _checkboxElement;
            if (element == null ||
                element.Bounds.Width <= 0 || element.Bounds.Height <= 0)
                return;

            if (TryLoadMaterial(element.MaterialId, out Bitmap material) &&
                material != null)
            {
                DrawMaterial(graphics, material, element.Bounds);
                return;
            }

            Rectangle fallback = GetFallbackSelectionBounds();
            using var brush = new SolidBrush(element.FallbackColor);
            graphics.FillRectangle(brush, fallback);
        }

        private static void DrawMaterial(Graphics graphics, Bitmap material, Rectangle destination)
        {
            bool downscale =
                material.Width > destination.Width * 2 ||
                material.Height > destination.Height * 2;
            graphics.InterpolationMode = downscale
                ? InterpolationMode.HighQualityBilinear
                : InterpolationMode.NearestNeighbor;
            graphics.DrawImage(material, destination);
        }

        private Rectangle GetFallbackSelectionBounds()
        {
            Rectangle hotbar = _hotbarElement.Bounds;
            if (hotbar.Width <= 0 || hotbar.Height <= 0)
                return _checkboxElement.Bounds;

            double slot = VisualDisplayedSlot;
            int x = hotbar.X + (int)Math.Round(
                (SlotCellOffsetLogical + slot * SlotPitchLogical) * _hotbarScaleX);
            int y = hotbar.Y + (int)Math.Round(SlotCellOffsetLogical * _hotbarScaleY);
            int w = Math.Max(1, (int)Math.Round(SlotCellLogicalSize * _hotbarScaleX));
            int h = Math.Max(1, (int)Math.Round(SlotCellLogicalSize * _hotbarScaleY));
            return new Rectangle(x, y, w, h);
        }

        private void DrawSlotDividers(Graphics graphics, Rectangle hotbarBounds)
        {
            if (hotbarBounds.Width < SlotCount || hotbarBounds.Height <= 0)
                return;
            using var pen = new Pen(SlotDividerColor, 1f);
            int y0 = hotbarBounds.Y +
                     (int)Math.Round(SlotCellOffsetLogical * _hotbarScaleY);
            int y1 = hotbarBounds.Y +
                     (int)Math.Round((SlotCellOffsetLogical + SlotCellLogicalSize) * _hotbarScaleY) - 1;
            for (int i = 1; i < SlotCount; i++)
            {
                int x = hotbarBounds.X + (int)Math.Round(
                    (SlotCellOffsetLogical + i * SlotPitchLogical) * _hotbarScaleX);
                graphics.DrawLine(pen, x, y0, x, y1);
            }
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
                    $"Hotbar overlay material '{materialId}' load failed: {ex.Message}");
            }

            if (bitmap == null)
            {
                _materialFailures.Add(materialId);
                LogOnce("material:" + materialId,
                    $"Hotbar overlay material '{materialId}' unavailable; using fallback.");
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

        private void PushLayeredWindow()
        {
            if (_disposed || !IsHandleCreated || _layerBitmap == null)
                return;

            IntPtr createdHandle = IntPtr.Zero;
            IntPtr useHandle = _layerHBitmap;
            if (useHandle == IntPtr.Zero || _layerHBitmapStale)
            {
                try
                {
                    createdHandle = _layerBitmap.GetHbitmap(Color.FromArgb(0));
                }
                catch (Exception ex)
                {
                    LogOnce("layerbitmap", "Hotbar overlay GetHbitmap failed: " + ex.Message);
                    return;
                }
                if (createdHandle == IntPtr.Zero)
                    return;
                useHandle = createdHandle;
            }

            IntPtr screenDc = IntPtr.Zero;
            IntPtr memDc = IntPtr.Zero;
            IntPtr oldObject = IntPtr.Zero;
            bool updated = false;
            try
            {
                screenDc = GetDC(IntPtr.Zero);
                if (screenDc != IntPtr.Zero)
                {
                    memDc = CreateCompatibleDC(screenDc);
                    if (memDc != IntPtr.Zero)
                    {
                        oldObject = SelectObject(memDc, useHandle);
                        if (oldObject != IntPtr.Zero)
                        {
                            var size = new NativeSize
                            {
                                cx = _layerBitmap.Width,
                                cy = _layerBitmap.Height,
                            };
                            var source = new NativePoint { x = 0, y = 0 };
                            byte alpha = (byte)Math.Clamp(
                                (int)Math.Round(_windowOpacity * 255.0), 0, 255);
                            var blend = new BlendFunction
                            {
                                BlendOp = AC_SRC_OVER,
                                BlendFlags = 0,
                                SourceConstantAlpha = alpha,
                                AlphaFormat = AC_SRC_ALPHA,
                            };
                            updated = UpdateLayeredWindow(
                                Handle, IntPtr.Zero, IntPtr.Zero, ref size,
                                memDc, ref source, 0, ref blend, ULW_ALPHA);
                            if (!updated)
                            {
                                LogOnce("updateLayered",
                                    "Hotbar overlay UpdateLayeredWindow failed: " +
                                    Marshal.GetLastWin32Error());
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                LogOnce("updateLayered", "Hotbar overlay UpdateLayeredWindow failed: " + ex.Message);
            }
            finally
            {
                if (oldObject != IntPtr.Zero && memDc != IntPtr.Zero)
                    SelectObject(memDc, oldObject);
                if (memDc != IntPtr.Zero)
                    DeleteDC(memDc);
                if (screenDc != IntPtr.Zero)
                    ReleaseDC(IntPtr.Zero, screenDc);
            }

            if (createdHandle != IntPtr.Zero)
            {
                if (updated)
                {
                    if (_layerHBitmap != IntPtr.Zero)
                    {
                        try { DeleteObject(_layerHBitmap); } catch (Exception) { }
                    }
                    _layerHBitmap = createdHandle;
                    _layerHBitmapStale = false;
                }
                else
                {
                    try { DeleteObject(createdHandle); } catch (Exception) { }
                }
            }
        }

        private void ReleaseLayerHBitmap()
        {
            _layerHBitmapStale = true;
            if (_layerHBitmap == IntPtr.Zero)
                return;
            try { DeleteObject(_layerHBitmap); } catch (Exception) { }
            _layerHBitmap = IntPtr.Zero;
        }

        private void LogOnce(string key, string message)
        {
            if (_loggedOnce.Add(key))
                Logger.Info("Overlay", message);
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            ReleaseLayerHBitmap();
            base.OnHandleDestroyed(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _disposed = true;
                _hotbarVisible = false;
                if (_followTimer != null)
                {
                    try { _followTimer.Change(Timeout.Infinite, Timeout.Infinite); }
                    catch (ObjectDisposedException) { }
                    try { _followTimer.Dispose(); } catch (Exception) { }
                    _followTimer = null;
                }
                Interlocked.Exchange(ref _tickQueued, 0);
                _idleStopwatch.Reset();
                ReleaseLayerHBitmap();
                try { _layerBitmap?.Dispose(); } catch (Exception) { }
                _layerBitmap = null;
                try { _staticOverlayBitmap?.Dispose(); } catch (Exception) { }
                _staticOverlayBitmap = null;
                try { _iconResolver?.Dispose(); } catch (Exception) { }
                _iconResolver = null;
                DisposeMaterialCache();
                try { Visible = false; } catch (Exception) { }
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
        private static extern IntPtr GetDC(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteDC(IntPtr hdc);

        [DllImport("gdi32.dll")]
        private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr hObject);
    }
}
