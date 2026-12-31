// Designed & Programmed By Theseus_Xiusi
using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows.Forms;
using System.Collections.Generic;
using System.Linq;

namespace MCDesktop
{
    /// <summary>
    /// 窗口外壳：Win32 透明/置顶状态机、生命周期、鼠标键盘输入、与核心的网络通信。
    /// 渲染委托给 Renderer，世界数据与文件逻辑委托给 WorldManager。
    /// </summary>
    public abstract class RenderHostBase : Form, IRenderHost
    {
        private readonly WorldManager _worlds;
        private readonly InteractionRegistry _interactions;
        private IRenderContext _context;
        private Renderer _renderer;

        // 共享状态的只读别名：保持原有调用点不变
        private World _world => _worlds?.World;
        private HotbarManager _hotbar => _worlds?.Hotbar;
        private string _root => _worlds?.Root;

        // 渲染状态放在 Renderer 中，这里转发；句柄创建前用本地兜底值保存
        private int _tileFallback;
        private int _hoverXFallback = -1;
        private int _hoverYFallback = -1;

        private int _tile
        {
            get => _renderer?.Tile ?? _tileFallback;
            set { _tileFallback = value; if (_renderer != null) _renderer.Tile = value; }
        }

        private int _hoverX
        {
            get => _renderer?.HoverX ?? _hoverXFallback;
            set { _hoverXFallback = value; if (_renderer != null) _renderer.HoverX = value; }
        }

        private int _hoverY
        {
            get => _renderer?.HoverY ?? _hoverYFallback;
            set { _hoverYFallback = value; if (_renderer != null) _renderer.HoverY = value; }
        }

        protected RenderHostBase(string root)
        {
            _worlds = new WorldManager(root, this);
            if (!_worlds.BeginLoad(out string loadError))
            {
                Logger.Error("World", "读档失败且无法回退到 Default：" + loadError);
                MessageBox.Show(
                    "读档失败：" + loadError +
                    "\n\n已尝试回退到 Default 世界并重新生成，仍然失败。请检查 WorldData 目录是否可写。",
                    "错误");
                Environment.Exit(1);
                return;
            }

            Logger.Init(_world.RootPath);
            Logger.Info("Startup", $"World loaded: {_world.Name}, " +
                                    $"editing={_world.IsEditing}, translucent={_world.IsAllowTranslucent}");

            _isEditing = _world.IsEditing;
            _uiScale = WorldLoader.NormalizeUiScale(_worlds.Config?.Settings?.UiScale ?? 1f);
            Logger.Info("Config", $"UiScale={_uiScale:0.##}.");
            _frameRateLimit = NormalizeFrameRateLimit(_worlds.Config?.Settings?.FrameRateLimit ?? 60);
            _hotbarOverlayIntervalMs = HotbarOverlayForm.NormalizeFollowInterval(
                _worlds.Config?.Settings?.HotbarOverlayIntervalMs ?? HotbarOverlayForm.DefaultFollowIntervalMs);
            Logger.Info("Config", _frameRateLimit == 0
                ? "FrameRateLimit=unlimited"
                : $"FrameRateLimit={_frameRateLimit} (timer period {RenderLoopPeriodMs}ms)");

            // 粒子 padding 的开关"重启生效"，取启动时的配置快照
            _particleOverflowAtStartup = _worlds.Config?.Settings?.ParticleOverflow ?? true;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;

            _displayDevice = _worlds.Config?.Settings?.DisplayDevice ?? string.Empty;

            ComputeLayout(out _initialWidth, out _initialHeight, out _initialX, out _initialY);
            ClientSize = new Size(_initialWidth, _initialHeight);
            Location = new Point(_initialX, _initialY);

            _interactions = new InteractionRegistry(_worlds,
                (x, y, z, note) => _renderer?.SpawnNoteParticle(x, y, z, note));

            _worlds.LayerSelectionChanged += OnWorldLayerSelectionChanged;
            _worlds.RenderRequested += RefreshEditingRender;
            _worlds.WorldReloaded += OnWorldReloaded;
            _worlds.ConfigReloaded += OnConfigReloaded;
            _worlds.ZoomChanged += OnZoomChanged;
            _worlds.LayerChanged += OnLayerChanged;

            _server = new NetworkServer(NetworkServer.DefaultHost, NetworkServer.DefaultPort);
            _server.CommandHandler = HandleUiCommand;
            if (!_server.Start())
            {
                // 端口被占用说明已有实例在跑（或其它程序占用），与原核心一致：直接退出
                Logger.Error("Network",
                    $"无法监听 {_server.Endpoint}，渲染器退出（端口已被占用）。");
                Environment.Exit(2);
                return;
            }

            _deactivateTimer = new System.Windows.Forms.Timer { Interval = 100 };
            _deactivateTimer.Tick += (s, e) =>
            {
                _deactivateTimer.Stop();
                ApplyWindowState();
            };
            _foregroundTimer = new System.Windows.Forms.Timer { Interval = 200 };
            _foregroundTimer.Tick += (s, e) =>
            {
                // 其他置顶窗口激活或系统重排 Z 序后，顶层窗口可能被挤到后面；
                // 置顶开启时定期把本窗重新提回置顶组最前（SWP_NOACTIVATE 不抢焦点）。
                EnsureTopMost();
                // 前台窗口变化不一定都触发 OnActivated/OnDeactivate（例如启动时窗口从未激活），
                // 定期按实际前台窗口同步全局输入钩子。
                SyncMouseWheelHook();

                // 编辑模式或有焦点时窗口状态固定，无需检查
                if (_isEditing || _hasFocus) return;
                ApplyWindowState();
            };
            _foregroundTimer.Start();

            _wheelDrainTimer = new System.Windows.Forms.Timer { Interval = WheelDrainIntervalMs };
            _wheelDrainTimer.Tick += OnWheelDrainTimerTick;
            _hotbarFlushTimer = new System.Windows.Forms.Timer { Interval = HotbarFlushIntervalMs };
            _hotbarFlushTimer.Tick += OnHotbarFlushTimerTick;

            KeyPreview = true;

            // 显示器插拔/分辨率变化：重新落位并通知 UI 刷新候选列表
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
            _displayWatchAttached = true;
        }

        private bool _displayWatchAttached;

        private void OnDisplaySettingsChanged(object sender, EventArgs e)
        {
            if (IsDisposed || !IsHandleCreated) return;

            try
            {
                BeginInvoke(new Action(() =>
                {
                    if (IsDisposed) return;

                    bool wasRequested = !string.IsNullOrEmpty(_displayDevice);
                    if (wasRequested)
                    {
                        // 目标屏被拔掉时回退主屏，并把配置改回主屏，避免下次启动继续找不存在的设备
                        Screen resolved = ResolveTargetScreen();
                        if (resolved != null &&
                            !string.Equals(resolved.DeviceName, _displayDevice, StringComparison.OrdinalIgnoreCase))
                        {
                            Logger.Info("Display",
                                $"Display '{_displayDevice}' is gone; falling back to '{resolved.DeviceName}'.");
                            _displayDevice = resolved.DeviceName;
                            _worlds.Config.Settings.DisplayDevice = _displayDevice;
                            _worlds.SaveGlobalConfig();
                        }
                    }

                    ApplyLayout();
                    _hotbarOverlay?.RefreshLayout();
                    if (_inventoryOpen)
                        PositionInventoryAboveHotbar();
                    _server?.Broadcast(new
                    {
                        type = "displaysChanged",
                        device = _displayDevice ?? string.Empty,
                        displays = BuildDisplayInfos(),
                    });
                }));
            }
            catch (Exception ex)
            {
                Logger.Warn("Display", "Display change handling failed: " + ex.Message);
            }
        }

        private int[] CaptureLayout()
        {
            ComputeLayout(out int width, out int height, out int x, out int y);
            return new[] { width, height, x, y };
        }

        private void RenderAndPush(int width, int height, int dstX, int dstY)
        {
            // 资源（BlockRegistry）在 ApplyLayout 里才就绪，光照引擎必须等它存在再建，
            // 否则不透明判定拿不到 TransparentBlocks，整个世界会被当成全透明。
            EnsureLighting();
            _renderer?.SetWorldViewport(_worldOffsetX, _worldOffsetY, _worldW, _worldH);
            OnRenderFrame(width, height, dstX, dstY);
        }

        /// <summary>
        /// 登记"下一帧需要重绘"。
        /// GL 后端由常驻渲染循环合并出图（超频的鼠标/编辑事件会自动并成下一帧）；
        /// GDI+ 后端没有渲染循环，只能立即重绘。
        /// </summary>
        private void RequestRender()
        {
            if (ContinuousRender)
            {
                _renderRequested = true;
                return;
            }

            RefreshEditingRender();
        }

        /// <summary>
        /// 渲染一帧。GDI+ 下 Renderer.Render 自己完成推屏；
        /// OpenGL 下上下文只画进 FBO，子类在这里回读并提交到分层窗口。
        /// </summary>
        protected virtual void OnRenderFrame(int width, int height, int dstX, int dstY)
        {
            _renderer?.Render(width, height, dstX, dstY, _globalAlpha);
        }

        /// <summary>
        /// 缩放过渡的拉伸预览帧。GDI+ 下 Renderer 自己完成推屏；
        /// OpenGL 下必须由子类把 FBO 回读并提交到分层窗口。
        /// </summary>
        protected virtual bool PushScaledPreviewFrame(int width, int height, int dstX, int dstY)
            => _renderer?.PushScaledPreview(width, height, dstX, dstY) == true;

        /// <summary>供子类读取当前渲染器 / 上下文 / 全局透明度。</summary>
        protected Renderer RendererInstance => _renderer;
        protected IRenderContext ContextInstance => _context;
        protected byte GlobalAlpha => _globalAlpha;
        protected bool EditingFlag => _isEditing;

        private void OnWorldReloaded()
        {
            _isEditing = _world.IsEditing;
            SyncHotbarOverlayState();
            SyncMouseWheelHook();
            SyncWheelDrainTimer();

            // 新世界：全量重算光照（编辑模式进入时已冻结则保持冻结，不覆盖）
            if (_lighting != null && !_isEditing)
                _lighting.Rebuild(_world);
            EnsureLighting();

            // 切换世界时彻底清理旧世界的粒子（世界坐标已失效）
            _renderer?.RecycleActiveParticles();

            if (_inventoryOpen)
                SetInventoryOpen(false);
            ApplyTopMost(_world.IsAlwaysOnTop);
            ApplyLayout();
            _hotbarOverlay?.RefreshMaterials();
            _inventoryForm?.RefreshMaterials();
            _layerLockForm?.RefreshMaterials();
            ReloadLanguage();
            _tooltipService?.RefreshMaterials();
            ApplyWindowState();

            // 新世界有自己的 Hotbar.json：图层锁定状态重新对齐并播放一次淡入
            _renderer?.StopLayerTransition();
            _renderer?.ResetLayerFadeToUnlocked();
            if (_isEditing)
                _renderer?.OnLayerSelectionChanged();

            Logger.Info("Reload", $"World reloaded: {_world.Name}");
            // 世界重载会把 IsAllowSmooth / UseLighting 从 GlobalConfig 重新读一遍，
            // 可能和 UI 手里那份不同（例如磁盘写入失败时的旧值）——推一次真实状态让 UI 对齐
            BroadcastRenderFlags();
        }

        private void OnConfigReloaded()
        {
            ApplyTopMost(_world.IsAlwaysOnTop);
            ApplyLayout();
            _hotbarOverlay?.RefreshMaterials();
            _inventoryForm?.RefreshMaterials();
            _layerLockForm?.RefreshMaterials();
            ReloadLanguage();
            _tooltipService?.RefreshMaterials();
            ApplyWindowState();
            SyncHotbarOverlayState();
            RefreshLayerLockForm();
            BroadcastRenderFlags();
        }

        /// <summary>
        /// 把"平滑光照 / 光照"这两个开关的**真实内存状态**推给 UI。
        /// UI 侧不再各自猜：收到就照抄，避免两边状态漂移。
        /// </summary>
        private void BroadcastRenderFlags()
        {
            if (_world == null) return;

            _server?.Broadcast(new
            {
                type = "renderFlagsChanged",
                smooth = _world.IsAllowSmooth,
                useLighting = _world.UseLighting,
            });
        }

        private void OnZoomChanged()
        {
            // 两段式缩放：
            // 1) 先把上一帧按新尺寸拉伸推一帧（即时反馈，几毫秒）
            // 2) 再重建（这一遍跳过 AO 阴影烘焙，先把画面换过去）
            // 3) 150ms 后补一次带阴影的"质量帧"
            ComputeLayout(out int width, out int height, out int x, out int y);
            bool preview = PushScaledPreviewFrame(width, height, x, y);

            if (_renderer != null)
                _renderer.SuppressShadowBakes = true;

            _renderer?.InvalidateBackdrop();
            ApplyLayout();
            ScheduleZoomQualityPass();

            Logger.Info("Zoom", $"Zoom layout applied (preview={preview}); " +
                                "shadows deferred to the quality pass.");
        }

        private System.Windows.Forms.Timer _zoomQualityTimer;

        /// <summary>缩放后的质量补帧：补回 AO 阴影再推一帧。</summary>
        private void ScheduleZoomQualityPass()
        {
            if (_zoomQualityTimer == null)
            {
                _zoomQualityTimer = new System.Windows.Forms.Timer { Interval = ZoomQualityDelayMs };
                _zoomQualityTimer.Tick += (s, e) =>
                {
                    _zoomQualityTimer.Stop();
                    ApplyZoomQualityPass();
                };
            }

            _zoomQualityTimer.Stop();
            _zoomQualityTimer.Start();
        }

        private void ApplyZoomQualityPass()
        {
            if (IsDisposed || _world == null || _renderer == null) return;
            if (!_renderer.SuppressShadowBakes) return;

            _renderer.SuppressShadowBakes = false;
            _renderer.InvalidateBackdrop();
            ComputeLayout(out int width, out int height, out int x, out int y);
            RenderAndPush(width, height, x, y);
            Logger.Info("Zoom", "Zoom quality pass applied (shadows rebuilt).");
        }

        private System.Windows.Forms.Timer _foregroundTimer;
        private readonly System.Diagnostics.Stopwatch _gameStopwatch =
            new System.Diagnostics.Stopwatch();
        private bool? _lastAppliedTransparent;
        private NetworkServer _server;

        private NotifyIcon _notifyIcon;
        private Icon _trayIcon;
        private ContextMenuStrip _trayMenu;
        private readonly List<TrayMenuItem> _trayMenuItems = new List<TrayMenuItem>();
        private readonly HashSet<string> _trayLogged = new HashSet<string>();

        private HotbarOverlayForm _hotbarOverlay;
        private LayerLockForm _layerLockForm;
        private int _hotbarOverlayIntervalMs = HotbarOverlayForm.DefaultFollowIntervalMs;
        private InventoryForm _inventoryForm;
        private LangManager _lang;
        private TooltipService _tooltipService;
        private bool _inventoryOpen;
        private bool _inventoryKeyHeld;
        private float _uiScale = 1f;

        private IntPtr _mouseWheelHook;
        private LowLevelMouseProc _mouseWheelHookProc;
        private bool _mouseWheelHookFailureLogged;
        private IntPtr _keyboardHook;
        private LowLevelKeyboardProc _keyboardHookProc;
        private bool _keyboardHookFailureLogged;
        private bool _escapeKeyHeld;
        private System.Windows.Forms.Timer _wheelDrainTimer;
        private System.Windows.Forms.Timer _hotbarFlushTimer;
        private int _pendingWheelSteps;
        private bool _hotbarSyncPending;
        private const int WheelDrainIntervalMs = 16;
        private const int HotbarFlushIntervalMs = 80;

        private readonly object _hotbarBroadcastLock = new object();
        private System.Threading.Thread _hotbarBroadcastThread;
        private bool _hotbarBroadcastWorkerStarted;
        private bool _hotbarBroadcastWorkerStop;
        private object _pendingHotbarBroadcast;
        private readonly System.Threading.AutoResetEvent _hotbarBroadcastSignal =
            new System.Threading.AutoResetEvent(false);

        private int _initialWidth, _initialHeight, _initialX, _initialY;
        /// <summary>缩放后补阴影的等待时间（ms）：为 0/负数表示不补（不会发生）。</summary>
        private const int ZoomQualityDelayMs = 150;
        /// <summary>世界投到哪块屏幕（Screen.DeviceName；空 = 主屏）。</summary>
        private string _displayDevice = string.Empty;

        private bool _isEditing;
        private bool _forceLightingUpdateOnce;
        private readonly HashSet<string> _debugStickNoStateLogged =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 光照：纯逻辑引擎，仅 GL 后端生效；编辑模式冻结
        private LightingEngine _lighting;
        private bool _lightingGdiLogged;
        private bool _lightingSmoothLogged;
        private const double MouseRenderIntervalSeconds = 1.0 / 60.0;
        private bool _hasFocus = true;   // 启动时假定有焦点，避免启动瞬间半透明
        private byte _globalAlpha = 255;

        private const int BASE_TILE = 16;
        private const byte ALPHA_TRANSLUCENT = 150;
        private const byte ALPHA_OPAQUE = 255;
        #region Win32
        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentProcessId();

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool ShowWindowAsync(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        private delegate IntPtr LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);
        private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);
        private const int WH_MOUSE_LL = 14;
        private const int WH_KEYBOARD_LL = 13;
        private const uint WM_MOUSEWHEEL = 0x020A;
        private const uint WM_LBUTTONDOWN = 0x0201;
        private const uint WM_RBUTTONDOWN = 0x0204;
        private const uint WM_KEYDOWN = 0x0100;
        private const uint WM_KEYUP = 0x0101;
        private const uint WM_SYSKEYDOWN = 0x0104;
        private const uint WM_SYSKEYUP = 0x0105;
        private const int VK_SHIFT = 0x10;
        private const int VK_CONTROL = 0x11;
        private const int VK_MENU = 0x12;
        private const int VK_ESCAPE = 0x1B;
        private const int VK_E = 0x45;

        [StructLayout(LayoutKind.Sequential)]
        private struct NativePoint
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MsllHookStruct
        {
            public NativePoint pt;
            public uint mouseData;
            public uint flags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct KbdllHookStruct
        {
            public uint vkCode;
            public uint scanCode;
            public uint flags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelMouseProc lpfn,
            IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "SetWindowsHookExW")]
        private static extern IntPtr SetWindowsHookExKeyboard(int idHook, LowLevelKeyboardProc lpfn,
            IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        [DllImport("user32.dll")]
        private static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll")]
        private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode,
            IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr GetModuleHandle(string lpModuleName);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);
        [DllImport("user32.dll")]
        private static extern IntPtr GetShellWindow();

        [DllImport("dwmapi.dll", PreserveSig = true)]
        private static extern int DwmGetColorizationColor(
            out uint colorizationColor,
            [MarshalAs(UnmanagedType.Bool)] out bool opaqueBlend);

        private const int WS_EX_LAYERED = 0x00080000;
        private const int WS_EX_TRANSPARENT = 0x00000020;
        private const int WS_EX_TOPMOST = 0x00000008;
        private const int GWL_EXSTYLE = -20;
        private const int SW_RESTORE = 9;
        private System.Windows.Forms.Timer _deactivateTimer;
        private const int WM_NCHITTEST = 0x0084;
        private const int HTCLIENT = 1;
        private const int HTTRANSPARENT = -1;
        private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        private static readonly IntPtr HWND_NOTOPMOST = new IntPtr(-2);

        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_NOZORDER = 0x0004;
        private const uint SWP_NOACTIVATE = 0x0010;
        private const uint SWP_FRAMECHANGED = 0x0020;

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter,
            int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll")]
        private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [StructLayout(LayoutKind.Sequential)]
        private struct Win32Rect
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out Win32Rect lpRect);

        private const uint GW_HWNDPREV = 3;
        private const uint GW_HWNDNEXT = 2;

        [DllImport("user32.dll")]
        private static extern IntPtr GetTopWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

        private static bool IsWindowAboveInZOrder(IntPtr candidate, IntPtr reference)
        {
            if (candidate == reference) return false;
            IntPtr h = GetTopWindow(IntPtr.Zero);
            int guard = 0;
            while (h != IntPtr.Zero && guard++ < 1024)
            {
                if (h == candidate) return true;
                if (h == reference) return false;
                h = GetWindow(h, GW_HWNDNEXT);
            }
            return false;
        }

        internal static bool IsTopMostWindow(IntPtr hWnd)
        {
            return hWnd != IntPtr.Zero && IsWindowVisible(hWnd) &&
                   (GetWindowLong(hWnd, GWL_EXSTYLE) & WS_EX_TOPMOST) != 0;
        }

        /// <summary>
        /// 仅当窗口当前不置顶、或 Z 序里已被应位于其下的窗口压住时，才需要重提 HWND_TOPMOST。
        /// 避免每次激活/点击都无条件重排置顶组造成一帧闪动。
        /// </summary>
        internal static bool NeedsTopMostRaise(IntPtr hWnd, params IntPtr[] mustBeBelow)
        {
            if (hWnd == IntPtr.Zero || !IsWindowVisible(hWnd))
                return false;
            if ((GetWindowLong(hWnd, GWL_EXSTYLE) & WS_EX_TOPMOST) == 0)
                return true;
            if (mustBeBelow == null)
                return false;
            for (int i = 0; i < mustBeBelow.Length; i++)
            {
                IntPtr other = mustBeBelow[i];
                if (other != IntPtr.Zero && other != hWnd &&
                    IsWindowAboveInZOrder(other, hWnd))
                    return true;
            }
            return false;
        }

        private static bool IsSystemImeCompositionWindow(IntPtr hWnd)
        {
            if (hWnd == IntPtr.Zero)
                return false;
            var className = new StringBuilder(64);
            return GetClassName(hWnd, className, className.Capacity) > 0 &&
                   string.Equals(className.ToString(), "MSCTFIME Composition",
                       StringComparison.Ordinal);
        }

        /// <summary>在候选窗口里挑 Z 序最低的那个；全为 0 时返回 0。</summary>
        private static IntPtr PickLowestZOrder(params IntPtr[] handles)
        {
            IntPtr lowest = IntPtr.Zero;
            for (int i = 0; i < handles.Length; i++)
            {
                IntPtr candidate = handles[i];
                if (candidate == IntPtr.Zero)
                    continue;
                if (lowest == IntPtr.Zero)
                {
                    lowest = candidate;
                    continue;
                }
                if (IsWindowAboveInZOrder(lowest, candidate))
                    lowest = candidate;
            }
            return lowest;
        }

        private const int WM_WINDOWPOSCHANGING = 0x0046;

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeWindowPos
        {
            public IntPtr hwnd;
            public IntPtr hwndInsertAfter;
            public int x;
            public int y;
            public int cx;
            public int cy;
            public uint flags;
        }

        private bool _allowMainAboveOverlay;

        #endregion

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= WS_EX_LAYERED;
                return cp;
            }
        }

        // ---------- 生命周期 ----------

        protected override void OnPaintBackground(PaintEventArgs e) { }
        protected override void OnPaint(PaintEventArgs e) { }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            CreateRendererCore();
            if (!_gameStopwatch.IsRunning)
                _gameStopwatch.Start();
            ApplyTopMost(_world.IsAlwaysOnTop);
            ApplyLayout();
            ApplyWindowState();
            CreateTrayIcon();
            CreateHotbarOverlay();
            CreateInventoryForm();
            CreateLayerLockForm();
            SyncMouseWheelHook();
            SyncWheelDrainTimer();
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            // 句柄创建时窗口尚未可见，显示后再落一次置顶，避免首次显示被系统重新排到后面
            ApplyTopMost(_world.IsAlwaysOnTop);
            ApplyWindowState();
        }

        private void CreateHotbarOverlay()
        {
            if (_hotbarOverlay != null)
                return;

            HotbarOverlayForm overlay = null;
            try
            {
                overlay = new HotbarOverlayForm();
                overlay.SetUiScale(_uiScale);
                overlay.SetMaterialLoader(LoadHotbarOverlayMaterial);
                overlay.SetIconResolver(new HotbarIconResolver(
                    () => _worlds?.Textures, () => _worlds?.Registry));
                overlay.SetFollowInterval(_hotbarOverlayIntervalMs);
                overlay.SetHotbarState(_hotbar?.Current?.Slots,
                    _hotbar?.Current?.SelectedSlot ?? HotbarManager.DefaultSelectedSlot);
                _hotbarOverlay = overlay;
                overlay.SetHotbarVisible(_isEditing);
            }
            catch (Exception ex)
            {
                try { overlay?.Dispose(); } catch (Exception) { }
                _hotbarOverlay = null;
                Logger.Info("Overlay", "Failed to create hotbar overlay: " + ex.Message);
            }
        }

        private Bitmap LoadHotbarOverlayMaterial(string materialId)
        {
            string relativePath;
            if (materialId == HotbarOverlayForm.MaterialIdHotbar)
                relativePath = "Texture/UI/sprites/hud/hotbar.png";
            else if (materialId == HotbarOverlayForm.MaterialIdSelection)
                relativePath = "Texture/UI/sprites/hud/hotbar_selection.png";
            else
                return null;

            TextureCache textures = _worlds?.Textures;
            return textures?.LoadUiTexture(relativePath);
        }

        private void DisposeHotbarOverlay()
        {
            HotbarOverlayForm overlay = _hotbarOverlay;
            _hotbarOverlay = null;
            if (overlay == null)
                return;

            try { overlay.Dispose(); } catch (Exception) { }
        }

        private void CreateLayerLockForm()
        {
            if (_layerLockForm != null || IsDisposed)
                return;

            LayerLockForm form = null;
            try
            {
                form = new LayerLockForm();
                form.SetUiScale(_uiScale);
                form.SetTopMost(_world?.IsAlwaysOnTop == true);
                form.SetResourceLoaders(
                    relativePath => _worlds?.Textures?.LoadUiTexture(relativePath),
                    relativePath => _worlds?.Textures?.ReadAssetBytes(relativePath));
                form.SetMaterialLoader(LoadLayerLockMaterial);
                if (_tooltipService == null)
                    CreateTooltipService();
                form.SetTooltipService(_tooltipService);
                GlobalSettings lockSettings = _worlds?.Config?.Settings;
                string editMaterial = LayerLockForm.NormalizeEditButtonMaterial(
                    lockSettings?.EditButtonMaterial) ??
                    LayerLockForm.DefaultEditButtonMaterial;
                form.SetEditButtonMaterial(editMaterial);
                form.SetEditButtonPosition(
                    lockSettings?.EditButtonX ?? -1f,
                    lockSettings?.EditButtonY ?? -1f);
                form.RequestLayerSelected = ApplyLayerSelectedValue;
                form.RequestToggleEditing = () =>
                {
                    if (IsDisposed || _world == null)
                        return;
                    SetEditingValue(!_isEditing);
                };
                form.EditButtonPositionChanged = HandleEditButtonPositionChanged;
                form.RequestReturnFocus = () =>
                {
                    if (IsDisposed || !IsHandleCreated)
                        return;
                    try { Activate(); } catch (Exception) { }
                };
                _layerLockForm = form;
                RefreshLayerLockForm();
            }
            catch (Exception ex)
            {
                try { form?.Dispose(); } catch (Exception) { }
                _layerLockForm = null;
                Logger.Info("LayerLock", "Failed to create layer lock window: " + ex.Message);
            }
        }

        private void DisposeLayerLockForm()
        {
            LayerLockForm form = _layerLockForm;
            _layerLockForm = null;
            if (form == null)
                return;
            try { form.Dispose(); } catch (Exception) { }
        }

        private Bitmap LoadLayerLockMaterial(string materialId)
        {
            if (!string.IsNullOrEmpty(materialId) &&
                materialId.StartsWith(LayerLockForm.MaterialIdEditPrefix,
                    StringComparison.Ordinal))
            {
                string name = materialId.Substring(LayerLockForm.MaterialIdEditPrefix.Length);
                string normalized = LayerLockForm.NormalizeEditButtonMaterial(name);
                if (string.IsNullOrEmpty(normalized))
                    return null;
                TextureCache itemTextures = _worlds?.Textures;
                return itemTextures?.LoadAssetBitmap("minecraft",
                    "Texture/Items/" + normalized + ".png");
            }

            string relativePath;
            if (materialId == LayerLockForm.MaterialIdLocked)
                relativePath = "Texture/UI/sprites/widget/locked_button.png";
            else if (materialId == LayerLockForm.MaterialIdUnlocked)
                relativePath = "Texture/UI/sprites/widget/unlocked_button.png";
            else if (materialId == LayerLockForm.MaterialIdLockedHighlighted)
                relativePath = "Texture/UI/sprites/widget/locked_button_highlighted.png";
            else if (materialId == LayerLockForm.MaterialIdUnlockedHighlighted)
                relativePath = "Texture/UI/sprites/widget/unlocked_button_highlighted.png";
            else if (materialId == LayerLockForm.MaterialIdArrowLeft)
                relativePath = "Texture/UI/sprites/recipe_book/page_backward.png";
            else if (materialId == LayerLockForm.MaterialIdArrowRight)
                relativePath = "Texture/UI/sprites/recipe_book/page_forward.png";
            else if (materialId == LayerLockForm.MaterialIdArrowLeftHighlighted)
                relativePath = "Texture/UI/sprites/recipe_book/page_backward_highlighted.png";
            else if (materialId == LayerLockForm.MaterialIdArrowRightHighlighted)
                relativePath = "Texture/UI/sprites/recipe_book/page_forward_highlighted.png";
            else
                return null;

            TextureCache textures = _worlds?.Textures;
            return textures?.LoadUiTexture(relativePath);
        }

        private void RefreshLayerLockForm()
        {
            LayerLockForm form = _layerLockForm;
            if (form == null || form.IsDisposed || _world == null)
                return;
            try
            {
                int layerCount = _world.Layers?.Length ?? 0;
                bool visible = layerCount > 0 && _hotbar?.Current != null;
                int raw = _hotbar?.Current?.LayerSelected ?? -1;
                bool locked = raw >= 0;
                int layer = locked && layerCount > 0
                    ? Math.Min(raw, layerCount - 1)
                    : 0;
                ComputeLayout(out int width, out int height, out int x, out int y);
                Rectangle hostBounds = _worldW > 0 && _worldH > 0
                    ? new Rectangle(x + _worldOffsetX, y + _worldOffsetY,
                        _worldW, _worldH)
                    : new Rectangle(x, y, width, height);
                form.UpdateState(visible, _isEditing, locked, layer, layerCount, hostBounds);
            }
            catch (Exception ex)
            {
                Logger.Info("LayerLock", "Refresh layer lock failed: " + ex.Message);
            }
        }

        private void HandleEditButtonPositionChanged(float x, float y)
        {
            GlobalSettings settings = _worlds?.Config?.Settings;
            if (settings == null)
                return;
            if (float.IsNaN(x) || float.IsNaN(y) ||
                float.IsInfinity(x) || float.IsInfinity(y))
                return;
            settings.EditButtonX = x;
            settings.EditButtonY = y;
            _worlds.SaveGlobalConfig();
        }

        private void SetEditingValue(bool value)
        {
            ApplyEditing(value);
            PersistSettings();
            _server?.Broadcast(new { type = "editingChanged", value });
        }

        private void OnWorldLayerSelectionChanged()
        {
            _renderer?.OnLayerSelectionChanged();
            RefreshLayerLockForm();
        }

        /// <summary>
        /// 图层锁定唯一数据入口：setLayerSelected 指令与 LayerLockForm 共用。
        /// 负值解锁，非负值按世界图层数上限 clamp。
        /// </summary>
        private int ApplyLayerSelectedValue(int value)
        {
            if (_world == null || _hotbar?.Current == null)
                return -1;

            int maxLayer = Math.Max(0, (_world.Layers?.Length ?? 1) - 1);
            int clamped = value < 0 ? -1 : Math.Min(value, maxLayer);
            _hotbar.Current.LayerSelected = clamped;
            _worlds.QueueSaveHotbar();
            _renderer?.OnLayerSelectionChanged();
            Logger.Info("Layer", $"LayerSelected={clamped}");
            _server?.Broadcast(new { type = "layerSelectedChanged", value = clamped });
            RefreshLayerLockForm();
            return clamped;
        }

        private void SyncHotbarOverlayState()
        {
            _hotbarOverlayIntervalMs = HotbarOverlayForm.NormalizeFollowInterval(
                _worlds.Config?.Settings?.HotbarOverlayIntervalMs ??
                HotbarOverlayForm.DefaultFollowIntervalMs);
            _hotbarOverlay?.SetFollowInterval(_hotbarOverlayIntervalMs);
            PushHotbarStateToUi();
            _hotbarOverlay?.SetHotbarVisible(_isEditing);
        }

        private static string ResolvePackForNamespace(
            Dictionary<string, string> selections, string namespaceName)
        {
            if (selections != null)
            {
                if (selections.TryGetValue(namespaceName, out string pack) &&
                    !string.IsNullOrWhiteSpace(pack))
                    return pack;
                if (selections.TryGetValue("*", out pack) && !string.IsNullOrWhiteSpace(pack))
                    return pack;
            }
            return "Default";
        }

        private void ReloadLanguage()
        {
            if (_lang == null)
                _lang = new LangManager();
            string root = _world?.RootPath ?? _worlds?.Root ?? string.Empty;
            if (string.IsNullOrWhiteSpace(root) || _world == null)
                return;
            string packRoot = Path.Combine(root, "Package", "TexturePack");
            string selectedPack = ResolvePackForNamespace(_world.NamespaceTextures, "minecraft");
            string fallbackPack = ResolvePackForNamespace(_world.NamespaceFallbacks, "minecraft");
            string primaryDir = Path.Combine(packRoot, selectedPack,
                "assets", "minecraft", "UI", "Lang");
            string fallbackDir = Path.Combine(packRoot, fallbackPack,
                "assets", "minecraft", "UI", "Lang");
            _lang.Load(primaryDir, fallbackDir);
        }

        private void CreateTooltipService()
        {
            if (_tooltipService != null || IsDisposed)
                return;
            try
            {
                if (_lang == null)
                    _lang = new LangManager();
                ReloadLanguage();
                _tooltipService = new TooltipService(_lang,
                    relativePath => _worlds?.Textures?.LoadUiTexture(relativePath),
                    relativePath => _worlds?.Textures?.ReadAssetBytes(relativePath),
                    _uiScale);
            }
            catch (Exception ex)
            {
                _tooltipService = null;
                Logger.Info("Tooltip", "Failed to create tooltip service: " + ex.Message);
            }
        }

        private void CreateInventoryForm()
        {
            if (_inventoryForm != null)
                return;

            InventoryForm form = null;
            try
            {
                form = new InventoryForm();
                form.SetUiScale(_uiScale);
                form.SetTextureLoader(
                    relativePath => _worlds?.Textures?.LoadUiTexture(relativePath),
                    relativePath => _worlds?.Textures?.ReadAssetBytes(relativePath));
                form.SetIconResolver(new HotbarIconResolver(
                    () => _worlds?.Textures, () => _worlds?.Registry));
                CreateTooltipService();
                form.SetTooltipService(_tooltipService);
                string root = _world?.RootPath ?? _worlds?.Root ?? string.Empty;
                form.LoadTabs(Path.Combine(root, "Package", "ConfigPack", "minecraft", "InventoryTabs.json"));
                form.SetHotbarState(_hotbar?.Current?.Slots,
                    _hotbar?.Current?.SelectedSlot ?? HotbarManager.DefaultSelectedSlot);
                form.OnHotbarStateEdited = HandleInventoryHotbarEdited;
                form.OnRequestReturnFocus = () =>
                {
                    if (IsDisposed || !IsHandleCreated)
                        return;
                    try { Activate(); } catch (Exception) { }
                };
                _inventoryForm = form;
            }
            catch (Exception ex)
            {
                try { form?.Dispose(); } catch (Exception) { }
                _inventoryForm = null;
                Logger.Info("Inventory", "Failed to create inventory window: " + ex.Message);
            }
        }

        private void DisposeInventoryForm()
        {
            _tooltipService?.Hide();
            InventoryForm form = _inventoryForm;
            _inventoryForm = null;
            _inventoryOpen = false;
            _inventoryKeyHeld = false;
            if (form == null)
                return;

            try { form.Dispose(); } catch (Exception) { }
        }

        private void PushHotbarStateToUi()
        {
            IReadOnlyList<HotbarSlot> slots = _hotbar?.Current?.Slots;
            int selectedSlot = _hotbar?.Current?.SelectedSlot ?? HotbarManager.DefaultSelectedSlot;
            _hotbarOverlay?.SetHotbarState(slots, selectedSlot);
            _inventoryForm?.SetHotbarState(slots, selectedSlot);
        }

        private void HandleInventoryHotbarEdited(IReadOnlyList<HotbarSlot> slots)
        {
            if (_hotbar?.Current?.Slots == null || slots == null)
                return;
            int count = Math.Min(slots.Count, _hotbar.Current.Slots.Count);
            for (int i = 0; i < count; i++)
            {
                HotbarSlot slot = slots[i];
                if (slot == null || string.Equals(slot.Type, "Empty", StringComparison.OrdinalIgnoreCase))
                    _hotbar.SetSlot(i, "Empty", "");
                else
                    _hotbar.SetSlot(i, slot.Type, slot.Id, slot.State);
            }
            RefreshEditingRender();
            ScheduleHotbarStateSync();
            PushHotbarStateToUi();
        }

        private void ToggleInventory()
        {
            SetInventoryOpen(!_inventoryOpen);
        }

        private void SetInventoryOpen(bool open)
        {
            if (open && (!_isEditing || _world == null))
                open = false;

            if (open)
            {
                CreateInventoryForm();
                if (_inventoryForm == null)
                {
                    _inventoryOpen = false;
                    return;
                }
                _inventoryOpen = true;
                _escapeKeyHeld = false;
                _inventoryForm.SetHotbarState(_hotbar?.Current?.Slots,
                    _hotbar?.Current?.SelectedSlot ?? HotbarManager.DefaultSelectedSlot);
                if (_hotbarOverlay != null && !_hotbarOverlay.IsDisposed &&
                    _hotbarOverlay.IsHotbarVisible && _hotbarOverlay.IsHandleCreated)
                {
                    _hotbarOverlay.SetHotbarPinned(
                        new Point(_hotbarOverlay.Left, _hotbarOverlay.Top));
                }
                PositionInventoryAboveHotbar();
                SyncMouseWheelHook();
            }
            else
            {
                _inventoryOpen = false;
                _escapeKeyHeld = false;
                try { _inventoryForm?.HideInventory(); } catch (Exception) { }
                _hotbarOverlay?.ClearHotbarPinned();
                SyncMouseWheelHook();
            }
        }

        private void PositionInventoryAboveHotbar()
        {
            if (_inventoryForm == null || _inventoryForm.IsDisposed)
                return;

            Rectangle hotbarBounds = Rectangle.Empty;
            if (_hotbarOverlay != null && !_hotbarOverlay.IsDisposed && _hotbarOverlay.IsHandleCreated)
                hotbarBounds = _hotbarOverlay.HotbarScreenBounds;
            if (hotbarBounds.Width <= 0 || hotbarBounds.Height <= 0)
                hotbarBounds = new Rectangle(Left + Width / 2 - 96, Bottom - 24, 192, 23);
            _inventoryForm.ShowAbove(hotbarBounds);
        }

        // ---------- 托盘图标 / 右键菜单 ----------

        private sealed class TrayMenuItem
        {
            public string Id;
            public string Text;
            public Func<bool> IsEnabled;
            public Action OnClick;
            public bool Visible = true;
        }

        private sealed class ConsoleLaunchTarget
        {
            public string FileName;
            public string Arguments = string.Empty;
            public string WorkingDirectory;
            public bool IsScript;
        }

        private void LogTrayOnce(string key, string message)
        {
            if (_trayLogged.Add(key))
                Logger.Info("Tray", message);
        }

        private void RegisterDefaultTrayMenuItems()
        {
            _trayMenuItems.Add(new TrayMenuItem
            {
                Id = "console",
                Text = "唤起控制台",
                IsEnabled = () =>
                {
                    bool available = ResolveConsoleTarget() != null;
                    if (!available)
                    {
                        LogTrayOnce("console-missing",
                            "Console not found (MysteryUI.exe / MysteryUI.py); '唤起控制台' disabled.");
                    }
                    return available;
                },
                OnClick = ShowConsole,
            });

            _trayMenuItems.Add(new TrayMenuItem
            {
                Id = "exit",
                Text = "退出",
                OnClick = () => Close(),
            });
        }

        private ContextMenuStrip BuildTrayMenu()
        {
            var menu = new ContextMenuStrip();
            foreach (TrayMenuItem definition in _trayMenuItems)
            {
                var item = new ToolStripMenuItem(definition.Text)
                {
                    Tag = definition,
                    Visible = definition.Visible,
                };
                TrayMenuItem captured = definition;
                item.Click += (s, e) =>
                {
                    try
                    {
                        captured.OnClick?.Invoke();
                    }
                    catch (Exception ex)
                    {
                        Logger.Warn("Tray",
                            $"Tray menu item '{captured.Id}' failed: {ex.Message}");
                    }
                };
                menu.Items.Add(item);
            }
            menu.Opening += (s, e) => RefreshTrayMenu(menu);
            RefreshTrayMenu(menu);
            return menu;
        }

        private void RefreshTrayMenu(ContextMenuStrip menu)
        {
            foreach (ToolStripItem item in menu.Items)
            {
                if (item.Tag is TrayMenuItem definition)
                {
                    item.Visible = definition.Visible;
                    item.Enabled = definition.IsEnabled == null || definition.IsEnabled();
                }
            }
        }

        private Icon LoadTrayIcon()
        {
            string iconPath = Path.Combine(AppContext.BaseDirectory, "tray.ico");
            if (File.Exists(iconPath))
            {
                try
                {
                    return new Icon(iconPath);
                }
                catch (Exception ex)
                {
                    LogTrayOnce("tray.ico",
                        $"Failed to load tray.ico, falling back to exe icon: {ex.Message}");
                }
            }

            try
            {
                Icon associated = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
                if (associated != null)
                    return associated;
                LogTrayOnce("exe-icon",
                    "ExtractAssociatedIcon returned null; falling back to default application icon.");
            }
            catch (Exception ex)
            {
                LogTrayOnce("exe-icon",
                    $"Failed to extract exe icon, falling back to default application icon: {ex.Message}");
            }

            return SystemIcons.Application;
        }

        private void CreateTrayIcon()
        {
            if (_notifyIcon != null) return;
            if (_trayMenuItems.Count == 0)
                RegisterDefaultTrayMenuItems();

            _trayIcon = LoadTrayIcon();
            _trayMenu = BuildTrayMenu();
            _notifyIcon = new NotifyIcon
            {
                Icon = _trayIcon,
                Text = "MC Desktop",
                Visible = true,
                ContextMenuStrip = _trayMenu,
            };
            // DoubleClick 不绑定：双击忽略
            Logger.Info("Tray", "Tray icon created.");
        }

        private void DisposeTrayIcon()
        {
            NotifyIcon notifyIcon = _notifyIcon;
            _notifyIcon = null;
            if (notifyIcon != null)
            {
                try { notifyIcon.Visible = false; } catch (Exception) { }
                try { notifyIcon.ContextMenuStrip = null; } catch (Exception) { }
                try { notifyIcon.Dispose(); } catch (Exception) { }
            }

            ContextMenuStrip menu = _trayMenu;
            _trayMenu = null;
            if (menu != null)
            {
                try { menu.Dispose(); } catch (Exception) { }
            }

            Icon trayIcon = _trayIcon;
            _trayIcon = null;
            if (trayIcon != null && !ReferenceEquals(trayIcon, SystemIcons.Application))
            {
                try { trayIcon.Dispose(); } catch (Exception) { }
            }

            _trayMenuItems.Clear();
        }

        private ConsoleLaunchTarget ResolveConsoleTarget()
        {
            string baseExe = Path.Combine(AppContext.BaseDirectory, "MysteryUI.exe");
            if (File.Exists(baseExe))
            {
                return new ConsoleLaunchTarget
                {
                    FileName = baseExe,
                    WorkingDirectory = Path.GetDirectoryName(baseExe),
                };
            }

            string rootDir = _root;
            if (string.IsNullOrEmpty(rootDir))
                return null;

            string rootExe = Path.Combine(rootDir, "MysteryUI.exe");
            if (File.Exists(rootExe))
            {
                return new ConsoleLaunchTarget
                {
                    FileName = rootExe,
                    WorkingDirectory = rootDir,
                };
            }

            string rootScript = Path.Combine(rootDir, "MysteryUI.py");
            if (!File.Exists(rootScript))
            {
                string packScript = Path.Combine(rootDir, "ProgramPack", "MysteryUI.py");
                if (File.Exists(packScript))
                    rootScript = packScript;
            }
            if (File.Exists(rootScript))
            {
                return new ConsoleLaunchTarget
                {
                    FileName = "python",
                    Arguments = "\"" + rootScript + "\"",
                    WorkingDirectory = rootDir,
                    IsScript = true,
                };
            }
            return null;
        }

        private void ShowConsole()
        {
            ConsoleLaunchTarget target = ResolveConsoleTarget();
            if (target == null)
            {
                LogTrayOnce("console-missing",
                    "Console not found (MysteryUI.exe / MysteryUI.py).");
                return;
            }

            if (TryActivateRunningConsole(target))
                return;

            try
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = target.FileName,
                    Arguments = target.Arguments ?? string.Empty,
                    WorkingDirectory = target.WorkingDirectory ?? AppContext.BaseDirectory,
                    UseShellExecute = true,
                };
                Process.Start(startInfo);
                Logger.Info("Tray",
                    $"Console started: {target.FileName} {target.Arguments}".Trim());
            }
            catch (Exception ex)
            {
                Logger.Warn("Tray",
                    $"Failed to start console '{target.FileName}': {ex.Message}");
            }
        }

        private bool TryActivateRunningConsole(ConsoleLaunchTarget target)
        {
            string[] processNames = target.IsScript
                ? new[] { "python", "pythonw" }
                : new[] { "MysteryUI" };
            var processes = new List<Process>();
            foreach (string processName in processNames)
            {
                try
                {
                    processes.AddRange(Process.GetProcessesByName(processName));
                }
                catch (Exception ex)
                {
                    Logger.Warn("Tray",
                        $"Failed to enumerate '{processName}' processes: {ex.Message}");
                }
            }

            try
            {
                Process fallback = null;
                foreach (Process process in processes)
                {
                    try
                    {
                        IntPtr hwnd = process.MainWindowHandle;
                        if (hwnd == IntPtr.Zero) continue;

                        if (!target.IsScript &&
                            PathMatchesConsoleProcess(process, target.FileName))
                        {
                            ActivateConsoleWindow(hwnd);
                            return true;
                        }

                        bool titleMatches = false;
                        try
                        {
                            string title = process.MainWindowTitle ?? string.Empty;
                            titleMatches = title.IndexOf("MC Desktop",
                                StringComparison.OrdinalIgnoreCase) >= 0;
                        }
                        catch (Exception) { }

                        if (titleMatches)
                            fallback ??= process;
                        else if (!target.IsScript)
                            fallback ??= process;
                    }
                    catch (Exception) { }
                }

                if (fallback != null)
                {
                    try
                    {
                        IntPtr hwnd = fallback.MainWindowHandle;
                        if (hwnd != IntPtr.Zero)
                        {
                            ActivateConsoleWindow(hwnd);
                            return true;
                        }
                    }
                    catch (Exception) { }
                }
                return false;
            }
            finally
            {
                foreach (Process process in processes)
                {
                    try { process.Dispose(); } catch (Exception) { }
                }
            }
        }

        private static bool PathMatchesConsoleProcess(Process process, string expectedPath)
        {
            try
            {
                string actualPath = process.MainModule?.FileName;
                if (string.IsNullOrEmpty(actualPath) || string.IsNullOrEmpty(expectedPath))
                    return false;
                return string.Equals(
                    Path.GetFullPath(actualPath),
                    Path.GetFullPath(expectedPath),
                    StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private void ActivateConsoleWindow(IntPtr hwnd)
        {
            bool shown = ShowWindowAsync(hwnd, SW_RESTORE);
            bool foreground = SetForegroundWindow(hwnd);
            Logger.Info("Tray",
                $"Console window activated: show={shown}, foreground={foreground}.");
        }

        /// <summary>
        /// 创建渲染上下文与 Renderer。子类通过 <see cref="CreateRenderContext"/> 决定后端，
        /// 因此 GDI / OpenGL 共用同一套窗口状态机与输入逻辑。
        /// </summary>
        protected void CreateRendererCore()
        {
            _renderer?.Dispose();
            _renderer = null;
            _context?.Dispose();
            _context = null;

            _context = CreateRenderContext();
            _renderer = new Renderer(this, _context, _worlds, CaptureLayout, _gameStopwatch)
            {
                UseBackdropCache = SupportsBackdropCache,
                DriveAnimationInternally = ContinuousRender,
                DrawLayersDirectly = DirectLayerComposite,
            };
            _renderer.Tile = _tileFallback;
            _renderer.HoverX = _hoverXFallback;
            _renderer.HoverY = _hoverYFallback;

            EnsureLighting();
            EnsureRenderLoop();
        }

        /// <summary>
        /// 是否每帧主动重绘。
        /// OpenGL 后端通过分层窗口提交像素，画面内容不会由系统自动重绘
        /// （窗口移动、遮挡恢复后必须重新提交），因此需要常驻渲染循环；
        /// GDI+ 后端直接写窗口 DC，保持事件驱动即可。
        /// </summary>
        protected virtual bool ContinuousRender => false;

        /// <summary>
        /// 本次提交是否必须立即反映刚渲染的这一帧。
        /// 静止画面里孤立一次重绘时置位：GL 后端的双 PBO 交替提交的是上一帧结果，
        /// 不特判的话屏幕会停在旧内容上（连续出帧时才会自然追上）。
        /// </summary>
        protected bool ImmediatePresent { get; private set; }

        private System.Threading.Timer _renderLoopTimer;
        private int _renderScheduled;
        private bool _renderTickFaulted;
        private double _lastContinuousPushSeconds;
        private bool _renderRequested = true;

        /// <summary>有动画/粒子/渐变时按配置帧率重绘，静止时降频重推（分层窗口需要周期性重新提交）。</summary>
        private void EnsureRenderLoop()
        {
            if (!ContinuousRender)
            {
                _renderLoopTimer?.Dispose();
                _renderLoopTimer = null;
                return;
            }

            int periodMs = RenderLoopPeriodMs;
            if (_renderLoopTimer == null)
            {
                // WM_TIMER 会被消息队列合并，实测只能到 ~40FPS；
                // 用线程定时器按帧间隔触发，并合并为"至多一个待处理帧"。
                _renderLoopTimer = new System.Threading.Timer(
                    _ => PumpRenderLoop(), null, 0, periodMs);
            }
            else if (_renderLoopPeriodMs != periodMs)
            {
                _renderLoopTimer.Change(0, periodMs);
            }

            _renderLoopPeriodMs = periodMs;
        }

        // 帧率上限为 0（无限制）时用 8ms ≈ 125FPS 的定时器周期，也就是渲染循环的硬件上限
        private const int UnlimitedFramePeriodMs = 8;
        private int _renderLoopPeriodMs;

        /// <summary>按当前帧率上限折算的定时器周期。</summary>
        private int RenderLoopPeriodMs
        {
            get
            {
                int limit = FrameRateLimit;
                if (limit <= 0) return UnlimitedFramePeriodMs;
                return Math.Clamp(1000 / limit, 2, 1000);
            }
        }

        private int _frameRateLimit = 60;

        /// <summary>连续渲染的帧率上限（0 = 不限制）。</summary>
        protected int FrameRateLimit => _frameRateLimit;

        private double _lastFrameSeconds = double.NaN;

        /// <summary>应用帧率上限：clamp 到 0 或 24..480，并重建渲染定时器周期。</summary>
        private void ApplyFrameRateLimit(int limit)
        {
            limit = NormalizeFrameRateLimit(limit);
            if (limit == _frameRateLimit && _renderLoopTimer != null)
                return;

            _frameRateLimit = limit;
            _lastFrameSeconds = double.NaN;
            _worlds.Config.Settings.FrameRateLimit = limit;
            EnsureRenderLoop();
            Logger.Info("Config", limit == 0
                ? "FrameRateLimit=unlimited"
                : $"FrameRateLimit={limit} (timer period {RenderLoopPeriodMs}ms)");
        }

        private static int NormalizeFrameRateLimit(int limit) =>
            limit <= 0 ? 0 : Math.Clamp(limit, 24, 480);

        /// <summary>运行时应用 UI 缩放（物品栏 / 快捷栏悬浮窗），并记录当前生效倍率。</summary>
        private void ApplyUiScale(float scale)
        {
            scale = WorldLoader.NormalizeUiScale(scale);
            _uiScale = scale;
            _hotbarOverlay?.SetUiScale(scale);
            _inventoryForm?.SetUiScale(scale);
            _layerLockForm?.SetUiScale(scale);
            _tooltipService?.SetUiScale(scale);
            RefreshLayerLockForm();
            if (_inventoryOpen)
                PositionInventoryAboveHotbar();
            Logger.Info("Config", $"UiScale={scale:0.##}.");
        }

        /// <summary>后台定时器 → 合并调度到 UI 线程渲染（GL 上下文只在 UI 线程有效）。</summary>
        private void PumpRenderLoop()
        {
            if (IsDisposed || !IsHandleCreated) return;
            if (System.Threading.Interlocked.CompareExchange(ref _renderScheduled, 1, 0) != 0) return;

            try
            {
                BeginInvoke((Action)(() =>
                {
                    try
                    {
                        TickRenderLoop();
                    }
                    catch (ObjectDisposedException)
                    {
                        // 关闭过程中残留的一帧：上下文/窗口已释放，直接丢弃，不弹异常对话框
                    }
                    catch (Exception ex)
                    {
                        // 渲染循环里的异常不能逃逸到 UI 线程（WinForms 会弹未处理异常对话框并卡住退出）
                        if (!_renderTickFaulted)
                        {
                            _renderTickFaulted = true;
                            Logger.Error("Host", "render loop tick failed: " + ex);
                        }
                    }
                    finally
                    {
                        System.Threading.Interlocked.Exchange(ref _renderScheduled, 0);
                    }
                }));
            }
            catch (Exception)
            {
                System.Threading.Interlocked.Exchange(ref _renderScheduled, 0);
            }
        }

        private void TickRenderLoop()
        {
            if (IsDisposed || !IsHandleCreated) return;

            double now = _gameStopwatch.Elapsed.TotalSeconds;
            bool animating = _renderer?.HasVisualActivity == true;
            bool requested = _renderRequested;
            bool needsRender = animating || requested;

            // 上一次是流水线提交（连续出帧时正常）：屏幕上的画面还差一帧。
            // 循环即将空闲时补一帧把它冲出去，否则静止下来后画面会停在上一次的内容上。
            bool drainFrame = false;
            if (!needsRender && _pendingPipelinedFrame)
            {
                drainFrame = true;
                requested = true;
                needsRender = true;
            }

            if (!needsRender)
            {
                _previousTickRendered = false;

                // 静止画面：只周期性重推一次分层窗口（被遮挡/最小化恢复时必须重提交），
                // 不重新渲染、不回读像素。
                if (now - _lastContinuousPushSeconds >= IdleRepushSeconds)
                {
                    _lastContinuousPushSeconds = now;
                    int[] idleLayout = CaptureLayout();
                    RepushFrame(idleLayout[0], idleLayout[1], idleLayout[2], idleLayout[3]);
                }

                MarkRenderIdle(now);
                return;
            }

            // 有明确重绘请求（编辑/悬停）时按配置帧率；只有背景动画在驱动时降频推屏
            int limit = requested ? _frameRateLimit : BackgroundActivityFrameLimit();
            if (limit > 0 && !double.IsNaN(_lastFrameSeconds))
            {
                double interval = 1.0 / limit;
                // 留 20% 余量：定时器周期是整数毫秒，严格比较会掉到半速
                if (now - _lastFrameSeconds < interval * 0.8)
                    return;
            }

            _renderRequested = false;
            _lastContinuousPushSeconds = now;
            _lastFrameSeconds = now;
            MarkRenderActive();

            // 上一 tick 没出过帧 = 这是一帧孤立重绘，必须同步提交它自己；
            // 补漏帧同理（它就是专门用来把上一帧冲出去的）
            ImmediatePresent = drainFrame || !_previousTickRendered;
            _previousTickRendered = true;
            _pendingPipelinedFrame = !ImmediatePresent;

            int[] layout = CaptureLayout();
            RenderAndPush(layout[0], layout[1], layout[2], layout[3]);
        }

        private bool _previousTickRendered;
        private bool _pendingPipelinedFrame;

        /// <summary>
        /// 只有粒子/贴图动画在驱动时的推屏帧率上限。
        /// 画面没有任何交互时没必要跑满 60fps：全量重绘 + 回读 + 分层窗口提交每帧要 5–8ms。
        /// </summary>
        private int BackgroundActivityFrameLimit()
        {
            int configured = _frameRateLimit > 0 ? _frameRateLimit : 60;
            return Math.Min(configured, BackgroundActivityFrameRate);
        }

        private const int BackgroundActivityFrameRate = 30;

        private const double IdleRepushSeconds = 0.25;

        /// <summary>
        /// 画面内容没变时把上一帧重新提交给窗口系统。
        /// GL 后端覆写此方法以复用已回读的 DIB（完全不碰 GPU），GDI 只能重画一次。
        /// </summary>
        protected virtual void RepushFrame(int width, int height, int dstX, int dstY)
        {
            RenderAndPush(width, height, dstX, dstY);
        }

        private double _lastRenderTickSeconds;
        private bool _renderActivityActive;

        /// <summary>渲染循环是否处于"持续出帧"状态（用于收窄高精度定时器的作用域）。</summary>
        protected void MarkRenderActive()
        {
            _lastRenderTickSeconds = _gameStopwatch.Elapsed.TotalSeconds;
            if (_renderActivityActive) return;
            _renderActivityActive = true;
            OnRenderActivityChanged(true);
        }

        private void MarkRenderIdle(double now)
        {
            if (!_renderActivityActive) return;
            if (now - _lastRenderTickSeconds < 1.0) return;   // 留 1s 迟滞，避免抖动
            _renderActivityActive = false;
            OnRenderActivityChanged(false);
        }

        /// <summary>子类可据此收窄/恢复系统级设置（例如 <c>timeBeginPeriod(1)</c>）。</summary>
        protected virtual void OnRenderActivityChanged(bool active)
        {
        }

        /// <summary>创建本宿主的渲染上下文（GDI+ 或 OpenGL）。句柄已就绪。</summary>
        protected abstract IRenderContext CreateRenderContext();

        /// <summary>
        /// 是否启用"按层位图缓存"。GDI+ 下必须开（否则每帧全量重绘太慢）；
        /// OpenGL 下关掉，直接每帧全量重绘（GPU 上更便宜，且省掉位图合成）。
        /// </summary>
        protected virtual bool SupportsBackdropCache => true;

        /// <summary>当前是否真的跑在 GPU 后端（用于 UI 状态回报；初始化失败回退时为 false）。</summary>
        protected virtual bool IsHardwareAccelerated => false;

        /// <summary>是否放弃“整屏合成缓存”，每帧直接合成各层。</summary>
        protected virtual bool DirectLayerComposite => false;

        protected override void OnHandleDestroyed(EventArgs e)
        {
            UninstallMouseWheelHook();
            UninstallKeyboardHook();
            try { _wheelDrainTimer?.Stop(); }
            catch (ObjectDisposedException) { }
            try { _hotbarFlushTimer?.Stop(); }
            catch (ObjectDisposedException) { }
            DisposeInventoryForm();
            DisposeHotbarOverlay();
            DisposeLayerLockForm();
            DisposeTrayIcon();
            _tooltipService?.Hide();
            _renderLoopTimer?.Dispose();
            _renderLoopTimer = null;
            _renderer?.Dispose();
            _renderer = null;
            _context?.Dispose();
            _context = null;
            base.OnHandleDestroyed(e);
        }

        protected override void OnActivated(EventArgs e)
        {
            base.OnActivated(e);
            _hasFocus = true;
            ApplyWindowState();     // 渲染窗口获得焦点 → 立即退出半透明
            // 点击主窗口激活它时，系统会把主窗口提到置顶组最前，短暂盖住同样置顶的快捷栏悬浮窗；
            // 立刻把悬浮窗/物品栏提回主窗口上方，避免激活那一帧快捷栏闪一下。
            EnsureUiTopMostAbove();
            SyncMouseWheelHook();
        }

        protected override void OnDeactivate(EventArgs e)
        {
            base.OnDeactivate(e);
            _hasFocus = false;
            SyncMouseWheelHook();

            // 不立即 ApplyWindowState，因为前台窗口此时可能还没切换完成。
            // 延迟 100ms 再查，避免"刚点桌面就被判定为其他应用"的误判。
            _deactivateTimer?.Stop();
            _deactivateTimer?.Start();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);

            // 渐变期间不处理悬停：避免与渐变帧抢 CPU 造成同帧多次重绘
            if (!_isEditing || _renderer?.IsLayerTransitionActive == true) return;

            ComputeLayout(out int w, out int h, out int x, out int y);

            // 窗口 = 世界 + 粒子 padding，鼠标坐标要先减去世界偏移
            int mx = e.X - _worldOffsetX;
            int my = e.Y - _worldOffsetY;
            int tileNow = Math.Max(1, _tile);

            int gx = mx / tileNow;
            int gy = _world.SizeY - 1 - (my / tileNow);

            bool outside = mx < 0 || my < 0 ||
                           mx >= _worldW || my >= _worldH ||
                           gx < 0 || gx >= _world.SizeX || gy < 0 || gy >= _world.SizeY;
            int newX = outside ? -1 : gx;
            int newY = outside ? -1 : gy;

            if (newX == _hoverX && newY == _hoverY) return;

            _hoverX = newX;
            _hoverY = newY;

            // 悬停只登记"要出一帧"，真正出图交给渲染循环：
            // 循环本身有帧率上限，超频的移动事件会被合并成下一帧，不再需要自己节流。
            RequestRender();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);

            // 兜底：某些情况下系统在 WM_MOUSEACTIVATE / 点击时抬升主窗口，同步把悬浮窗/物品栏提回上面。
            EnsureUiTopMostAbove();

            // 物品栏打开时禁用主窗口的破坏/放置/交互
            if (_inventoryOpen)
                return;

            if (_world == null || _worlds == null)
                return;

            if (!_isEditing)
            {
                TryInteractAt(e.Location, e.Button);
                return;
            }

            // 图层锁定渐变期间禁用鼠标操作
            if (_renderer?.IsLayerTransitionActive == true)
                return;

            if (e.Button != MouseButtons.Left && e.Button != MouseButtons.Right)
                return;

            if (!TryGetEditingCell(e.Location, out int gx, out int gy))
                return;

            // 锁定图层时只操作该层，否则由 WorldManager 自动定位层
            int lockedLayer = _renderer?.SelectedEditLayer ?? -1;

            if (e.Button == MouseButtons.Left)
            {
                if (lockedLayer >= 0)
                    _worlds.BreakBlock(gx, gy, lockedLayer);
                else
                    _worlds.BreakBlockAuto(gx, gy);
                return;
            }

            HotbarSlot slot = _hotbar.GetSelectedSlot();
            if (slot == null || string.IsNullOrWhiteSpace(slot.Id))
                return;

            if (e.Button == MouseButtons.Right && IsDebugStickSlot(slot))
            {
                TryUseDebugStick(gx, gy, lockedLayer);
                return;
            }

            if (slot.Type == "Block")
            {
                if (lockedLayer >= 0)
                    _worlds.PlaceBlock(gx, gy, lockedLayer, slot.Id, slot.State);
                else
                    _worlds.PlaceBlockAuto(gx, gy, slot.Id, slot.State);
            }
            else if (slot.Type == "Tool")
            {
                // 工具交互暂未在 C# 端实现（原 interactBlock 由核心负责）
                Logger.Info("Editing", $"Tool '{slot.Id}' interaction at ({gx},{gy}) is not supported yet.");
            }
        }

        private static bool IsDebugStickSlot(HotbarSlot slot)
        {
            if (slot == null || string.IsNullOrWhiteSpace(slot.Id))
                return false;
            if (!string.Equals(slot.Type, "Tool", StringComparison.OrdinalIgnoreCase))
                return false;
            string bare = slot.Id;
            int colon = bare.IndexOf(':');
            if (colon >= 0)
                bare = bare.Substring(colon + 1);
            return string.Equals(bare, "debug_stick", StringComparison.OrdinalIgnoreCase);
        }

        private void TryUseDebugStick(int gx, int gy, int lockedLayer)
        {
            if (_worlds == null || _world == null)
                return;
            if (!_worlds.TryResolveEntryAt(gx, gy, lockedLayer,
                    out int z, out int targetX, out int targetY, out BlockEntry entry) ||
                entry == null || string.IsNullOrWhiteSpace(entry.Id))
                return;
            if (ColorBlockParser.IsColorBlock(entry.Id))
                return;

            BlockRegistry registry = _worlds.Registry;
            if (registry == null)
                return;

            if (!DebugStickCycler.HasStateDefinition(entry, registry))
            {
                if (_debugStickNoStateLogged.Add(entry.Id))
                    Logger.Info("DebugStick", $"{entry.Id} has no properties; skipped.");
                return;
            }

            if (!DebugStickCycler.TryCycle(entry, registry, out Dictionary<string, string> newState))
            {
                if (_debugStickNoStateLogged.Add(entry.Id))
                    Logger.Info("DebugStick", $"{entry.Id} has no cyclable properties; skipped.");
                return;
            }

            _forceLightingUpdateOnce = true;
            List<BlockChange> changes = null;
            try
            {
                changes = _worlds.SetBlock(targetX, targetY, z, entry.Id, newState, isForced: true);
            }
            catch (Exception ex)
            {
                _forceLightingUpdateOnce = false;
                Logger.Info("DebugStick", $"{entry.Id} state update failed: {ex.Message}");
                return;
            }
            if (changes == null)
            {
                _forceLightingUpdateOnce = false;
                Logger.Info("DebugStick",
                    $"{entry.Id} state update rejected at ({targetX},{targetY},{z}).");
                return;
            }
            Logger.Info("DebugStick",
                $"{entry.Id} at ({targetX},{targetY},{z}) -> {DescribeState(newState)}");
        }

        private static string DescribeState(Dictionary<string, string> state)
        {
            if (state == null || state.Count == 0)
                return "{}";
            var parts = new List<string>(state.Count);
            foreach (KeyValuePair<string, string> pair in state)
                parts.Add(pair.Key + "=" + pair.Value);
            return "{" + string.Join(", ", parts) + "}";
        }

        /// <summary>
        /// 非编辑模式点击：从最前层向底层找目标，占位符先解析到宿主；宿主有交互规则才触发，
        /// 解析失败或无规则时继续向下找。
        /// </summary>
        private void TryInteractAt(Point location, MouseButtons button)
        {
            if (_world?.Layers == null || _interactions == null) return;
            if (button != MouseButtons.Left && button != MouseButtons.Right) return;
            if (!TryGetEditingCell(location, out int gx, out int gy)) return;

            for (int z = _world.Layers.Length - 1; z >= 0; z--)
            {
                LayerData layer = _world.Layers[z];
                if (layer?.Blocks == null || gx >= layer.Blocks.Length) continue;
                BlockEntry[] column = layer.Blocks[gx];
                if (column == null || gy >= column.Length) continue;

                BlockEntry entry = column[gy];
                if (entry == null || string.IsNullOrEmpty(entry.Id) ||
                    string.Equals(entry.Id, "EMPTY", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (InteractionRegistry.IsPlaceholderId(entry.Id))
                {
                    if (!_interactions.TryResolveHost(_world, gx, gy, z,
                            out _, out _, out _, out string hostId))
                        continue;
                    if (!_interactions.HasRule(hostId))
                        continue;
                    _interactions.TryInteract(gx, gy, z, button);
                    return;
                }

                _interactions.TryInteract(gx, gy, z, button);
                return;
            }
        }

        private bool IsInventorySearchInputFocused()
        {
            return _inventoryOpen && _inventoryForm != null &&
                   !_inventoryForm.IsDisposed && _inventoryForm.IsSearchInputFocused;
        }

        private bool IsLayerLockInputFocused()
        {
            return _layerLockForm != null && !_layerLockForm.IsDisposed &&
                   _layerLockForm.IsInputFocused;
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (IsInventorySearchInputFocused() || IsLayerLockInputFocused())
                return;

            if (e.KeyCode == Keys.E && !e.Control && !e.Alt && !e.Shift)
            {
                if (!_isEditing || _world == null)
                    return;
                e.Handled = true;
                e.SuppressKeyPress = true;
                if (!_inventoryKeyHeld)
                {
                    _inventoryKeyHeld = true;
                    ToggleInventory();
                }
                return;
            }

            if (e.KeyCode == Keys.Escape && _inventoryOpen)
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
                HandleInventoryEscape();
                return;
            }

            if (!_isEditing || _world == null)
                return;

            // 物品栏打开时键盘只响应 E 关闭与 Esc 取消拖拽
            if (_inventoryOpen)
                return;

            int index = e.KeyCode - Keys.D1;
            if (index < 0 || index >= HotbarManager.SlotCount)
                return;

            int previousLayer = _renderer?.SelectedEditLayer ?? -1;

            if (_hotbar.SelectSlot(index))
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
                RefreshAfterHotbarSelection(previousLayer);
                ScheduleHotbarStateSync();
                PushHotbarStateToUi();
            }
        }

        protected override void OnKeyUp(KeyEventArgs e)
        {
            base.OnKeyUp(e);
            if (e.KeyCode == Keys.E)
                _inventoryKeyHeld = false;
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);

            if (e.Delta == 0)
                return;

            if (_inventoryOpen)
            {
                if (_inventoryForm != null && !_inventoryForm.IsDisposed && _inventoryForm.IsShown)
                    _inventoryForm.HandleMouseWheel(e.Delta);
                if (e is HandledMouseEventArgs handledWheel)
                    handledWheel.Handled = true;
                return;
            }

            if (_world == null || _worlds == null || !_isEditing)
                return;

            QueueWheelStep(e.Delta > 0 ? -1 : 1);
            if (e is HandledMouseEventArgs handled)
                handled.Handled = true;
        }

        private void QueueWheelStep(int direction)
        {
            if (!_isEditing || _world == null || _worlds == null || direction == 0)
                return;
            if (_inventoryOpen)
                return;

            System.Threading.Interlocked.Add(ref _pendingWheelSteps, direction);
        }

        private void SyncWheelDrainTimer()
        {
            if (_wheelDrainTimer == null)
                return;

            try
            {
                bool need = _isEditing && IsHandleCreated && !IsDisposed;
                if (need && !_wheelDrainTimer.Enabled)
                    _wheelDrainTimer.Start();
                else if (!need && _wheelDrainTimer.Enabled)
                    _wheelDrainTimer.Stop();
            }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
        }

        private void OnWheelDrainTimerTick(object sender, EventArgs e)
        {
            DrainPendingWheelSteps();
        }

        private void DrainPendingWheelSteps(bool requireEditing = true)
        {
            int steps = System.Threading.Interlocked.Exchange(ref _pendingWheelSteps, 0);
            if (steps == 0)
                return;

            if ((requireEditing && !_isEditing) || _world == null || _worlds == null)
                return;

            int slotCount = HotbarManager.SlotCount;
            int current = _hotbar.Current?.SelectedSlot ?? HotbarManager.DefaultSelectedSlot;
            int next = ((current + steps) % slotCount + slotCount) % slotCount;
            if (next == current)
                return;

            int previousLayer = _renderer?.SelectedEditLayer ?? -1;
            if (_hotbar.SelectSlot(next))
            {
                RefreshAfterHotbarSelection(previousLayer);
                ScheduleHotbarStateSync();
                PushHotbarStateToUi();
            }
        }

        private void ScheduleHotbarStateSync()
        {
            _hotbarSyncPending = true;
            try
            {
                if (_hotbarFlushTimer != null && !_hotbarFlushTimer.Enabled)
                    _hotbarFlushTimer.Start();
            }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
        }

        private void OnHotbarFlushTimerTick(object sender, EventArgs e)
        {
            FlushHotbarState(synchronousSave: false);
        }

        private void FlushHotbarState(bool synchronousSave)
        {
            try { _hotbarFlushTimer?.Stop(); }
            catch (ObjectDisposedException) { }

            bool hadPending = _hotbarSyncPending;
            _hotbarSyncPending = false;
            if (_world == null || _worlds == null)
                return;

            if (synchronousSave)
                _worlds.SaveHotbar();
            else if (hadPending)
                _worlds.QueueSaveHotbar();

            if (hadPending)
                EnqueueHotbarChangedBroadcast();
        }

        private void EnqueueHotbarChangedBroadcast()
        {
            if (_server == null || IsDisposed)
                return;

            object message = new { type = "hotbarChanged", hotbar = BuildHotbarState() };
            lock (_hotbarBroadcastLock)
            {
                if (_hotbarBroadcastWorkerStop)
                    return;
                EnsureHotbarBroadcastWorkerLocked();
                _pendingHotbarBroadcast = message;
                _hotbarBroadcastSignal.Set();
            }
        }

        private void EnsureHotbarBroadcastWorkerLocked()
        {
            if (_hotbarBroadcastWorkerStarted)
                return;

            _hotbarBroadcastWorkerStop = false;
            _hotbarBroadcastThread = new System.Threading.Thread(HotbarBroadcastWorkerLoop)
            {
                IsBackground = true,
                Name = "HotbarBroadcastWorker",
            };
            _hotbarBroadcastThread.Start();
            _hotbarBroadcastWorkerStarted = true;
        }

        private void HotbarBroadcastWorkerLoop()
        {
            while (true)
            {
                _hotbarBroadcastSignal.WaitOne();
                while (true)
                {
                    object message;
                    lock (_hotbarBroadcastLock)
                    {
                        if (_pendingHotbarBroadcast == null)
                        {
                            if (_hotbarBroadcastWorkerStop)
                                return;
                            break;
                        }
                        message = _pendingHotbarBroadcast;
                        _pendingHotbarBroadcast = null;
                    }

                    try
                    {
                        _server?.Broadcast(message);
                    }
                    catch (Exception) { }
                }
            }
        }

        private void StopHotbarBroadcastWorker()
        {
            System.Threading.Thread worker = null;
            lock (_hotbarBroadcastLock)
            {
                _hotbarBroadcastWorkerStop = true;
                _pendingHotbarBroadcast = null;
                try { _hotbarBroadcastSignal.Set(); }
                catch (ObjectDisposedException) { }
                worker = _hotbarBroadcastThread;
            }

            if (worker != null && worker.IsAlive)
            {
                try { worker.Join(1000); } catch (Exception) { }
            }
            if (worker == null || !worker.IsAlive)
            {
                try { _hotbarBroadcastSignal.Dispose(); } catch (Exception) { }
            }
        }

        /// <summary>
        /// 编辑模式下主窗口未聚焦时，鼠标滚轮不会送到 WM_MOUSEWHEEL；
        /// 用 WH_MOUSE_LL 在光标位于世界矩形时转发到主窗口。聚焦时直接用 OnMouseWheel，避免全局钩子开销。
        /// </summary>
        private bool IsMainWindowForeground()
        {
            if (!IsHandleCreated || IsDisposed)
                return false;
            IntPtr foreground = GetForegroundWindow();
            return foreground != IntPtr.Zero && foreground == Handle;
        }

        private bool IsForegroundAllowedForGlobalKeys()
        {
            IntPtr foreground = GetForegroundWindow();
            if (foreground == IntPtr.Zero)
                return false;
            try
            {
                GetWindowThreadProcessId(foreground, out uint processId);
                if (processId == GetCurrentProcessId())
                    return true;
            }
            catch (Exception) { }
            if (foreground == GetShellWindow())
                return true;
            var sb = new StringBuilder(256);
            if (GetClassName(foreground, sb, sb.Capacity) > 0)
            {
                string cls = sb.ToString();
                if (cls == "Progman" || cls == "WorkerW" || cls == "Shell_TrayWnd")
                    return true;
            }
            return false;
        }

        private void SyncMouseWheelHook()
        {
            // 启动时或失去/获得焦点后，以实际前台窗口为准，避免 _hasFocus 初值假定有焦点导致钩子没装上。
            if (IsHandleCreated && !IsDisposed)
                _hasFocus = IsMainWindowForeground();
            bool needMouseHook = _isEditing && IsHandleCreated && !IsDisposed && (!_hasFocus || _inventoryOpen);
            if (needMouseHook)
                InstallMouseWheelHook();
            else
                UninstallMouseWheelHook();

            // E/Esc 只在物品栏打开、或前台是本程序/桌面时全局响应；其他应用输入框优先。
            bool needKeyboardHook = _isEditing && IsHandleCreated && !IsDisposed &&
                (_inventoryOpen || (!_hasFocus && IsForegroundAllowedForGlobalKeys()));
            if (needKeyboardHook)
                InstallKeyboardHook();
            else
                UninstallKeyboardHook();
        }

        private void InstallMouseWheelHook()
        {
            if (_mouseWheelHook != IntPtr.Zero)
                return;
            if (_mouseWheelHookProc == null)
                _mouseWheelHookProc = MouseWheelHookCallback;

            string moduleName = null;
            try { moduleName = Process.GetCurrentProcess().MainModule?.ModuleName; }
            catch (Exception) { }
            IntPtr module = string.IsNullOrEmpty(moduleName)
                ? IntPtr.Zero
                : GetModuleHandle(moduleName);
            if (module == IntPtr.Zero)
                module = GetModuleHandle(null);

            _mouseWheelHook = SetWindowsHookEx(WH_MOUSE_LL, _mouseWheelHookProc, module, 0);
            if (_mouseWheelHook == IntPtr.Zero && !_mouseWheelHookFailureLogged)
            {
                _mouseWheelHookFailureLogged = true;
                Logger.Warn("Input",
                    "SetWindowsHookEx(WH_MOUSE_LL) failed: " + Marshal.GetLastWin32Error());
            }
        }

        private void UninstallMouseWheelHook()
        {
            if (_mouseWheelHook == IntPtr.Zero)
                return;
            try { UnhookWindowsHookEx(_mouseWheelHook); } catch (Exception) { }
            _mouseWheelHook = IntPtr.Zero;
        }

        private void InstallKeyboardHook()
        {
            if (_keyboardHook != IntPtr.Zero)
                return;
            if (_keyboardHookProc == null)
                _keyboardHookProc = KeyboardHookCallback;

            IntPtr module = GetHookModuleHandle();
            _keyboardHook = SetWindowsHookExKeyboard(WH_KEYBOARD_LL, _keyboardHookProc, module, 0);
            if (_keyboardHook == IntPtr.Zero && !_keyboardHookFailureLogged)
            {
                _keyboardHookFailureLogged = true;
                Logger.Warn("Input",
                    "SetWindowsHookEx(WH_KEYBOARD_LL) failed: " + Marshal.GetLastWin32Error());
            }
        }

        private void UninstallKeyboardHook()
        {
            if (_keyboardHook == IntPtr.Zero)
                return;
            try { UnhookWindowsHookEx(_keyboardHook); } catch (Exception) { }
            _keyboardHook = IntPtr.Zero;
        }

        private static IntPtr GetHookModuleHandle()
        {
            string moduleName = null;
            try { moduleName = Process.GetCurrentProcess().MainModule?.ModuleName; }
            catch (Exception) { }
            IntPtr module = string.IsNullOrEmpty(moduleName)
                ? IntPtr.Zero
                : GetModuleHandle(moduleName);
            if (module == IntPtr.Zero)
                module = GetModuleHandle(null);
            return module;
        }

        private static bool IsModifierKeyDown()
        {
            return (GetAsyncKeyState(VK_SHIFT) & 0x8000) != 0 ||
                   (GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0 ||
                   (GetAsyncKeyState(VK_MENU) & 0x8000) != 0;
        }

        private void PostToUi(Action action)
        {
            if (action == null)
                return;
            try
            {
                if (IsHandleCreated && !IsDisposed)
                    BeginInvoke(action);
            }
            catch (Exception) { }
        }

        private void HandleInventoryEscape()
        {
            if (!_inventoryOpen)
                return;
            if (_inventoryForm != null && !_inventoryForm.IsDisposed && _inventoryForm.HasHeldItem)
                _inventoryForm.CancelHeldItem();
            else
                SetInventoryOpen(false);
        }

        private IntPtr KeyboardHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0 && _isEditing && IsHandleCreated && !IsDisposed)
            {
                uint msg = unchecked((uint)wParam.ToInt64());
                bool isDown = msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN;
                bool isUp = msg == WM_KEYUP || msg == WM_SYSKEYUP;
                if (isDown || isUp)
                {
                    KbdllHookStruct info = Marshal.PtrToStructure<KbdllHookStruct>(lParam);
                    int vk = (int)info.vkCode;
                    if ((vk == VK_E || vk == VK_ESCAPE) &&
                        (IsInventorySearchInputFocused() || IsLayerLockInputFocused()))
                    {
                        if (vk == VK_E)
                            _inventoryKeyHeld = false;
                        else
                            _escapeKeyHeld = false;
                        return CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
                    }
                    if (vk == VK_E)
                    {
                        if (isDown)
                        {
                            bool allowed = _inventoryOpen || IsForegroundAllowedForGlobalKeys();
                            if (!allowed)
                            {
                                _inventoryKeyHeld = false;
                                return CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
                            }
                            if (!IsModifierKeyDown())
                            {
                                if (!_inventoryKeyHeld)
                                {
                                    _inventoryKeyHeld = true;
                                    PostToUi(() =>
                                    {
                                        if (!IsDisposed && _isEditing && _world != null)
                                            ToggleInventory();
                                    });
                                }
                                return (IntPtr)1;
                            }
                        }
                        else
                        {
                            bool captured = _inventoryKeyHeld;
                            _inventoryKeyHeld = false;
                            if (captured)
                                return (IntPtr)1;
                            return CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
                        }
                    }
                    else if (vk == VK_ESCAPE && _inventoryOpen)
                    {
                        if (isDown)
                        {
                            if (!_escapeKeyHeld)
                            {
                                _escapeKeyHeld = true;
                                PostToUi(HandleInventoryEscape);
                            }
                            return (IntPtr)1;
                        }
                        bool captured = _escapeKeyHeld;
                        _escapeKeyHeld = false;
                        if (captured)
                            return (IntPtr)1;
                        return CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
                    }
                }
            }
            return CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
        }

        private IntPtr MouseWheelHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0 && _isEditing && IsHandleCreated && !IsDisposed)
            {
                uint msg = unchecked((uint)wParam.ToInt64());
                if (msg == WM_LBUTTONDOWN || msg == WM_RBUTTONDOWN)
                {
                    // 物品栏打开且手里拖着物品时，在桌面（物品栏窗口外）左右键点击 → 丢弃拖拽物品（回到空状态）
                    if (_inventoryOpen && _inventoryForm != null && !_inventoryForm.IsDisposed &&
                        _inventoryForm.IsShown && _inventoryForm.HasHeldItem)
                    {
                        MsllHookStruct info = Marshal.PtrToStructure<MsllHookStruct>(lParam);
                        Point screenPoint = new Point(info.pt.X, info.pt.Y);
                        if (!_inventoryForm.Bounds.Contains(screenPoint))
                        {
                            try
                            {
                                BeginInvoke(new Action(() =>
                                {
                                    if (!IsDisposed && _inventoryOpen && _inventoryForm != null &&
                                        !_inventoryForm.IsDisposed)
                                        _inventoryForm.DiscardHeldItem();
                                }));
                            }
                            catch (Exception) { }
                            return (IntPtr)1;
                        }
                    }
                }
                else if (msg == WM_MOUSEWHEEL)
                {
                    MsllHookStruct info = Marshal.PtrToStructure<MsllHookStruct>(lParam);
                    int delta = unchecked((short)((info.mouseData >> 16) & 0xFFFF));
                    Point screenPoint = new Point(info.pt.X, info.pt.Y);
                    if (_inventoryOpen)
                    {
                        // 物品栏打开时不论光标在世界窗口内还是窗口外，滚轮都滚动物品栏
                        if (_inventoryForm != null && !_inventoryForm.IsDisposed &&
                            _inventoryForm.IsShown && delta != 0)
                        {
                            _inventoryForm.HandleMouseWheel(delta);
                            return (IntPtr)1;
                        }
                    }
                    else
                    {
                        Point client = PointToClient(screenPoint);
                        int mx = client.X - _worldOffsetX;
                        int my = client.Y - _worldOffsetY;
                        if (mx >= 0 && my >= 0 && mx < _worldW && my < _worldH)
                        {
                            if (delta != 0)
                            {
                                QueueWheelStep(delta > 0 ? -1 : 1);
                                return (IntPtr)1;
                            }
                        }
                    }
                }
            }
            return CallNextHookEx(_mouseWheelHook, nCode, wParam, lParam);
        }

        /// <summary>
        /// 快捷栏切换后的刷新：槽位若带来图层变化（未来槽位自带 LayerSelected）也走渐变，
        /// 而不是直接重绘造成跳变。
        /// </summary>
        private void RefreshAfterHotbarSelection(int previousLayer)
        {
            if ((_renderer?.SelectedEditLayer ?? -1) != previousLayer)
            {
                _renderer?.OnLayerSelectionChanged();
                return;
            }

            // 仅切换选中槽位时主世界画面没有变化，不需要整帧重推，避免切槽位时闪动。
        }

        /// <summary>编辑模式下重新计算布局并重绘（快捷栏状态变化时使用）。</summary>
        private void RefreshEditingRender()
        {
            if (!_isEditing || _world == null || !IsHandleCreated)
                return;

            ComputeLayout(out int width, out int height, out int x, out int y);
            RenderAndPush(width, height, x, y);
        }

        /// <summary>
        /// 把客户区鼠标坐标换算成世界格子坐标，越界或无效时返回 false。
        /// 与 OnMouseMove / WndProc 的算法保持一致。
        /// </summary>
        private bool TryGetEditingCell(Point location, out int gx, out int gy)
        {
            gx = -1;
            gy = -1;

            if (_world == null || _world.SizeX <= 0 || _world.SizeY <= 0)
                return false;

            int tile = _tile > 0 ? _tile : BASE_TILE;
            if (tile <= 0) return false;

            // 世界坐标（窗口带 padding 时鼠标坐标要减掉世界偏移）
            int worldPixelX = location.X - _worldOffsetX;
            int worldPixelY = location.Y - _worldOffsetY;
            if (worldPixelX < 0 || worldPixelY < 0 ||
                worldPixelX >= _worldW || worldPixelY >= _worldH)
                return false;

            int cellX = worldPixelX / tile;
            int cellY = worldPixelY / tile;
            if (cellX < 0 || cellX >= _world.SizeX || cellY < 0 || cellY >= _world.SizeY)
                return false;

            gx = cellX;
            gy = _world.SizeY - 1 - cellY;
            return true;
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);

            if (!_isEditing) return;
            if (_hoverX == -1 && _hoverY == -1) return;

            _hoverX = -1;
            _hoverY = -1;

            ComputeLayout(out int w, out int h, out int x, out int y);
            RenderAndPush(w, h, x, y);
        }
        // ---------- 状态机 ----------

        /// <summary>
        /// 唯一的"整窗完全穿透 + 半透明"条件：
        ///   IsEditing=false && 无焦点 && 置顶 && 允许半透明
        /// 其他所有情况都不半透明、不加 WS_EX_TRANSPARENT：
        ///   - IsEditing=true                  → 不透明，整窗捕获（包括空气）
        ///   - IsEditing=false && 有焦点       → 不透明，区域捕获（有方块捕获、空气穿透）
        ///   - IsEditing=false && 无焦点但不满足半透明条件 → 不透明，区域捕获
        /// </summary>
        private bool ShouldFullyTransparent()
        {
            if (_isEditing) return false;
            if (_hasFocus) return false;
            if (!_world.IsAlwaysOnTop) return false;
            if (!_world.IsAllowTranslucent) return false;

            IntPtr fg = GetForegroundWindow();
            if (fg == IntPtr.Zero) return false;
            if (fg == Handle) return false;

            // shell 窗口 = 桌面
            if (fg == GetShellWindow()) return false;

            var sb = new StringBuilder(256);
            GetClassName(fg, sb, sb.Capacity);
            string cls = sb.ToString();

            if (cls == "Progman" || cls == "WorkerW" || cls == "Shell_TrayWnd")
                return false;

            return true;
        }

        private void ApplyWindowState()
        {
            if (!IsHandleCreated) return;

            bool wantTransparent = ShouldFullyTransparent();

            // 状态没变就不做事，避免 200ms 定时器反复触发同一状态
            if (_lastAppliedTransparent == wantTransparent) return;
            _lastAppliedTransparent = wantTransparent;

            byte targetAlpha = wantTransparent ? ALPHA_TRANSLUCENT : ALPHA_OPAQUE;

            int ex = GetWindowLong(Handle, GWL_EXSTYLE);
            bool hasTransparent = (ex & WS_EX_TRANSPARENT) != 0;

            if (hasTransparent != wantTransparent)
            {
                if (wantTransparent)
                    ex |= WS_EX_TRANSPARENT;
                else
                    ex &= ~WS_EX_TRANSPARENT;

                SetWindowLong(Handle, GWL_EXSTYLE, ex);
                SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0,
                    SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
            }

            UpdateAlpha(targetAlpha);

            Logger.Info("State", $"IsEditing={_isEditing}, HasFocus={_hasFocus}, " +
                                $"Topmost={_world.IsAlwaysOnTop}, Translucent={_world.IsAllowTranslucent}, " +
                                $"ExStyle=0x{GetWindowLong(Handle, GWL_EXSTYLE):X8}, Alpha={_globalAlpha}");
        }
        private void UpdateAlpha(byte alpha)
        {
            if (_globalAlpha == alpha) return;
            _globalAlpha = alpha;

            if (_renderer == null) return;

            ComputeLayout(out int width, out int height, out int x, out int y);
            RenderAndPush(width, height, x, y);
        }

        private void ApplyTopMost(bool topmost)
        {
            _world.IsAlwaysOnTop = topmost;
            if (!IsHandleCreated || IsDisposed) return;
            bool prev = _allowMainAboveOverlay;
            _allowMainAboveOverlay = topmost;
            try
            {
                if (!SetWindowPos(Handle, topmost ? HWND_TOPMOST : HWND_NOTOPMOST,
                        0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE))
                {
                    Logger.Warn("State",
                        $"SetWindowPos topmost={topmost} failed: win32={Marshal.GetLastWin32Error()}");
                }
            }
            finally
            {
                _allowMainAboveOverlay = prev;
            }
            _layerLockForm?.SetTopMost(topmost);
            EnsureUiTopMostAbove();
        }

        /// <summary>保证悬浮窗和（打开时的）物品栏都在主窗口之上；只在 Z 序确实不对时重排。</summary>
        private void EnsureUiTopMostAbove()
        {
            if (IsDisposed || !IsHandleCreated)
                return;
            IntPtr mainHandle = Handle;
            IntPtr overlayHandle =
                _hotbarOverlay != null && !_hotbarOverlay.IsDisposed &&
                _hotbarOverlay.IsHandleCreated && _hotbarOverlay.Visible
                    ? _hotbarOverlay.Handle
                    : IntPtr.Zero;
            bool inventoryShown = _inventoryForm != null && !_inventoryForm.IsDisposed &&
                                  _inventoryForm.IsHandleCreated && _inventoryForm.IsShown;
            IntPtr inventoryHandle = inventoryShown ? _inventoryForm.Handle : IntPtr.Zero;
            IntPtr searchHandle = inventoryShown ? _inventoryForm.SearchBoxHandle : IntPtr.Zero;
            IntPtr dragHandle = inventoryShown ? _inventoryForm.DragIconHandle : IntPtr.Zero;
            IntPtr layerLockHandle = _layerLockForm?.VisibleHandle ?? IntPtr.Zero;
            IntPtr tooltipHandle = _tooltipService?.VisibleHandle ?? IntPtr.Zero;

            if (NeedsTopMostRaise(overlayHandle, mainHandle))
                _hotbarOverlay.EnsureTopMostAbove();

            if (inventoryShown)
            {
                if (NeedsTopMostRaise(inventoryHandle, mainHandle, overlayHandle))
                    _inventoryForm.EnsureTopMostAbove();
                else
                    _inventoryForm.EnsureOverlaysTopMostAbove();
            }

            if (layerLockHandle != IntPtr.Zero)
            {
                if (_world != null && _world.IsAlwaysOnTop)
                {
                    if (NeedsTopMostRaise(layerLockHandle, mainHandle, overlayHandle,
                            inventoryHandle, searchHandle, dragHandle))
                        _layerLockForm.EnsureTopMostAbove();
                }
                else if (IsWindowAboveInZOrder(mainHandle, layerLockHandle))
                {
                    _layerLockForm.EnsureAboveMain();
                }
            }

            if (NeedsTopMostRaise(tooltipHandle, mainHandle, overlayHandle,
                    inventoryHandle, searchHandle, dragHandle, layerLockHandle))
                _tooltipService?.EnsureTopMostAbove();
        }

        /// <summary>
        /// 置顶开启时保持窗口在置顶组最前：WS_EX_TOPMOST 位丢失就重新应用；
        /// 位仍在时，仅在确实有其它可见且与主窗口区域相交的窗口压在它上面时，才重新提交 HWND_TOPMOST。
        /// 主窗口上方只有悬浮窗（或 1×1 的系统辅助窗口）时不要重提：SetWindowPos(main, HWND_TOPMOST)
        /// 会先把主窗口抬到悬浮窗上面、随后才把悬浮窗提回去；这段间隙里悬浮窗正在播放选中框动画时，
        /// DWM 合成的一帧会呈现悬浮窗被主窗盖住的样子，看起来就是选中框闪一下。
        /// </summary>
        private void EnsureTopMost()
        {
            if (_world == null || !_world.IsAlwaysOnTop) return;
            if (!IsHandleCreated || IsDisposed || !Visible) return;

            if ((GetWindowLong(Handle, GWL_EXSTYLE) & WS_EX_TOPMOST) == 0)
            {
                ApplyTopMost(true);
                return;
            }

            IntPtr overlayHandle =
                _hotbarOverlay != null && !_hotbarOverlay.IsDisposed && _hotbarOverlay.IsHandleCreated
                    ? _hotbarOverlay.Handle
                    : IntPtr.Zero;
            IntPtr inventoryHandle =
                _inventoryForm != null && !_inventoryForm.IsDisposed &&
                _inventoryForm.IsHandleCreated && _inventoryForm.IsShown
                    ? _inventoryForm.Handle
                    : IntPtr.Zero;
            IntPtr dragHandle =
                _inventoryForm != null && !_inventoryForm.IsDisposed
                    ? _inventoryForm.DragIconHandle
                    : IntPtr.Zero;
            IntPtr searchHandle =
                _inventoryForm != null && !_inventoryForm.IsDisposed
                    ? _inventoryForm.SearchBoxHandle
                    : IntPtr.Zero;
            IntPtr layerLockHandle = _layerLockForm?.VisibleHandle ?? IntPtr.Zero;
            IntPtr tooltipHandle = _tooltipService?.VisibleHandle ?? IntPtr.Zero;

            GetWindowRect(Handle, out Win32Rect mainRect);
            bool otherVisibleAbove = false;
            IntPtr current = GetWindow(Handle, GW_HWNDPREV);
            int guard = 0;
            while (current != IntPtr.Zero && guard++ < 512)
            {
                if (current == overlayHandle ||
                    (inventoryHandle != IntPtr.Zero && current == inventoryHandle) ||
                    (dragHandle != IntPtr.Zero && current == dragHandle) ||
                    (searchHandle != IntPtr.Zero && current == searchHandle) ||
                    (layerLockHandle != IntPtr.Zero && current == layerLockHandle) ||
                    (tooltipHandle != IntPtr.Zero && current == tooltipHandle))
                {
                    // 已知置顶 UI 窗口，跳过。
                }
                else if (IsWindowVisible(current) &&
                         !IsSystemImeCompositionWindow(current) &&
                         GetWindowRect(current, out Win32Rect rect) &&
                         rect.Right > rect.Left && rect.Bottom > rect.Top &&
                         rect.Right > mainRect.Left && rect.Left < mainRect.Right &&
                         rect.Bottom > mainRect.Top && rect.Top < mainRect.Bottom)
                {
                    otherVisibleAbove = true;
                    break;
                }
                current = GetWindow(current, GW_HWNDPREV);
            }

            if (!otherVisibleAbove)
            {
                EnsureUiTopMostAbove();
                return;
            }

            bool prev = _allowMainAboveOverlay;
            _allowMainAboveOverlay = true;
            try
            {
                SetWindowPos(Handle, HWND_TOPMOST,
                    0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            }
            finally
            {
                _allowMainAboveOverlay = prev;
            }
            EnsureUiTopMostAbove();
        }

        private void ApplyEditing(bool editing)
        {
            if (!editing && _inventoryOpen)
                SetInventoryOpen(false);

            if (!editing)
            {
                DrainPendingWheelSteps(requireEditing: true);
            }
            else
            {
                if (_isEditing)
                    DrainPendingWheelSteps(requireEditing: true);
                else
                    System.Threading.Interlocked.Exchange(ref _pendingWheelSteps, 0);
                if (_hotbarSyncPending)
                    FlushHotbarState(synchronousSave: true);
            }

            _isEditing = editing;
            _world.IsEditing = editing;
            SyncMouseWheelHook();
            SyncWheelDrainTimer();

            // 编辑模式：冻结光照（不计算、不更新），退出时全量重算一次
            if (_lighting != null)
            {
                if (editing)
                {
                    _lighting.Freeze();
                    Logger.Info("Lighting", "Lighting frozen (editing mode)");
                }
                else if (_lighting.IsFrozen)
                {
                    _lighting.Unfreeze(_world);
                    Logger.Info("Lighting",
                        $"Lighting unfrozen, rebuild={_lighting.LastRebuildMs:F2}ms");
                }
            }

            _renderer?.InvalidateBackdrop();
            if (!editing)
            {
                _renderer?.ReleaseAirGridBackdrop();
            }

            if (_world != null && !string.IsNullOrWhiteSpace(_world.Name))
            {
                if (editing)
                    _worlds.LoadHotbar();
                else
                    FlushHotbarState(synchronousSave: true);
            }

            if (editing)
            {
                // 进入编辑模式：复位为未锁定，锁定的图层会重新淡入
                _renderer?.StopLayerTransition();
                _renderer?.ResetLayerFadeToUnlocked();
                _renderer?.OnLayerSelectionChanged();
            }
            else
            {
                // 离开编辑模式：停止渐变并复位（再次进入时重新播放）
                _renderer?.StopLayerTransition();
                _renderer?.ResetLayerFadeToUnlocked();
                Cursor = Cursors.Default;
            }

            if (!editing)
            {
                _hoverX = -1;
                _hoverY = -1;
            }

            if (!IsHandleCreated) return;

            ApplyWindowState();

            ComputeLayout(out int w, out int h, out int x, out int y);
            RenderAndPush(w, h, x, y);

            Logger.Info("Editing", $"IsEditing={editing}");
            PushHotbarStateToUi();
            _hotbarOverlay?.SetHotbarVisible(editing);
            RefreshLayerLockForm();
        }

        private void ApplySmooth(bool smooth)
        {
            _world.IsAllowSmooth = smooth;

            // 光照计算跟"启用平滑光照"这个开关走：关掉时不跑光照图，也不会套明暗
            if (_worlds?.Config?.Settings != null && _worlds.Config.Settings.UseLighting != smooth)
            {
                _worlds.Config.Settings.UseLighting = smooth;
                _worlds.SaveGlobalConfig();
            }
            _world.UseLighting = smooth;

            if (!IsHandleCreated) return;

            if (smooth)
            {
                _renderer?.EnsureShadowCache();
                // 重新打开时要先把光照图算出来，否则这一帧会按"无光照"绘制
                if (_lighting != null)
                    _lighting.Rebuild(_world);
            }
            _renderer?.InvalidateBackdrop();
            ComputeLayout(out int width, out int height, out int x, out int y);
            RenderAndPush(width, height, x, y);
            Logger.Info("Config",
                $"IsAllowSmooth={smooth}, UseLighting={_world.UseLighting}（光照跟随平滑光照）");
        }

        private void ApplySmoothSettings(SmoothSettingsData settings)
        {
            settings = WorldLoader.NormalizeSmoothSettings(settings);
            _world.ShadowWidth = settings.ShadowWidth;
            _world.Softness = settings.Softness;
            _world.CornerWeight = settings.CornerWeight;
            _world.Opacity = settings.Opacity;
            _world.ShadowPreset = settings.ShadowPreset;
            _world.CustomAlphas = settings.CustomAlphas;

            if (!_world.IsAllowSmooth || !IsHandleCreated)
                return;

            _renderer?.EnsureShadowCache();
            // 阴影是烘进图层位图的，换参数必须让缓存失效，否则画面仍是旧阴影
            _renderer?.InvalidateBackdrop();
            ComputeLayout(out int width, out int height, out int x, out int y);
            RenderAndPush(width, height, x, y);
            Logger.Info("Config", "Smooth shadow settings updated.");
        }

        // ---------- 布局 ----------

        // 最近一次布局算出来的几何：窗口是"世界 + 粒子 padding"，世界在窗口里有自己的偏移。
        private int _worldW, _worldH;          // 世界矩形（像素）
        private int _worldOffsetX, _worldOffsetY;   // 世界左上角在窗口内的坐标
        private int _lastPaddingSignature;     // padding 截断告警的去重签名
        private int _lastPadLeft, _lastPadUp;   // 最近一次布局的有效 padding（= 世界在窗口内的偏移）

        /// <summary>
        /// 该后端能不能做"窗口大于世界、粒子飘出世界"。
        /// GDI+ 后端是分层窗口直接位图推送，不支持扩展 padding。
        /// </summary>
        protected virtual bool SupportsParticleOverflow => false;

        // 粒子 padding 变化（换世界/新方块类型带来新粒子）时重算窗口：
        // 只在新范围真的变了才走，且合到 UI 线程做，避免在事件里递归布局。
        private ParticleExtent _appliedExtent = ParticleExtent.Zero;
        private bool _extentRelayoutQueued;
        private bool _overflowUnsupportedLogged;
        private bool _particleOverflowAtStartup = true;   // 启动时的配置快照（开关重启生效）

        /// <summary>粒子最坏范围变大了就重排布局（窗口 = 世界 + padding）。</summary>
        private void CheckParticleExtentChanged()
        {
            ParticleExtent extent = _renderer?.ParticlePaddingExtent ?? ParticleExtent.Zero;
            if (SameExtent(extent, _appliedExtent)) return;

            _appliedExtent = extent;
            if (!SupportsParticleOverflow) return;
            if (_extentRelayoutQueued || IsDisposed || !IsHandleCreated) return;

            _extentRelayoutQueued = true;
            BeginInvoke(new Action(() =>
            {
                _extentRelayoutQueued = false;
                if (!IsDisposed) ApplyLayout();
            }));
        }

        private static bool SameExtent(in ParticleExtent a, in ParticleExtent b)
            => Math.Abs(a.Left - b.Left) < 0.001f && Math.Abs(a.Right - b.Right) < 0.001f &&
               Math.Abs(a.Up - b.Up) < 0.001f && Math.Abs(a.Down - b.Down) < 0.001f;

        /// <summary>粒子 padding 当前是否生效（后端支持 + **启动时**的配置值）。</summary>
        /// <remarks>
        /// 开关是"重启生效"的：这里用启动时快照，而不是实时读配置。
        /// 否则 UI 一写配置窗口就会立刻改尺寸，与"重启生效"的语义自相矛盾。
        /// </remarks>
        private bool ParticleOverflowActive
            => SupportsParticleOverflow && _particleOverflowAtStartup;

        /// <summary>
        /// 世界要投到的那块屏幕。配置里记的是 DeviceName（例如 \\.\DISPLAY2）；
        /// 记空、或那块屏已经拔掉，就回退主屏。
        /// </summary>
        private Screen ResolveTargetScreen()
        {
            Screen primary = Screen.PrimaryScreen;
            if (string.IsNullOrEmpty(_displayDevice))
                return primary;

            Screen[] screens = Screen.AllScreens;
            for (int i = 0; i < screens.Length; i++)
            {
                if (string.Equals(screens[i].DeviceName, _displayDevice,
                        StringComparison.OrdinalIgnoreCase))
                    return screens[i];
            }

            return primary;
        }

        /// <summary>粒子 padding（像素，格单位 extent × tile）。</summary>
        private void GetParticlePadding(out int left, out int right, out int up, out int down)
        {
            left = right = up = down = 0;
            if (!ParticleOverflowActive)
                return;

            ParticleExtent extent = _renderer?.ParticlePaddingExtent ?? ParticleExtent.Zero;
            if (extent.IsEmpty)
                return;

            int tile = Math.Max(1, _tile);
            left = (int)Math.Ceiling(extent.Left * tile);
            right = (int)Math.Ceiling(extent.Right * tile);
            up = (int)Math.Ceiling(extent.Up * tile);
            down = (int)Math.Ceiling(extent.Down * tile);
        }

        /// <summary>世界矩形：SizeX/Y × tile，与窗口无关。</summary>
        private void ComputeWorldLayout(out int worldW, out int worldH)
        {
            int tile = Math.Max(1, (int)Math.Round(BASE_TILE * _world.Zoom));
            worldW = _world.SizeX * tile;
            worldH = _world.SizeY * tile;
        }

        /// <summary>
        /// 窗口矩形 = 世界 + 粒子 padding，世界按锚点定位、窗口再夹进工作区（不含任务栏）。
        /// 夹不进去时 padding 被截断，世界位置保持不变，只是粒子能飘的范围变小。
        /// </summary>
        private void ComputeWindowLayout(out int width, out int height, out int x, out int y)
        {
            ComputeWorldLayout(out int worldW, out int worldH);
            GetParticlePadding(out int padLeft, out int padRight, out int padUp, out int padDown);

            var area = ResolveTargetScreen()?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
            int ox = (_world.Origin != null && _world.Origin.Length > 0) ? _world.Origin[0] : 0;
            int oy = (_world.Origin != null && _world.Origin.Length > 1) ? _world.Origin[1] : 0;

            int worldX, worldY;
            switch (_world.OriginModeX)
            {
                case 0: worldX = area.Left + ox; break;
                case 2: worldX = area.Right - worldW + ox; break;
                default: worldX = area.Left + (area.Width - worldW) / 2 + ox; break;
            }

            switch (_world.OriginModeY)
            {
                case 0: worldY = area.Top + oy; break;
                case 2: worldY = area.Bottom - worldH + oy; break;
                default: worldY = area.Top + (area.Height - worldH) / 2 + oy; break;
            }

            x = worldX - padLeft;
            y = worldY - padUp;
            width = worldW + padLeft + padRight;
            height = worldH + padUp + padDown;

            // 越出工作区的部分从 padding 里扣掉（世界本身不动，保证方块位置不变）
            int overLeft = area.Left - x;
            if (overLeft > 0) { int cut = Math.Min(padLeft, overLeft); padLeft -= cut; }
            int overRight = x + width - area.Right;
            if (overRight > 0) { int cut = Math.Min(padRight, overRight); padRight -= cut; }
            int overTop = area.Top - y;
            if (overTop > 0) { int cut = Math.Min(padUp, overTop); padUp -= cut; }
            int overBottom = y + height - area.Bottom;
            if (overBottom > 0) { int cut = Math.Min(padDown, overBottom); padDown -= cut; }

            x = worldX - padLeft;
            y = worldY - padUp;
            width = worldW + padLeft + padRight;
            height = worldH + padUp + padDown;

            // 窗口本身就比工作区大（超大世界/极高缩放）：连世界一起夹进去，交给下游裁剪
            if (width > area.Width)
            {
                width = area.Width;
                x = area.Left;
            }
            if (height > area.Height)
            {
                height = area.Height;
                y = area.Top;
            }

            _lastPadLeft = worldX - x;
            _lastPadUp = worldY - y;
            ReportPaddingTruncation(padLeft, padRight, padUp, padDown, worldW, worldH);
        }

        /// <summary>padding 被工作区截断时提示一次（数值不变不重复刷日志）。</summary>
        private void ReportPaddingTruncation(
            int padLeft, int padRight, int padUp, int padDown, int worldW, int worldH)
        {
            if (!ParticleOverflowActive) return;

            ParticleExtent extent = _renderer?.ParticlePaddingExtent ?? ParticleExtent.Zero;
            int tile = Math.Max(1, _tile);
            int wantLeft = (int)Math.Ceiling(extent.Left * tile);
            int wantRight = (int)Math.Ceiling(extent.Right * tile);
            int wantUp = (int)Math.Ceiling(extent.Up * tile);
            int wantDown = (int)Math.Ceiling(extent.Down * tile);

            int signature = HashCode.Combine(padLeft, padRight, padUp, padDown, worldW, worldH);
            if (signature == _lastPaddingSignature) return;
            _lastPaddingSignature = signature;

            ReportSide("left", padLeft, wantLeft);
            ReportSide("right", padRight, wantRight);
            ReportSide("top", padUp, wantUp);
            ReportSide("bottom", padDown, wantDown);

            void ReportSide(string side, int actual, int predicted)
            {
                if (actual >= predicted) return;
                Logger.Warn("ParticleOverflow",
                    $"Particle padding truncated on {side}, visible extent " +
                    $"{actual / (float)tile:0.##} < predicted {predicted / (float)tile:0.##} cells");
            }
        }

        /// <summary>窗口矩形 + 世界在窗口内的偏移（两者配合才完整）。</summary>
        private void ComputeLayout(out int width, out int height, out int x, out int y)
        {
            ComputeWindowLayout(out width, out height, out x, out y);

            // 窗口左上角 = 世界左上角 - padding，所以世界在窗口内的偏移就是有效的 padding
            _worldOffsetX = _lastPadLeft;
            _worldOffsetY = _lastPadUp;
            _worldW = _world.SizeX * Math.Max(1, (int)Math.Round(BASE_TILE * _world.Zoom));
            _worldH = _world.SizeY * Math.Max(1, (int)Math.Round(BASE_TILE * _world.Zoom));
        }

        private void ApplyLayout()
        {
            if (IsDisposed || _world == null) return;

            _tile = Math.Max(1, (int)Math.Round(BASE_TILE * _world.Zoom));

            _worlds.EnsureResources(_tile);
            _renderer?.OnWorldResourcesChanged();

            // 快捷栏必须先于渲染加载：启动时若处于编辑模式，才能按 Hotbar 记录的锁定层直接绘制
            _worlds.EnsureHotbarLoaded();

            if (_isEditing && _renderer != null && !_renderer.IsLayerTransitionActive)
            {
                // 初始化 / 布局重建：直接对齐到锁定层，不播放渐变（后续换层仍走渐变）
                _renderer.AlignLayerTransition();
                _renderer.UpdateLayerCursor();
            }

            ComputeLayout(out int width, out int height, out int x, out int y);
            RenderAndPush(width, height, x, y);
            RefreshLayerLockForm();

            // 布局已经按最新 extent 算过，记下来免得 CheckParticleExtentChanged 再触发一次重排
            _appliedExtent = _renderer?.ParticlePaddingExtent ?? ParticleExtent.Zero;

            if (!SupportsParticleOverflow && !_overflowUnsupportedLogged &&
                (_worlds?.Config?.Settings?.ParticleOverflow ?? true))
            {
                _overflowUnsupportedLogged = true;
                Logger.Info("ParticleOverflow", "ParticleOverflow: not supported on GDI backend");
            }

            Logger.Info("Layout", $"Applied window={width}x{height} at ({x},{y}), " +
                                  $"world={_worldW}x{_worldH} offset=({_worldOffsetX},{_worldOffsetY}), " +
                                  $"tile={_tile}, layers={_world.Layers.Length}, alpha={_globalAlpha}, " +
                                  $"particleOverflow={(ParticleOverflowActive ? "on" : "off")}" +
                                  (SupportsParticleOverflow ? string.Empty : " (backend unsupported)"));
        }

        // ---------- 鼠标命中 ----------

        protected override void WndProc(ref Message m)
        {
            bool overlayUiVisible = _hotbarOverlay != null && !_hotbarOverlay.IsDisposed &&
                _hotbarOverlay.IsHandleCreated && _hotbarOverlay.Visible;
            bool inventoryUiVisible = _inventoryForm != null && !_inventoryForm.IsDisposed &&
                _inventoryForm.IsHandleCreated && _inventoryForm.IsShown;
            if (m.Msg == WM_WINDOWPOSCHANGING && !_allowMainAboveOverlay &&
                (overlayUiVisible || inventoryUiVisible))
            {
                // 主窗口被系统激活（例如点击主窗口放置/破坏方块）时，会在置顶组内把主窗口抬到
                // 悬浮窗/物品栏/拖拽图标之上；在提交 Z 序前把插入位置改成它们之后，主窗口就永远不会盖住 UI。
                var pos = Marshal.PtrToStructure<NativeWindowPos>(m.LParam);
                if ((pos.flags & SWP_NOZORDER) == 0)
                {
                    IntPtr overlayHandle = overlayUiVisible ? _hotbarOverlay.Handle : IntPtr.Zero;
                    IntPtr inventoryHandle = inventoryUiVisible ? _inventoryForm.Handle : IntPtr.Zero;
                    IntPtr dragHandle = inventoryUiVisible ? _inventoryForm.DragIconHandle : IntPtr.Zero;
                    IntPtr searchHandle = inventoryUiVisible ? _inventoryForm.SearchBoxHandle : IntPtr.Zero;
                    IntPtr layerLockHandle = _layerLockForm?.VisibleHandle ?? IntPtr.Zero;
                    IntPtr tooltipHandle = _tooltipService?.VisibleHandle ?? IntPtr.Zero;
                    // 主窗口要插在所有置顶 UI 窗口的下方：选择 Z 序里最低的那个作为插入锚点。
                    IntPtr insertAfter = PickLowestZOrder(overlayHandle, inventoryHandle, dragHandle, searchHandle, layerLockHandle, tooltipHandle);
                    bool mainTopmost = (GetWindowLong(Handle, GWL_EXSTYLE) & WS_EX_TOPMOST) != 0;
                    bool requestsTopmost = pos.hwndInsertAfter == HWND_TOPMOST;
                    bool willBeTopmost = requestsTopmost ||
                        (mainTopmost && pos.hwndInsertAfter != HWND_NOTOPMOST);
                    if (insertAfter != IntPtr.Zero && willBeTopmost &&
                        pos.hwndInsertAfter != insertAfter &&
                        pos.hwndInsertAfter != HWND_NOTOPMOST)
                    {
                        pos.hwndInsertAfter = insertAfter;
                        Marshal.StructureToPtr(pos, m.LParam, false);
                    }
                }
            }
            if (m.Msg == WM_NCHITTEST && IsHandleCreated)
            {
                // 走到这里说明窗口不是"整窗完全穿透"状态（否则 WS_EX_TRANSPARENT 让消息根本不进来）
                //
                //   IsEditing=true                     → 世界矩形内捕获（padding 区域仍穿透）
                //   IsEditing=false && 无焦点但不半透明  → 区域捕获（有方块捕获、空气穿透）
                //   IsEditing=false && 有焦点           → 区域捕获
                long lp = m.LParam.ToInt64();
                int screenX = (short)(lp & 0xFFFF);
                int screenY = (short)((lp >> 16) & 0xFFFF);
                var clientPoint = PointToClient(new Point(screenX, screenY));

                int mx = clientPoint.X - _worldOffsetX;
                int my = clientPoint.Y - _worldOffsetY;
                if (mx < 0 || my < 0 || mx >= _worldW || my >= _worldH)
                {
                    // 粒子 padding 区域：不拦截鼠标，直接穿透到桌面
                    m.Result = (IntPtr)HTTRANSPARENT;
                    return;
                }

                if (_isEditing)
                {
                    m.Result = (IntPtr)HTCLIENT;
                    return;
                }

                int tile = Math.Max(1, _tile);
                int gx = mx / tile;
                int gy = _world.SizeY - 1 - (my / tile);

                m.Result = _renderer == null || _renderer.IsAllAirAt(gx, gy)
                    ? (IntPtr)HTTRANSPARENT
                    : (IntPtr)HTCLIENT;
                return;
            }
            base.WndProc(ref m);
        }

        // ---------- 世界变更广播 ----------

        /// <summary>WorldManager 修改图层后：刷新缓存/画面，并广播给所有 UI。</summary>
        private void OnLayerChanged(int layer, List<BlockChange> changes)
        {
            // 光照在画面刷新之前更新，避免这一帧用到旧光照图；
            // 同时拿回受影响的格矩形，渲染器只重烘这一块。
            var lightRegions = new List<(int Layer, Rectangle Cells)>();
            bool forceLight = _forceLightingUpdateOnce;
            _forceLightingUpdateOnce = false;
            _lighting?.ApplyChanges(_world, layer, changes, lightRegions, forceLight);

            // 只登记改动的那一小块（必要时渲染器自己回落到整幅重烘），
            // 不再整幅重建缓存，也不在本线程同步出图——先把命令回给 UI，下一帧再画。
            _renderer?.OnLayerCellsChanged(layer, changes, lightRegions);
            _renderer?.RebuildParticleGrid();

            // 破坏碎屑：放在 RebuildParticleGrid 之后，遮挡网格才是"方块已经没了"的状态
            SpawnDebrisForChanges(layer, changes);

            // 音效：破坏/放置成功后播放，后台线程解码 + 输出，不阻塞渲染
            PlayBlockSoundsForChanges(changes);

            _renderer?.UpdateAnimationTimer();
            CheckParticleExtentChanged();
            RequestRender();

            if (changes == null || changes.Count == 0)
                return;

            var payload = new object[changes.Count];
            for (int i = 0; i < changes.Count; i++)
                payload[i] = changes[i].ToJson();

            _server?.Broadcast(new { type = "layerChanged", layer, changes = payload });
        }

        /// <summary>
        /// 破坏成功（格子从非空变空）时抛碎屑。放置/填充不走这里。
        /// 旧 id 由 <see cref="BlockChange.PreviousId"/> 带过来——世界数据此时已经改完，拿不到原方块了。
        /// </summary>
        private void SpawnDebrisForChanges(int layer, List<BlockChange> changes)
        {
            if (changes == null || changes.Count == 0 || _renderer == null) return;

            for (int i = 0; i < changes.Count; i++)
            {
                BlockChange change = changes[i];
                if (change == null) continue;
                if (string.IsNullOrEmpty(change.PreviousId)) continue;
                if (change.Id != "EMPTY") continue;          // 只处理"被移除"的变化
                if (change.X < 0 || change.X >= _world.SizeX) continue;
                if (change.Y < 0 || change.Y >= _world.SizeY) continue;

                _renderer.SpawnBlockDebris(change.PreviousId, change.PreviousState,
                    change.X, change.Y, layer);
            }
        }

        /// <summary>
        /// 破坏/放置成功后播放方块音效。
        /// 一次回调可能带来整层填充这类几百个变化，所以同批里同一（方块, 动作）只播一次，且最多播 3 声。
        /// 状态变化（门开关等）新旧 id 相同，不算破坏/放置，不会走到这里。
        /// </summary>
        private void PlayBlockSoundsForChanges(List<BlockChange> changes)
        {
            if (changes == null || changes.Count == 0) return;

            AudioManager audio = _worlds?.Audio;
            if (audio == null || !audio.Enabled) return;

            const int maxPerBatch = 3;
            HashSet<string> seen = null;
            int played = 0;

            for (int i = 0; i < changes.Count && played < maxPerBatch; i++)
            {
                BlockChange change = changes[i];
                if (change == null) continue;

                string blockId;
                string action;

                if (!string.IsNullOrEmpty(change.PreviousId) && change.Id == "EMPTY")
                {
                    blockId = change.PreviousId;
                    action = "Break";
                }
                else if (!string.IsNullOrEmpty(change.Id) &&
                         change.Id != "EMPTY" &&
                         !string.Equals(change.Id, change.PreviousId, StringComparison.Ordinal))
                {
                    blockId = change.Id;
                    action = "Place";
                }
                else
                {
                    continue;
                }

                if (ColorBlockParser.IsColorBlock(blockId)) continue;

                seen ??= new HashSet<string>(StringComparer.Ordinal);
                if (!seen.Add(action + "|" + blockId)) continue;

                audio.PlayBlock(blockId, action);
                played++;
            }
        }

        // ---------- 光照 ----------
        /// <summary>
        /// 创建/挂载光照引擎。GDI 后端不参与光照计算（仍会构造成本极低的空图，
        /// 但渲染路径忽略它），启动日志明确写出后端。
        /// </summary>
        private void EnsureLighting()
        {
            if (_world == null) return;

            // 资源未就绪：等下一帧（ApplyLayout 之后 RenderAndPush 会再调一次）
            if (_worlds?.Registry == null) return;

            if (!(_context is OpenGlRenderContext))
            {
                if (!_lightingGdiLogged)
                {
                    _lightingGdiLogged = true;
                    Logger.Info("Lighting", "Lighting: not supported on GDI backend");
                }
                return;
            }

            // 光照计算跟随"启用平滑光照"：关掉时不建图、也不算，省下整块 CPU
            if (!_world.IsAllowSmooth)
            {
                if (!_lightingSmoothLogged)
                {
                    _lightingSmoothLogged = true;
                    Logger.Info("Lighting", "Lighting: skipped because smooth lighting is disabled.");
                }
                return;
            }
            _lightingSmoothLogged = false;

            if (_lighting == null)
            {
                _lighting = new LightingEngine(_world, IsOpaqueBlockId, EmissionAt,
                    _world.LightZAttenuation, _world.SkyLightLevel)
                {
                    SkyTint = _world.SkyLightTint,
                    BlockTint = _world.BlockLightTint,
                };

                // 启动时就已经是编辑模式时这里也必须冻结：ApplyEditing 只在"切换"时调用，
                // 而构造阶段已经把 _isEditing 设成世界的值，随后的 SetWindowState
                // 判定为"没变化"，不会走到 ApplyEditing(true) 那条路径。
                if (_isEditing)
                    _lighting.Freeze();

                Logger.Info("Lighting",
                    $"Lighting enabled={_world.UseLighting}, backend=GL, " +
                    $"zAttenuation={_lighting.ZAttenuation}, frozen={_lighting.IsFrozen}, " +
                    $"rebuild={_lighting.LastRebuildMs:F2}ms");

                // 首帧可能早于光照引擎就绪就已经烘焙过图层缓存，
                // 那份缓存里没有光照（还带着发光方框），必须让它重烘一次。
                _renderer?.InvalidateBackdrop();
            }

            if (_renderer != null)
                _renderer.Lighting = _lighting;
        }

        /// <summary>
        /// 挡光判定：统一走 <see cref="BlockOcclusion.BlocksLight"/>。
        /// 判据 = RenderRules.LightBlockingBlocks 里的透明挡光块（遮光玻璃）优先挡光；
        /// 其它 RenderRules.TransparentBlocks 里的透明块透光；
        /// 剩下的只有渲染样式是 Full（台阶/楼梯/植物/火把/门/床/栏杆/薄柱…都另有样式）才挡光。
        /// 早先用"不在 TransparentBlocks 就算挡光"，会把火把、植物、灯笼全当成实心块，
        /// 结果发光方块既发不出光、也把光挡在自己身上。
        /// </summary>
        private bool IsOpaqueBlockId(string id) =>
            BlockOcclusion.BlocksLight(_worlds?.Registry, id);

        /// <summary>
        /// 方块发光强度：来自 RenderRules 的 LightEmittingBlocks（是否发光 + Levels 里的级别），
        /// 没配级别的发光方块按 15 处理。
        /// </summary>
        private byte EmissionAt(int x, int y, int z)
        {
            World world = _worlds?.World;
            var registry = _worlds?.Registry;
            if (world?.Layers == null || registry == null) return 0;
            if (z < 0 || z >= world.Layers.Length) return 0;

            LayerData layer = world.Layers[z];
            if (layer?.Blocks == null || x < 0 || x >= layer.Blocks.Length) return 0;

            BlockEntry[] column = layer.Blocks[x];
            if (column == null || y < 0 || y >= column.Length) return 0;

            BlockEntry entry = column[y];
            if (entry == null || string.IsNullOrEmpty(entry.Id) || entry.Id == "EMPTY")
                return 0;

            return registry.GetLightLevel(entry);
        }

        /// <summary>把当前内存状态写回 GlobalConfig.json。</summary>
        private void PersistSettings()
        {
            _worlds?.SaveGlobalConfig();
        }

        // ---------- 指令分发 ----------

        /// <summary>NetworkServer 的指令入口：从网络线程调用，同步切到 UI 线程执行。</summary>
        private object HandleUiCommand(JsonElement msg)
        {
            if (IsDisposed)
                return new { ok = false, error = "renderer disposed" };
            if (_world == null)
                return new { ok = false, error = "world not loaded" };
            if (!IsHandleCreated)
                return new { ok = false, error = "window handle not created" };

            try
            {
                return Invoke(new Func<object>(() => DispatchCommand(msg)));
            }
            catch (Exception ex)
            {
                Logger.Error("Command", "Dispatch failed: " + ex);
                return new { ok = false, error = ex.Message };
            }
        }

        private object DispatchCommand(JsonElement msg)
        {
            if (IsDisposed || _world == null)
                return new { ok = false, error = "renderer disposed" };

            string cmd = GetString(msg, "cmd", null);
            if (string.IsNullOrEmpty(cmd))
                return new { ok = false, error = "missing cmd" };

            switch (cmd)
            {
                case "getStatus":
                    return BuildStatus();

                case "setEditing":
                {
                    bool value = GetBool(msg, "value", false);
                    SetEditingValue(value);
                    return new { ok = true };
                }

                case "setTranslucent":
                {
                    bool value = GetBool(msg, "value", false);
                    _world.IsAllowTranslucent = value;
                    ApplyWindowState();
                    PersistSettings();
                    _server?.Broadcast(new { type = "translucentChanged", value });
                    return new { ok = true };
                }

                case "setSmooth":
                {
                    bool value = GetBool(msg, "value", false);
                    ApplySmooth(value);
                    PersistSettings();
                    // 广播真实状态（而不是请求值）：UI 以渲染端为准
                    _server?.Broadcast(new
                    {
                        type = "smoothChanged",
                        value = _world.IsAllowSmooth,
                        useLighting = _world.UseLighting,
                    });
                    BroadcastRenderFlags();
                    return new { ok = true, value = _world.IsAllowSmooth };
                }

                case "setAnimation":
                {
                    bool value = GetBool(msg, "value", true);
                    _world.IsAllowAnimation = value;
                    _renderer?.UpdateAnimationTimer();
                    RefreshEditingRender();
                    PersistSettings();
                    _server?.Broadcast(new { type = "animationChanged", value });
                    return new { ok = true, value };
                }

                case "setFrameRateLimit":
                {
                    if (!msg.TryGetProperty("value", out var limitElement) ||
                        limitElement.ValueKind != JsonValueKind.Number ||
                        !limitElement.TryGetInt32(out int requested))
                        return new { ok = false, error = "setFrameRateLimit requires an integer 'value'" };

                    ApplyFrameRateLimit(requested);
                    PersistSettings();
                    int applied = _frameRateLimit;
                    _server?.Broadcast(new { type = "frameRateLimitChanged", value = applied });
                    return new { ok = true, value = applied };
                }

                case "setOverlayInterval":
                {
                    if (!msg.TryGetProperty("value", out var intervalElement) ||
                        intervalElement.ValueKind != JsonValueKind.Number ||
                        !intervalElement.TryGetInt32(out int requested))
                        return new { ok = false, error = "setOverlayInterval requires an integer 'value'" };

                    int applied = HotbarOverlayForm.NormalizeFollowInterval(requested);
                    _worlds.Config.Settings.HotbarOverlayIntervalMs = applied;
                    if (!_worlds.SaveGlobalConfig())
                        return new { ok = false, error = "failed to write GlobalConfig.json" };

                    _hotbarOverlayIntervalMs = applied;
                    _hotbarOverlay?.SetFollowInterval(applied);
                    Logger.Info("Overlay", $"HotbarOverlayIntervalMs={applied}.");
                    _server?.Broadcast(new { type = "overlayIntervalChanged", value = applied });
                    return new { ok = true, value = applied };
                }

                case "setUiScale":
                {
                    if (!msg.TryGetProperty("value", out var scaleElement) ||
                        scaleElement.ValueKind != JsonValueKind.Number ||
                        !scaleElement.TryGetSingle(out float requested))
                        return new { ok = false, error = "setUiScale requires a number 'value'" };

                    float applied = WorldLoader.NormalizeUiScale(requested);
                    _worlds.Config.Settings.UiScale = applied;
                    if (!_worlds.SaveGlobalConfig())
                        return new { ok = false, error = "failed to write GlobalConfig.json" };

                    ApplyUiScale(applied);
                    _server?.Broadcast(new
                    {
                        type = "uiScaleChanged",
                        value = applied,
                        effective = _uiScale,
                        restartRequired = false,
                    });
                    return new { ok = true, value = applied, restartRequired = false };
                }

                case "toggleTop":
                {
                    // 兼容旧 UI（不带 value → 翻转），新 UI 直接给目标值，避免状态漂移
                    bool value;
                    if (msg.TryGetProperty("value", out var topValue) &&
                        (topValue.ValueKind == JsonValueKind.True ||
                         topValue.ValueKind == JsonValueKind.False))
                    {
                        value = topValue.GetBoolean();
                    }
                    else
                    {
                        value = !_world.IsAlwaysOnTop;
                    }
                    ApplyTopMost(value);
                    PersistSettings();
                    _server?.Broadcast(new
                    {
                        type = "configChanged",
                        key = "IsAlwaysOnTop",
                        value,
                    });
                    return new { ok = true, value };
                }

                case "setSmoothSettings":
                {
                    if (!msg.TryGetProperty("settings", out var settingsElement) ||
                        settingsElement.ValueKind != JsonValueKind.Object)
                        return new { ok = false, error = "smooth settings must be an object" };

                    SmoothSettingsData settings;
                    try
                    {
                        settings = JsonSerializer.Deserialize<SmoothSettingsData>(
                            settingsElement.GetRawText()) ?? new SmoothSettingsData();
                    }
                    catch (JsonException ex)
                    {
                        return new { ok = false, error = "invalid smooth settings: " + ex.Message };
                    }

                    ApplySmoothSettings(settings);
                    PersistSettings();

                    object normalized = new
                    {
                        ShadowWidth = _world.ShadowWidth,
                        Softness = _world.Softness,
                        CornerWeight = _world.CornerWeight,
                        Opacity = _world.Opacity,
                        ShadowPreset = _world.ShadowPreset,
                        CustomAlphas = _world.CustomAlphas,
                    };
                    _server?.Broadcast(new { type = "smoothSettingsChanged", value = normalized });
                    return new { ok = true, smoothSettings = normalized };
                }

                case "setParticles":
                {
                    if (!msg.TryGetProperty("enabled", out var enabledElement) ||
                        (enabledElement.ValueKind != JsonValueKind.True &&
                         enabledElement.ValueKind != JsonValueKind.False))
                        return new { ok = false, error = "setParticles requires a boolean 'enabled'" };
                    if (!msg.TryGetProperty("quality", out var qualityElement) ||
                        qualityElement.ValueKind != JsonValueKind.Number ||
                        !qualityElement.TryGetInt32(out int quality))
                        return new { ok = false, error = "setParticles requires an integer 'quality'" };

                    bool enabled = enabledElement.GetBoolean();
                    quality = Math.Clamp(quality, 1, 3);

                    _world.IsAllowParticles = enabled;
                    _world.ParticleQuality = quality;
                    _renderer?.RebuildParticleGrid();
                    RefreshEditingRender();
                    PersistSettings();

                    _server?.Broadcast(new
                    {
                        type = "particlesChanged",
                        enabled,
                        quality,
                    });
                    return new { ok = true };
                }

                case "setTintSettings":
                {
                    if (!msg.TryGetProperty("enabled", out var enabledElement) ||
                        (enabledElement.ValueKind != JsonValueKind.True &&
                         enabledElement.ValueKind != JsonValueKind.False))
                        return new { ok = false, error = "Tint enabled must be a boolean." };
                    if (!msg.TryGetProperty("mode", out var modeElement) ||
                        modeElement.ValueKind != JsonValueKind.String)
                        return new { ok = false, error = "Tint mode must be a string." };

                    bool enabled = enabledElement.GetBoolean();
                    string mode = Renderer.NormalizeTintMode(modeElement.GetString());

                    Color start = _world.TintGradientStart;
                    Color end = _world.TintGradientEnd;

                    if (msg.TryGetProperty("startColor", out var startValue) &&
                        startValue.ValueKind == JsonValueKind.String)
                    {
                        if (!BlockRegistry.TryParseHexColor(startValue.GetString(), out Color parsed))
                            return new { ok = false, error = "Tint color must be a #RRGGBB string." };
                        start = parsed;
                    }
                    if (msg.TryGetProperty("endColor", out var endValue) &&
                        endValue.ValueKind == JsonValueKind.String)
                    {
                        if (!BlockRegistry.TryParseHexColor(endValue.GetString(), out Color parsed))
                            return new { ok = false, error = "Tint color must be a #RRGGBB string." };
                        end = parsed;
                    }

                    int startAlpha = GetInt(msg, "startAlpha", start.A);
                    int endAlpha = GetInt(msg, "endAlpha", end.A);

                    _world.IsAllowTint = enabled;
                    _world.TintMode = mode;
                    _world.TintGradientStart = Renderer.WithTintAlpha(start, startAlpha);
                    _world.TintGradientEnd = Renderer.WithTintAlpha(end, endAlpha);
                    _renderer?.InvalidateBackdrop();
                    RefreshEditingRender();
                    PersistSettings();

                    object payload = new
                    {
                        type = "tintChanged",
                        enabled = _world.IsAllowTint,
                        mode = _world.TintMode,
                        startColor = HexOf(_world.TintGradientStart),
                        endColor = HexOf(_world.TintGradientEnd),
                        startAlpha = _world.TintGradientStart.A,
                        endAlpha = _world.TintGradientEnd.A,
                    };
                    _server?.Broadcast(payload);
                    return new
                    {
                        ok = true,
                        enabled = _world.IsAllowTint,
                        mode = _world.TintMode,
                        startColor = HexOf(_world.TintGradientStart),
                        endColor = HexOf(_world.TintGradientEnd),
                        startAlpha = _world.TintGradientStart.A,
                        endAlpha = _world.TintGradientEnd.A,
                    };
                }

                case "changeWorld":
                {
                    string world = GetString(msg, "world", null);
                    if (!_worlds.ChangeWorld(world))
                        return new { ok = false, error = $"world '{world}' unavailable" };

                    _server?.Broadcast(new { type = "worldChanged", key = "WorldSelected", value = _world.Name });
                    return new { ok = true, world = _world.Name };
                }

                case "setDisplay":
                {
                    // 把世界挪到另一块屏幕：device = Screen.DeviceName，"" = 主屏
                    string device = GetString(msg, "device", null);
                    int index = GetInt(msg, "index", int.MinValue);
                    if (device == null && index == int.MinValue)
                        return new { ok = false, error = "setDisplay requires 'device' or 'index'" };

                    Screen[] screens = Screen.AllScreens;
                    Screen target = null;
                    if (!string.IsNullOrEmpty(device))
                    {
                        for (int i = 0; i < screens.Length; i++)
                        {
                            if (string.Equals(screens[i].DeviceName, device, StringComparison.OrdinalIgnoreCase))
                            {
                                target = screens[i];
                                break;
                            }
                        }
                    }
                    else if (index >= 0 && index < screens.Length)
                    {
                        target = screens[index];
                    }

                    if (target == null)
                        return new { ok = false, error = "display not found" };

                    _displayDevice = target.DeviceName;
                    _worlds.Config.Settings.DisplayDevice = _displayDevice;
                    if (!_worlds.SaveGlobalConfig())
                        return new { ok = false, error = "failed to write GlobalConfig.json" };

                    // 重新算位置并推一帧：两个后端都靠 UpdateLayeredWindow 的 pptDst 摆窗口
                    ApplyLayout();
                    Logger.Info("Display",
                        $"World moved to '{target.DeviceName}' " +
                        $"({target.Bounds.X},{target.Bounds.Y} {target.Bounds.Width}x{target.Bounds.Height}).");

                    _server?.Broadcast(new
                    {
                        type = "displayChanged",
                        device = _displayDevice,
                        displays = BuildDisplayInfos(),
                    });

                    return new { ok = true, device = _displayDevice };
                }

                case "setZoom":
                {
                    if (!msg.TryGetProperty("zoom", out var zoomElement) ||
                        zoomElement.ValueKind != JsonValueKind.Number)
                        return new { ok = false, error = "setZoom requires a numeric zoom" };

                    float zoom = (float)zoomElement.GetDouble();
                    bool changed = _worlds.SetZoom(zoom);
                    if (changed)
                    {
                        _server?.Broadcast(new
                        {
                            type = "worldZoomChanged",
                            world = _world.Name,
                            zoom = _world.Zoom,
                        });
                    }
                    return new { ok = true, zoom = _world.Zoom, changed };
                }

                case "setWorldOrigin":
                {
                    if (!msg.TryGetProperty("world", out var worldElement) ||
                        worldElement.ValueKind != JsonValueKind.String ||
                        !string.Equals(worldElement.GetString(), _world.Name, StringComparison.Ordinal))
                        return new { ok = false, error = "世界名称不匹配" };

                    if (!msg.TryGetProperty("origin", out var originElement) ||
                        originElement.ValueKind != JsonValueKind.Array ||
                        originElement.GetArrayLength() != 2)
                        return new { ok = false, error = "Origin must contain two integer offsets." };

                    var origin = new int[2];
                    int index = 0;
                    foreach (JsonElement value in originElement.EnumerateArray())
                    {
                        if (value.ValueKind != JsonValueKind.Number ||
                            !value.TryGetInt32(out origin[index++]))
                            return new { ok = false, error = "Origin must contain two integer offsets." };
                    }

                    int modeX = GetInt(msg, "modeX", -1);
                    int modeY = GetInt(msg, "modeY", -1);
                    if (!_worlds.SetWorldOrigin(origin, modeX, modeY))
                        return new { ok = false, error = "modeX/modeY must be 0, 1, or 2." };

                    ApplyLayout();
                    _server?.Broadcast(new
                    {
                        type = "worldOriginChanged",
                        world = _world.Name,
                        origin,
                        modeX,
                        modeY,
                    });
                    return new { ok = true, origin, modeX, modeY };
                }

                case "createWorld":
                {
                    string requested = GetString(msg, "world", null);
                    int sizeX = GetInt(msg, "sizeX", WorldManager.DefaultWorldSize);
                    int sizeY = GetInt(msg, "sizeY", WorldManager.DefaultWorldSize);
                    int layers = GetInt(msg, "layers", WorldManager.DefaultWorldLayers);

                    string created = _worlds.CreateNewWorld(requested, sizeX, sizeY, layers);
                    if (created == null)
                        return new { ok = false, error = "createWorld failed" };

                    _server?.Broadcast(new { type = "worldCreated", world = created });
                    BroadcastWorldList();
                    return new { ok = true, world = created, worlds = BuildWorldInfos() };
                }

                case "renameWorld":
                {
                    string oldName = GetString(msg, "world", _world.Name);
                    string newName = GetString(msg, "newName", null);
                    if (!_worlds.RenameWorld(newName))
                        return new { ok = false, error = "renameWorld failed" };

                    _worlds.ReloadConfigKeepLayers();
                    _server?.Broadcast(new { type = "worldRenamed", oldName, newName = _world.Name });
                    BroadcastWorldList();
                    return new { ok = true, world = _world.Name, newName = _world.Name };
                }

                case "addLayer":
                {
                    if (!_worlds.AddLayer())
                        return new { ok = false, error = "addLayer failed" };

                    _worlds.ReloadWorld();
                    _server?.Broadcast(new { type = "worldChanged", key = "WorldSelected", value = _world.Name });
                    BroadcastWorldList();
                    return new { ok = true };
                }
                case "copyLayer":
                {
                    int chosen = GetInt(msg, "chosen", -1);
                    int target = GetInt(msg, "target", -1);
                    if (!_worlds.CopyLayer(chosen, target))
                        return new { ok = false, error = "copyLayer failed" };

                    _worlds.ReloadWorld();
                    _server?.Broadcast(new { type = "worldChanged", key = "WorldSelected", value = _world.Name });
                    return new { ok = true };
                }

                case "setBlock":
                {
                    int x = GetInt(msg, "x", int.MinValue);
                    int y = GetInt(msg, "y", int.MinValue);
                    int z = GetInt(msg, "z", int.MinValue);
                    string block = GetString(msg, "block", null);
                    if (x == int.MinValue || y == int.MinValue || z == int.MinValue || string.IsNullOrEmpty(block))
                        return new { ok = false, error = "SetBlock requires a world name and integer coordinates." };

                    bool forced = GetBool(msg, "isForced", GetBool(msg, "force", false));
                    if (_worlds.SetBlock(x, y, z, block, ReadState(msg), forced) == null)
                        return new { ok = false, error = "setBlock rejected" };
                    return new { ok = true };
                }

                case "placeBlock":
                {
                    int x = GetInt(msg, "x", int.MinValue);
                    int y = GetInt(msg, "y", int.MinValue);
                    string block = GetString(msg, "block", null);
                    if (x == int.MinValue || y == int.MinValue || string.IsNullOrEmpty(block))
                        return new { ok = false, error = "PlaceBlock requires a world name and integer coordinates." };

                    int z = GetInt(msg, "z", -1);
                    List<BlockChange> changes = z >= 0
                        ? _worlds.PlaceBlock(x, y, z, block, ReadState(msg))
                        : _worlds.PlaceBlockAuto(x, y, block, ReadState(msg));

                    return changes == null
                        ? new { ok = false, error = "placeBlock rejected" }
                        : (object)new { ok = true };
                }

                case "breakBlock":
                {
                    int x = GetInt(msg, "x", int.MinValue);
                    int y = GetInt(msg, "y", int.MinValue);
                    if (x == int.MinValue || y == int.MinValue)
                        return new { ok = false, error = "BreakBlock requires a world name and integer coordinates." };

                    int z = GetInt(msg, "z", -1);
                    List<BlockChange> changes = z >= 0
                        ? _worlds.BreakBlock(x, y, z)
                        : _worlds.BreakBlockAuto(x, y);

                    return changes == null
                        ? new { ok = false, error = "breakBlock rejected" }
                        : (object)new { ok = true };
                }

                case "fillBlocks":
                {
                    string block = GetString(msg, "block", null);
                    if (string.IsNullOrEmpty(block))
                        return new { ok = false, error = "FillBlocks requires a block id." };

                    if (!msg.TryGetProperty("scope", out var scopeElement) ||
                        scopeElement.ValueKind != JsonValueKind.Array ||
                        scopeElement.GetArrayLength() != 6)
                        return new { ok = false, error = "Scope must contain six integer coordinates." };

                    var scope = new int[6];
                    int index = 0;
                    foreach (JsonElement value in scopeElement.EnumerateArray())
                    {
                        if (value.ValueKind != JsonValueKind.Number ||
                            !value.TryGetInt32(out scope[index++]))
                            return new { ok = false, error = "Scope must contain six integer coordinates." };
                    }

                    var filled = _worlds.FillBlocks(block, scope, ReadState(msg));
                    return filled == null
                        ? new { ok = false, error = "fillBlocks rejected" }
                        : (object)new { ok = true };
                }

                case "setLayerSelected":
                {
                    int value = GetInt(msg, "value", int.MinValue);
                    if (value == int.MinValue)
                        return new { ok = false, error = "setLayerSelected requires an integer value" };

                    int clamped = ApplyLayerSelectedValue(value);
                    return new { ok = true, value = clamped };
                }

                case "setHotbarSlot":
                case "setHotbar":
                {
                    // 兼容 UI 的两种字段名：index / slot
                    int index = GetInt(msg, "index", GetInt(msg, "slot", int.MinValue));
                    if (index == int.MinValue)
                        return new { ok = false, error = "setHotbarSlot requires an integer index" };

                    Dictionary<string, string> state = null;
                    if (msg.TryGetProperty("state", out var stateElement))
                    {
                        if (stateElement.ValueKind != JsonValueKind.Object)
                            return new { ok = false, error = "state must be an object" };
                        state = ReadState(msg);
                    }

                    string type = GetString(msg, "type", null);
                    string id = GetString(msg, "id", null);
                    if (!_hotbar.SetSlot(index, type, id, state))
                    {
                        Logger.Info("Hotbar", $"setHotbarSlot failed: index {index} out of range");
                        return new { ok = false, error = $"index {index} out of range" };
                    }

                    RefreshEditingRender();
                    ScheduleHotbarStateSync();
                    PushHotbarStateToUi();
                    return new { ok = true };
                }

                case "selectHotbar":
                {
                    int index = GetInt(msg, "index", int.MinValue);
                    if (index == int.MinValue)
                        return new { ok = false, error = "selectHotbar requires an integer index" };

                    int previousLayer = _renderer?.SelectedEditLayer ?? -1;
                    if (!_hotbar.SelectSlot(index))
                        return new { ok = false, error = $"index {index} invalid" };

                    RefreshAfterHotbarSelection(previousLayer);
                    ScheduleHotbarStateSync();
                    PushHotbarStateToUi();
                    return new { ok = true };
                }

                case "changeTexturePack":
                {
                    string ns = GetString(msg, "namespace", "minecraft");
                    string selected = GetString(msg, "textureSelected", null);
                    if (!_worlds.SetTexturePack(ns, selected))
                        return new { ok = false, error = "changeTexturePack failed" };

                    _worlds.ReleaseResources();
                    ApplyLayout();
                    _hotbarOverlay?.ClearIcons();
                    _hotbarOverlay?.RefreshMaterials();
                    _inventoryForm?.ClearIcons();
                    _inventoryForm?.RefreshMaterials();
                    _tooltipService?.Hide();
                    ReloadLanguage();
                    _tooltipService?.RefreshMaterials();
                    var pack = _worlds.GetPackConfig(ns);
                    _server?.Broadcast(new
                    {
                        type = "texturePackChanged",
                        @namespace = ns,
                        textureSelected = pack.TextureSelected,
                        fallbackTexture = pack.FallbackTexture,
                    });
                    return new
                    {
                        ok = true,
                        @namespace = ns,
                        textureSelected = pack.TextureSelected,
                        fallbackTexture = pack.FallbackTexture,
                    };
                }

                case "setHardwareAcceleration":
                {
                    if (!msg.TryGetProperty("value", out var flagElement) ||
                        (flagElement.ValueKind != JsonValueKind.True &&
                         flagElement.ValueKind != JsonValueKind.False))
                        return new { ok = false, error = "setHardwareAcceleration requires a boolean 'value'" };

                    bool value = flagElement.GetBoolean();
                    _worlds.Config.Settings.UseHardwareAcceleration = value;
                    if (!_worlds.SaveGlobalConfig())
                        return new { ok = false, error = "failed to write GlobalConfig.json" };

                    Logger.Info("Config", $"UseHardwareAcceleration={value} (restart required).");

                    // 运行期无法热切换后端：写入配置 + 广播，让 UI 提示"重启生效"
                    _server?.Broadcast(new
                    {
                        type = "hardwareAccelerationChanged",
                        value,
                        effective = _worlds.World?.UseHardwareAcceleration ?? value,
                        restartRequired = true,
                    });
                    return new { ok = true, value, restartRequired = true };
                }

                case "setParticleOverflow":
                {
                    if (!msg.TryGetProperty("value", out var overflowElement) ||
                        (overflowElement.ValueKind != JsonValueKind.True &&
                         overflowElement.ValueKind != JsonValueKind.False))
                        return new { ok = false, error = "setParticleOverflow requires a boolean 'value'" };

                    bool value = overflowElement.GetBoolean();
                    _worlds.Config.Settings.ParticleOverflow = value;
                    if (!_worlds.SaveGlobalConfig())
                        return new { ok = false, error = "failed to write GlobalConfig.json" };

                    Logger.Info("Config", $"ParticleOverflow={value} (restart required).");

                    // 窗口尺寸由 padding 决定，运行期改不了（要重建 FBO/DIB），和硬件加速一样重启生效
                    _server?.Broadcast(new
                    {
                        type = "particleOverflowChanged",
                        value,
                        effective = SupportsParticleOverflow && value,
                        supported = SupportsParticleOverflow,
                        restartRequired = true,
                    });
                    return new
                    {
                        ok = true,
                        value,
                        restartRequired = true,
                        supported = SupportsParticleOverflow,
                    };
                }

                case "setEditButtonMaterial":
                {
                    string raw = GetString(msg, "material", GetString(msg, "value", null));
                    string normalized = LayerLockForm.NormalizeEditButtonMaterial(raw);
                    if (string.IsNullOrEmpty(normalized))
                        return new { ok = false, error = "setEditButtonMaterial requires a valid material name" };

                    TextureCache textures = _worlds?.Textures;
                    Bitmap probe = textures?.LoadAssetBitmap("minecraft",
                        "Texture/Items/" + normalized + ".png");
                    if (probe == null)
                        return new { ok = false, error = "edit button material not found" };
                    try { probe.Dispose(); } catch (Exception) { }

                    if (_worlds?.Config?.Settings == null)
                        return new { ok = false, error = "settings unavailable" };
                    _worlds.Config.Settings.EditButtonMaterial = normalized;
                    if (!_worlds.SaveGlobalConfig())
                        return new { ok = false, error = "failed to write GlobalConfig.json" };

                    _layerLockForm?.SetEditButtonMaterial(normalized);
                    Logger.Info("LayerLock", $"EditButtonMaterial={normalized}");
                    _server?.Broadcast(new { type = "editButtonMaterialChanged", value = normalized });
                    return new { ok = true, value = normalized };
                }

                case "resetEditButton":
                {
                    if (_worlds?.Config?.Settings == null)
                        return new { ok = false, error = "settings unavailable" };
                    _worlds.Config.Settings.EditButtonMaterial =
                        LayerLockForm.DefaultEditButtonMaterial;
                    _worlds.Config.Settings.EditButtonX = -1f;
                    _worlds.Config.Settings.EditButtonY = -1f;
                    if (!_worlds.SaveGlobalConfig())
                        return new { ok = false, error = "failed to write GlobalConfig.json" };

                    _layerLockForm?.SetEditButtonMaterial(
                        LayerLockForm.DefaultEditButtonMaterial);
                    _layerLockForm?.SetEditButtonPosition(-1f, -1f);
                    Logger.Info("LayerLock", "EditButton reset to default position and material.");
                    _server?.Broadcast(new
                    {
                        type = "editButtonReset",
                        value = LayerLockForm.DefaultEditButtonMaterial,
                        material = LayerLockForm.DefaultEditButtonMaterial,
                    });
                    return new
                    {
                        ok = true,
                        value = LayerLockForm.DefaultEditButtonMaterial,
                        material = LayerLockForm.DefaultEditButtonMaterial,
                    };
                }

                case "setBlockSounds":
                {
                    if (!msg.TryGetProperty("value", out var soundFlag) ||
                        (soundFlag.ValueKind != JsonValueKind.True &&
                         soundFlag.ValueKind != JsonValueKind.False))
                        return new { ok = false, error = "setBlockSounds requires a boolean 'value'" };

                    bool on = soundFlag.GetBoolean();
                    _worlds.Config.Settings.UseBlockSounds = on;
                    if (!_worlds.SaveGlobalConfig())
                        return new { ok = false, error = "failed to write GlobalConfig.json" };

                    // 运行期热切换：AudioManager 只做一次布尔判断，不需要重启
                    if (_worlds.Audio != null) _worlds.Audio.Enabled = on;

                    Logger.Info("Config", $"UseBlockSounds={on}.");
                    _server?.Broadcast(new
                    {
                        type = "blockSoundsChanged",
                        value = on,
                        active = _worlds.Audio?.Enabled ?? on,
                    });
                    return new { ok = true, value = on, restartRequired = false };
                }

                case "setLighting":
                {
                    if (!msg.TryGetProperty("value", out var lightFlag) ||
                        (lightFlag.ValueKind != JsonValueKind.True &&
                         lightFlag.ValueKind != JsonValueKind.False))
                        return new { ok = false, error = "setLighting requires a boolean 'value'" };

                    bool on = lightFlag.GetBoolean();
                    _worlds.Config.Settings.UseLighting = on;
                    if (!_worlds.SaveGlobalConfig())
                        return new { ok = false, error = "failed to write GlobalConfig.json" };

                    // 运行期即时生效：只切渲染路径，光照图已算好不需要重算
                    _world.UseLighting = on;
                    Logger.Info("Config", $"UseLighting={on}（GL 生效，GDI 不支持）.");
                    _server?.Broadcast(new
                    {
                        type = "lightingChanged",
                        value = _world.UseLighting,
                        smooth = _world.IsAllowSmooth,
                    });
                    BroadcastRenderFlags();
                    RefreshEditingRender();
                    return new { ok = true, value = _world.UseLighting };
                }

                case "setSkyLight":
                {
                    if (!msg.TryGetProperty("value", out var skyElement) ||
                        skyElement.ValueKind != JsonValueKind.Number)
                        return new { ok = false, error = "setSkyLight requires a numeric 'value'" };

                    float level = WorldLoader.ClampSkyLightLevel((float)skyElement.GetDouble());
                    _world.SkyLightLevel = level;
                    _worlds.Config.Settings.SkyLightLevel = level;
                    if (!_worlds.SaveGlobalConfig())
                        return new { ok = false, error = "failed to write GlobalConfig.json" };

                    // 天光变了整张光照图都要重算（比逐格编辑贵得多，但这是低频操作）
                    if (_lighting != null)
                        _lighting.SetSkyLightLevel(_world, level);
                    _renderer?.InvalidateBackdrop();
                    Logger.Info("Config", $"SkyLightLevel={level:F0}/15（光照图已重建）");
                    _server?.Broadcast(new { type = "skyLightChanged", value = level });
                    RequestRender();
                    return new { ok = true, value = level };
                }

                case "setLightTint":
                {
                    bool changed = false;

                    string sky = GetString(msg, "sky", null);
                    if (!string.IsNullOrWhiteSpace(sky))
                    {
                        if (!BlockRegistry.TryParseHexColor(sky, out Color skyColor))
                            return new { ok = false, error = "invalid 'sky' color" };
                        _world.SkyLightTint = skyColor;
                        _worlds.Config.Settings.SkyLightColor = HexOf(skyColor);
                        changed = true;
                    }

                    string block = GetString(msg, "block", null);
                    if (!string.IsNullOrWhiteSpace(block))
                    {
                        if (!BlockRegistry.TryParseHexColor(block, out Color blockColor))
                            return new { ok = false, error = "invalid 'block' color" };
                        _world.BlockLightTint = blockColor;
                        _worlds.Config.Settings.BlockLightColor = HexOf(blockColor);
                        changed = true;
                    }

                    if (!changed)
                        return new { ok = false, error = "setLightTint requires 'sky' and/or 'block'" };

                    if (!_worlds.SaveGlobalConfig())
                        return new { ok = false, error = "failed to write GlobalConfig.json" };

                    if (_lighting != null)
                    {
                        _lighting.SkyTint = _world.SkyLightTint;
                        _lighting.BlockTint = _world.BlockLightTint;
                    }

                    // 色温是在烘焙时乘进位图的，必须整幅重烘
                    _renderer?.InvalidateBackdrop();
                    Logger.Info("Config", $"LightTint sky={HexOf(_world.SkyLightTint)} block={HexOf(_world.BlockLightTint)}");
                    _server?.Broadcast(new
                    {
                        type = "lightTintChanged",
                        sky = HexOf(_world.SkyLightTint),
                        block = HexOf(_world.BlockLightTint),
                    });
                    RequestRender();
                    return new { ok = true, sky = HexOf(_world.SkyLightTint), block = HexOf(_world.BlockLightTint) };
                }

                case "setLightDebug":
                {
                    string mode = GetString(msg, "mode", "off")?.Trim().ToLowerInvariant() ?? "off";
                    Renderer.LightDebugMode parsed;
                    switch (mode)
                    {
                        case "off": parsed = Renderer.LightDebugMode.Off; break;
                        case "shade": parsed = Renderer.LightDebugMode.Shade; break;
                        case "sky": parsed = Renderer.LightDebugMode.Sky; break;
                        case "block": parsed = Renderer.LightDebugMode.Block; break;
                        default:
                            return new { ok = false, error = "mode must be off|shade|sky|block" };
                    }

                    if (_renderer != null)
                        _renderer.LightDebug = parsed;
                    Logger.Info("Lighting", $"LightDebug={mode}");
                    _server?.Broadcast(new { type = "lightDebugChanged", mode });
                    RequestRender();
                    return new { ok = true, mode };
                }

                case "setGpuAdapter":
                {
                    // UI 的显卡候选框：写入配置，并立刻尝试落到 Windows 的按应用显卡偏好
                    string name = GetString(msg, "name", null);
                    if (name == null)
                        return new { ok = false, error = "setGpuAdapter requires a 'name' string" };

                    _worlds.Config.Settings.PreferredGpu = name;
                    if (!_worlds.SaveGlobalConfig())
                        return new { ok = false, error = "failed to write GlobalConfig.json" };

                    bool restarting = GpuBootstrap.TrySwitchTo(name, out string detail);
                    Logger.Info("GPU", string.IsNullOrEmpty(name)
                        ? "首选显卡已设为自动（高性能）。" + detail
                        : $"首选显卡已设为 '{name}'。{detail}");

                    _server?.Broadcast(new
                    {
                        type = "gpuAdapterChanged",
                        value = name,
                        detail,
                        restartRequired = restarting,
                    });

                    if (restarting)
                    {
                        // 新实例已经带着 --await-pid 在等本进程退出，必须真的关掉
                        Logger.Info("GPU", "Restarting the renderer to apply the GPU preference.");
                        BeginInvoke(new Action(Close));
                    }

                    return new { ok = true, value = name, restarting, detail };
                }

                case "setConnectedTextures":
                {
                    if (!msg.TryGetProperty("value", out var flagElement) ||
                        (flagElement.ValueKind != JsonValueKind.True &&
                         flagElement.ValueKind != JsonValueKind.False))
                        return new { ok = false, error = "setConnectedTextures requires a boolean 'value'" };

                    bool value = flagElement.GetBoolean();
                    _worlds.Config.Settings.UseConnectedTextures = value;
                    if (!_worlds.SaveGlobalConfig())
                        return new { ok = false, error = "failed to write GlobalConfig.json" };

                    Logger.Info("Config", $"UseConnectedTextures={value} (restart required).");

                    _server?.Broadcast(new
                    {
                        type = "connectedTexturesChanged",
                        value,
                        effective = _worlds.World?.UseConnectedTextures ?? value,
                        restartRequired = true,
                    });
                    return new { ok = true, value, restartRequired = true };
                }

                case "exit":
                {
                    Logger.Info("Command", "UI requested exit.");
                    BeginInvoke(new Action(Close));
                    return new { ok = true };
                }

                default:
                    Logger.Warn("Command", $"Unknown command '{cmd}'.");
                    return new { ok = false, error = "unknown command" };
            }
        }

        // ---------- 状态快照 ----------

        /// <summary>世界列表（含尺寸/层数/缩放），UI 据此驱动坐标范围，无需读文件。</summary>
        private object[] BuildWorldInfos()
        {
            List<WorldManager.WorldInfo> infos = _worlds.DescribeWorlds();
            var result = new object[infos.Count];

            for (int i = 0; i < infos.Count; i++)
            {
                WorldManager.WorldInfo info = infos[i];
                result[i] = new
                {
                    name = info.Name,
                    zoom = info.Zoom,
                    sizeX = info.SizeX,
                    sizeY = info.SizeY,
                    layers = info.Layers,
                    origin = info.Origin,
                    modeX = info.OriginModeX,
                    modeY = info.OriginModeY,
                };
            }

            return result;
        }

        private void BroadcastWorldList()
        {
            _server?.Broadcast(new { type = "worldListChanged", worlds = BuildWorldInfos() });
        }

        private object BuildHotbarState()
        {
            var slots = new object[_hotbar.Current.Slots.Count];
            for (int i = 0; i < slots.Length; i++)
            {
                HotbarSlot slot = _hotbar.Current.Slots[i];
                slots[i] = slot.State != null
                    ? new { Type = slot.Type, Id = slot.Id, State = slot.State }
                    : new { Type = slot.Type, Id = slot.Id };
            }

            return new
            {
                SelectedSlot = _hotbar.Current.SelectedSlot,
                LayerSelected = _hotbar.Current.LayerSelected,
                Slots = slots,
            };
        }

        private object BuildStatus()
        {
            PackConfigData pack = _worlds.GetPackConfig("minecraft");
            string[] worlds = _worlds.ListWorlds().ToArray();
            object smoothSettings = new
            {
                ShadowWidth = _world.ShadowWidth,
                Softness = _world.Softness,
                CornerWeight = _world.CornerWeight,
                Opacity = _world.Opacity,
                ShadowPreset = _world.ShadowPreset,
                CustomAlphas = _world.CustomAlphas,
            };

            return new
            {
                ok = true,
                editing = _isEditing,
                world = _world.Name,
                worldList = worlds,
                worlds = BuildWorldInfos(),
                texturePacks = _worlds.ListTexturePacks().ToArray(),
                translucent = _world.IsAllowTranslucent,
                smooth = _world.IsAllowSmooth,
                animationsEnabled = _world.IsAllowAnimation,
                alwaysOnTop = _world.IsAlwaysOnTop,
                packName = "minecraft",
                textureSelected = pack.TextureSelected,
                fallbackTexture = pack.FallbackTexture,
                particlesEnabled = _world.IsAllowParticles,
                particleQuality = _world.ParticleQuality,
                frameRateLimit = _frameRateLimit,
                hotbarOverlayIntervalMs = _hotbarOverlayIntervalMs,
                tintEnabled = _world.IsAllowTint,
                tintMode = _world.TintMode,
                tintStartColor = HexOf(_world.TintGradientStart),
                tintEndColor = HexOf(_world.TintGradientEnd),
                tintStartAlpha = _world.TintGradientStart.A,
                tintEndAlpha = _world.TintGradientEnd.A,
                smoothSettings,
                hotbar = BuildHotbarState(),
                hardwareAcceleration = _worlds.Config?.Settings?.UseHardwareAcceleration ?? true,
                connectedTextures = _worlds.Config?.Settings?.UseConnectedTextures ?? true,
                useLighting = _worlds.Config?.Settings?.UseLighting ?? true,
                particleOverflow = _worlds.Config?.Settings?.ParticleOverflow ?? true,
                particleOverflowActive = ParticleOverflowActive,
                particleOverflowSupported = SupportsParticleOverflow,
                blockSounds = _worlds.Config?.Settings?.UseBlockSounds ?? true,
                blockSoundsActive = _worlds?.Audio?.Enabled ?? false,
                soundCache = _worlds?.Audio?.CachedSoundCount ?? 0,
                soundCacheFromDisk = _worlds?.Audio?.CachedSoundFromDiskCount ?? 0,
                skyLight = _world.SkyLightLevel,
                uiScale = _uiScale,
                editButtonMaterial = LayerLockForm.NormalizeEditButtonMaterial(
                    _worlds?.Config?.Settings?.EditButtonMaterial) ??
                    LayerLockForm.DefaultEditButtonMaterial,
                skyLightColor = HexOf(_world.SkyLightTint),
                blockLightColor = HexOf(_world.BlockLightTint),
                hardwareAccelerationActive = IsHardwareAccelerated,
                gpuPreferred = _worlds.Config?.Settings?.PreferredGpu ?? string.Empty,
                gpuActive = GpuBootstrap.ActiveGlRenderer ?? string.Empty,
                gpuPreference = DescribeGpuPreference(),
                gpuAdapters = BuildGpuAdapterInfos(),
                displaySelected = _displayDevice ?? string.Empty,
                displays = BuildDisplayInfos(),
            };
        }

        /// <summary>UI 用的显示器候选列表。</summary>
        private static object[] BuildDisplayInfos()
        {
            Screen primary = Screen.PrimaryScreen;
            Screen[] screens = Screen.AllScreens;
            var result = new List<object>();
            for (int i = 0; i < screens.Length; i++)
            {
                Screen screen = screens[i];
                Rectangle bounds = screen.Bounds;
                Rectangle work = screen.WorkingArea;
                result.Add(new
                {
                    index = i,
                    device = screen.DeviceName,
                    primary = primary != null &&
                        string.Equals(screen.DeviceName, primary.DeviceName, StringComparison.OrdinalIgnoreCase),
                    bounds = new { x = bounds.X, y = bounds.Y, width = bounds.Width, height = bounds.Height },
                    workArea = new { x = work.X, y = work.Y, width = work.Width, height = work.Height },
                });
            }
            return result.ToArray();
        }

        /// <summary>Windows 上本进程当前的按应用显卡偏好（注册表里的 GpuPreference）。</summary>
        private static string DescribeGpuPreference()
        {
            int? preference = GpuBootstrap.ReadCurrentPreference();
            return preference switch
            {
                0 => "系统决定",
                1 => "省电（核显）",
                2 => "高性能（独显）",
                _ => "未设置",
            };
        }

        /// <summary>UI 用的显卡候选列表（DXGI 枚举，只读，不建 D3D 设备）。</summary>
        private static object[] BuildGpuAdapterInfos()
        {
            if (!GpuEnumerator.TryEnumerate(out List<GpuAdapterInfo> adapters))
                return Array.Empty<object>();

            GpuEnumerator.Classify(adapters, out GpuAdapterInfo highPerformance);

            var result = new List<object>();
            foreach (GpuAdapterInfo adapter in adapters)
            {
                result.Add(new
                {
                    name = adapter.Name,
                    vendorId = adapter.VendorId,
                    deviceId = adapter.DeviceId,
                    memoryMiB = adapter.DedicatedVideoMemory / (1024 * 1024),
                    software = adapter.IsSoftware,
                    highPerformance = highPerformance != null &&
                        string.Equals(highPerformance.Name, adapter.Name, StringComparison.Ordinal),
                });
            }
            return result.ToArray();
        }

        // ---------- JSON 小工具 ----------

        private static string HexOf(Color color) =>
            $"#{color.R:X2}{color.G:X2}{color.B:X2}";

        private static bool GetBool(JsonElement msg, string name, bool fallback)
        {
            if (msg.TryGetProperty(name, out var value) &&
                (value.ValueKind == JsonValueKind.True || value.ValueKind == JsonValueKind.False))
                return value.GetBoolean();
            return fallback;
        }

        private static int GetInt(JsonElement msg, string name, int fallback)
        {
            if (msg.TryGetProperty(name, out var value) &&
                value.ValueKind == JsonValueKind.Number &&
                value.TryGetInt32(out int parsed))
                return parsed;
            return fallback;
        }

        private static string GetString(JsonElement msg, string name, string fallback)
        {
            if (msg.TryGetProperty(name, out var value) &&
                value.ValueKind == JsonValueKind.String)
                return value.GetString();
            return fallback;
        }

        private static Dictionary<string, string> ReadState(JsonElement msg)
        {
            if (!msg.TryGetProperty("state", out var stateElement) ||
                stateElement.ValueKind != JsonValueKind.Object)
                return null;

            var state = new Dictionary<string, string>();
            foreach (JsonProperty property in stateElement.EnumerateObject())
            {
                state[property.Name] = property.Value.ValueKind == JsonValueKind.String
                    ? property.Value.GetString()
                    : property.Value.ToString();
            }
            return state.Count == 0 ? null : state;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                DrainPendingWheelSteps(requireEditing: false);
                try { _wheelDrainTimer?.Stop(); _wheelDrainTimer?.Dispose(); }
                catch (ObjectDisposedException) { }
                _wheelDrainTimer = null;
                try { _hotbarFlushTimer?.Stop(); _hotbarFlushTimer?.Dispose(); }
                catch (ObjectDisposedException) { }
                _hotbarFlushTimer = null;

                UninstallMouseWheelHook();
                UninstallKeyboardHook();
                DisposeInventoryForm();
                DisposeHotbarOverlay();
                DisposeLayerLockForm();
                try { _tooltipService?.Dispose(); } catch (Exception) { }
                _tooltipService = null;
                DisposeTrayIcon();

                if (_displayWatchAttached)
                {
                    Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
                    _displayWatchAttached = false;
                }

                if ((_isEditing || _hotbarSyncPending) &&
                    _world != null && !string.IsNullOrWhiteSpace(_world.Name))
                {
                    _hotbarSyncPending = false;
                    _worlds.SaveHotbar();
                }
                _hotbarSyncPending = false;

                StopHotbarBroadcastWorker();
                _worlds?.Dispose();

                _foregroundTimer?.Stop();
                _foregroundTimer?.Dispose();
                _foregroundTimer = null;

                _deactivateTimer?.Stop();
                _deactivateTimer?.Dispose();
                _deactivateTimer = null;

                _zoomQualityTimer?.Stop();
                _zoomQualityTimer?.Dispose();
                _zoomQualityTimer = null;

                _renderer?.Dispose();
                _renderer = null;

                _server?.Dispose();
                _server = null;

                _context?.Dispose();
                _context = null;

                _worlds?.ReleaseResources();
            }
            base.Dispose(disposing);
        }
    
        // ---------- IRenderHost ----------

        IntPtr IRenderHost.Handle => Handle;

        public void Run() => Application.Run(this);

        public void UpdateWorld(World world)
        {
            if (world == null) return;
            _worlds.AdoptWorld(world);
        }

        public void InvalidateBackdrop() => _renderer?.InvalidateBackdrop();

        public void SetWindowState(bool isEditing, bool isTopMost, bool isTranslucent)
        {
            if (_world == null) return;
            ApplyTopMost(isTopMost);
            _world.IsAllowTranslucent = isTranslucent;
            if (_isEditing != isEditing)
                ApplyEditing(isEditing);
            else
                ApplyWindowState();
        }

        public void TriggerRender()
        {
            _renderRequested = true;
            RefreshEditingRender();
        }
}
}
