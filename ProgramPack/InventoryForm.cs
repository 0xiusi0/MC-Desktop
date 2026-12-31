// Designed & Programmed By Theseus_Xiusi
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace MCDesktop
{
    /// <summary>
    /// 原版创造模式风格的物品栏窗口：分层透明窗口 + 顶部图标标签 + 9×5 网格 + 滚动条 + 快捷栏行。
    /// 支持创造模式物品栏与快捷栏行之间的拖拽交互（物品栏格子为无限源）。
    /// </summary>
    public sealed class InventoryForm : Form
    {
        private const int WS_EX_LAYERED = 0x00080000;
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

        // 原版创造模式物品栏逻辑尺寸（与 tab_items.png 贴图一致）
        private const int PanelWidth = 195;
        private const int PanelHeight = 136;
        private const int PanelTop = 28;
        private const int GridColumns = 9;
        private const int GridRows = 5;
        private const int GridLeft = 8;
        private const int GridTopInPanel = 17;
        private const int SlotSize = 18;
        private const int IconSize = 16;
        private const int HotbarTopInPanel = 111;
        // 滚动条轨道（tab_items.png 内 x=174..187、y=17..128：上边框 1px、内部 y=18..127 高 110px、下高光 1px）
        private const int ScrollXInPanel = 175;
        private const int ScrollTopInPanel = 18;
        private const int ScrollTrackHeight = 110;
        private const int ScrollerWidth = 12;
        private const int ScrollerHeight = 15;
        private const int TabWidth = 26;
        private const int TabHeight = 32;
        private const int TabStep = 27;
        // 原版创造物品栏底部还有一排分类标签，窗口向下留出 28px。
        private const int BottomTabHeight = 28;
        private const int BottomTabOverlap = 4;
        // 第一个标签与面板左外边框对齐（原版创世物品栏的标签行从面板最左列开始）
        private const int TabStartX = 0;
        // 图标在完整 32px 标签体内居中（底部 4px 会被面板遮住；参考原版图标中心在标签顶下 17px 处）
        private const int TabIconX = 5;
        private const int TabIconY = 9;
        private const string SearchTabId = "__search__";
        private const string SearchTabName = "搜索物品";
        private const int SearchBoxLeft = 80;
        private const int SearchBoxWidth = 90;
        private const int SearchBoxTopInPanel = 4;
        private const int SearchBoxHeight = 12;

        private const string PanelTexturePath =
            "Texture/UI/container/creative_inventory/tab_items.png";
        private const string TabSelectedFirstTexturePath =
            "Texture/UI/sprites/container/creative_inventory/tab_top_selected_1.png";
        private const string TabSelectedMiddleTexturePath =
            "Texture/UI/sprites/container/creative_inventory/tab_top_selected_2.png";
        private const string TabSelectedLastTexturePath =
            "Texture/UI/sprites/container/creative_inventory/tab_top_selected_7.png";
        private const string TabUnselectedTexturePath =
            "Texture/UI/sprites/container/creative_inventory/tab_top_unselected_1.png";
        private const string TabSelectedBottomTexturePath =
            "Texture/UI/sprites/container/creative_inventory/tab_bottom_selected_1.png";
        private const string TabUnselectedBottomTexturePath =
            "Texture/UI/sprites/container/creative_inventory/tab_bottom_unselected_1.png";
        private const string ScrollerTexturePath =
            "Texture/UI/sprites/container/creative_inventory/scroller.png";
        private const string ScrollerDisabledTexturePath =
            "Texture/UI/sprites/container/creative_inventory/scroller_disabled.png";
        private const string SlotHighlightTexturePath =
            "Texture/UI/sprites/container/slot_highlight_back.png";

        private static readonly Color PanelColor = Color.FromArgb(198, 198, 198);
        private static readonly Color PanelBorderColor = Color.FromArgb(55, 55, 55);
        private static readonly Color SlotBackColor = Color.FromArgb(139, 139, 139);
        private static readonly Color SlotDarkColor = Color.FromArgb(55, 55, 55);
        private static readonly Color SlotLightColor = Color.FromArgb(255, 255, 255);
        private static readonly Color TitleColor = Color.FromArgb(64, 64, 64);

        private readonly Font _font;
        private FontManager _fontManager;
        private Func<string, byte[]> _fontDataLoader;
        private readonly List<InventoryTab> _tabs = new List<InventoryTab>();
        private readonly List<Rectangle> _tabRects = new List<Rectangle>();
        private readonly List<HotbarSlot> _slots = new List<HotbarSlot>();
        private readonly List<SearchEntry> _searchEntries = new List<SearchEntry>();
        private InventoryTab _searchTab;
        private SearchBoxForm _searchBox;
        private readonly HashSet<string> _loggedTextureFailures =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private HotbarIconResolver _iconResolver;
        private TooltipService _tooltipService;
        private Func<string, Bitmap> _textureLoader;
        private bool _texturesLoaded;
        private bool _texturesDirty = true;
        private Bitmap _panelBitmap;
        private Bitmap _tabSelectedFirstBitmap;
        private Bitmap _tabSelectedMiddleBitmap;
        private Bitmap _tabSelectedLastBitmap;
        private Bitmap _tabUnselectedBitmap;
        private Bitmap _tabSelectedBottomBitmap;
        private Bitmap _tabUnselectedBottomBitmap;
        private Bitmap _scrollerBitmap;
        private Bitmap _scrollerDisabledBitmap;
        private Bitmap _slotHighlightBitmap;

        private Bitmap _layerBitmap;
        private Bitmap _logicalBitmap;
        private IntPtr _layerHBitmap = IntPtr.Zero;
        private bool _layerHBitmapStale = true;
        private int _logicalWidth = PanelWidth;
        private int _logicalHeight = PanelTop + PanelHeight;
        private int _windowWidth = PanelWidth;
        private int _windowHeight = PanelTop + PanelHeight;
        private float _uiScale = 1f;
        private bool _isShown;
        private bool _disposed;

        private int _activeTab;
        private int _scrollRow;
        private string _slotsSignature = string.Empty;
        private bool _scrollbarDragging;
        private int _scrollDragOffset;

        // 拖拽状态
        private HotbarSlot _heldItem;
        private int _heldHotbarSource = -1;
        private bool _mouseDragging;
        // 本次按下拿起物品时的来源（用于区分“点按拿起”和“拖拽放下”）
        private int _dragStartHotbarIndex = -1;
        private int _dragStartFlatIndex = -1;
        private bool _dragMoved;
        private DragIconForm _dragIconForm;
        private System.Windows.Forms.Timer _dragTimer;
        private int _hoverKind;      // 0 = 无，1 = 网格格子，2 = 快捷栏槽位
        private int _hoverIndex;

        // 重绘合并：滚动条拖动/滚轮连续触发时每帧最多重绘一次
        private System.Windows.Forms.Timer _redrawTimer;
        private bool _redrawPending;

        // 图标后台预加载
        private int _iconPrefetchVersion;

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

        /// <summary>物品栏快捷栏行被拖拽修改后通知主窗口写回 HotbarManager 并保存/广播。</summary>
        public Action<IReadOnlyList<HotbarSlot>> OnHotbarStateEdited;

        /// <summary>需要把键盘焦点还给主窗口时调用（切回普通标签 / 点击搜索框外区域）。</summary>
        public Action OnRequestReturnFocus;

        private sealed class SearchEntry
        {
            public string Type;
            public string Id;
            public Dictionary<string, string> State;
        }

        public InventoryForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            DoubleBuffered = true;
            SetStyle(ControlStyles.UserPaint |
                     ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer, true);
            _font = new Font("Microsoft YaHei UI", 9f, FontStyle.Regular, GraphicsUnit.Point);
            _dragTimer = new System.Windows.Forms.Timer { Interval = 15 };
            _dragTimer.Tick += (s, e) => OnDragTimerTick();
            UpdateWindowWidth();
        }

        protected override bool ShowWithoutActivation => true;

        public bool IsShown => _isShown;

        public bool HasHeldItem => _heldItem != null;

        public bool IsSearchInputFocused =>
            !_disposed && _searchBox != null && !_searchBox.IsDisposed &&
            _searchBox.IsInputFocused;

        public IntPtr SearchBoxHandle =>
            !_disposed && _searchBox != null && !_searchBox.IsDisposed
                ? _searchBox.VisibleHandle
                : IntPtr.Zero;

        /// <summary>拖拽图标小窗句柄（未显示时返回 IntPtr.Zero），供主窗口维护 Z 序。</summary>
        public IntPtr DragIconHandle =>
            _dragIconForm != null && !_dragIconForm.IsDisposed &&
            _dragIconForm.IsHandleCreated && _dragIconForm.IsDragShown
                ? _dragIconForm.Handle
                : IntPtr.Zero;

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= WS_EX_LAYERED | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW;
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

        public void LoadTabs(string path)
        {
            List<InventoryTab> loaded = InventoryTabsLoader.Load(path);
            _tabs.Clear();
            _tabs.AddRange(loaded);
            _searchTab = new InventoryTab
            {
                Id = SearchTabId,
                Name = SearchTabName,
                Icon = "minecraft:compass",
                IconType = "Tool",
                Row = "Top",
            };
            _tabs.Add(_searchTab);
            BuildSearchEntries();
            SyncCreativeTabs();
            _searchBox?.HideSearchBox();
            _activeTab = 0;
            _scrollRow = 0;
            UpdateWindowWidth();
            if (_isShown && IsHandleCreated && _tabs.Count > 0)
            {
                SetWindowPos(Handle, IntPtr.Zero, 0, 0, _windowWidth, _windowHeight,
                    SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE);
            }
            RestartIconPrefetch();
            Redraw();
        }

        public void SetTextureLoader(Func<string, Bitmap> loader,
            Func<string, byte[]> dataLoader = null)
        {
            _textureLoader = loader;
            _fontDataLoader = dataLoader;
            RebuildFontManager();
            ClearTextureCache();
            _texturesDirty = true;
            _searchBox?.SetTextureLoader(_textureLoader);
            RestartIconPrefetch();
            Redraw();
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
                Logger.Info("Font", "创建 FontManager 失败，回退系统字体: " + ex.Message);
            }
            _searchBox?.SetFontManager(_fontManager);
        }

        public void SetIconResolver(HotbarIconResolver resolver)
        {
            if (ReferenceEquals(_iconResolver, resolver))
                return;
            try { _iconResolver?.Dispose(); } catch (Exception) { }
            _iconResolver = resolver;
            RestartIconPrefetch();
            Redraw();
        }

        public void ClearIcons()
        {
            try { _iconResolver?.Clear(); } catch (Exception) { }
            RestartIconPrefetch();
            Redraw();
        }

        public void SetTooltipService(TooltipService service)
        {
            _tooltipService = service;
            if (_tooltipService == null)
            {
                HideTooltip();
            }
            else if (_tabs.Count > 0)
            {
                SyncCreativeTabs();
            }
        }

        public void RefreshMaterials()
        {
            try { _iconResolver?.Clear(); } catch (Exception) { }
            RebuildFontManager();
            ClearTextureCache();
            _texturesDirty = true;
            _searchBox?.SetTextureLoader(_textureLoader);
            RestartIconPrefetch();
            Redraw();
        }

        public void SetHotbarState(IReadOnlyList<HotbarSlot> slots, int selectedSlot)
        {
            if (IsDisposed)
                return;

            HideTooltip();
            string signature = BuildSlotsSignature(slots, selectedSlot);
            if (string.Equals(signature, _slotsSignature, StringComparison.Ordinal))
                return;
            _slotsSignature = signature;

            _slots.Clear();
            if (slots != null)
            {
                int count = Math.Min(slots.Count, HotbarManager.SlotCount);
                for (int i = 0; i < count; i++)
                    _slots.Add(CloneSlot(slots[i]));
            }
            while (_slots.Count < HotbarManager.SlotCount)
                _slots.Add(new HotbarSlot());
            Redraw();
        }

        private static string BuildSlotsSignature(IReadOnlyList<HotbarSlot> slots, int selectedSlot)
        {
            var sb = new StringBuilder();
            sb.Append(selectedSlot).Append('|');
            if (slots != null)
            {
                int count = Math.Min(slots.Count, HotbarManager.SlotCount);
                for (int i = 0; i < count; i++)
                {
                    HotbarSlot slot = slots[i];
                    sb.Append(i).Append('=')
                      .Append(slot?.Type ?? "Empty").Append(':')
                      .Append(slot?.Id ?? string.Empty).Append(':');
                    if (slot?.State != null && slot.State.Count > 0)
                    {
                        foreach (KeyValuePair<string, string> pair in slot.State)
                            sb.Append(pair.Key).Append('=').Append(pair.Value).Append(';');
                    }
                    sb.Append('|');
                }
            }
            return sb.ToString();
        }

        /// <summary>把窗口放到快捷栏正上方（物品栏底部与快捷栏顶部对齐），并按工作区钳制。</summary>
        public void ShowAbove(Rectangle hotbarScreenBounds)
        {
            if (_disposed)
                return;
            HideTooltip();
            UpdateWindowWidth();

            int centerX = hotbarScreenBounds.Width > 0
                ? hotbarScreenBounds.Left + hotbarScreenBounds.Width / 2
                : Cursor.Position.X;
            int anchorTop = hotbarScreenBounds.Height > 0
                ? hotbarScreenBounds.Top
                : Cursor.Position.Y - 60;

            int x = centerX - _windowWidth / 2;
            int y = anchorTop - _windowHeight;
            Screen screen = Screen.FromPoint(new Point(centerX, anchorTop));
            Rectangle work = screen != null ? screen.WorkingArea : Screen.PrimaryScreen.WorkingArea;
            x = Math.Max(work.Left, Math.Min(x, work.Right - _windowWidth));
            y = Math.Max(work.Top, Math.Min(y, work.Bottom - _windowHeight));

            if (!IsHandleCreated)
            {
                IntPtr forceHandle = Handle;
            }
            RenderAndPush();
            SetWindowPos(Handle, HWND_TOPMOST, x, y, _windowWidth, _windowHeight,
                SWP_NOACTIVATE | SWP_SHOWWINDOW);
            _isShown = true;
            RenderAndPush();
            if (IsSearchTabActive)
                UpdateSearchBoxBounds(focusInput: false);
        }

        public void HideInventory()
        {
            if (_heldItem != null)
                CancelHeldItem();
            HideTooltip();
            _searchBox?.HideSearchBox();
            _searchTab?.Items.Clear();
            _activeTab = 0;
            _scrollRow = 0;
            _hoverKind = 0;
            _hoverIndex = -1;
            _isShown = false;
            _scrollbarDragging = false;
            ClearPendingRedraw();
            try { Capture = false; } catch (Exception) { }
            HideDragIcon();
            if (IsHandleCreated)
                ShowWindow(Handle, SW_HIDE);
        }

        public void EnsureTopMostAbove()
        {
            if (_disposed || !_isShown || !IsHandleCreated)
                return;
            SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            EnsureOverlaysTopMostAbove();
        }

        public void EnsureOverlaysTopMostAbove()
        {
            if (_disposed || !_isShown || !IsHandleCreated)
                return;
            IntPtr inventoryHandle = Handle;
            IntPtr searchHandle = SearchBoxHandle;
            if (RenderHostBase.NeedsTopMostRaise(searchHandle, inventoryHandle))
                _searchBox?.EnsureTopMostAbove();
            IntPtr dragHandle = DragIconHandle;
            if (RenderHostBase.NeedsTopMostRaise(dragHandle, inventoryHandle, searchHandle) &&
                _dragIconForm != null && !_dragIconForm.IsDisposed)
                _dragIconForm.EnsureTopMostAbove();
        }

        public void CancelHeldItem()
        {
            if (_heldItem == null)
                return;
            if (_mouseDragging)
            {
                _mouseDragging = false;
                try { Capture = false; } catch (Exception) { }
            }
            ReturnHeldOrDiscard();
        }

        public bool HandleMouseWheel(int delta)
        {
            if (_disposed || !_isShown || delta == 0)
                return false;
            int steps = Math.Max(1, Math.Abs(delta) / 120);
            int direction = delta > 0 ? -1 : 1;
            ScrollRows(direction * steps * 3);
            UpdateTooltipFromClient(ToLogical(PointToClient(Cursor.Position)));
            return true;
        }

        private InventoryTab CurrentTab =>
            _activeTab >= 0 && _activeTab < _tabs.Count ? _tabs[_activeTab] : null;

        private bool IsSearchTabActive => IsSearchTab(CurrentTab);

        private static bool IsSearchTab(InventoryTab tab)
        {
            return tab != null &&
                   string.Equals(tab.Id, SearchTabId, StringComparison.OrdinalIgnoreCase);
        }

        private string GetTabTitle(InventoryTab tab)
        {
            if (tab == null)
                return string.Empty;
            if (IsSearchTab(tab))
            {
                LangManager lang = _tooltipService?.Language;
                if (lang != null && lang.TryGet("itemGroup.search", out string localized) &&
                    !string.IsNullOrWhiteSpace(localized))
                    return localized;
            }
            return tab.Name ?? string.Empty;
        }

        private void BuildSearchEntries()
        {
            _searchEntries.Clear();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (InventoryTab tab in _tabs)
            {
                if (tab == null || IsSearchTab(tab))
                    continue;
                foreach (InventoryItem item in tab.Items)
                {
                    if (item == null || string.IsNullOrWhiteSpace(item.Id))
                        continue;
                    string id = item.Id.Trim();
                    if (id.StartsWith(ColorBlockParser.Prefix, StringComparison.OrdinalIgnoreCase))
                        continue;
                    string normalized = id.IndexOf(':') >= 0 ? id : "minecraft:" + id;
                    if (!seen.Add(normalized))
                        continue;
                    _searchEntries.Add(new SearchEntry
                    {
                        Type = string.IsNullOrWhiteSpace(item.Type) ? "Block" : item.Type,
                        Id = id,
                        State = item.State != null && item.State.Count > 0
                            ? new Dictionary<string, string>(item.State, StringComparer.OrdinalIgnoreCase)
                            : null,
                    });
                }
            }
        }

        private void SyncCreativeTabs()
        {
            if (_tooltipService == null)
                return;
            var creativeTabs = new List<InventoryTab>(_tabs.Count);
            foreach (InventoryTab tab in _tabs)
            {
                if (!IsSearchTab(tab))
                    creativeTabs.Add(tab);
            }
            _tooltipService.SetCreativeTabs(creativeTabs);
        }

        private void EnsureSearchBox()
        {
            if (_searchBox != null && !_searchBox.IsDisposed)
                return;
            _searchBox = new SearchBoxForm();
            _searchBox.SetTextureLoader(_textureLoader);
            _searchBox.SetFontManager(_fontManager);
            _searchBox.QueryChanged += OnSearchQueryChanged;
        }

        private void OnSearchQueryChanged(string query)
        {
            if (!IsSearchTabActive)
                return;
            ApplySearchFilter(query);
        }

        private void ApplySearchFilter(string query, bool redraw = true)
        {
            if (_disposed || _searchTab == null)
                return;
            _searchTab.Items.Clear();
            _scrollRow = 0;
            _hoverKind = 0;
            _hoverIndex = -1;
            string raw = query ?? string.Empty;
            if (raw.Length == 0)
            {
                foreach (SearchEntry entry in _searchEntries)
                    AddSearchResult(entry);
            }
            else if (!string.IsNullOrWhiteSpace(raw))
            {
                string q = raw.Trim();
                foreach (SearchEntry entry in _searchEntries)
                {
                    GetSearchDisplayNames(entry, out string currentName, out string englishName);
                    bool currentHit = !string.IsNullOrEmpty(currentName) &&
                        currentName.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0;
                    bool englishHit = !string.IsNullOrEmpty(englishName) &&
                        englishName.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0;
                    if (!currentHit && !englishHit)
                        continue;
                    AddSearchResult(entry);
                }
            }
            if (redraw && _isShown)
                Redraw();
        }

        private void AddSearchResult(SearchEntry entry)
        {
            _searchTab.Items.Add(new InventoryItem
            {
                Type = entry.Type,
                Id = entry.Id,
                State = entry.State != null && entry.State.Count > 0
                    ? new Dictionary<string, string>(entry.State, StringComparer.OrdinalIgnoreCase)
                    : null,
            });
        }

        private void GetSearchDisplayNames(SearchEntry entry, out string currentName, out string englishName)
        {
            currentName = null;
            englishName = null;
            if (_tooltipService != null &&
                _tooltipService.TryGetDisplayNames(entry.Type, entry.Id,
                    out currentName, out englishName) &&
                (!string.IsNullOrEmpty(currentName) || !string.IsNullOrEmpty(englishName)))
            {
                return;
            }
            currentName = entry.Id ?? string.Empty;
            englishName = currentName;
        }

        private void UpdateSearchBoxBounds(bool focusInput)
        {
            if (_disposed || !IsSearchTabActive)
                return;
            EnsureSearchBox();
            Rectangle logicalRect = MapLogicalRectToWindow(
                SearchBoxLeft, PanelTop + SearchBoxTopInPanel,
                SearchBoxWidth, SearchBoxHeight);
            Point origin = IsHandleCreated ? PointToScreen(Point.Empty) : new Point(Left, Top);
            var screenBounds = new Rectangle(
                origin.X + logicalRect.X, origin.Y + logicalRect.Y,
                Math.Max(1, logicalRect.Width), Math.Max(1, logicalRect.Height));
            _searchBox.ShowAt(screenBounds, _uiScale, focusInput);
        }

        private void EnterSearchMode()
        {
            EnsureSearchBox();
            ApplySearchFilter(_searchBox?.Query ?? string.Empty, redraw: false);
            UpdateSearchBoxBounds(focusInput: true);
        }

        private void LeaveSearchMode()
        {
            _searchBox?.HideSearchBox();
            if (_searchTab != null)
                _searchTab.Items.Clear();
            _scrollRow = 0;
            _hoverKind = 0;
            _hoverIndex = -1;
        }

        private int MaxScrollRow
        {
            get
            {
                InventoryTab tab = CurrentTab;
                if (tab == null || tab.Items.Count == 0)
                    return 0;
                int totalRows = (tab.Items.Count + GridColumns - 1) / GridColumns;
                return Math.Max(0, totalRows - GridRows);
            }
        }

        /// <summary>UI 缩放（运行时生效）：整个物品栏按 UiScale 等比缩放，图标用 NearestNeighbor 保持像素感。</summary>
        public void SetUiScale(float scale)
        {
            if (_disposed)
                return;
            scale = WorldLoader.NormalizeUiScale(scale);
            if (Math.Abs(_uiScale - scale) < 0.0001f)
                return;
            _uiScale = scale;
            UpdateWindowWidth();
            if (_dragIconForm != null && !_dragIconForm.IsDisposed)
                _dragIconForm.SetIconSize(Math.Max(1, (int)Math.Round(IconSize * _uiScale)));
            if (_isShown && IsHandleCreated)
            {
                SetWindowPos(Handle, IntPtr.Zero, 0, 0, _windowWidth, _windowHeight,
                    SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE);
            }
            if (IsSearchTabActive)
                UpdateSearchBoxBounds(focusInput: false);
            RestartIconPrefetch();
            Redraw();
        }

        private Point ToLogical(Point clientPoint)
        {
            if (_uiScale <= 0.0001f)
                return clientPoint;
            return new Point(
                (int)Math.Floor(clientPoint.X / _uiScale),
                (int)Math.Floor(clientPoint.Y / _uiScale));
        }

        private void UpdateWindowWidth()
        {
            int topCount = 0;
            int bottomCount = 0;
            for (int i = 0; i < _tabs.Count; i++)
            {
                if (IsBottomRow(_tabs[i])) bottomCount++;
                else topCount++;
            }
            int rowMax = Math.Max(topCount, bottomCount);
            int tabsWidth = rowMax > 0
                ? TabStartX + TabStep * (rowMax - 1) + TabWidth + 2
                : PanelWidth;
            _logicalWidth = Math.Max(PanelWidth, tabsWidth);
            _logicalHeight = PanelTop + PanelHeight + (bottomCount > 0 ? BottomTabHeight : 0);
            _windowWidth = Math.Max(1, (int)Math.Round(_logicalWidth * _uiScale));
            _windowHeight = Math.Max(1, (int)Math.Round(_logicalHeight * _uiScale));
        }

        private static bool IsBottomRow(InventoryTab tab)
        {
            return tab != null &&
                   string.Equals(tab.Row, "Bottom", StringComparison.OrdinalIgnoreCase);
        }

        private int GetTabX(int index)
        {
            if (index < 0 || index >= _tabs.Count)
                return 0;
            if (IsSearchTab(_tabs[index]))
                return Math.Max(0, _logicalWidth - TabWidth);
            bool bottom = IsBottomRow(_tabs[index]);
            int rowIndex = 0;
            for (int i = 0; i < _tabs.Count; i++)
            {
                if (IsBottomRow(_tabs[i]) != bottom)
                    continue;
                if (i < index)
                    rowIndex++;
            }
            // 上下两排都从面板左外框对齐，标签列上下对应。
            return TabStartX + rowIndex * TabStep;
        }

        private Rectangle GetTabRect(int index)
        {
            int x = GetTabX(index);
            if (IsBottomRow(_tabs[index]))
                return new Rectangle(x, PanelTop + PanelHeight, TabWidth, BottomTabHeight);
            return new Rectangle(x, 0, TabWidth, PanelTop);
        }

        private void OnDragTimerTick()
        {
            if (_disposed || _heldItem == null)
            {
                try { _dragTimer?.Stop(); } catch (Exception) { }
                return;
            }
            if (_dragIconForm != null && !_dragIconForm.IsDisposed)
                _dragIconForm.FollowCursor();
            Point p = ToLogical(PointToClient(Cursor.Position));
            if (_mouseDragging && !_dragMoved && !IsSameSourceSlot(p))
                _dragMoved = true;
            UpdateHoverFromClient(p);
        }

        private void UpdateHoverFromClient(Point clientPoint)
        {
            int newKind = 0;
            int newIndex = -1;
            if (_heldItem != null)
            {
                if (TryGetHotbarIndex(clientPoint, out int hotbarIndex))
                {
                    newKind = 2;
                    newIndex = hotbarIndex;
                }
                else if (TryGetGridItem(clientPoint, out InventoryItem item))
                {
                    newKind = 1;
                    newIndex = item != null ? FindGridItemFlatIndex(clientPoint) : -1;
                }
            }
            if (newKind == _hoverKind && newIndex == _hoverIndex)
                return;
            _hoverKind = newKind;
            _hoverIndex = newIndex;
            RequestRedraw();
        }

        private void HideTooltip()
        {
            try { _tooltipService?.Hide(); } catch (Exception) { }
        }

        /// <summary>普通悬停（未拿取/拖拽物品时）更新 tooltip；不属于槽位则隐藏。</summary>
        private void UpdateTooltipFromClient(Point clientPoint)
        {
            if (_tooltipService == null || _disposed || !_isShown ||
                _heldItem != null || _mouseDragging)
            {
                HideTooltip();
                return;
            }

            Point screenPoint = Cursor.Position;
            for (int i = 0; i < _tabRects.Count && i < _tabs.Count; i++)
            {
                if (!_tabRects[i].Contains(clientPoint))
                    continue;
                string title = GetTabTitle(_tabs[i]);
                if (string.IsNullOrWhiteSpace(title))
                {
                    HideTooltip();
                    return;
                }
                _tooltipService.ShowText(title, screenPoint);
                return;
            }
            if (TryGetHotbarIndex(clientPoint, out int hotbarIndex))
            {
                HotbarSlot slot = hotbarIndex >= 0 && hotbarIndex < _slots.Count
                    ? _slots[hotbarIndex] : null;
                if (IsEmptySlot(slot))
                {
                    HideTooltip();
                    return;
                }
                _tooltipService.ShowItem(slot.Type, slot.Id, slot.State, screenPoint);
                return;
            }

            if (TryGetGridItem(clientPoint, out InventoryItem item) && item != null)
            {
                _tooltipService.ShowItem(item.Type, item.Id, item.State, screenPoint);
                return;
            }

            HideTooltip();
        }

        private int FindGridItemFlatIndex(Point clientPoint)
        {
            int gx = clientPoint.X - GridLeft;
            int gy = clientPoint.Y - (PanelTop + GridTopInPanel);
            if (gx < 0 || gy < 0 ||
                gx >= GridColumns * SlotSize || gy >= GridRows * SlotSize)
                return -1;
            int col = gx / SlotSize;
            int row = gy / SlotSize;
            return (_scrollRow + row) * GridColumns + col;
        }

        private bool TryGetGridItem(Point clientPoint, out InventoryItem item)
        {
            item = null;
            InventoryTab tab = CurrentTab;
            if (tab == null)
                return false;
            int flat = FindGridItemFlatIndex(clientPoint);
            if (flat < 0 || flat >= tab.Items.Count)
                return false;
            item = tab.Items[flat];
            return item != null;
        }

        private bool TryGetHotbarIndex(Point clientPoint, out int index)
        {
            index = -1;
            int gx = clientPoint.X - GridLeft;
            int gy = clientPoint.Y - (PanelTop + HotbarTopInPanel);
            if (gx < 0 || gy < 0 || gx >= GridColumns * SlotSize || gy >= SlotSize)
                return false;
            index = gx / SlotSize;
            return index >= 0 && index < HotbarManager.SlotCount;
        }

        private void ScrollRows(int deltaRows)
        {
            int max = MaxScrollRow;
            int next = Math.Clamp(_scrollRow + deltaRows, 0, max);
            if (next == _scrollRow)
                return;
            _scrollRow = next;
            ClearHoverAfterScroll();
            RequestRedraw();
        }

        private void ClearHoverAfterScroll()
        {
            if (_heldItem == null)
                return;
            if (_hoverKind == 0 && _hoverIndex == -1)
                return;
            _hoverKind = 0;
            _hoverIndex = -1;
        }

        private int ScrollThumbTop()
        {
            int max = MaxScrollRow;
            if (max <= 0)
                return PanelTop + ScrollTopInPanel;
            int travel = ScrollTrackHeight - ScrollerHeight;
            return PanelTop + ScrollTopInPanel +
                   (int)Math.Round(travel * (_scrollRow / (double)max));
        }

        private Rectangle ScrollThumbRect()
        {
            return new Rectangle(ScrollXInPanel, ScrollThumbTop(), ScrollerWidth, ScrollerHeight);
        }

        private void SetScrollFromThumbTop(int thumbTop)
        {
            int max = MaxScrollRow;
            if (max <= 0)
                return;
            int travel = ScrollTrackHeight - ScrollerHeight;
            if (travel <= 0)
                return;
            double ratio = (thumbTop - (PanelTop + ScrollTopInPanel)) / (double)travel;
            int row = (int)Math.Round(Math.Clamp(ratio, 0.0, 1.0) * max);
            if (row == _scrollRow)
                return;
            _scrollRow = Math.Clamp(row, 0, max);
            ClearHoverAfterScroll();
            RequestRedraw();
        }

        private bool TryStartScrollbarInteraction(Point clientPoint)
        {
            Rectangle track = new Rectangle(ScrollXInPanel, PanelTop + ScrollTopInPanel,
                ScrollerWidth, ScrollTrackHeight);
            if (!track.Contains(clientPoint))
                return false;
            int max = MaxScrollRow;
            if (max <= 0)
                return true;
            Rectangle thumb = ScrollThumbRect();
            if (thumb.Contains(clientPoint))
            {
                _scrollbarDragging = true;
                _scrollDragOffset = clientPoint.Y - thumb.Top;
                Capture = true;
                return true;
            }
            int direction = clientPoint.Y < thumb.Top ? -1 : 1;
            ScrollRows(direction * GridRows);
            return true;
        }

        private void PlaceHeldAt(Point clientPoint)
        {
            if (_heldItem == null)
                return;

            // 拖到桌面（物品栏窗口外）松开：物品直接消失（创造模式丢弃），源槽位保持空。
            if (clientPoint.X < 0 || clientPoint.Y < 0 ||
                clientPoint.X >= _logicalWidth || clientPoint.Y >= _logicalHeight)
            {
                DiscardHeldItem();
                return;
            }

            if (TryGetHotbarIndex(clientPoint, out int hotbarIndex))
            {
                if (hotbarIndex == _heldHotbarSource && IsEmptySlot(_slots[hotbarIndex]))
                {
                    ReturnHeldOrDiscard();
                    return;
                }

                HotbarSlot targetItem = CloneSlot(_slots[hotbarIndex]);
                _slots[hotbarIndex] = CloneSlot(_heldItem);
                if (!IsEmptySlot(targetItem))
                {
                    _heldItem = targetItem;
                    _heldHotbarSource = -1;
                    ApplySlotsToHost();
                    UpdateDragIcon();
                    UpdateHoverFromClient(clientPoint);
                    Redraw();
                }
                else
                {
                    _heldItem = null;
                    _heldHotbarSource = -1;
                    ApplySlotsToHost();
                    EndHeldVisual();
                }
                return;
            }

            // 放回物品栏网格/面板：不替换格子里的物品，而是直接回到空状态（丢弃持有物）。
            DiscardHeldItem();
        }

        private bool IsSameSourceSlot(Point logicalPoint)
        {
            if (_dragStartHotbarIndex >= 0)
                return TryGetHotbarIndex(logicalPoint, out int idx) && idx == _dragStartHotbarIndex;
            if (_dragStartFlatIndex >= 0)
                return FindGridItemFlatIndex(logicalPoint) == _dragStartFlatIndex;
            return false;
        }

        private void ReturnHeldOrDiscard()
        {
            if (_heldItem == null)
                return;

            bool applied = false;
            if (_heldHotbarSource >= 0 && _heldHotbarSource < _slots.Count &&
                IsEmptySlot(_slots[_heldHotbarSource]))
            {
                _slots[_heldHotbarSource] = CloneSlot(_heldItem);
                applied = true;
            }
            else if (_heldHotbarSource >= 0)
            {
                int empty = FindEmptyHotbarSlot();
                if (empty >= 0)
                {
                    _slots[empty] = CloneSlot(_heldItem);
                    applied = true;
                }
                else
                {
                    Logger.Info("Inventory", $"拖拽取消且没有空槽，丢弃：{_heldItem.Id}");
                }
            }

            _heldItem = null;
            _heldHotbarSource = -1;
            if (applied)
                ApplySlotsToHost();
            EndHeldVisual();
        }

        private int FindEmptyHotbarSlot()
        {
            for (int i = 0; i < _slots.Count; i++)
            {
                if (IsEmptySlot(_slots[i]))
                    return i;
            }
            return -1;
        }

        /// <summary>
        /// 丢弃当前持有的拖拽物品（回到空状态）：不回源槽位，源槽位若来自快捷栏则保持清空。
        /// 用于左键/右键点击桌面（物品栏窗口外）时丢弃。
        /// </summary>
        public void DiscardHeldItem()
        {
            if (_disposed || _heldItem == null)
                return;
            bool hadHotbarSource = _heldHotbarSource >= 0;
            Logger.Info("Inventory", $"丢弃拖拽物品：{_heldItem.Id}");
            _heldItem = null;
            _heldHotbarSource = -1;
            if (_mouseDragging)
            {
                _mouseDragging = false;
                try { Capture = false; } catch (Exception) { }
            }
            if (hadHotbarSource)
                ApplySlotsToHost();
            EndHeldVisual();
        }

        private void ApplySlotsToHost()
        {
            Action<IReadOnlyList<HotbarSlot>> handler = OnHotbarStateEdited;
            if (handler == null)
                return;
            var snapshot = new List<HotbarSlot>(HotbarManager.SlotCount);
            for (int i = 0; i < HotbarManager.SlotCount; i++)
                snapshot.Add(CloneSlot(i < _slots.Count ? _slots[i] : null));
            try
            {
                handler(snapshot);
            }
            catch (Exception ex)
            {
                Logger.Info("Inventory", "拖拽更新快捷栏失败：" + ex.Message);
            }
        }

        private void UpdateDragIcon()
        {
            if (_heldItem == null || IsEmptySlot(_heldItem))
            {
                HideDragIcon();
                _hoverKind = 0;
                _hoverIndex = -1;
                return;
            }
            if (_dragIconForm == null || _dragIconForm.IsDisposed)
                _dragIconForm = new DragIconForm();
            _dragIconForm.SetIconSize(Math.Max(1, (int)Math.Round(IconSize * _uiScale)));
            Bitmap icon = null;
            try
            {
                icon = _iconResolver?.Resolve(_heldItem.Type, _heldItem.Id, _heldItem.State, IconSize);
            }
            catch (Exception)
            {
                icon = null;
            }
            if (icon == null)
            {
                HideDragIcon();
                return;
            }
            _dragIconForm.SetIcon(icon);
            _dragIconForm.FollowCursor();
            try
            {
                if (_dragTimer != null && !_dragTimer.Enabled)
                    _dragTimer.Start();
            }
            catch (Exception) { }
        }

        private void HideDragIcon()
        {
            try { _dragTimer?.Stop(); } catch (Exception) { }
            if (_dragIconForm != null && !_dragIconForm.IsDisposed)
                _dragIconForm.HideDrag();
        }

        private void EndHeldVisual()
        {
            HideDragIcon();
            _hoverKind = 0;
            _hoverIndex = -1;
            Redraw();
        }

        private static HotbarSlot CloneSlot(HotbarSlot slot)
        {
            if (slot == null)
                return new HotbarSlot();
            var copy = new HotbarSlot
            {
                Type = slot.Type ?? "Empty",
                Id = slot.Id ?? string.Empty,
            };
            if (slot.State != null && slot.State.Count > 0)
                copy.State = new Dictionary<string, string>(slot.State, StringComparer.OrdinalIgnoreCase);
            return copy;
        }

        private static bool IsEmptySlot(HotbarSlot slot)
        {
            return slot == null || string.IsNullOrWhiteSpace(slot.Id) ||
                   string.Equals(slot.Type, "Empty", StringComparison.OrdinalIgnoreCase);
        }

        private Bitmap ResolveIcon(string type, string id, Dictionary<string, string> state,
            int iconSize = IconSize)
        {
            if (string.IsNullOrWhiteSpace(id))
                return null;
            try
            {
                return _iconResolver?.Resolve(type, id, state,
                    Math.Max(1, iconSize));
            }
            catch (Exception)
            {
                return null;
            }
        }

        private sealed class IconPrefetchEntry
        {
            public string Type;
            public string Id;
            public Dictionary<string, string> State;
            public int Size;
        }

        private List<int> GetInventoryIconPixelSizes()
        {
            var sizes = new List<int>(3);
            for (int row = 0; row < GridRows; row++)
            {
                for (int col = 0; col < GridColumns; col++)
                {
                    Rectangle slotRect = MapLogicalRectToWindow(
                        GridLeft + col * SlotSize + 1,
                        PanelTop + GridTopInPanel + row * SlotSize + 1,
                        IconSize, IconSize);
                    AddSize(sizes, Math.Min(slotRect.Width, slotRect.Height));
                }
            }
            for (int i = 0; i < HotbarManager.SlotCount; i++)
            {
                Rectangle slotRect = MapLogicalRectToWindow(
                    GridLeft + i * SlotSize + 1,
                    PanelTop + HotbarTopInPanel + 1,
                    IconSize, IconSize);
                AddSize(sizes, Math.Min(slotRect.Width, slotRect.Height));
            }
            return sizes;
        }

        private static void AddSize(List<int> sizes, int size)
        {
            if (size <= 0 || sizes.Contains(size))
                return;
            sizes.Add(size);
        }

        private List<IconPrefetchEntry> BuildIconPrefetchEntries(List<int> mainSizes)
        {
            var entries = new List<IconPrefetchEntry>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void Add(string type, string id, Dictionary<string, string> state, int size)
            {
                if (string.IsNullOrWhiteSpace(id) ||
                    string.Equals(type, "Empty", StringComparison.OrdinalIgnoreCase))
                    return;
                string normalizedType = string.IsNullOrWhiteSpace(type) ? "Block" : type;
                var stateCopy = state != null && state.Count > 0
                    ? new Dictionary<string, string>(state, StringComparer.OrdinalIgnoreCase)
                    : null;
                string key = BuildPrefetchKey(normalizedType, id, stateCopy, size);
                if (!seen.Add(key))
                    return;
                entries.Add(new IconPrefetchEntry
                {
                    Type = normalizedType,
                    Id = id,
                    State = stateCopy,
                    Size = size,
                });
            }

            InventoryTab active = CurrentTab;
            void AddTab(InventoryTab tab)
            {
                if (tab == null || IsSearchTab(tab))
                    return;
                foreach (InventoryItem item in tab.Items)
                {
                    if (item == null)
                        continue;
                    for (int i = 0; i < mainSizes.Count; i++)
                        Add(item.Type, item.Id, item.State, mainSizes[i]);
                }
            }

            if (active != null && !IsSearchTab(active))
                AddTab(active);
            foreach (InventoryTab tab in _tabs)
            {
                if (tab != null && !ReferenceEquals(tab, active))
                    AddTab(tab);
            }

            for (int i = 0; i < _slots.Count; i++)
            {
                HotbarSlot slot = _slots[i];
                if (IsEmptySlot(slot))
                    continue;
                for (int j = 0; j < mainSizes.Count; j++)
                    Add(slot.Type, slot.Id, slot.State, mainSizes[j]);
            }

            foreach (InventoryTab tab in _tabs)
            {
                if (tab == null)
                    continue;
                string iconId = string.IsNullOrWhiteSpace(tab.Icon) ? null : tab.Icon;
                string iconType = tab.IconType;
                if (string.IsNullOrEmpty(iconId) && tab.Items.Count > 0)
                {
                    iconId = tab.Items[0].Id;
                    iconType = tab.Items[0].Type;
                }
                Add(iconType, iconId, null, IconSize);
            }
            return entries;
        }

        private static string BuildPrefetchKey(string type, string id,
            Dictionary<string, string> state, int size)
        {
            var sb = new StringBuilder();
            sb.Append(type ?? string.Empty).Append('|').Append(id ?? string.Empty).Append('|');
            if (state != null && state.Count > 0)
            {
                var keys = new List<string>(state.Keys);
                keys.Sort(StringComparer.Ordinal);
                for (int i = 0; i < keys.Count; i++)
                    sb.Append(keys[i]).Append('=').Append(state[keys[i]]).Append(';');
            }
            sb.Append('|').Append(size);
            return sb.ToString();
        }

        private void RestartIconPrefetch()
        {
            if (_disposed || _iconResolver == null)
                return;
            List<int> mainSizes = GetInventoryIconPixelSizes();
            if (mainSizes.Count == 0)
                mainSizes.Add(IconSize);

            List<IconPrefetchEntry> entries = BuildIconPrefetchEntries(mainSizes);
            int version = Interlocked.Increment(ref _iconPrefetchVersion);
            if (entries.Count == 0)
                return;
            HotbarIconResolver resolver = _iconResolver;
            var thread = new Thread(() => RunIconPrefetch(resolver, entries, version))
            {
                IsBackground = true,
                Priority = ThreadPriority.BelowNormal,
            };
            thread.Start();
        }

        private void RunIconPrefetch(HotbarIconResolver resolver,
            List<IconPrefetchEntry> entries, int version)
        {
            for (int i = 0; i < entries.Count; i++)
            {
                if (Volatile.Read(ref _iconPrefetchVersion) != version || _disposed)
                    return;
                IconPrefetchEntry entry = entries[i];
                try
                {
                    resolver.Prefetch(entry.Type, entry.Id, entry.State, entry.Size);
                }
                catch (Exception)
                {
                }
            }
        }

        private void RequestRedraw()
        {
            if (_disposed)
                return;
            _redrawPending = true;
            if (_redrawTimer == null)
            {
                _redrawTimer = new System.Windows.Forms.Timer { Interval = 15 };
                _redrawTimer.Tick += (s, e) =>
                {
                    try { _redrawTimer?.Stop(); } catch (ObjectDisposedException) { }
                    if (!_redrawPending || _disposed)
                        return;
                    _redrawPending = false;
                    if (_isShown)
                        Redraw();
                };
            }
            try
            {
                if (!_redrawTimer.Enabled)
                    _redrawTimer.Start();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private void ClearPendingRedraw()
        {
            _redrawPending = false;
            try { _redrawTimer?.Stop(); } catch (ObjectDisposedException) { }
        }

        // ---------- 分层窗口渲染 ----------

        private void EnsureLayerBitmap()
        {
            if (_layerBitmap == null ||
                _layerBitmap.Width != _windowWidth || _layerBitmap.Height != _windowHeight)
            {
                try { _layerBitmap?.Dispose(); } catch (Exception) { }
                _layerBitmap = new Bitmap(_windowWidth, _windowHeight, PixelFormat.Format32bppArgb);
                _layerHBitmapStale = true;
            }
            if (_logicalBitmap == null ||
                _logicalBitmap.Width != _logicalWidth || _logicalBitmap.Height != _logicalHeight)
            {
                try { _logicalBitmap?.Dispose(); } catch (Exception) { }
                _logicalBitmap = new Bitmap(_logicalWidth, _logicalHeight, PixelFormat.Format32bppArgb);
            }
        }

        private void Redraw()
        {
            if (_disposed || !_isShown || !IsHandleCreated)
                return;
            RenderAndPush();
        }

        private void RenderAndPush()
        {
            if (_disposed || !IsHandleCreated)
                return;
            EnsureLayerBitmap();
            EnsureTextures();

            using (Graphics g = Graphics.FromImage(_logicalBitmap))
            {
                g.Clear(Color.Transparent);
                g.SmoothingMode = SmoothingMode.None;
                g.InterpolationMode = InterpolationMode.NearestNeighbor;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

                // 原版层级：未选中标签在面板下层，面板在选中标签下层
                DrawTabs(g);
                DrawPanel(g);
                DrawSelectedTab(g);
                DrawSlotHighlights(g);
                DrawScrollBar(g);
                if (!HasMcFont)
                    DrawTitleFallback(g);
            }

            using (Graphics g = Graphics.FromImage(_layerBitmap))
            {
                g.Clear(Color.Transparent);
                g.SmoothingMode = SmoothingMode.None;
                g.InterpolationMode = InterpolationMode.NearestNeighbor;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                if (_windowWidth == _logicalWidth && _windowHeight == _logicalHeight)
                    g.DrawImageUnscaled(_logicalBitmap, 0, 0);
                else
                    g.DrawImage(_logicalBitmap,
                        new Rectangle(0, 0, _windowWidth, _windowHeight),
                        new Rectangle(0, 0, _logicalWidth, _logicalHeight), GraphicsUnit.Pixel);
                if (HasMcFont)
                    DrawTitleMc(g, _uiScale);
                // 槽位图标按物理分辨率绘制：以缩放后槽位内区的几何中心为锚点，
                // 避免先按 16px 逻辑分辨率缩放导致工具等不对称贴图整体偏右下。
                g.InterpolationMode = InterpolationMode.NearestNeighbor;
                g.PixelOffsetMode = PixelOffsetMode.None;
                DrawGridItems(g);
                DrawHotbarItems(g);
            }
            // 每次重绘都要重新从当前位图生成 HBitmap，否则 UpdateLayeredWindow 会一直使用旧画面。
            _layerHBitmapStale = true;
            PushLayeredWindow();
        }

        private void PushLayeredWindow()
        {
            if (_disposed || !IsHandleCreated || _layerBitmap == null)
                return;

            IntPtr createdHandle = IntPtr.Zero;
            IntPtr useHandle = _layerHBitmap;
            if (useHandle == IntPtr.Zero || _layerHBitmapStale)
            {
                try { createdHandle = _layerBitmap.GetHbitmap(Color.FromArgb(0)); }
                catch (Exception) { return; }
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
                            var blend = new BlendFunction
                            {
                                BlendOp = AC_SRC_OVER,
                                BlendFlags = 0,
                                SourceConstantAlpha = 255,
                                AlphaFormat = AC_SRC_ALPHA,
                            };
                            updated = UpdateLayeredWindow(Handle, IntPtr.Zero, IntPtr.Zero,
                                ref size, memDc, ref source, 0, ref blend, ULW_ALPHA);
                        }
                    }
                }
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

        // ---------- 原版 UI 材质 ----------

        private void EnsureTextures()
        {
            if (_texturesLoaded && !_texturesDirty)
                return;
            _texturesDirty = false;
            ClearTextureCache();

            _panelBitmap = LoadPanelBitmap();
            _tabSelectedFirstBitmap = LoadSizedBitmap(TabSelectedFirstTexturePath, TabWidth, TabHeight);
            _tabSelectedMiddleBitmap = LoadSizedBitmap(TabSelectedMiddleTexturePath, TabWidth, TabHeight);
            _tabSelectedLastBitmap = LoadSizedBitmap(TabSelectedLastTexturePath, TabWidth, TabHeight);
            _tabUnselectedBitmap = LoadSizedBitmap(TabUnselectedTexturePath, TabWidth, TabHeight);
            _tabSelectedBottomBitmap = LoadSizedBitmap(TabSelectedBottomTexturePath, TabWidth, TabHeight);
            _tabUnselectedBottomBitmap = LoadSizedBitmap(TabUnselectedBottomTexturePath, TabWidth, TabHeight);
            _scrollerBitmap = LoadSizedBitmap(ScrollerTexturePath, ScrollerWidth, ScrollerHeight);
            _scrollerDisabledBitmap = LoadSizedBitmap(ScrollerDisabledTexturePath, ScrollerWidth, ScrollerHeight);
            _slotHighlightBitmap = LoadSizedBitmap(SlotHighlightTexturePath, 24, 24);
            _texturesLoaded = true;
        }

        private void ClearTextureCache()
        {
            try { _panelBitmap?.Dispose(); } catch (Exception) { }
            _panelBitmap = null;
            try { _tabSelectedFirstBitmap?.Dispose(); } catch (Exception) { }
            _tabSelectedFirstBitmap = null;
            try { _tabSelectedMiddleBitmap?.Dispose(); } catch (Exception) { }
            _tabSelectedMiddleBitmap = null;
            try { _tabSelectedLastBitmap?.Dispose(); } catch (Exception) { }
            _tabSelectedLastBitmap = null;
            try { _tabUnselectedBitmap?.Dispose(); } catch (Exception) { }
            _tabUnselectedBitmap = null;
            try { _tabSelectedBottomBitmap?.Dispose(); } catch (Exception) { }
            _tabSelectedBottomBitmap = null;
            try { _tabUnselectedBottomBitmap?.Dispose(); } catch (Exception) { }
            _tabUnselectedBottomBitmap = null;
            try { _scrollerBitmap?.Dispose(); } catch (Exception) { }
            _scrollerBitmap = null;
            try { _scrollerDisabledBitmap?.Dispose(); } catch (Exception) { }
            _scrollerDisabledBitmap = null;
            try { _slotHighlightBitmap?.Dispose(); } catch (Exception) { }
            _slotHighlightBitmap = null;
            _texturesLoaded = false;
        }

        private Bitmap LoadRawTexture(string relativePath)
        {
            Bitmap bitmap = null;
            try
            {
                bitmap = _textureLoader?.Invoke(relativePath);
            }
            catch (Exception ex)
            {
                LogTextureFailure(relativePath, ex.Message);
                return null;
            }
            if (bitmap == null)
            {
                LogTextureFailure(relativePath, "未找到贴图");
                return null;
            }
            return bitmap;
        }

        private void LogTextureFailure(string relativePath, string reason)
        {
            if (_loggedTextureFailures.Add(relativePath))
                Logger.Info("Inventory", $"UI 贴图不可用，使用降级绘制：{relativePath}（{reason}）");
        }

        private Bitmap LoadPanelBitmap()
        {
            Bitmap raw = LoadRawTexture(PanelTexturePath);
            if (raw == null)
                return null;
            try
            {
                var bitmap = new Bitmap(PanelWidth, PanelHeight, PixelFormat.Format32bppArgb);
                using (Graphics g = Graphics.FromImage(bitmap))
                {
                    g.InterpolationMode = InterpolationMode.NearestNeighbor;
                    g.PixelOffsetMode = PixelOffsetMode.Half;
                    Rectangle src = new Rectangle(0, 0,
                        Math.Min(PanelWidth, raw.Width), Math.Min(PanelHeight, raw.Height));
                    g.DrawImage(raw, new Rectangle(0, 0, PanelWidth, PanelHeight), src, GraphicsUnit.Pixel);
                }
                return bitmap;
            }
            catch (Exception)
            {
                return null;
            }
            finally
            {
                try { raw.Dispose(); } catch (Exception) { }
            }
        }

        private Bitmap LoadSizedBitmap(string relativePath, int width, int height)
        {
            Bitmap raw = LoadRawTexture(relativePath);
            if (raw == null)
                return null;
            try
            {
                var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
                using (Graphics g = Graphics.FromImage(bitmap))
                {
                    g.InterpolationMode = InterpolationMode.NearestNeighbor;
                    g.PixelOffsetMode = PixelOffsetMode.Half;
                    g.DrawImage(raw, new Rectangle(0, 0, width, height));
                }
                return bitmap;
            }
            catch (Exception)
            {
                return null;
            }
            finally
            {
                try { raw.Dispose(); } catch (Exception) { }
            }
        }

        // ---------- 绘制 ----------

        private void DrawPanel(Graphics g)
        {
            if (_panelBitmap != null)
            {
                g.DrawImageUnscaled(_panelBitmap, 0, PanelTop);
                return;
            }
            DrawFallbackPanel(g);
        }

        private void DrawFallbackPanel(Graphics g)
        {
            using (var fill = new SolidBrush(PanelColor))
                g.FillRectangle(fill, 0, PanelTop, PanelWidth, PanelHeight);
            using (var border = new Pen(PanelBorderColor, 2f))
                g.DrawRectangle(border, 1, PanelTop + 1, PanelWidth - 3, PanelHeight - 3);
            for (int row = 0; row < GridRows; row++)
            {
                for (int col = 0; col < GridColumns; col++)
                {
                    DrawFallbackSlot(g, new Rectangle(
                        GridLeft + col * SlotSize,
                        PanelTop + GridTopInPanel + row * SlotSize,
                        SlotSize, SlotSize));
                }
            }
            for (int i = 0; i < HotbarManager.SlotCount; i++)
            {
                DrawFallbackSlot(g, new Rectangle(
                    GridLeft + i * SlotSize,
                    PanelTop + HotbarTopInPanel,
                    SlotSize, SlotSize));
            }
        }

        private static void DrawFallbackSlot(Graphics g, Rectangle rect)
        {
            using (var fill = new SolidBrush(SlotBackColor))
                g.FillRectangle(fill, rect);
            using (var dark = new Pen(SlotDarkColor))
            {
                g.DrawLine(dark, rect.Left, rect.Top, rect.Right - 1, rect.Top);
                g.DrawLine(dark, rect.Left, rect.Top, rect.Left, rect.Bottom - 1);
            }
            using (var light = new Pen(SlotLightColor))
            {
                g.DrawLine(light, rect.Left + 1, rect.Bottom - 1, rect.Right - 1, rect.Bottom - 1);
                g.DrawLine(light, rect.Right - 1, rect.Top + 1, rect.Right - 1, rect.Bottom - 1);
            }
        }

        private void DrawTabs(Graphics g)
        {
            _tabRects.Clear();
            for (int i = 0; i < _tabs.Count; i++)
                _tabRects.Add(GetTabRect(i));
            for (int i = 0; i < _tabs.Count; i++)
            {
                if (i == _activeTab)
                    continue;
                DrawTab(g, i, selected: false);
            }
        }

        private void DrawSelectedTab(Graphics g)
        {
            if (_activeTab >= 0 && _activeTab < _tabs.Count)
                DrawTab(g, _activeTab, selected: true);
        }

        private Bitmap ResolveSelectedTabBitmap(int index)
        {
            if (_tabs.Count <= 1 || index <= 0)
                return _tabSelectedFirstBitmap ?? _tabSelectedMiddleBitmap ?? _tabSelectedLastBitmap;
            if (index >= _tabs.Count - 1)
                return _tabSelectedLastBitmap ?? _tabSelectedFirstBitmap ?? _tabSelectedMiddleBitmap;
            return _tabSelectedMiddleBitmap ?? _tabSelectedFirstBitmap ?? _tabSelectedLastBitmap;
        }

        private void DrawTab(Graphics g, int index, bool selected)
        {
            if (index < 0 || index >= _tabRects.Count || index >= _tabs.Count)
                return;
            Rectangle rect = _tabRects[index];
            int x = rect.X;
            bool bottom = IsBottomRow(_tabs[index]);
            Bitmap sprite;
            if (bottom)
                sprite = selected ? (_tabSelectedBottomBitmap ?? _tabSelectedMiddleBitmap) : _tabUnselectedBottomBitmap;
            else
                sprite = selected ? ResolveSelectedTabBitmap(index) : _tabUnselectedBitmap;
            // 下排未选中标签也向大框内缩：绘制在面板下层，被面板遮住顶部 4px，底部留出裁切感。
            int drawY = bottom ? PanelTop + PanelHeight - BottomTabOverlap : 0;
            if (sprite != null)
            {
                g.DrawImageUnscaled(sprite, x, drawY);
            }
            else
            {
                using var fill = new SolidBrush(selected ? PanelColor : SlotBackColor);
                g.FillRectangle(fill, x, drawY, TabWidth, TabHeight);
                using var border = new Pen(PanelBorderColor);
                g.DrawRectangle(border, x, drawY, TabWidth - 1, TabHeight - 1);
            }

            InventoryTab tab = _tabs[index];
            string iconId = string.IsNullOrWhiteSpace(tab.Icon) ? null : tab.Icon;
            string iconType = tab.IconType;
            if (string.IsNullOrEmpty(iconId) && tab.Items.Count > 0)
            {
                iconId = tab.Items[0].Id;
                iconType = tab.Items[0].Type;
            }
            Bitmap icon = ResolveIcon(iconType, iconId, null);
            // 未选中标签贴图透明边使标签向面板缩进；图标跟随标签一起缩进。
            int iconY = bottom
                ? PanelTop + PanelHeight + (BottomTabHeight - IconSize) / 2 - (selected ? 0 : 2)
                : (selected ? TabIconY - 2 : TabIconY);
            if (icon != null)
                DrawIcon16(g, icon, x + TabIconX, iconY);
        }

        private bool HasMcFont => _fontManager != null && _fontManager.IsAvailable;

        /// <summary>用 Minecraft 字体（英文 bitmap + 中文 legacy_unicode）把标签名画在已缩放的窗口位图上。</summary>
        private void DrawTitleMc(Graphics g, float scale)
        {
            InventoryTab tab = CurrentTab;
            string title = GetTabTitle(tab);
            if (string.IsNullOrEmpty(title))
                return;
            float x = GridLeft * scale;
            float y = (PanelTop + 6) * scale;
            _fontManager.DrawText(g, title, x, y, scale, TitleColor, 9);
        }

        /// <summary>Minecraft 字体不可用时的系统字体回退。</summary>
        private void DrawTitleFallback(Graphics g)
        {
            InventoryTab tab = CurrentTab;
            string title = GetTabTitle(tab);
            if (string.IsNullOrEmpty(title))
                return;
            float titleWidth = IsSearchTab(tab)
                ? Math.Max(8, SearchBoxLeft - GridLeft - 4)
                : PanelWidth - GridLeft - 8;
            using var brush = new SolidBrush(TitleColor);
            using var format = new StringFormat
            {
                Alignment = StringAlignment.Near,
                LineAlignment = StringAlignment.Center,
                Trimming = StringTrimming.EllipsisCharacter,
                FormatFlags = StringFormatFlags.NoWrap,
            };
            g.DrawString(title, _font, brush,
                new RectangleF(GridLeft, PanelTop + 3, titleWidth, 13), format);
        }

        private void DrawSlotHighlights(Graphics g)
        {
            // 物品栏内只高亮持物拖拽的目标槽位；快捷栏选中高亮由外部 HUD 快捷栏负责。
            if (_heldItem == null)
                return;
            if (_hoverKind == 2 && _hoverIndex >= 0 && _hoverIndex < HotbarManager.SlotCount)
            {
                DrawSlotHighlight(g,
                    GridLeft + _hoverIndex * SlotSize,
                    PanelTop + HotbarTopInPanel);
            }
            else if (_hoverKind == 1 && _hoverIndex >= 0)
            {
                int local = _hoverIndex - _scrollRow * GridColumns;
                if (local >= 0 && local < GridRows * GridColumns)
                {
                    int row = local / GridColumns;
                    int col = local % GridColumns;
                    DrawSlotHighlight(g,
                        GridLeft + col * SlotSize,
                        PanelTop + GridTopInPanel + row * SlotSize);
                }
            }
        }

        private void DrawSlotHighlight(Graphics g, int slotX, int slotY)
        {
            if (_slotHighlightBitmap != null)
            {
                g.DrawImageUnscaled(_slotHighlightBitmap, slotX - 3, slotY - 3);
                return;
            }
            using var brush = new SolidBrush(Color.FromArgb(96, 255, 255, 255));
            g.FillRectangle(brush, slotX + 1, slotY + 1, IconSize, IconSize);
        }

        private void DrawGridItems(Graphics g)
        {
            InventoryTab tab = CurrentTab;
            if (tab == null)
                return;
            for (int row = 0; row < GridRows; row++)
            {
                for (int col = 0; col < GridColumns; col++)
                {
                    int index = (_scrollRow + row) * GridColumns + col;
                    if (index < 0 || index >= tab.Items.Count)
                        continue;
                    InventoryItem item = tab.Items[index];
                    if (item == null)
                        continue;
                    DrawSlotItemIcon(g,
                        item.Type, item.Id, item.State,
                        GridLeft + col * SlotSize + 1,
                        PanelTop + GridTopInPanel + row * SlotSize + 1);
                }
            }
        }

        private void DrawHotbarItems(Graphics g)
        {
            for (int i = 0; i < HotbarManager.SlotCount; i++)
            {
                HotbarSlot slot = i < _slots.Count ? _slots[i] : null;
                if (IsEmptySlot(slot))
                    continue;
                DrawSlotItemIcon(g,
                    slot.Type, slot.Id, slot.State,
                    GridLeft + i * SlotSize + 1,
                    PanelTop + HotbarTopInPanel + 1);
            }
        }

        private void DrawSlotItemIcon(Graphics g, string type, string id,
            Dictionary<string, string> state, int logicalX, int logicalY)
        {
            if (g == null || string.IsNullOrWhiteSpace(id))
                return;

            Rectangle slotRect = MapLogicalRectToWindow(
                logicalX, logicalY, IconSize, IconSize);
            if (slotRect.Width <= 0 || slotRect.Height <= 0)
                return;

            int iconSize = Math.Min(slotRect.Width, slotRect.Height);
            Bitmap icon = ResolveIcon(type, id, state, iconSize);
            if (icon == null)
                return;

            // 图标中心对准槽位内区几何中心，尺寸铺满内区（仅可能因取整差 1px）。
            float centerX = slotRect.Left + slotRect.Width / 2f;
            float centerY = slotRect.Top + slotRect.Height / 2f;
            int x = (int)Math.Round(centerX - slotRect.Width / 2f);
            int y = (int)Math.Round(centerY - slotRect.Height / 2f);
            g.DrawImage(icon, new Rectangle(x, y, slotRect.Width, slotRect.Height));
        }

        /// <summary>
        /// 逻辑位图按 NearestNeighbor 放大到窗口位图时，目标像素 x 取源像素
        /// floor((x + 0.5) * sourceSize / destSize)，因此源边界 s 的第一个目标像素为
        /// ceil(s * destSize / sourceSize - 0.5)。
        /// </summary>
        private Rectangle MapLogicalRectToWindow(int x, int y, int width, int height)
        {
            int left = MapScaledBoundary(_windowWidth, x, _logicalWidth);
            int right = MapScaledBoundary(_windowWidth, x + width, _logicalWidth);
            int top = MapScaledBoundary(_windowHeight, y, _logicalHeight);
            int bottom = MapScaledBoundary(_windowHeight, y + height, _logicalHeight);
            return Rectangle.FromLTRB(left, top, right, bottom);
        }

        private static int MapScaledBoundary(int destinationSize, double sourceBoundary, double sourceSize)
        {
            if (destinationSize <= 0 || sourceSize <= 0)
                return 0;
            return (int)Math.Ceiling(sourceBoundary * destinationSize / sourceSize - 0.5);
        }

        private void DrawScrollBar(Graphics g)
        {
            int max = MaxScrollRow;
            Bitmap thumb = max > 0 ? _scrollerBitmap : _scrollerDisabledBitmap;
            int top = max > 0 ? ScrollThumbTop() : PanelTop + ScrollTopInPanel;
            if (thumb != null)
            {
                g.DrawImageUnscaled(thumb, ScrollXInPanel, top);
            }
            else if (max > 0)
            {
                using var brush = new SolidBrush(Color.FromArgb(198, 198, 198));
                g.FillRectangle(brush, ScrollXInPanel, top, ScrollerWidth, ScrollerHeight);
                using var border = new Pen(SlotDarkColor);
                g.DrawRectangle(border, ScrollXInPanel, top, ScrollerWidth - 1, ScrollerHeight - 1);
            }
        }

        private static void DrawIcon16(Graphics g, Bitmap icon, int x, int y)
        {
            if (icon == null)
                return;
            if (icon.Width == IconSize && icon.Height == IconSize)
                g.DrawImageUnscaled(icon, x, y);
            else
                g.DrawImage(icon, new Rectangle(x, y, IconSize, IconSize));
        }

        // ---------- 鼠标交互 ----------

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (IsSearchInputFocused)
                OnRequestReturnFocus?.Invoke();
            HideTooltip();
            Point p = ToLogical(e.Location);
            bool insideWindow = p.X >= 0 && p.Y >= 0 &&
                                p.X < _logicalWidth && p.Y < _logicalHeight;

            if (e.Button == MouseButtons.Right)
            {
                if (_heldItem != null)
                {
                    if (insideWindow)
                        CancelHeldItem();
                    else
                        DiscardHeldItem();
                }
                return;
            }
            if (e.Button != MouseButtons.Left)
                return;

            for (int i = 0; i < _tabRects.Count; i++)
            {
                if (!_tabRects[i].Contains(p))
                    continue;
                bool targetSearch = i < _tabs.Count && IsSearchTab(_tabs[i]);
                if (targetSearch)
                {
                    if (_activeTab != i)
                    {
                        _activeTab = i;
                        _scrollRow = 0;
                        _hoverKind = 0;
                        _hoverIndex = -1;
                        EnterSearchMode();
                        Redraw();
                    }
                    return;
                }
                if (_activeTab != i)
                {
                    bool leavingSearch = IsSearchTabActive;
                    _activeTab = i;
                    _scrollRow = 0;
                    _hoverKind = 0;
                    _hoverIndex = -1;
                    if (leavingSearch)
                        LeaveSearchMode();
                    RestartIconPrefetch();
                    Redraw();
                }
                return;
            }

            if (TryStartScrollbarInteraction(p))
                return;

            if (_heldItem != null)
            {
                // 手里已有物品：按下开始“放置拖拽”，松手时按落点提交。
                // 这样点按放置和按住拖到别处都成立，不会在按下瞬间就把物品误替换/误丢弃。
                _dragStartHotbarIndex = -1;
                _dragStartFlatIndex = -1;
                _dragMoved = false;
                _mouseDragging = true;
                Capture = true;
                UpdateHoverFromClient(p);
                Redraw();
                return;
            }

            if (TryGetHotbarIndex(p, out int hotbarIndex))
            {
                if (IsEmptySlot(_slots[hotbarIndex]))
                    return;
                HotbarSlot taken = CloneSlot(_slots[hotbarIndex]);
                _slots[hotbarIndex] = new HotbarSlot();
                _heldItem = taken;
                _heldHotbarSource = hotbarIndex;
                _dragStartHotbarIndex = hotbarIndex;
                _dragStartFlatIndex = -1;
                _dragMoved = false;
                _mouseDragging = true;
                Capture = true;
                UpdateDragIcon();
                UpdateHoverFromClient(p);
                Redraw();
                return;
            }

            if (TryGetGridItem(p, out InventoryItem item))
            {
                _heldItem = new HotbarSlot
                {
                    Type = string.IsNullOrWhiteSpace(item.Type) ? "Block" : item.Type,
                    Id = item.Id ?? string.Empty,
                    State = item.State != null && item.State.Count > 0
                        ? new Dictionary<string, string>(item.State, StringComparer.OrdinalIgnoreCase)
                        : null,
                };
                _heldHotbarSource = -1;
                _dragStartHotbarIndex = -1;
                _dragStartFlatIndex = FindGridItemFlatIndex(p);
                _dragMoved = false;
                _mouseDragging = true;
                Capture = true;
                UpdateDragIcon();
                UpdateHoverFromClient(p);
                Redraw();
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (_scrollbarDragging)
            {
                SetScrollFromThumbTop(ToLogical(e.Location).Y - _scrollDragOffset);
                HideTooltip();
                return;
            }
            Point p = ToLogical(e.Location);
            if (_mouseDragging && !_dragMoved && !IsSameSourceSlot(p))
                _dragMoved = true;
            if (_heldItem != null)
            {
                HideTooltip();
                UpdateHoverFromClient(p);
            }
            else
            {
                UpdateTooltipFromClient(p);
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            HideTooltip();
            if (_heldItem != null && !_scrollbarDragging &&
                (_hoverKind != 0 || _hoverIndex != -1))
            {
                _hoverKind = 0;
                _hoverIndex = -1;
                RequestRedraw();
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left)
                return;
            if (_scrollbarDragging)
            {
                _scrollbarDragging = false;
                Capture = false;
                return;
            }
            if (!_mouseDragging)
                return;

            _mouseDragging = false;
            Capture = false;
            Point p = ToLogical(e.Location);
            bool pickedThisPress = _dragStartHotbarIndex >= 0 || _dragStartFlatIndex >= 0;
            bool isPickClick = pickedThisPress && !_dragMoved && IsSameSourceSlot(p);
            _dragStartHotbarIndex = -1;
            _dragStartFlatIndex = -1;
            _dragMoved = false;

            if (isPickClick)
            {
                // 点按拿起：物品留在手上，可继续点按放置或按住拖动。
                if (_heldHotbarSource >= 0)
                    ApplySlotsToHost();
                UpdateDragIcon();
                UpdateHoverFromClient(p);
                Redraw();
                return;
            }

            PlaceHeldAt(p);
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (HandleMouseWheel(e.Delta) && e is HandledMouseEventArgs handled)
                handled.Handled = true;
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
                Interlocked.Increment(ref _iconPrefetchVersion);
                _isShown = false;
                ClearPendingRedraw();
                try { _redrawTimer?.Dispose(); } catch (Exception) { }
                _redrawTimer = null;
                HideTooltip();
                _tooltipService = null;
                try { _dragTimer?.Stop(); } catch (Exception) { }
                try { _dragTimer?.Dispose(); } catch (Exception) { }
                _dragTimer = null;
                if (_dragIconForm != null && !_dragIconForm.IsDisposed)
                {
                    try { _dragIconForm.Dispose(); } catch (Exception) { }
                }
                _dragIconForm = null;
                if (_searchBox != null && !_searchBox.IsDisposed)
                {
                    try { _searchBox.Dispose(); } catch (Exception) { }
                }
                _searchBox = null;
                try { _iconResolver?.Dispose(); } catch (Exception) { }
                _iconResolver = null;
                try { _fontManager?.Dispose(); } catch (Exception) { }
                _fontManager = null;
                ClearTextureCache();
                ReleaseLayerHBitmap();
                try { _layerBitmap?.Dispose(); } catch (Exception) { }
                _layerBitmap = null;
                try { _logicalBitmap?.Dispose(); } catch (Exception) { }
                _logicalBitmap = null;
                try { _font.Dispose(); } catch (Exception) { }
                if (IsHandleCreated)
                {
                    try { ShowWindow(Handle, SW_HIDE); } catch (Exception) { }
                }
            }
            base.Dispose(disposing);
        }
    }
}
