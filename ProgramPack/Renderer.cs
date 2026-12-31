// Designed & Programmed By Theseus_Xiusi
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Forms;

namespace MCDesktop
{
    public class ParticleInstance
    {
        public string Type;
        public string Texture;
        public string SourceBlockId;
        public float X, Y, Z;
        public float VX, VY, VZ;
        public float Life;
        public float MaxLife;
        public float MaxRiseHeight;
        public bool IsStopped;
        public bool IsLeaf;
        public int LeafCollisionY;
        public bool IsFadingOut;
        public float FadeOutRemaining;
        public int OriginX, OriginY, OriginZ;
        public bool IsStatic;

        /// <summary>实例级贴图覆盖（方块碎屑用）：不为 null 时优先于 <see cref="Texture"/>。</summary>
        public TextureHandle TextureOverride;
        /// <summary>实例级乘算色（碎屑继承方块 tint）；White 表示不额外着色。</summary>
        public Color TintColor = Color.White;
        /// <summary>受重力（碎屑）。</summary>
        public bool HasGravity;
        /// <summary>实例级尺寸（格）；≤0 时用 <see cref="ParticleInfo"/> 的 Width/Height。</summary>
        public float SizeCells;
        /// <summary>实例级尺寸系数（Flicker 类：同一发射器每颗粒子大小略有差异）。</summary>
        public float SizeScale = 1f;
        /// <summary>实例级不透明度系数（Flicker 类：明暗随机）。</summary>
        public float OpacityScale = 1f;
    }


    /// <summary>
    /// 纯渲染层：负责图层缓存、阴影、方块、粒子绘制与动画推进。
    /// 世界数据与快捷栏状态通过 WorldManager 读取；窗口交互（重绘请求、光标、布局）通过委托回到 MainForm。
    /// </summary>
    public sealed class Renderer : IDisposable
    {
        [DllImport("dwmapi.dll", PreserveSig = true)]
        private static extern int DwmGetColorizationColor(
            out uint colorizationColor,
            [MarshalAs(UnmanagedType.Bool)] out bool opaqueBlend);

        private readonly Control _host;
        private readonly IRenderContext _context;
        private readonly WorldManager _worlds;
        private readonly Func<int[]> _computeLayout;
        private readonly System.Diagnostics.Stopwatch _clock;
        private bool _disposed;

        private World _world => _worlds.World;
        private BlockRegistry _registry => _worlds.Registry;
        private TextureCache _textures => _worlds.Textures;
        private HotbarManager _hotbar => _worlds.Hotbar;
        private bool _isEditing => _world?.IsEditing == true;

        private bool IsDisposed => _host == null || _host.IsDisposed;
        private bool IsHandleCreated => _host != null && _host.IsHandleCreated;

        private byte _alpha = 255;

        public Renderer(Control host, IRenderContext context, WorldManager worlds,
                        Func<int[]> computeLayout, System.Diagnostics.Stopwatch clock)
        {
            _host = host;
            _context = context;
            _worlds = worlds;
            _computeLayout = computeLayout;
            _clock = clock;
        }

        public int Tile { get => _tile; set => _tile = value; }
        public int HoverX { get => _hoverX; set => _hoverX = value; }
        public int HoverY { get => _hoverY; set => _hoverY = value; }

        /// <summary>光照引擎（纯逻辑）。为空则不做光照。</summary>
        public LightingEngine Lighting { get => _lighting; set => _lighting = value; }

        private LightingEngine _lighting;

        // 当前正在绘制的格子坐标，供 DrawTileRegion 采样角亮度；-1 表示不在格子上下文里
        private int _lightCellX = -1;
        private int _lightCellY = -1;

        // 四角亮度中转缓冲（避免逐帧分配）
        private readonly float[] _cornerBuffer = new float[4];
        private readonly float[] _tintCornerBuffer = new float[4];

        /// <summary>
        /// 光照是否该参与绘制。跟"启用平滑光照"这个设置项走：
        /// 平滑光照关掉时不跑光照计算、也不套明暗，画面回到纯平涂。
        /// </summary>
        private bool LightingRequested =>
            _world?.UseLighting == true && _world?.IsAllowSmooth == true;

        private bool UseLightingPath =>
            _lighting != null && _lightCellX >= 0 && LightingRequested;

        /// <summary>世界最上面的那一层（最后绘制、视觉上盖在最上面）。</summary>
        private int TopLayerIndex => (_world?.Layers?.Length ?? 0) - 1;

        /// <summary>
        /// 光照只作用于顶层以下；最上位那一层保持原有亮度（不受光照影响）。
        /// 单层世界没有"下面"，仍然整体走光照，避免直接变成无光照。
        /// </summary>
        private bool LayerUsesLighting(int z) =>
            LightingRequested && (TopLayerIndex <= 0 || z < TopLayerIndex);

        /// <summary>
        /// 是否启用"按层位图缓存"。GDI+ 后端用 true（每帧全量重绘太慢），
        /// OpenGL 后端用 false：直接每帧全量绘制到 FBO，省掉位图烘焙与合成。
        /// </summary>
        public bool UseBackdropCache { get; set; } = true;

        private bool LightingActive => _lighting != null && LightingRequested;

        /// <summary>
        /// 由宿主每帧主动驱动（OpenGL 后端）：
        /// 渲染循环本身就按 60FPS 跑，不需要内部 Timer 再把画面推一遍。
        /// 此时粒子的时间步进也由 <see cref="RenderLive"/> 负责。
        /// </summary>
        public bool DriveAnimationInternally { get; set; }

        /// <summary>
        /// 每帧直接把各层烘焙结果合成到屏幕（不复用"整屏合成位图"）。
        /// OpenGL 后端用它：图层烘焙走 FBO 回读，整屏合成再多一次回读收益不大且易出错。
        /// </summary>
        public bool DrawLayersDirectly { get; set; }

        /// <summary>渲染一帧并推送到屏幕。</summary>
        public void Render(int width, int height, int dstX, int dstY, byte alpha)
        {
            _alpha = alpha;
            RenderAndPush(width, height, dstX, dstY);
        }

        /// <summary>
        /// 缩放过渡用：把上一次的整屏合成结果按新尺寸直接拉伸铺一帧。
        /// 只是一次贴图放大（几毫秒），用来给"改缩放"一个即时反馈，
        /// 真正的重烘焙随后再做。没有可用旧帧时返回 false。
        /// </summary>
        public bool PushScaledPreview(int width, int height, int dstX, int dstY)
        {
            if (_context == null || width <= 0 || height <= 0) return false;
            if (_compositedBackdropTexture?.Bitmap == null) return false;

            _context.BeginFrame(width, height);
            _context.Clear();
            _context.SetOffset(_worldOffsetX, _worldOffsetY);
            _context.DrawTexture(_compositedBackdropTexture,
                new Rectangle(0, 0, _world.SizeX * _tile, _world.SizeY * _tile));
            _context.SetOffset(0, 0);
            _context.Present(dstX, dstY, _alpha);
            return true;
        }

        private void ComputeLayout(out int width, out int height, out int x, out int y)
        {
            int[] layout = _computeLayout != null ? _computeLayout() : null;
            if (layout == null || layout.Length < 4)
            {
                width = 0; height = 0; x = 0; y = 0;
                return;
            }
            width = layout[0];
            height = layout[1];
            x = layout[2];
            y = layout[3];
        }

        private void RefreshEditingRender()
        {
            if (!_isEditing || _world == null || !IsHandleCreated)
                return;

            ComputeLayout(out int width, out int height, out int x, out int y);
            RenderAndPush(width, height, x, y);
        }

        /// <summary>世界数据或纹理资源变化后，重建与内容相关的缓存。</summary>
        public void OnWorldResourcesChanged()
        {
            // 材质包/资源变了 → 动画配置可能已经换过（ReloadAnimations），旧的动态区域表不再可信，
            // 动画扫描必须重算。两处都先置位，再往下走扫描与重烘，顺序就不影响了。
            _animationScanDirty = true;
            _dynamicMinLayerValid = false;

            _specialLeafColorCache.Clear();
            _particleTextureAverageCache.Clear();

            // 角度旋转贴图按旧 tile 生成过，缩放后必须重做
            foreach (TextureHandle rotated in _angledTextureCache.Values)
                rotated?.Dispose();
            _angledTextureCache.Clear();

            // 整格覆盖贴图同样按旧 tile 定型，一起丢掉
            foreach (TextureHandle overlay in _fullFaceOverlayCache.Values)
                overlay?.Dispose();
            _fullFaceOverlayCache.Clear();
            _fullFaceOverlayTile = -1;

            // 门的水平翻转副本（贴图包切换后要重做）
            foreach (TextureHandle flipped in _doorFlipCache.Values)
                flipped?.Dispose();
            _doorFlipCache.Clear();

            EnsureParticleTimer();
            RebuildParticleGrid();
            EnsureAnimationTimer();
            UpdateAnimationTimer();

            if (_world?.IsAllowSmooth == true)
                EnsureShadowCache();

            InvalidateBackdrop();
        }

        private int _tile;
        private System.Windows.Forms.Timer _particleTimer;
        private System.Windows.Forms.Timer _animationTimer;
        private double _renderTimeSeconds;
        private bool _hasAnimatedBlocks;
        private TextureHandle _glintTexture;
        private TextureCache _glintTextureOwner;
        private bool _glintMissingLogged;

        /// <summary>
        /// “世界里有带动画方块”这个扫描结果过期了：数据源（方块、动画配置、贴图包、世界）任何一项变了都置 true。
        /// 扫描本身只在置位时跑（见 <see cref="UpdateAnimationTimer"/>），由渲染帧末统一消费，
        /// 这样无论重建 <see cref="_dynamicMinLayer"/> 的那次调用发生在哪，扫描读到的都一定是同一批数据。
        /// </summary>
        private bool _animationScanDirty = true;
        private Color? _cachedSystemThemeColor;
        private int _hoverX = -1;
        private int _hoverY = -1;

        // 粒子最坏活动范围（格单位），由粒子发射器汇总得出；窗口 padding 用它乘 tile
        private ParticleExtent _particleExtent = ParticleExtent.Zero;
        // 宿主给的窗口/世界几何：窗口 = 世界 + padding，世界在窗口内的偏移由宿主决定
        private int _worldOffsetX, _worldOffsetY;
        private int _viewWorldW, _viewWorldH;
        private int _windowWidth, _windowHeight;   // 最近一帧的窗口尺寸（粒子边界判定用）
        /// <summary>当前世界所有粒子的最坏活动范围（格单位）。变化时触发 <see cref="ParticleExtentChanged"/>。</summary>
        public ParticleExtent ParticlePaddingExtent => _particleExtent;
        /// <summary>粒子范围变化（新世界/新方块类型）：宿主需要重算窗口 padding。</summary>
        public event Action ParticleExtentChanged;

        // 锁定图层编辑：逐层维护透明度/提亮，换层时各层各自平滑过渡（不会整体回弹到全不透明）
        private const float LayerTransitionSpeedPerSecond = 6f;    // 0.9 的距离约 150ms，与帧率无关
        private const double MaxLayerTransitionDeltaSeconds = 0.1; // 严重卡顿时的时间步长上限
        private float[] _layerAlpha;                 // 每层当前透明度
        private float[] _layerBoost;                 // 每层当前提亮程度（0 = 原亮度，1 = 提亮到 1.0）
        private bool _layerTransitionRunning;
        private System.Windows.Forms.Timer _layerTransitionTimer;
        private double _lastLayerTransitionTimeSeconds = double.NaN;
        private int _backdropLayerSelected = int.MinValue;
        private float _layerFadeAlpha = 1f;   // 当前绘制 z 的淡化系数，供阴影/光效使用

        // 编辑模式的缓存：按 Z 轴分层预渲染，鼠标移动/图层渐变时只需按层合成
        private Bitmap[] _layerBackdrops;
        private TextureHandle[] _layerBackdropTextures;
        private Rectangle[] _layerContentRects;       // 每层实际有像素的区域，合成时只贴这一块
        private Bitmap _airGridBackdrop;              // 空气网格（编辑模式，随选中层重建）
        private TextureHandle _airGridBackdropTexture;
        private Rectangle _airGridContentRect;
        private Bitmap _compositedBackdrop;           // 静止状态下的合成结果（1 次 blit 代替 N 次）
        private TextureHandle _compositedBackdropTexture;
        private bool _compositedDirty = true;
        private bool _backdropDirty = true;
        private bool _airGridDirty = true;
        private bool _bakingLayerBackdrop;            // 烘焙期间关闭淡化，缓存的是"中性"图层
        /// <summary>Orbit 粒子的水平旋转角速度（弧度/秒）。</summary>
        private const float ORBIT_ANGULAR_SPEED = 2.2f;

        private const float PARTICLE_FADE_OUT_SECONDS = 0.3f;
        // 粒子全局安全上限：只用于防止极端 dt 造成瞬间爆炸，不参与日常生成数量限制
        private const int ParticleHardLimit = 500;
        // 篝火烟雾寿命是动态的（受干草块与遮挡影响），用固定较高的基础生成率保证视觉不断流
        private const float CampfireSmokeBaseRate = 1.5f;
        private static readonly Color DefaultBiomeTint = Color.FromArgb(127, 178, 56);

        // 阴影纹理缓存：[4 边][4 强度档位]
        private TextureHandle[][] _shadowCache;
        private TextureHandle[][] _cornerShadowCache;
        private int _shadowCacheTile = 0;
        private float _shadowCacheWidth = float.NaN;
        private float _shadowCacheSoftness = float.NaN;
        private string _shadowCachePreset;
        private int[] _shadowCacheAlphas;
        private const int ShadowStrengthCount = 4;
        private static readonly int[] McShadowAlphas = { 10, 18, 25, 30 };
        private static readonly int[] ModerateShadowAlphas = { 15, 25, 35, 45 };
        private static readonly int[] HeavyShadowAlphas = { 25, 50, 75, 100 };

        private const int EdgeTop = 0;
        private const int EdgeBottom = 1;
        private const int EdgeLeft = 2;
        private const int EdgeRight = 3;
        private const int CornerNorthWest = 0;
        private const int CornerNorthEast = 1;
        private const int CornerSouthWest = 2;
        private const int CornerSouthEast = 3;
        private struct ModelRegions
        {
            public Rectangle First;
            public Rectangle Second;
            public int Count;

            public Rectangle this[int index] => index == 0 ? First : Second;

            public void Add(Rectangle region)
            {
                if (region.Width <= 0 || region.Height <= 0) return;
                if (Count == 0)
                    First = region;
                else if (Count == 1)
                    Second = region;
                else
                    return;
                Count++;
            }
        }
        private struct AnimationFrameState
        {
            public int FrameA;
            public int FrameB;
            public float Blend;
        }
        private struct ParticleCell
        {
            public bool IsOccupied;
        }

        private sealed class ParticleEmitter
        {
            public string ParticleId;
            public string SourceBlockId;
            public int X, Y, Z;
            public bool RequiresWorking;
            public bool IsLeaf;
            public float Rate;
            public float Accumulator;
        }

        private ParticleCell[,,] _particleGrid;
        private readonly List<ParticleInstance> _activeParticles =
            new List<ParticleInstance>();
        private readonly Stack<ParticleInstance> _particlePool =
            new Stack<ParticleInstance>();
        private readonly List<ParticleEmitter> _particleEmitters =
            new List<ParticleEmitter>();
        private readonly Dictionary<string, Color> _specialLeafColorCache =
            new Dictionary<string, Color>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Color> _particleTextureAverageCache =
            new Dictionary<string, Color>(StringComparer.OrdinalIgnoreCase);

        // 粒子绘制是每帧每颗都走的热路径：复用这几个缓冲，避免每帧 new List 产生垃圾
        private readonly List<Rectangle> _particleObstacleRects = new List<Rectangle>();
        private readonly List<Rectangle> _particleClipRegions = new List<Rectangle>();
        private readonly List<Rectangle> _particleClipScratch = new List<Rectangle>();

        // RefreshParticleExtent 每次重建都要按粒子类型汇总范围，复用字典避免每次改方块都分配
        private readonly Dictionary<string, (ParticleExtent Extent, float Fall, ParticleInfo Info)> _particleExtentByType =
            new Dictionary<string, (ParticleExtent Extent, float Fall, ParticleInfo Info)>(StringComparer.Ordinal);
        private readonly Random _particleRandom = new Random();
        private double _lastParticleTickTimeSeconds = double.NaN;
        private bool _hasMovingParticles;
        private GdiRenderContext _offscreenBakeContext;
        private TextureHandle _airGridTile;
        private int _airGridTileSize;

        // ---------- 方块碎屑 ----------
        private const string BlockDebrisType = "BlockDebris";
        private const string NoteParticleType = "Note";
        /// <summary>碎屑重力（格/秒²）：比现实小很多，0.4~0.8s 的生命周期里刚好抛一个小弧线。</summary>
        private const float DebrisGravity = 14f;
        private readonly DebrisTextureCache _debrisTextures = new DebrisTextureCache();
        /// <summary>碎屑小图是从哪份 TextureCache 的原图上切的；换贴图包/换世界后要整份重来。</summary>
        private TextureCache _debrisSourceCache;
        /// <summary>碎屑缓存淘汰守卫（延迟创建一次，避免每次破坏方块都分配委托）。</summary>
        private Predicate<string> _debrisInUseGuard;
        private readonly Dictionary<int, TextureHandle> _solidColorTextures = new();
        private float _colorLightFloor;
        private int _colorBlockAlphaOverride = 255;

        // ---------- 渲染 ----------

        /// <summary>
        /// 宿主布局结果：窗口是"世界 + 粒子 padding"，世界左上角在窗口里的位置由这里给出。
        /// 世界内所有绘制仍用世界坐标，由渲染上下文统一平移 (offsetX, offsetY)。
        /// </summary>
        public void SetWorldViewport(int offsetX, int offsetY, int worldW, int worldH)
        {
            if (_worldOffsetX == offsetX && _worldOffsetY == offsetY &&
                _viewWorldW == worldW && _viewWorldH == worldH)
                return;

            _worldOffsetX = offsetX;
            _worldOffsetY = offsetY;
            _viewWorldW = worldW;
            _viewWorldH = worldH;
        }

        /// <summary>世界矩形尺寸（像素）。窗口带 padding 时它比窗口小。</summary>
        private int WorldPixelWidth => _viewWorldW > 0
            ? _viewWorldW
            : (_world?.SizeX ?? 0) * Math.Max(1, _tile);

        private int WorldPixelHeight => _viewWorldH > 0
            ? _viewWorldH
            : (_world?.SizeY ?? 0) * Math.Max(1, _tile);

        private void RenderAndPush(int width, int height, int dstX, int dstY)
        {
            if (width <= 0 || height <= 0 || _context == null || _world?.Layers == null) return;

            _windowWidth = width;
            _windowHeight = height;
            _renderTimeSeconds = _clock.Elapsed.TotalSeconds;

            // 粒子步进必须挂在"每帧都会走的路径"上：
            // 宿主自己驱动帧（GL）时 WinForms 粒子定时器是关闭的，
            // 而带静态缓存时不会走 RenderLive，所以这里统一推进。
            if (DriveAnimationInternally && _world?.IsAllowParticles == true && _particleGrid != null)
                UpdateParticleInstances(GetParticleDeltaTime());

            if (!UseBackdropCache)
            {
                RenderLive(width, height, dstX, dstY);
                return;
            }

            // 图层/合成缓存永远按"世界尺寸"烘：窗口多出来的那圈只是粒子 padding。
            int worldW = WorldPixelWidth;
            int worldH = WorldPixelHeight;

            // 1. 需要时重建图层缓存（不含淡化，渐变/换层都可以直接复用）
            bool needLayerRebuild = _backdropDirty ||
                                    _layerBackdrops == null ||
                                    _layerBackdropTextures == null ||
                                    _layerBackdrops.Length != _world.Layers.Length ||
                                    (_layerBackdrops.Length > 0 &&
                                     (_layerBackdrops[0] == null ||
                                      _layerBackdrops[0].Width != worldW ||
                                      _layerBackdrops[0].Height != worldH));

            if (needLayerRebuild)
            {
                RebuildLayerBackdrops(worldW, worldH);          // 内部会一并重建空气网格
                _dirtyCellRects.Clear();
            }
            else
            {
                // 编辑期改方块：只重画改动的那一块，不整幅重烘
                if (_dirtyCellRects.Count > 0)
                    ApplyCellRegionUpdates(worldW, worldH);

                if (_isEditing &&
                    (_airGridDirty || _airGridBackdrop == null ||
                     _airGridBackdrop.Width != worldW || _airGridBackdrop.Height != worldH ||
                     _backdropLayerSelected != SelectedEditLayer))
                {
                    // 换层只需重建空气网格，图层缓存照旧复用
                    RebuildAirGridBackdrop(worldW, worldH);
                }
                else if (!_isEditing && _airGridBackdrop != null)
                {
                    ReleaseAirGridBackdrop();
                }
            }

            _lastCanvasWidth = worldW;
            _lastCanvasHeight = worldH;

            // 2. 正式开始屏幕渲染（画布 = 窗口；世界内容统一平移 _worldOffset）
            bool layerTransition = IsLayerTransitionActive || DrawLayersDirectly;
            if (layerTransition)
            {
                // 渐变中：逐层实时合成（每层只贴自己有内容的区域）
                _context.BeginFrame(width, height);
                _context.Clear();
                _context.SetOffset(_worldOffsetX, _worldOffsetY);
                DrawStaticComposite(_context, worldW, worldH);
            }
            else
            {
                // 合成缓存要先烘：重建时会临时把上下文切到离屏位图，
                // 必须先烘完再开屏幕帧，否则这一帧会画进那张位图里（方块整体错位）。
                if (_compositedDirty || _compositedBackdropTexture == null ||
                    _compositedBackdrop == null ||
                    _compositedBackdrop.Width != worldW || _compositedBackdrop.Height != worldH)
                {
                    RebuildCompositedBackdrop(worldW, worldH);
                }

                _context.BeginFrame(width, height);
                _context.Clear();
                _context.SetOffset(_worldOffsetX, _worldOffsetY);
                if (_compositedBackdropTexture != null)
                {
                    _context.DrawTexture(_compositedBackdropTexture,
                        new Rectangle(0, 0, worldW, worldH));
                }
            }

            // 3. 动态层（动画方块、门/床、粒子）
            DrawDynamicLayer(_context);

            // 3.5 光照调试覆盖层（排查用，画在最上层）
            DrawLightDebugOverlay(_context);

            // 4. 悬停框
            if (_isEditing && _hoverX >= 0 && _hoverY >= 0)
            {
                int hx = _hoverX * _tile;
                int hy = (_world.SizeY - 1 - _hoverY) * _tile;
                DrawHoverCorners(_context, new Rectangle(hx, hy, _tile, _tile), 1f);
            }

            // 5. 推送到屏幕
            _context.SetOffset(0, 0);
            _context.Present(dstX, dstY, _alpha);
            UpdateAnimationTimer();
        }

        /// <summary>光照调试覆盖层的显示内容。</summary>
        public enum LightDebugMode
        {
            Off = 0,
            /// <summary>最终着色值（不透明格已经过渗光）。</summary>
            Shade = 1,
            /// <summary>天光通道原始值。</summary>
            Sky = 2,
            /// <summary>方块光通道原始值。</summary>
            Block = 3,
        }

        /// <summary>
        /// 光照调试覆盖层（排查"这块为什么亮/暗"用）：按格画成灰度，
        /// 底部再加一条长度 = 级别/15 的白条，方便读出具体级别。
        /// 显示的是当前锁定图层（未锁定则为第 0 层）。
        /// </summary>
        public LightDebugMode LightDebug { get; set; } = LightDebugMode.Off;

        private void DrawLightDebugOverlay(IRenderContext g)
        {
            if (LightDebug == LightDebugMode.Off || _lighting == null) return;
            if (_world?.Layers == null || _tile <= 0) return;

            int z = SelectedEditLayer;
            if (z < 0 || z >= _world.Layers.Length) z = 0;

            int sx = _world.SizeX;
            int sy = _world.SizeY;
            int barHeight = Math.Max(2, _tile / 10);

            for (int y = 0; y < sy; y++)
            {
                int rowY = (sy - 1 - y) * _tile;
                for (int x = 0; x < sx; x++)
                {
                    int level = LightDebug switch
                    {
                        LightDebugMode.Sky => _lighting.Volume.GetSky(x, y, z),
                        LightDebugMode.Block => _lighting.Volume.GetBlock(x, y, z),
                        _ => _lighting.ShadeAt(x, y, z),
                    };

                    int shade = Math.Clamp(level * 255 / LightingEngine.MaxLevel, 0, 255);
                    var cell = new Rectangle(x * _tile, rowY, _tile, _tile);
                    g.DrawRect(cell, Color.FromArgb(235, shade, shade, shade));

                    var track = new Rectangle(cell.X, cell.Bottom - barHeight, cell.Width, barHeight);
                    g.DrawRect(track, Color.FromArgb(200, 40, 40, 40));

                    int barWidth = cell.Width * level / LightingEngine.MaxLevel;
                    if (barWidth > 0)
                        g.DrawRect(new Rectangle(track.X, track.Y, barWidth, barHeight),
                            Color.FromArgb(235, 255, 255, 255));
                }
            }
        }

        /// <summary>
        /// 不使用位图缓存时的渲染路径（OpenGL 后端）：每帧全量绘制到当前上下文。
        /// DrawWorldPass(All) 会一并处理编辑蒙版与空气网格；粒子与悬停四角由调用方随后叠加。
        /// </summary>
        private void RenderLive(int width, int height, int dstX, int dstY)
        {
            _context.BeginFrame(width, height);
            _context.Clear();
            // 世界内容按窗口坐标绘制：整帧统一平移，粒子靠 padding 飘到世界外
            _context.SetOffset(_worldOffsetX, _worldOffsetY);

            DrawWorldPass(_context, WorldDrawPass.All);
            DrawParticles(_context);
            DrawLightDebugOverlay(_context);

            // 四角标记放在粒子之后，与 GDI 路径（RenderAndPush 步骤 4）保持一致
            if (_isEditing && _hoverX >= 0 && _hoverY >= 0)
            {
                int hx = _hoverX * _tile;
                int hy = (_world.SizeY - 1 - _hoverY) * _tile;
                DrawHoverCorners(_context, new Rectangle(hx, hy, _tile, _tile), 1f);
            }

            _context.SetOffset(0, 0);
            _context.Present(dstX, dstY, _alpha);
            UpdateAnimationTimer();
        }

        /// <summary>
        /// 把深色蒙版、各静态层（按当前透明度/亮度）和空气网格合成到目标上下文。
        /// 渐变期间每帧实时调用；静止状态下结果会被缓存成一张位图。
        /// </summary>
        private void DrawStaticComposite(IRenderContext g, int width, int height)
        {
            // 编辑模式的深色蒙版只画一次：位于图层之下，只压暗空白区域
            if (_isEditing)
                g.DrawRect(new Rectangle(0, 0, width, height), Color.FromArgb(160, 0, 0, 0));

            _layerFadeAlpha = 1f;

            for (int z = 0; z < _layerBackdropTextures.Length; z++)
            {
                TextureHandle layerTexture = _layerBackdropTextures[z];
                if (layerTexture == null) continue;

                Rectangle content = GetLayerContentRect(z, width, height);
                if (content.Width <= 0 || content.Height <= 0) continue;   // 该层没有内容

                float alpha = Math.Clamp(GetLayerFadeAlpha(z), 0f, 1f);
                if (alpha <= 0.01f) continue;                  // 完全透明直接跳过

                float baseBrightness = _textures?.GetBrightnessFactor(z) ?? 1f;
                float brightness = GetLayerFadeBrightness(z, baseBrightness);
                float ratio = baseBrightness > 0.0001f ? brightness / baseBrightness : 1f;

                g.DrawTexture(layerTexture, content, content,
                    opacity: alpha, brightness: ratio);
            }

            if (_isEditing && _airGridBackdropTexture != null &&
                _airGridContentRect.Width > 0 && _airGridContentRect.Height > 0)
            {
                int gridLayer = SelectedEditLayer;
                float gridAlpha = gridLayer >= 0
                    ? Math.Clamp(GetLayerFadeAlpha(gridLayer), 0f, 1f)
                    : 1f;
                if (gridAlpha > 0.01f)
                    g.DrawTexture(_airGridBackdropTexture,
                        _airGridContentRect, _airGridContentRect, opacity: gridAlpha);
            }
        }

        /// <summary>鎶婂綋鍓嶉潤鎬佸悎鎴愮粨鏋滅儤鐒欐垚涓€寮犱綅鍥撅紝渚涢潤姝㈢姸鎬佹瘡甯х洿鎺ヨ创鍥俱€?/summary>
        private void RebuildCompositedBackdrop(int width, int height)
        {
            ReleaseCompositedBackdrop();
            _compositedDirty = false;

            if (_layerBackdropTextures == null || _context == null ||
                width <= 0 || height <= 0)
                return;

            var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            _context.BeginFrame(width, height, bitmap);
            _context.Clear();
            DrawStaticComposite(_context, width, height);
            _context.Present(0, 0, _alpha);   // 离屏帧，仅收尾 GDI 状态

            _compositedBackdrop = bitmap;
            _compositedBackdropTexture = new TextureHandle(bitmap);
        }

        private void ReleaseCompositedBackdrop()
        {
            _compositedBackdropTexture?.Dispose();
            _compositedBackdropTexture = null;
            _compositedBackdrop = null;
            _compositedDirty = true;
        }

        /// <summary>
        /// 按 Z 轴逐层预渲染：每层一张与世界等大的位图，只画该层自己的方块
        /// （含接触阴影与光效），不含动画方块/门/床（它们由动态层实时绘制）。
        /// 烘焙期间淡化被关闭，缓存的是"中性"图层，合成时再乘透明度/亮度，
        /// 因此换层、渐变都不需要重新烘焙。
        /// </summary>
        private void RebuildLayerBackdrops(int width, int height)
        {
            ReleaseLayerBackdrops();

            if (_world?.Layers == null || _context == null || width <= 0 || height <= 0)
            {
                _backdropDirty = false;
                return;
            }

            int layerCount = _world.Layers.Length;
            _layerBackdrops = new Bitmap[layerCount];
            _layerBackdropTextures = new TextureHandle[layerCount];
            _layerContentRects = new Rectangle[layerCount];

            // 动态区域（每列最底层动态格）整幅重算一次：静态烘焙与动态层都读它
            int sx = _world.SizeX;
            int sy = _world.SizeY;
            _dynamicMinLayer = new int[sx, sy];
            for (int y = 0; y < sy; y++)
                for (int x = 0; x < sx; x++)
                    _dynamicMinLayer[x, y] = ComputeDynamicMinLayer(x, y);
            _dynamicMinLayerValid = true;
            _dynamicMinLayerWorld = _world;
            _dynamicMinLayerLayers = layerCount;
            // 动态格的分布可能变了（门/动画方块增减），动画扫描结果要跟着重算
            _animationScanDirty = true;

            // 阴影内容网格必须先建好：逐层烘焙时的 AO 用它做“邻居都是空的”快速跳过
            RebuildShadowInfo();

            _bakingLayerBackdrop = true;
            _bakeDynamicMinLayer = _dynamicMinLayer;
            _layerFadeAlpha = 1f;
            try
            {
                // 烘焙统一走 GDI+：GL 离屏帧回读出来的是预乘 alpha，
                // 当普通贴图再上传会被二次乘 alpha（颜色偏暗、半透明边缘发灰）。
                IRenderContext bake = GetOffscreenBakeContext();

                for (int z = 0; z < layerCount; z++)
                {
                    var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
                    _layerBackdrops[z] = bitmap;
                    _layerBackdropTextures[z] = new TextureHandle(bitmap);

                    bake.BeginFrame(width, height, bitmap);
                    bake.Clear();

                    _bakeSingleLayer = z;
                    try
                    {
                        DrawWorldPass(bake, WorldDrawPass.Static);
                    }
                    finally
                    {
                        _bakeSingleLayer = -1;
                    }

                    bake.Present(0, 0, _alpha);   // 离屏帧，仅收尾状态
                }

                // 光照乘进图层位图：这样每帧只需要贴几张缓存图层，
                // 不必为了四角渐变整帧重画整个世界（实测能省掉约 40% 单核占用）。
                ApplyLightingToLayerBackdrops(width, height);
            }
            finally
            {
                _bakeSingleLayer = -1;
                _bakeDynamicMinLayer = null;
                _bakingLayerBackdrop = false;
                _layerFadeAlpha = 1f;
            }

            RebuildAirGridBackdrop(width, height);

            _backdropDirty = false;
        }

        /// <summary>重建阴影内容网格（整幅重烘前调用）。</summary>
        private void RebuildShadowInfo()
        {
            int sx = _world?.SizeX ?? 0;
            int sy = _world?.SizeY ?? 0;
            int layers = _world?.Layers?.Length ?? 0;
            _shadowInfoSizeY = sy;
            _shadowInfoLayers = layers;
            if (sx <= 0 || sy <= 0 || layers <= 0)
            {
                _shadowInfo = null;
                return;
            }

            _shadowInfo = new byte[sx * sy * layers];
            for (int z = 0; z < layers; z++)
                for (int x = 0; x < sx; x++)
                    for (int y = 0; y < sy; y++)
                    {
                        _shadowInfo[(x * sy + y) * layers + z] =
                            (byte)(GetModelRegionsAt(x, y, z, out _).Count > 0 ? 1 : 0);
                    }
        }

        /// <summary>某一列的方块变了：只刷新这一列的阴影内容网格。</summary>
        private void RefreshShadowInfoColumn(int x, int y)
        {
            if (_shadowInfo == null || _world?.Layers == null) return;
            int layers = _shadowInfoLayers;
            if (layers != _world.Layers.Length) return;
            for (int z = 0; z < layers; z++)
                _shadowInfo[(x * _shadowInfoSizeY + y) * layers + z] =
                    (byte)(GetModelRegionsAt(x, y, z, out _).Count > 0 ? 1 : 0);
        }

        /// <summary>正上方 + 8 个斜/正邻居（都在 z+1 层）是否有内容。</summary>
        private bool AnyShadowNeighbor(int x, int y, int z)
        {
            if (_shadowInfo == null) return true;
            int above = z + 1;
            if (above < 0 || above >= _shadowInfoLayers) return false;

            int sy = _shadowInfoSizeY;
            int stride = _shadowInfoLayers;

            for (int dy = -1; dy <= 1; dy++)
            {
                int ny = y + dy;
                if (ny < 0 || ny >= sy) continue;
                for (int dx = -1; dx <= 1; dx++)
                {
                    int nx = x + dx;
                    if (nx < 0 || nx >= _world.SizeX) continue;
                    if (_shadowInfo[(nx * sy + ny) * stride + above] != 0) return true;
                }
            }
            return false;
        }

        /// <summary>
        /// 把该层的光照亮度按四角双线性插值乘进烘焙位图（只动已有着色的像素，alpha 不变）。
        /// 光照图只在世界重建时更新，所以这步也只在重建/局部重绘时跑。
        /// <paramref name="region"/> 为 null 时处理整张位图，否则只处理该像素矩形（增量重绘用）。
        /// </summary>
        private void ApplyLightingToLayerBitmap(Bitmap bitmap, int z, int width, int height,
            Rectangle? region = null)
        {
            if (_lighting == null || !LayerUsesLighting(z)) return;
            if (bitmap == null || width <= 0 || height <= 0 || _tile <= 0) return;
            if (_world.SizeX <= 0 || _world.SizeY <= 0) return;

            float[] cornerBuffer = _cornerBuffer;
            float[] tintCornerBuffer = _tintCornerBuffer;

            Rectangle area = region ?? new Rectangle(0, 0, width, height);
            area = Rectangle.Intersect(area, new Rectangle(0, 0, width, height));
            if (area.Width <= 0 || area.Height <= 0) return;

            BitmapData data = bitmap.LockBits(new Rectangle(0, 0, width, height),
                ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
            try
            {
                int stride = data.Stride;
                // 直接在锁定内存里改：以前每层都要分配一份 9MB 的镜像数组再拷进拷出，
                // 1536² 画布上这两次 memcpy 本身就是十几毫秒。
                unsafe
                {
                    byte* scan0 = (byte*)data.Scan0;

                    int wx = _world.SizeX, wy = _world.SizeY;
                    float invTile = 1f / _tile;
                    float skyR = _lighting.SkyTint.R / 255f, skyG = _lighting.SkyTint.G / 255f,
                          skyB = _lighting.SkyTint.B / 255f;
                    float blkR = _lighting.BlockTint.R / 255f, blkG = _lighting.BlockTint.G / 255f,
                          blkB = _lighting.BlockTint.B / 255f;
                    bool useCornerTint = tintCornerBuffer != null;

                    int cellY0 = Math.Max(0, area.Top / _tile);
                    int cellY1 = Math.Min(wy, (area.Bottom + _tile - 1) / _tile);
                    int cellX0 = Math.Max(0, area.Left / _tile);
                    int cellX1 = Math.Min(wx, (area.Right + _tile - 1) / _tile);

                    for (int cy = cellY0; cy < cellY1; cy++)
                    {
                        int gy = wy - 1 - cy;
                        if (gy < 0 || gy >= wy) continue;

                        int pyTop = Math.Max(area.Top, cy * _tile);
                        int pyBottom = Math.Min(area.Bottom, (cy + 1) * _tile);
                        if (pyBottom <= pyTop) continue;

                        for (int cx = cellX0; cx < cellX1; cx++)
                        {
                            if (!_lighting.TryGetCorners(cx, gy, z, cornerBuffer)) continue;

                            int cellLeft = cx * _tile;
                            int pxLeft = Math.Max(area.Left, cellLeft);
                            int pxRight = Math.Min(area.Right, cellLeft + _tile);
                            if (pxRight <= pxLeft) continue;

                            // 位图第 0 行是屏幕最上面，对应 tile 的顶边 → tl/tr
                            float tl = cornerBuffer[0], tr = cornerBuffer[1];
                            float bl = cornerBuffer[2], br = cornerBuffer[3];
                            if (TryGetColorBlockBrightnessFloor(cx, gy, z, out float colorFloor))
                            {
                                tl = Math.Max(tl, colorFloor);
                                tr = Math.Max(tr, colorFloor);
                                bl = Math.Max(bl, colorFloor);
                                br = Math.Max(br, colorFloor);
                            }

                            bool cornerTint = useCornerTint &&
                                _lighting.TryGetTintCorners(cx, gy, z, tintCornerBuffer);

                            // 四角色温（占比先换算成乘算色，之后对色温本身插值——
                            // 色温是占比的仿射函数，所以与"先插值占比再换算"完全等价）
                            float tTLr = 1f, tTRr = 1f, tBLr = 1f, tBRr = 1f;
                            float tTLg = 1f, tTRg = 1f, tBLg = 1f, tBRg = 1f;
                            float tTLb = 1f, tTRb = 1f, tBLb = 1f, tBRb = 1f;
                            if (cornerTint)
                            {
                                tTLr = skyR + (blkR - skyR) * tintCornerBuffer[0];
                                tTRr = skyR + (blkR - skyR) * tintCornerBuffer[1];
                                tBLr = skyR + (blkR - skyR) * tintCornerBuffer[2];
                                tBRr = skyR + (blkR - skyR) * tintCornerBuffer[3];
                                tTLg = skyG + (blkG - skyG) * tintCornerBuffer[0];
                                tTRg = skyG + (blkG - skyG) * tintCornerBuffer[1];
                                tBLg = skyG + (blkG - skyG) * tintCornerBuffer[2];
                                tBRg = skyG + (blkG - skyG) * tintCornerBuffer[3];
                                tTLb = skyB + (blkB - skyB) * tintCornerBuffer[0];
                                tTRb = skyB + (blkB - skyB) * tintCornerBuffer[1];
                                tBLb = skyB + (blkB - skyB) * tintCornerBuffer[2];
                                tBRb = skyB + (blkB - skyB) * tintCornerBuffer[3];
                            }
                            else
                            {
                                Color flat = _lighting.GetAverageTint(cx, gy, z);
                                tTLr = tTRr = tBLr = tBRr = flat.R / 255f;
                                tTLg = tTRg = tBLg = tBRg = flat.G / 255f;
                                tTLb = tTRb = tBLb = tBRb = flat.B / 255f;
                            }

                            // 行内起点与逐像素步长：亮度和色温在同一行里都是 x 的线性函数，
                            // 所以每行只算一次斜率和起点，逐像素改成累加，省掉每像素 4 次乘法。
                            float fx0 = (pxLeft - cellLeft + 0.5f) * invTile;

                            for (int py = pyTop; py < pyBottom; py++)
                            {
                                // 行内从上到下的 fy：0 = 该行像素顶边，1 = 底边
                                float fy = (py % _tile + 0.5f) * invTile;

                                float lightTop = tl + (bl - tl) * fy;
                                float lightStepBase = (tr - tl) + (((br - bl) - (tr - tl)) * fy);
                                float light = lightTop + lightStepBase * fx0;
                                float dLight = lightStepBase * invTile;

                                float tTopR = tTLr + (tBLr - tTLr) * fy;
                                float tBaseR = (tTRr - tTLr) + (((tBRr - tBLr) - (tTRr - tTLr)) * fy);
                                float tR = tTopR + tBaseR * fx0;
                                float dTR = tBaseR * invTile;

                                float tTopG = tTLg + (tBLg - tTLg) * fy;
                                float tBaseG = (tTRg - tTLg) + (((tBRg - tBLg) - (tTRg - tTLg)) * fy);
                                float tG = tTopG + tBaseG * fx0;
                                float dTG = tBaseG * invTile;

                                float tTopB = tTLb + (tBLb - tTLb) * fy;
                                float tBaseB = (tTRb - tTLb) + (((tBRb - tBLb) - (tTRb - tTLb)) * fy);
                                float tB = tTopB + tBaseB * fx0;
                                float dTB = tBaseB * invTile;

                                byte* row = scan0 + (long)py * stride;
                                byte* pixel = row + (long)pxLeft * 4;
                                byte* pixelEnd = row + (long)pxRight * 4;

                                for (; pixel < pixelEnd; pixel += 4)
                                {
                                    if (pixel[3] != 0)   // 空格子（含透明贴图内侧）不动
                                    {
                                        // Format32bppArgb 的内存序是 B,G,R,A，所以 B 用 tB、R 用 tR
                                        pixel[0] = (byte)(pixel[0] * light * tB);
                                        pixel[1] = (byte)(pixel[1] * light * tG);
                                        pixel[2] = (byte)(pixel[2] * light * tR);
                                    }

                                    light += dLight;
                                    tR += dTR; tG += dTG; tB += dTB;
                                }
                            }
                        }
                    }
                }
            }
            finally
            {
                bitmap.UnlockBits(data);
            }
        }

        /// <summary>整幅重烘收尾：逐层做光照乘算与内容框。</summary>
        private void ApplyLightingToLayerBackdrops(int width, int height)
        {
            if (_layerBackdrops == null) return;

            for (int z = 0; z < _layerBackdrops.Length; z++)
            {
                Bitmap bitmap = _layerBackdrops[z];
                if (bitmap == null) continue;

                ApplyLightingToLayerBitmap(bitmap, z, width, height);
                _layerContentRects[z] = GetBitmapContentBounds(bitmap);
            }
        }

        /// <summary>释放逐层缓存（TextureHandle 负责释放其包裹的 Bitmap）。</summary>
        private void ReleaseLayerBackdrops()
        {
            if (_layerBackdropTextures != null)
            {
                foreach (TextureHandle texture in _layerBackdropTextures)
                    texture?.Dispose();
            }

            _layerBackdropTextures = null;
            _layerBackdrops = null;
            _layerContentRects = null;
            _dynamicMinLayer = null;
            _dynamicMinLayerValid = false;
            _dynamicMinLayerWorld = null;
            _dynamicMinLayerLayers = 0;
            _animationScanDirty = true;
            _dirtyCellRects.Clear();
            ReleaseCompositedBackdrop();
        }

        // ---------- 编辑期增量重绘 ----------
        // 每改一格就整幅重烘所有图层太贵（5 层 × 全画布，实测 100–300ms），
        // 这里改成"只重画改动那一层的一小块"：区域 = 改动格 + EditRegionMarginCells 圈，
        // 先按 SourceCopy 把这块擦成透明再画，并用同样的矩形做裁剪，
        // 保证区域外的像素一个都不动（相邻格的接触阴影也在这圈里）。
        private const int EditRegionMarginCells = 2;
        private readonly Dictionary<int, Rectangle> _dirtyCellRects = new();
        private int _lastCanvasWidth;
        private int _lastCanvasHeight;
        private static readonly Color EditMaskColor = Color.FromArgb(160, 0, 0, 0);

        /// <summary>
        /// 方块变化后登记需要重画的格子区域；条件不满足时自动回落到整幅重烘。
        /// <paramref name="lightRegions"/> 是光照引擎给出的受影响范围，
        /// 有它时即使光照没冻结也能只重烘这一块（区域之外的光照保证不变）。
        /// </summary>
        public void OnLayerCellsChanged(int layer, IReadOnlyList<BlockChange> changes,
            IReadOnlyList<(int Layer, Rectangle Cells)> lightRegions = null)
        {
            if (changes == null || changes.Count == 0) return;

            // 方块内容变了，动画扫描结果要重算（新增/移除了带动画的方块）
            _animationScanDirty = true;

            // 光照还在实时重算、又不知道影响范围时，明暗会全图变化，只能整幅重烘
            if (_lighting != null && !_lighting.IsFrozen && lightRegions == null)
            {
                InvalidateBackdrop();
                return;
            }
            if (!CanRedrawRegions()) { InvalidateBackdrop(); return; }

            // 阴影内容网格跟着刷新（AO 用它做快速跳过）
            for (int i = 0; i < changes.Count; i++)
            {
                BlockChange change = changes[i];
                if (change == null) continue;
                if (change.X < 0 || change.X >= _world.SizeX) continue;
                if (change.Y < 0 || change.Y >= _world.SizeY) continue;
                RefreshShadowInfoColumn(change.X, change.Y);
            }

            int sx = _world.SizeX;
            int sy = _world.SizeY;
            var worldCells = new Rectangle(0, 0, sx, sy);

            // 动态区域缓存同步：改动列重新算"最底层动态格"，动态层扫描与静态跳过都读它。
            // zmin 一变，受影响的不止变更层：旧/新 zmin 以上的层"该烘还是该交给动态层"的结论跟着变
            // （动态→静态要把方块补烘回位图，静态→动态要擦掉避免叠画），
            // 所以从 min(旧, 新) 起的所有层在这一列都要重烘。
            if (_dynamicMinLayer != null &&
                _dynamicMinLayer.GetLength(0) == sx && _dynamicMinLayer.GetLength(1) == sy)
            {
                int layerCount = _world.Layers?.Length ?? 0;
                for (int i = 0; i < changes.Count; i++)
                {
                    BlockChange change = changes[i];
                    if (change == null) continue;
                    if (change.X < 0 || change.X >= sx) continue;
                    if (change.Y < 0 || change.Y >= sy) continue;

                    int oldMin = _dynamicMinLayer[change.X, change.Y];
                    int newMin = ComputeDynamicMinLayer(change.X, change.Y);
                    if (oldMin == newMin) continue;
                    _dynamicMinLayer[change.X, change.Y] = newMin;

                    int fromLayer = oldMin < 0 ? newMin
                        : newMin < 0 ? oldMin
                        : Math.Min(oldMin, newMin);
                    if (fromLayer < 0) continue;

                    var flipCells = new Rectangle(
                        change.X - EditRegionMarginCells, change.Y - EditRegionMarginCells,
                        EditRegionMarginCells * 2 + 1, EditRegionMarginCells * 2 + 1);
                    flipCells.Intersect(worldCells);
                    if (flipCells.Width <= 0 || flipCells.Height <= 0) continue;

                    for (int z = fromLayer; z < layerCount; z++)
                    {
                        _dirtyCellRects[z] = _dirtyCellRects.TryGetValue(z, out Rectangle flipExisting)
                            ? Rectangle.Union(flipExisting, flipCells)
                            : flipCells;
                    }
                }
            }

            for (int i = 0; i < changes.Count; i++)
            {
                BlockChange change = changes[i];
                if (change == null) continue;

                var cells = new Rectangle(
                    change.X - EditRegionMarginCells, change.Y - EditRegionMarginCells,
                    EditRegionMarginCells * 2 + 1, EditRegionMarginCells * 2 + 1);
                cells.Intersect(worldCells);
                if (cells.Width <= 0 || cells.Height <= 0) continue;

                _dirtyCellRects[layer] = _dirtyCellRects.TryGetValue(layer, out Rectangle existing)
                    ? Rectangle.Union(existing, cells)
                    : cells;
            }

            // 光照受影响范围（已经含了阴影/角点的邻格余量）
            if (lightRegions != null)
            {
                for (int i = 0; i < lightRegions.Count; i++)
                {
                    (int lightLayer, Rectangle cells) = lightRegions[i];
                    Rectangle clamped = Rectangle.Intersect(cells, worldCells);
                    if (clamped.Width <= 0 || clamped.Height <= 0) continue;

                    _dirtyCellRects[lightLayer] =
                        _dirtyCellRects.TryGetValue(lightLayer, out Rectangle existing)
                            ? Rectangle.Union(existing, clamped)
                            : clamped;
                }
            }

            // 脏区占到全世界的四分之三以上就没省的必要了，整幅重烘更简单
            long dirty = 0;
            foreach (KeyValuePair<int, Rectangle> pair in _dirtyCellRects)
                dirty += (long)pair.Value.Width * pair.Value.Height;

            long totalCells = (long)sx * sy * Math.Max(1, _world.Layers?.Length ?? 1);
            if (dirty * 4 >= totalCells * 3)
            {
                _dirtyCellRects.Clear();
                InvalidateBackdrop();
            }
        }

        /// <summary>增量重绘的前提：逐层位图缓存已就绪且尺寸与当前画布一致。</summary>
        private bool CanRedrawRegions()
        {
            if (!UseBackdropCache || DrawLayersDirectly) return false;
            if (_world?.Layers == null || _context == null) return false;
            if (_backdropDirty || _layerBackdrops == null || _layerBackdropTextures == null) return false;
            if (_layerBackdrops.Length != _world.Layers.Length) return false;
            if (_lastCanvasWidth <= 0 || _lastCanvasHeight <= 0) return false;

            Bitmap first = _layerBackdrops.Length > 0 ? _layerBackdrops[0] : null;
            if (first != null &&
                (first.Width != _lastCanvasWidth || first.Height != _lastCanvasHeight))
                return false;

            return true;
        }

        private void ApplyCellRegionUpdates(int width, int height)
        {
            Rectangle pixelUnion = Rectangle.Empty;

            foreach (KeyValuePair<int, Rectangle> pair in _dirtyCellRects)
            {
                Rectangle pixelRect = CellRectToPixel(pair.Value);
                RedrawLayerRegion(pair.Key, pair.Value, pixelRect, width, height);
                pixelUnion = pixelUnion.IsEmpty ? pixelRect : Rectangle.Union(pixelUnion, pixelRect);
            }
            _dirtyCellRects.Clear();

            if (pixelUnion.IsEmpty) return;

            UpdateAirGridRegion(pixelUnion);
            UpdateCompositedRegion(pixelUnion, width, height);
        }

        /// <summary>格子矩形 → 像素矩形（世界 y 向上，位图 y 向下）。</summary>
        private Rectangle CellRectToPixel(Rectangle cells)
        {
            int sy = _world?.SizeY ?? 0;
            int top = (sy - cells.Bottom) * _tile;
            return new Rectangle(cells.X * _tile, top, cells.Width * _tile, cells.Height * _tile);
        }

        private void RedrawLayerRegion(int z, Rectangle cells, Rectangle pixelRect, int width, int height)
        {
            if (_layerBackdrops == null || z < 0 || z >= _layerBackdrops.Length) return;

            Bitmap target = _layerBackdrops[z];
            if (target == null) return;

            Rectangle area = Rectangle.Intersect(pixelRect, new Rectangle(0, 0, width, height));
            if (area.Width <= 0 || area.Height <= 0) return;

            EraseBitmapRegion(target, area);

            // 局部烘焙：只画这一块格子，其余像素由裁剪保护
            IRenderContext bake = GetOffscreenBakeContext();
            bake.BeginFrame(width, height, target);
            bake.PushClip(area);
            _bakeSingleLayer = z;
            _bakeCellRegion = cells;
            _bakeDynamicMinLayer = _dynamicMinLayer;
            try
            {
                DrawWorldPass(bake, WorldDrawPass.Static);
            }
            finally
            {
                _bakeDynamicMinLayer = null;
                _bakeCellRegion = null;
                _bakeSingleLayer = -1;
                bake.PopClip();
            }
            bake.Present(0, 0, _alpha);   // 离屏帧，仅收尾状态

            ApplyLightingToLayerBitmap(target, z, width, height, area);

            _layerBackdropTextures[z]?.MarkContentDirty();

            // 内容框取并集：可能略大（旧内容被擦掉后仍保留范围），只是多贴一块透明像素
            if (_layerContentRects != null && z < _layerContentRects.Length)
            {
                Rectangle content = _layerContentRects[z];
                _layerContentRects[z] = content.IsEmpty ? area : Rectangle.Union(content, area);
            }
        }

        private void UpdateAirGridRegion(Rectangle pixelRect)
        {
            if (!_isEditing || _airGridBackdrop == null || _airGridDirty) return;
            if (_airGridBackdrop.Width != _lastCanvasWidth ||
                _airGridBackdrop.Height != _lastCanvasHeight)
                return;

            Rectangle area = Rectangle.Intersect(pixelRect,
                new Rectangle(0, 0, _airGridBackdrop.Width, _airGridBackdrop.Height));
            if (area.Width <= 0 || area.Height <= 0) return;

            Rectangle cells = PixelRectToCellRect(area);
            if (cells.Width <= 0 || cells.Height <= 0) return;

            EraseBitmapRegion(_airGridBackdrop, area);

            int gridLayer = SelectedEditLayer;
            IRenderContext bake = GetOffscreenBakeContext();
            bake.BeginFrame(_airGridBackdrop.Width, _airGridBackdrop.Height, _airGridBackdrop);
            bake.PushClip(area);
            try
            {
                for (int y = cells.Top; y < cells.Bottom; y++)
                {
                    if (y < 0 || y >= _world.SizeY) continue;
                    int rowY = (_world.SizeY - 1 - y) * _tile;
                    for (int x = cells.Left; x < cells.Right; x++)
                    {
                        if (x < 0 || x >= _world.SizeX) continue;
                        if (!CellShowsAirGrid(x, y, gridLayer)) continue;
                        DrawAirCell(bake, new Rectangle(x * _tile, rowY, _tile, _tile));
                    }
                }
            }
            finally
            {
                bake.PopClip();
            }
            bake.Present(0, 0, _alpha);

            _airGridBackdropTexture?.MarkContentDirty();
            _airGridContentRect = _airGridContentRect.IsEmpty
                ? area
                : Rectangle.Union(_airGridContentRect, area);
        }

        /// <summary>像素矩形 → 格子矩形（用于反查需要重画的空气格）。</summary>
        private Rectangle PixelRectToCellRect(Rectangle pixelRect)
        {
            if (_tile <= 0 || _world == null) return Rectangle.Empty;

            int sy = _world.SizeY;
            int left = pixelRect.Left / _tile;
            int right = (pixelRect.Right - 1) / _tile;
            int topRow = pixelRect.Top / _tile;
            int bottomRow = (pixelRect.Bottom - 1) / _tile;

            int cellTop = sy - 1 - bottomRow;
            int cellBottom = sy - 1 - topRow;

            var cells = Rectangle.FromLTRB(left, cellTop, right + 1, cellBottom + 1);
            cells.Intersect(new Rectangle(0, 0, _world.SizeX, sy));
            return cells;
        }

        /// <summary>
        /// 局部更新合成缓存：只重贴这一块，避免整幅合成（GL 下整幅合成要回读 FBO，80ms 起）。
        /// 渐变/直绘期间不使用合成缓存，直接跳过——渐变结束时会整幅重烘。
        /// </summary>
        private void UpdateCompositedRegion(Rectangle pixelRect, int width, int height)
        {
            if (_compositedBackdrop == null || _compositedDirty) return;
            if (IsLayerTransitionActive || DrawLayersDirectly) return;
            if (_compositedBackdrop.Width != width || _compositedBackdrop.Height != height) return;

            Rectangle area = Rectangle.Intersect(pixelRect, new Rectangle(0, 0, width, height));
            if (area.Width <= 0 || area.Height <= 0) return;

            using (var g = Graphics.FromImage(_compositedBackdrop))
            {
                g.SmoothingMode = SmoothingMode.None;
                g.InterpolationMode = InterpolationMode.NearestNeighbor;
                g.PixelOffsetMode = PixelOffsetMode.Half;

                using (var brush = new SolidBrush(Color.Transparent))
                {
                    g.CompositingMode = CompositingMode.SourceCopy;
                    g.FillRectangle(brush, area);
                    g.CompositingMode = CompositingMode.SourceOver;
                }

                if (_isEditing)
                {
                    using var mask = new SolidBrush(EditMaskColor);
                    g.FillRectangle(mask, area);
                }

                _layerFadeAlpha = 1f;

                for (int z = 0; z < _layerBackdropTextures.Length; z++)
                {
                    Bitmap layerBitmap = _layerBackdropTextures[z]?.Bitmap;
                    if (layerBitmap == null) continue;

                    Rectangle content = GetLayerContentRect(z, width, height);
                    Rectangle src = Rectangle.Intersect(content, area);
                    if (src.Width <= 0 || src.Height <= 0) continue;

                    float alpha = Math.Clamp(GetLayerFadeAlpha(z), 0f, 1f);
                    if (alpha <= 0.01f) continue;

                    float baseBrightness = _textures?.GetBrightnessFactor(z) ?? 1f;
                    float brightness = GetLayerFadeBrightness(z, baseBrightness);
                    float ratio = baseBrightness > 0.0001f ? brightness / baseBrightness : 1f;

                    DrawBitmapRegion(g, layerBitmap, src, alpha, ratio);
                }

                if (_isEditing && _airGridBackdrop != null)
                {
                    Rectangle src = Rectangle.Intersect(_airGridContentRect, area);
                    if (src.Width > 0 && src.Height > 0)
                    {
                        int gridLayer = SelectedEditLayer;
                        float gridAlpha = gridLayer >= 0
                            ? Math.Clamp(GetLayerFadeAlpha(gridLayer), 0f, 1f)
                            : 1f;
                        if (gridAlpha > 0.01f)
                            DrawBitmapRegion(g, _airGridBackdrop, src, gridAlpha, 1f);
                    }
                }
            }

            _compositedBackdropTexture?.MarkContentDirty();
        }

        /// <summary>把位图的一块按 1:1 画到目标 Graphics 上（透明度/亮度语义与 DrawStaticComposite 一致）。</summary>
        private static void DrawBitmapRegion(Graphics g, Bitmap source, Rectangle rect,
            float opacity, float brightness)
        {
            if (Math.Abs(opacity - 1f) < 0.001f && Math.Abs(brightness - 1f) < 0.001f)
            {
                g.DrawImage(source, rect, rect.X, rect.Y, rect.Width, rect.Height,
                    GraphicsUnit.Pixel);
                return;
            }

            var matrix = new ColorMatrix(new[]
            {
                new[] { brightness, 0f, 0f, 0f, 0f },
                new[] { 0f, brightness, 0f, 0f, 0f },
                new[] { 0f, 0f, brightness, 0f, 0f },
                new[] { 0f, 0f, 0f, opacity, 0f },
                new[] { 0f, 0f, 0f, 0f, 1f },
            });

            using var attributes = new ImageAttributes();
            attributes.SetColorMatrix(matrix);
            g.DrawImage(source, rect, rect.X, rect.Y, rect.Width, rect.Height,
                GraphicsUnit.Pixel, attributes);
        }

        /// <summary>把一枚位图区域擦成全透明（GDI+ 默认 SourceOver 擦不掉像素，必须 SourceCopy）。</summary>
        private static void EraseBitmapRegion(Bitmap bitmap, Rectangle area)
        {
            using var g = Graphics.FromImage(bitmap);
            CompositingMode previous = g.CompositingMode;
            g.CompositingMode = CompositingMode.SourceCopy;
            using var brush = new SolidBrush(Color.Transparent);
            g.FillRectangle(brush, area);
            g.CompositingMode = previous;
        }

        private Rectangle GetLayerContentRect(int z, int width, int height)
        {
            if (_layerContentRects != null && z >= 0 && z < _layerContentRects.Length)
                return _layerContentRects[z];

            return new Rectangle(0, 0, width, height);
        }

        /// <summary>
        /// 计算位图中非透明像素的包围盒。合成时只贴这一块，
        /// 空层/局部内容层的整层 blit 开销就被省掉了。
        /// </summary>
        private static Rectangle GetBitmapContentBounds(Bitmap bitmap)
        {
            if (bitmap == null || bitmap.Width <= 0 || bitmap.Height <= 0)
                return Rectangle.Empty;

            int width = bitmap.Width;
            int height = bitmap.Height;
            BitmapData data = bitmap.LockBits(new Rectangle(0, 0, width, height),
                ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                // 直接在锁定内存里扫：以前先拷出 9MB 的 int[] 再扫，
                // 光分配 + Marshal.Copy 就比扫描本身贵（1536² 画布上约 25ms/层）。
                int stride = data.Stride;
                int minX = width, minY = height, maxX = -1, maxY = -1;
                unsafe
                {
                    byte* scan0 = (byte*)data.Scan0;
                    for (int y = 0; y < height; y++)
                    {
                        byte* row = scan0 + (long)y * stride;
                        int rowMin = -1, rowMax = -1;
                        for (int x = 0; x < width; x++)
                        {
                            if (row[x * 4 + 3] == 0) continue;
                            if (rowMin < 0) rowMin = x;
                            rowMax = x;
                        }
                        if (rowMin < 0) continue;

                        if (y < minY) minY = y;
                        maxY = y;
                        if (rowMin < minX) minX = rowMin;
                        if (rowMax > maxX) maxX = rowMax;
                    }
                }

                if (maxX < minX || maxY < minY)
                    return Rectangle.Empty;

                return Rectangle.FromLTRB(minX, minY, maxX + 1, maxY + 1);
            }
            finally
            {
                bitmap.UnlockBits(data);
            }
        }

        /// <summary>
        /// 离屏烘焙用的上下文。
        /// OpenGL 后端的离屏帧要经过 FBO 回读，细线（1px 点划线）在回读时容易失真/丢失。
        /// 烘焙这类静态位图直接用 GDI+ 更可靠，随后再由 GL 当作普通贴图上传。
        /// </summary>
        private IRenderContext GetOffscreenBakeContext()
        {
            if (!(_context is OpenGlRenderContext))
                return _context;

            if (_offscreenBakeContext == null)
                _offscreenBakeContext = new GdiRenderContext(_host.Handle);
            return _offscreenBakeContext;
        }

        /// <summary>重建空气网格缓存（只与编辑模式、锁定图层、世界数据有关）。</summary>
        private void RebuildAirGridBackdrop(int width, int height)
        {
            ReleaseAirGridBackdrop();
            _airGridDirty = false;

            if (!_isEditing || _world?.Layers == null || _context == null ||
                width <= 0 || height <= 0)
            {
                _backdropLayerSelected = SelectedEditLayer;
                return;
            }

            var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            _airGridBackdrop = bitmap;
            _airGridBackdropTexture = new TextureHandle(bitmap);

            int sx = _world.SizeX;
            int sy = _world.SizeY;
            int gridLayer = SelectedEditLayer;

            IRenderContext bake = GetOffscreenBakeContext();
            bake.BeginFrame(width, height, bitmap);
            bake.Clear();

            for (int y = 0; y < sy; y++)
            {
                int rowY = (sy - 1 - y) * _tile;
                for (int x = 0; x < sx; x++)
                {
                    if (!CellShowsAirGrid(x, y, gridLayer)) continue;
                    DrawAirCell(bake, new Rectangle(x * _tile, rowY, _tile, _tile));
                }
            }

            bake.Present(0, 0, _alpha);   // 离屏帧，仅收尾状态

            _airGridContentRect = GetBitmapContentBounds(bitmap);
            _backdropLayerSelected = gridLayer;
            _compositedDirty = true;
        }

        public void ReleaseAirGridBackdrop()
        {
            _airGridBackdropTexture?.Dispose();
            _airGridBackdropTexture = null;
            _airGridBackdrop = null;
            _airGridContentRect = Rectangle.Empty;
        }

        /// <summary>该格是否应画空气网格（锁定层为空气，且没有门上半/床占位覆盖）。</summary>
        private bool CellShowsAirGrid(int x, int y, int gridLayer)
        {
            if (gridLayer < 0)
                return IsAllAirAt(x, y);

            if (!IsLayerAirAt(gridLayer, x, y))
                return false;

            LayerData layer = _world.Layers[gridLayer];
            if (TryGetDoorBaseBelow(layer, x, y, out _))
                return false;
            if (TryGetBedAtAdjacent(layer, x, y, out _, out _))
                return false;

            return true;
        }

        public void InvalidateBackdrop()
        {
            _backdropDirty = true;
            _airGridDirty = true;
            _compositedDirty = true;
            _dirtyCellRects.Clear();
            // 走到这里说明世界数据/动画配置已经变了而表还没重算：在重烘之前不能拿它当依据
            _dynamicMinLayerValid = false;
        }

        // ---------- 锁定图层编辑 ----------

        /// <summary>当前锁定编辑的图层（-1 表示不锁定）；越界时钳制到世界层数范围内。</summary>
        public int SelectedEditLayer
        {
            get
            {
                int value = _hotbar?.Current?.LayerSelected ?? -1;
                if (value < 0)
                    return -1;

                int max = (_world?.Layers?.Length ?? 0) - 1;
                return max >= 0 ? Math.Min(value, max) : value;
            }
        }

        /// <summary>渐变是否正在播放。</summary>
        public bool IsLayerTransitionActive => _layerTransitionRunning;

        /// <summary>
        /// 画面是否存在需要逐帧推进的内容（渐变动画、方块贴图动画、运动中的粒子）。
        /// 宿主据此决定是满帧重绘还是降频重推。
        /// </summary>
        public bool HasVisualActivity =>
            _layerTransitionRunning ||
            (_world?.IsAllowAnimation == true && _hasAnimatedBlocks) ||
            // 注意要带上 _hasMovingParticles：粒子是"按时间陆续生成"的，
            // 刚进世界时 _activeParticles 还是 0，只判断数量会导致渲染循环直接休眠，
            // 粒子永远不生成（所有带粒子的方块都不冒粒子）。
            (_world?.IsAllowParticles == true &&
             (_hasMovingParticles || _activeParticles.Count > 0));

        private int LayerFadeCount => Math.Max(1, _world?.Layers?.Length ?? 0);

        /// <summary>某层在"锁定 lockedLayer"状态下的目标透明度：锁定层以上淡到 10%。</summary>
        private static float GetLayerAlphaTarget(int z, int lockedLayer) =>
            lockedLayer >= 0 && z > lockedLayer ? 0.1f : 1f;

        /// <summary>某层在"锁定 lockedLayer"状态下的目标提亮程度：只有锁定层提亮。</summary>
        private static float GetLayerBoostTarget(int z, int lockedLayer) =>
            lockedLayer >= 0 && z == lockedLayer ? 1f : 0f;

        /// <summary>
        /// 保证逐层状态数组与世界层数一致；世界切换或层数变化时直接对齐到当前锁定状态，
        /// 不做动画（首次进入编辑时由 ApplyEditing 重置为未锁定再淡入）。
        /// </summary>
        private void EnsureLayerFadeBuffers()
        {
            int count = LayerFadeCount;
            if (_layerAlpha != null && _layerAlpha.Length == count)
                return;

            _layerAlpha = new float[count];
            _layerBoost = new float[count];

            int locked = SelectedEditLayer;
            for (int z = 0; z < count; z++)
            {
                _layerAlpha[z] = GetLayerAlphaTarget(z, locked);
                _layerBoost[z] = GetLayerBoostTarget(z, locked);
            }
        }

        /// <summary>把逐层状态直接对齐到未锁定（全部不透明、不提亮）。</summary>
        public void ResetLayerFadeToUnlocked()
        {
            EnsureLayerFadeBuffers();
            for (int z = 0; z < _layerAlpha.Length; z++)
            {
                _layerAlpha[z] = 1f;
                _layerBoost[z] = 0f;
            }
        }

        /// <summary>锁定层以上的方块按锁定程度淡出，最低到 10% 不透明度。</summary>
        private float GetLayerFadeAlpha(int z)
        {
            if (!_isEditing || _bakingLayerBackdrop)
                return 1f;

            EnsureLayerFadeBuffers();
            if (z < 0 || z >= _layerAlpha.Length)
                return 1f;

            return _layerAlpha[z];
        }

        /// <summary>
        /// 锁定层的提亮：按该层基准亮度等比缩放，而不是把每个像素的亮度直接拉到 1.0，
        /// 否则楼梯暗面、门/床等模型内部相对阴影会被一起抹平。
        /// </summary>
        private float GetLayerFadeBrightness(int z, float baseBrightness)
        {
            if (!_isEditing || _bakingLayerBackdrop)
                return baseBrightness;

            EnsureLayerFadeBuffers();
            if (z < 0 || z >= _layerBoost.Length)
                return baseBrightness;

            float boost = _layerBoost[z];
            if (boost <= 0.0001f)
                return baseBrightness;

            float layerBase = _textures?.GetBrightnessFactor(z) ?? baseBrightness;
            if (layerBase <= 0.0001f)
                return baseBrightness;

            float boosted = layerBase + (1f - layerBase) * boost;
            return Math.Min(1f, baseBrightness * boosted / layerBase);
        }

        private void EnsureLayerTransitionTimer()
        {
            if (_layerTransitionTimer != null)
                return;

            _layerTransitionTimer = new System.Windows.Forms.Timer { Interval = 16 };
            _layerTransitionTimer.Tick += (s, e) => AdvanceLayerTransition();
        }

        private void StartLayerTransition()
        {
            EnsureLayerTransitionTimer();
            if (!_layerTransitionRunning)
                _lastLayerTransitionTimeSeconds = double.NaN;   // 首帧用标称帧时长
            _layerTransitionRunning = true;
            _layerTransitionTimer.Start();
        }

        public void StopLayerTransition()
        {
            _layerTransitionTimer?.Stop();
            _layerTransitionRunning = false;
            _lastLayerTransitionTimeSeconds = double.NaN;
        }

        /// <summary>把逐层状态直接对齐到当前选中层（不播放动画）。</summary>
        public void AlignLayerTransition()
        {
            StopLayerTransition();
            EnsureLayerFadeBuffers();

            int locked = SelectedEditLayer;
            for (int z = 0; z < _layerAlpha.Length; z++)
            {
                _layerAlpha[z] = GetLayerAlphaTarget(z, locked);
                _layerBoost[z] = GetLayerBoostTarget(z, locked);
            }

            _compositedDirty = true;
        }

        /// <summary>逐层状态是否已经全部到达目标（锁定层/未锁定）。</summary>
        private bool LayerFadeMatchesTarget()
        {
            int locked = SelectedEditLayer;
            for (int z = 0; z < _layerAlpha.Length; z++)
            {
                if (Math.Abs(_layerAlpha[z] - GetLayerAlphaTarget(z, locked)) > 0.0001f ||
                    Math.Abs(_layerBoost[z] - GetLayerBoostTarget(z, locked)) > 0.0001f)
                    return false;
            }
            return true;
        }

        private static float StepToward(float value, float target, float step)
        {
            if (value < target)
                return Math.Min(target, value + step);
            if (value > target)
                return Math.Max(target, value - step);
            return target;
        }

        /// <summary>
        /// 把逐层状态向目标推进一帧，返回是否已全部到位。
        /// 换层时只有"边界经过的层"发生淡入/淡出，边界之上的层始终保持 0.1 透明度，
        /// 不会被拉回全不透明。
        /// </summary>
        private static bool StepLayerFade(
            float[] alpha, float[] boost, int lockedLayer, float step)
        {
            bool done = true;
            for (int z = 0; z < alpha.Length; z++)
            {
                alpha[z] = StepToward(alpha[z], GetLayerAlphaTarget(z, lockedLayer), step);
                boost[z] = StepToward(boost[z], GetLayerBoostTarget(z, lockedLayer), step);

                if (Math.Abs(alpha[z] - GetLayerAlphaTarget(z, lockedLayer)) > 0.0001f ||
                    Math.Abs(boost[z] - GetLayerBoostTarget(z, lockedLayer)) > 0.0001f)
                    done = false;
            }
            return done;
        }

        /// <summary>
        /// 按真实时间推进一帧（掉帧时限幅，NaN/负值回退到 60FPS 标称帧时长）。
        /// 返回是否已全部到位。
        /// </summary>
        private static bool StepLayerFadeTimed(
            float[] alpha, float[] boost, int lockedLayer, double dtSeconds)
        {
            if (double.IsNaN(dtSeconds) || dtSeconds <= 0.0)
                dtSeconds = 1.0 / 60.0;
            if (dtSeconds > MaxLayerTransitionDeltaSeconds)
                dtSeconds = MaxLayerTransitionDeltaSeconds;

            return StepLayerFade(
                alpha, boost, lockedLayer, (float)(dtSeconds * LayerTransitionSpeedPerSecond));
        }

        /// <summary>
        /// 每帧按真实时间步长推进（与帧率无关）：每一层各自向自己的目标靠拢。
        /// 换层时只有"边界经过的层"发生淡入/淡出，边界之上的层始终保持 0.1 透明度，
        /// 不会被拉回全不透明。
        /// </summary>
        private void AdvanceLayerTransition()
        {
            if (IsDisposed || _world == null)
            {
                StopLayerTransition();
                return;
            }

            EnsureLayerFadeBuffers();

            double now = _clock.Elapsed.TotalSeconds;
            double nominalFrame = (_layerTransitionTimer?.Interval ?? 16) / 1000.0;
            double dt = double.IsNaN(_lastLayerTransitionTimeSeconds)
                ? nominalFrame
                : now - _lastLayerTransitionTimeSeconds;
            _lastLayerTransitionTimeSeconds = now;

            bool done = StepLayerFadeTimed(
                _layerAlpha, _layerBoost, SelectedEditLayer, dt);

            if (done)
            {
                // 结束标记要在本帧渲染前清掉，让这一帧直接烘焙最终状态的合成缓存
                _layerTransitionRunning = false;
                _layerTransitionTimer?.Stop();
                _lastLayerTransitionTimeSeconds = double.NaN;
                _compositedDirty = true;
            }

            UpdateLayerCursor();

            if (_isEditing && IsHandleCreated)
            {
                ComputeLayout(out int width, out int height, out int x, out int y);
                RenderAndPush(width, height, x, y);
            }
        }

        public void UpdateLayerCursor()
        {
            _host.Cursor = _isEditing && IsLayerTransitionActive ? Cursors.No : Cursors.Default;
        }

        /// <summary>图层选择变化：只重建空气网格，图层缓存照旧复用，渐变直接合成。</summary>
        public void OnLayerSelectionChanged()
        {
            _airGridDirty = true;

            if (!_isEditing)
            {
                // 非编辑模式不播动画，直接对齐（下次进入编辑时会重新淡入）
                AlignLayerTransition();
                return;
            }

            EnsureLayerFadeBuffers();

            if (LayerFadeMatchesTarget())
                StopLayerTransition();
            else
                StartLayerTransition();

            UpdateLayerCursor();

            if (IsHandleCreated)
                RefreshEditingRender();
        }

        /// <summary>指定图层在该格是否为空气（用于锁定图层时的空气网格过滤）。</summary>
        private bool IsLayerAirAt(int z, int x, int y)
        {
            if (_world?.Layers == null || z < 0 || z >= _world.Layers.Length)
                return true;
            if (x < 0 || x >= _world.SizeX || y < 0 || y >= _world.SizeY)
                return true;

            LayerData layer = _world.Layers[z];
            if (layer?.Blocks == null || x >= layer.Blocks.Length)
                return true;

            BlockEntry[] column = layer.Blocks[x];
            if (column == null || y >= column.Length)
                return true;

            return IsAirBlock(column[y]?.Id);
        }

        private void DrawDynamicLayer(IRenderContext g)
        {
            DrawWorldPass(g, WorldDrawPass.Dynamic);
            DrawParticles(g);
        }

        /// <summary>
        /// 该列最底层动态格（动画方块、门、床及其占位格）的层号；-1 表示整列都是静态内容。
        /// 只在整幅重烘或格子改动时计算，绘制阶段直接读 <see cref="_dynamicMinLayer"/>。
        /// </summary>
        private int ComputeDynamicMinLayer(int x, int y)
        {
            if (_world?.Layers == null || _registry == null)
                return -1;
            if (x < 0 || x >= _world.SizeX || y < 0 || y >= _world.SizeY)
                return -1;

            LayerData[] layers = _world.Layers;
            for (int z = 0; z < layers.Length; z++)
            {
                LayerData layer = layers[z];
                if (layer?.Blocks == null || x >= layer.Blocks.Length)
                    continue;
                BlockEntry[] column = layer.Blocks[x];
                if (column == null || y >= column.Length)
                    continue;
                if (IsDynamicEntry(column[y]))
                    return z;
            }
            return -1;
        }

        /// <summary>
        /// 门、床（含占位格）与带动画的方块由动态层负责绘制，静态层要跳过它们。
        /// </summary>
        private bool IsDynamicEntry(BlockEntry entry)
        {
            if (entry == null || string.IsNullOrEmpty(entry.Id) ||
                string.Equals(entry.Id, "EMPTY", StringComparison.Ordinal))
                return false;

            if (entry.Id == "(door)" || entry.Id == "(bed)")
                return true;

            string bare = entry.Id;
            int colon = bare.IndexOf(':');
            if (colon >= 0)
                bare = bare.Substring(colon + 1);

            if (bare.EndsWith("_door", StringComparison.Ordinal) || IsBedBlockId(entry.Id))
                return true;

            // 带附魔光效的方块必须逐帧实时绘制：静态层会走 GDI+ 烘焙，
            // 只有动态层才会经过当前渲染上下文（GL 才能走光效 shader）。
            if (GlintTexture.HasGlint(entry.State))
                return true;

            return HasBlockAnimation(entry);
        }

        /// <summary>
        /// 方块是否有需要逐帧重绘的动画：拼合模型按部件来源贴图判断（任一部件带动画帧即算），
        /// 非拼合模型沿用原来的整块动画表。
        /// </summary>
        private bool HasBlockAnimation(BlockEntry entry)
        {
            if (_registry == null || entry == null) return false;

            if (_registry.TryGetCompositeModel(entry.Id, false, out CompositeModelData composite))
                return CompositeModelHasAnimation(composite);

            return _registry.TryGetAnimation(entry.Id, out _);
        }

        private bool CompositeModelHasAnimation(CompositeModelData model)
        {
            if (model?.Parts == null || _registry == null) return false;

            foreach (CompositePart part in model.Parts)
            {
                if (part == null || string.IsNullOrWhiteSpace(part.Source)) continue;
                if (_registry.TryGetAnimationForTexture(part.Source, out AnimationData animation) &&
                    animation != null && !animation.IsOverlay && animation.Frames > 1)
                    return true;
            }
            return false;
        }

        private bool CompositeModelShouldAnimate(BlockEntry entry, CompositeModelData model)
        {
            if (model?.Parts == null || _registry == null || _world == null) return false;

            foreach (CompositePart part in model.Parts)
            {
                if (part == null || string.IsNullOrWhiteSpace(part.Source)) continue;
                if (!_registry.TryGetAnimationForTexture(part.Source, out AnimationData animation) ||
                    animation == null || animation.IsOverlay || animation.Frames <= 1)
                    continue;
                if (IsAnimationActive(entry, animation))
                    return true;
            }
            return false;
        }

        private CompositePartFrame ResolveCompositePartFrame(BlockEntry owner, string sourceTextureId)
        {
            if (_registry == null || _textures == null ||
                !_registry.TryGetAnimationForTexture(sourceTextureId, out AnimationData animation) ||
                animation == null || animation.IsOverlay)
                return default;

            string textureId = !string.IsNullOrWhiteSpace(animation.Texture)
                ? animation.Texture
                : sourceTextureId;
            int frames = animation.Frames;
            if (frames <= 0 || string.IsNullOrWhiteSpace(textureId))
                return default;

            if (_world == null || !_world.IsAllowAnimation || !IsAnimationActive(owner, animation))
            {
                TextureHandle firstFrame = _textures.GetAnimatedFrame(textureId, frames, 0);
                return firstFrame == null
                    ? default
                    : new CompositePartFrame(firstFrame, frames, 0, 0, 0);
            }

            AnimationFrameState frameState = GetAnimationFrameState(animation, frames);
            TextureHandle frameTexture = _textures.GetBlendedAnimationFrame(
                textureId, frames, frameState.FrameA, frameState.FrameB, frameState.Blend);
            if (frameTexture == null)
                return default;

            int blendByte = animation.Interpolate
                ? (int)Math.Clamp(Math.Round(frameState.Blend * 255f), 0, 255)
                : 0;
            return new CompositePartFrame(frameTexture, frames,
                frameState.FrameA, frameState.FrameB, blendByte);
        }

        private enum WorldDrawPass
        {
            All,
            Static,
            Dynamic
        }

        /// <summary>
        /// 逐层烘焙时只画指定层（-1 表示正常全层遍历）。
        /// 这样每层位图只包含该层自己的方块与接触阴影，合成时再乘透明度/亮度。
        /// </summary>
        private int _bakeSingleLayer = -1;

        /// <summary>
        /// 局部重绘时只画这个格子矩形内的格子（含边界），配合裁剪保证区域外的像素一个都不动。
        /// null 琛ㄧず涓嶉檺鍒躲€?
        /// </summary>
        private Rectangle? _bakeCellRegion;

        /// <summary>
        /// 阴影相关的内容网格：1 = 该格在 z+1 层会生成 ModelRegions（有可见模型）。
        /// AO 对每个格子要查 9 个邻居（正上方 + 8 邻），每次都要走完整的样式/占位符判定，
        /// 而绝大多数邻居是空的。先把这张网格算一遍（每格一次），就能用一次数组读跳过整段逻辑。
        /// </summary>
        private byte[] _shadowInfo;
        private int _shadowInfoLayers;
        private int _shadowInfoSizeY;

        /// <summary>
        /// 动态区域缓存：<c>[x, y]</c> = 该列最底层动态格（门/床/动画方块）的层号，-1 = 该列没有动态内容。
        ///
        /// 规则：静态烘焙只烘 z &lt; zmin 的层；z &gt;= zmin 的层不烘进静态位图，由动态层每帧按 z 次序
        /// 实时绘制（保持遮挡次序，动态格上方的方块也不会被静态层提前画死）。
        /// 整幅重烘时重建，格子改动时只更新改动列（zmin 变化会连带标记该列受影响层）。
        /// 绘制阶段只读这张表，不再每帧逐层扫描世界判断动态格。
        /// </summary>
        private int[,] _dynamicMinLayer;

        /// <summary>
        /// <see cref="_dynamicMinLayer"/> 是否仍与当前世界数据一致。
        /// 只要方块数据或动画配置变了而表还没重算（例如 <see cref="InvalidateBackdrop"/> 之后的路径），
        /// 就置 false，避免有人拿过期的表做判定依据。
        /// </summary>
        private bool _dynamicMinLayerValid;

        /// <summary>建表时对应的世界对象与层数，用来挡住“换世界但尺寸相同”的串用。</summary>
        private World _dynamicMinLayerWorld;
        private int _dynamicMinLayerLayers;

        /// <summary>烘焙/局部重烘期间使用的动态区域表（静态 pass 据它跳过 z &gt;= zmin 的层）。</summary>
        private int[,] _bakeDynamicMinLayer;

        private void DrawWorldPass(IRenderContext g, WorldDrawPass pass)
        {
            int sx = _world.SizeX;
            int sy = _world.SizeY;

            if (_isEditing && pass != WorldDrawPass.Dynamic && _bakeSingleLayer < 0)
            {
                int fullW = sx * _tile;
                int fullH = sy * _tile;
                g.DrawRect(new Rectangle(0, 0, fullW, fullH),
                    Color.FromArgb(160, 0, 0, 0));
            }

            // 动态区域表：动态 pass 读全局缓存，静态烘焙读当前烘焙用的那张。
            // zmin = 该列最底层动态格的层号（-1 = 该列纯静态）。
            int[,] dynamicMinLayer = pass == WorldDrawPass.Dynamic ? _dynamicMinLayer : _bakeDynamicMinLayer;
            bool needDynamicMin = pass == WorldDrawPass.Dynamic || _bakeSingleLayer >= 0;

            for (int y = 0; y < sy; y++)
            {
                for (int x = 0; x < sx; x++)
                {
                    // 局部重绘：只画区域内的格子，区域外的像素保持原样
                    if (_bakeCellRegion.HasValue)
                    {
                        Rectangle bakeRegion = _bakeCellRegion.Value;
                        if (x < bakeRegion.X || x >= bakeRegion.Right ||
                            y < bakeRegion.Y || y >= bakeRegion.Bottom)
                            continue;
                    }

                    int dynamicMin = -1;
                    if (needDynamicMin)
                        dynamicMin = dynamicMinLayer != null
                            ? dynamicMinLayer[x, y]
                            : ComputeDynamicMinLayer(x, y);

                    if (pass == WorldDrawPass.Dynamic)
                    {
                        // 没有动态格的列已经整列烘在静态位图里
                        if (dynamicMin < 0) continue;
                    }
                    else if (dynamicMin >= 0 && _bakeSingleLayer >= dynamicMin)
                    {
                        // 逐层烘焙：z >= zmin 的层不烘进静态位图（交给动态层按 z 次序实时画）
                        continue;
                    }

                    int cellX = x * _tile;
                    int cellY = (sy - 1 - y) * _tile;
                    var cellRect = new Rectangle(cellX, cellY, _tile, _tile);

                    bool isDoorUpperHalf = false;
                    bool isBedPlaceholder = false;

                    for (int z = 0; z < _world.Layers.Length; z++)
                    {
                        if (_bakeSingleLayer >= 0 && z != _bakeSingleLayer)
                            continue;

                        // 动态层只画 z >= zmin：更低的层已烘进静态位图，重画只会叠深
                        if (pass == WorldDrawPass.Dynamic && z < dynamicMin)
                            continue;

                        var layer = _world.Layers[z];
                        if (layer?.Blocks == null) continue;
                        if (x >= layer.Blocks.Length) continue;

                        var col = layer.Blocks[x];
                        if (col == null || y >= col.Length) continue;

                        BlockEntry entry = col[y];

                        // 当前图层的淡化系数（选中层以上淡出），供阴影与光效使用
                        _layerFadeAlpha = GetLayerFadeAlpha(z);
                        _lightCellX = x;
                        _lightCellY = y;

                        if (entry?.Id == "(door)")
                        {
                            if (TryGetDoorBaseBelow(layer, x, y, out var markerDoor))
                            {
                                isDoorUpperHalf = true;
                                DrawDoorHalf(g, markerDoor, cellRect, z, upperHalf: true,
                                    GetBlockTintColor(markerDoor, x, y, z));
                                if (_world.IsAllowSmooth)
                                    DrawModelAwareShadows(g, x, y, z, cellRect, markerDoor, RenderStyle.Door);
                            }
                            continue;
                        }

                        if (entry?.Id == "(bed)")
                        {
                            if (TryGetBedAtAdjacent(layer, x, y, out var markerBed, out var markerPart))
                            {
                                isBedPlaceholder = true;
                                DrawBedTexture(g, markerBed, markerPart,
                                    GetState(markerBed, "facing") ?? "north", cellRect, z,
                                    GetBlockTintColor(markerBed, x, y, z));
                                if (_world.IsAllowSmooth)
                                    DrawModelAwareShadows(g, x, y, z, cellRect, markerBed, RenderStyle.Full);
                            }
                            continue;
                        }

                        if (entry == null || string.IsNullOrEmpty(entry.Id) || entry.Id == "EMPTY")
                        {
                            if (entry?.Id == "EMPTY" &&
                                TryGetDoorBaseBelow(layer, x, y, out var emptyCellDoor))
                            {
                                isDoorUpperHalf = true;
                                DrawDoorHalf(g, emptyCellDoor, cellRect, z, upperHalf: true,
                                    GetBlockTintColor(emptyCellDoor, x, y, z));
                                if (_world.IsAllowSmooth)
                                    DrawModelAwareShadows(g, x, y, z, cellRect, emptyCellDoor, RenderStyle.Door);
                            }
                            else if (entry?.Id == "EMPTY" &&
                                TryGetBedAtAdjacent(layer, x, y, out var emptyCellBed, out var emptyCellPart))
                            {
                                isBedPlaceholder = true;
                                DrawBedTexture(g, emptyCellBed, emptyCellPart,
                                    GetState(emptyCellBed, "facing") ?? "north", cellRect, z,
                                    GetBlockTintColor(emptyCellBed, x, y, z));
                                if (_world.IsAllowSmooth)
                                    DrawModelAwareShadows(g, x, y, z, cellRect, emptyCellBed, RenderStyle.Full);
                            }
                            continue;
                        }

                        string bareId = entry.Id;
                        int namespaceSeparator = bareId.IndexOf(':');
                        if (namespaceSeparator >= 0)
                            bareId = bareId.Substring(namespaceSeparator + 1);
                        if (bareId.EndsWith("_door", StringComparison.Ordinal))
                        {
                            DrawDoorHalf(g, entry, cellRect, z, upperHalf: false,
                                GetBlockTintColor(entry, x, y, z));
                            if (_world.IsAllowSmooth)
                                DrawModelAwareShadows(g, x, y, z, cellRect, entry, RenderStyle.Door);
                            continue;
                        }

                        if (IsBedBlockId(entry.Id))
                        {
                            DrawBedTexture(g, entry, GetState(entry, "part") ?? "foot",
                                GetState(entry, "facing") ?? "north", cellRect, z,
                                GetBlockTintColor(entry, x, y, z));
                            if (_world.IsAllowSmooth)
                                DrawModelAwareShadows(g, x, y, z, cellRect, entry, RenderStyle.Full);
                            continue;
                        }

                        RenderStyle style;
                        Color blockTint;
                        if (ColorBlockParser.IsColorBlock(entry.Id))
                        {
                            ColorBlockParser.TryParse(entry.Id, entry.State, out ColorBlockData colorData);
                            style = colorData?.Style ?? RenderStyle.Full;
                            blockTint = Color.White;
                        }
                        else
                        {
                            style = _registry?.GetRenderStyle(entry.Id) ?? RenderStyle.Full;
                            blockTint = GetBlockTintColor(entry, x, y, z);
                        }
                        DrawBlock(g, entry, style, cellRect, z, blockTint, x, y);
                        if (_world.IsAllowSmooth)
                            DrawModelAwareShadows(g, x, y, z, cellRect, entry, style);
                    }


                    // 离开格子上下文：空气网格、粒子等不再套用角亮度
                    _lightCellX = -1;
                    _lightCellY = -1;

                    int gridLayer = SelectedEditLayer;
                    if (pass != WorldDrawPass.Dynamic && _bakeSingleLayer < 0 && _isEditing &&
                        !isDoorUpperHalf && !isBedPlaceholder &&
                        (gridLayer >= 0
                            ? IsLayerAirAt(gridLayer, x, y)
                            : IsAllAirAt(x, y)))
                        DrawAirCell(g, cellRect,
                            gridLayer >= 0 ? Math.Clamp(GetLayerFadeAlpha(gridLayer), 0f, 1f) : 1f);

                }
            }

            // 悬停反馈只有四角标记，由调用方在粒子之后绘制（保证四角盖在粒子上）
        }

        /// <summary>
        /// 楼梯"台阶面"的暗面亮度：用下一层的亮度模拟竖直踏步面，
        /// 未开启平滑光照时再压到 78%。正面楼梯的半个方块与缺角楼梯的角共用这一套。
        /// </summary>
        private float GetStairShadedBrightness(int z)
        {
            float normalBrightness = _textures.GetBrightnessFactor(z);
            float behindBrightness = z > 0
                ? _textures.GetBrightnessFactor(z - 1)
                : normalBrightness * 0.78f;
            float layerShadedBrightness = normalBrightness +
                (behindBrightness - normalBrightness) * 0.9f;
            return _world.IsAllowSmooth ? layerShadedBrightness * 0.78f : layerShadedBrightness;
        }

        private void DrawBlock(
            IRenderContext g, BlockEntry entry, RenderStyle style, Rectangle cell, int z,
            Color tintColor, int x, int y)
        {
            DrawBlockCore(g, entry, style, cell, z, tintColor, x, y);

            if (entry == null || !GlintTexture.HasGlint(entry.State))
                return;
            TextureHandle glint = EnsureGlintTexture();
            if (glint == null)
                return;
            try
            {
                g.DrawGlintOverlay(cell, glint, (float)_renderTimeSeconds);
            }
            catch (Exception)
            {
            }
        }

        private TextureHandle EnsureGlintTexture()
        {
            if (_textures == null)
                return null;
            if (_glintTexture != null &&
                ReferenceEquals(_glintTextureOwner, _textures) &&
                _glintTexture.Bitmap != null)
                return _glintTexture;

            try { _glintTexture?.Dispose(); } catch (Exception) { }
            _glintTexture = null;
            _glintTextureOwner = _textures;

            Bitmap bitmap = GlintTexture.Load(_textures);
            if (bitmap == null)
            {
                if (!_glintMissingLogged)
                {
                    _glintMissingLogged = true;
                    Logger.Info("Render", "Glint texture missing; glint overlay skipped.");
                }
                return null;
            }
            _glintTexture = new TextureHandle(bitmap);
            return _glintTexture;
        }

        private void DrawBlockCore(
            IRenderContext g, BlockEntry entry, RenderStyle style, Rectangle cell, int z,
            Color tintColor, int x, int y)
        {
            if (ColorBlockParser.IsColorBlock(entry?.Id))
            {
                ColorBlockParser.TryParse(entry.Id, entry.State, out ColorBlockData colorData);
                DrawColorBlock(g, entry, colorData, style, cell, z);
                return;
            }

            // 配置了 TextureCrops 的方块（末地烛/闪电杆/锁链等）直接按裁剪片段拼正视图；
            // 阴影仍由调用方按 RenderStyle 统一画（与普通方块一致，不在这里重复画）
            if (TryDrawTextureCrops(g, entry, cell, z, tintColor))
                return;

            if (TryDrawTorch(g, entry, cell, z, tintColor))
            {
                // 光照开启时发光效果由光照图本身体现，再叠一圈方框反而像"没接入光照"
                if (!LightingActive && _registry != null && _registry.IsLit(entry))
                    DrawGlowOverlay(g, cell);
                return;
            }

            if (TryDrawEnchantingTable(g, entry, cell, z, tintColor))
            {
                if (_world.IsAllowSmooth)
                    DrawModelAwareShadows(g, x, y, z, cell, entry, RenderStyle.BottomHalf);
                return;
            }

            if (TryDrawLantern(g, entry, cell, z, tintColor))
            {
                if (_world.IsAllowSmooth)
                    DrawModelAwareShadows(g, x, y, z, cell, entry, RenderStyle.ThinPillar);
                return;
            }

            if (TryDrawFence(g, entry, cell, x, y, z, tintColor))
            {
                if (_world.IsAllowSmooth)
                    DrawModelAwareShadows(g, x, y, z, cell, entry, RenderStyle.Fence);
                return;
            }

            if (TryDrawGlassPane(g, entry, cell, x, y, z, tintColor))
            {
                if (_world.IsAllowSmooth)
                    DrawModelAwareShadows(g, x, y, z, cell, entry, RenderStyle.Full);
                return;
            }

            bool isCampfire = IsCampfireBlock(entry?.Id);
            bool reverseCampfireFacing = isCampfire &&
                _registry?.IsCampfireReverseFacing(entry) == true;
            AnimationData campfireAnimation = null;
            TextureHandle campfireFlame = null;
            TextureHandle campfireLog = null;
            if (isCampfire && TryGetOverlayTexture(entry,
                    out campfireAnimation, out campfireFlame))
            {
                if (!reverseCampfireFacing &&
                    !string.IsNullOrWhiteSpace(campfireAnimation.UnderlayTexture))
                {
                    campfireLog = GetAnimationFrameTexture(
                        campfireAnimation, campfireAnimation.UnderlayTexture,
                        campfireAnimation.UnderlayFrames);
                }

                DrawCampfireFlame(g, campfireFlame, cell, z,
                    GetOverlayOpacity(campfireAnimation), tintColor);
                if (!reverseCampfireFacing)
                    DrawCampfireLogUnderlay(g, campfireLog, cell, z, tintColor);
            }

            // 未点燃 + 朝 south（Normal 分支）：拼合底座中间缺一条横木（点燃时由柴堆底层补）
            if (isCampfire && !reverseCampfireFacing && _registry?.IsLit(entry) != true)
                DrawUnlitCampfireFill(g, cell, z, tintColor);

            TextureHandle bmp = isCampfire
                ? GetCampfireBaseTexture(reverseCampfireFacing)
                : (ResolveConnectorTexture(entry, x, y, z, z) ?? ResolveTexture(entry));
            if (_registry?.ShouldRotateAxisTexture(entry) == true)
            {
                string rotationKey = entry.Id;
                bool refreshAnimatedRotation = false;
                if (_world.IsAllowAnimation &&
                    _registry.TryGetAnimation(entry.Id, out AnimationData animation) &&
                    ShouldAnimateTexture(entry, _registry.ResolveSpecialTexture(entry), animation))
                {
                    rotationKey += "|animated";
                    refreshAnimatedRotation = true;
                }
                bmp = _textures.GetRotated90(rotationKey, bmp, refreshAnimatedRotation);
            }

            if (isCampfire || IsStonecutterBlock(entry.Id) ||
                UsesNativeSizePlantTexture(entry.Id, style))
            {
                // 切石机按正视图铺满整格：静态机身占底部约半砖高度，锯片动画在上方。
                DrawTile(g, bmp, cell, z, tintColor: tintColor);
            }
            else if (TryDrawFullFaceOverlay(g, entry, cell, z, tintColor))
            {
                // 发光地衣 / 幽匿网络：整格铺满，已画过
            }
            else DrawStyledTile(g, entry, style, cell, z, bmp, tintColor);

            if (!isCampfire && TryGetOverlayTexture(entry, out AnimationData overlayAnimation,
                    out TextureHandle overlayTexture))
            {
                DrawBlockOverlay(g, entry.Id, overlayTexture, style, cell, z,
                    GetOverlayOpacity(overlayAnimation), tintColor);
            }

            if (!LightingActive && _registry != null && _registry.IsLit(entry))
                DrawGlowOverlay(g, cell);
        }

        private void DrawColorBlock(IRenderContext g, BlockEntry entry, ColorBlockData data,
            RenderStyle style, Rectangle cell, int z)
        {
            if (data == null) return;
            TextureHandle bmp = GetSolidColorTexture(data.Color);
            if (bmp == null) return;

            RenderStyle effectiveStyle = data.Style;
            BlockEntry renderEntry = data.RenderEntry ?? entry;
            Color tint = Color.White;
            float previousFloor = _colorLightFloor;
            int previousAlphaOverride = _colorBlockAlphaOverride;
            _colorLightFloor = Math.Clamp(data.Brightness, 0, LightingEngine.MaxLevel) / 15f;
            _colorBlockAlphaOverride = data.IsTransparent ? 128 : 255;
            try
            {
                if (UsesNativeSizePlantTexture(entry?.Id, effectiveStyle) ||
                    effectiveStyle == RenderStyle.Door)
                {
                    DrawTile(g, bmp, cell, z, tintColor: tint);
                }
                else
                {
                    DrawStyledTile(g, renderEntry, effectiveStyle, cell, z, bmp, tint);
                }
            }
            finally
            {
                _colorLightFloor = previousFloor;
                _colorBlockAlphaOverride = previousAlphaOverride;
            }
        }

        private TextureHandle GetSolidColorTexture(Color color)
        {
            int key = color.ToArgb();
            if (_solidColorTextures.TryGetValue(key, out TextureHandle cached) && cached?.Bitmap != null)
                return cached;

            var bitmap = new Bitmap(16, 16, PixelFormat.Format32bppArgb);
            using (var graphics = Graphics.FromImage(bitmap))
                graphics.Clear(color);
            var created = new TextureHandle(bitmap);
            _solidColorTextures[key] = created;
            return created;
        }

        private void DrawStyledTile(IRenderContext g, BlockEntry entry, RenderStyle style,
            Rectangle cell, int z, TextureHandle bmp, Color tintColor)
        {
switch (style)
        {
            case RenderStyle.Full:
                DrawTile(g, bmp, cell, z, tintColor: tintColor);
                break;

            case RenderStyle.BottomHalf:
                {
                    string type = GetState(entry, "type");
                    string half = GetState(entry, "half");
                    if (type == "double")
                    {
                        DrawTile(g, bmp, cell, z, tintColor: tintColor);
                        break;
                    }
                    bool isTop = type == "top" || half == "top";
                    int sourceHalf = Math.Max(1, bmp.Height / 2);
                    var source = isTop
                        ? new Rectangle(0, 0, bmp.Width, sourceHalf)
                        : new Rectangle(0, bmp.Height - sourceHalf, bmp.Width, sourceHalf);
                    var destination = isTop
                        ? new Rectangle(cell.X, cell.Y, cell.Width, cell.Height / 2)
                        : new Rectangle(cell.X, cell.Y + cell.Height / 2, cell.Width, cell.Height / 2);
                    DrawTileRegion(g, bmp, destination, source, z, tintColor: tintColor);
                }
                break;

            case RenderStyle.Stair:
                {
                    if (cell.Width < 2 || cell.Height < 2 || bmp.Width < 2 || bmp.Height < 2)
                    {
                        DrawTile(g, bmp, cell, z, tintColor: tintColor);
                        break;
                    }

                    bool isTop = GetState(entry, "half") == "top";
                    string facing = GetState(entry, "facing");

                    // 内转角：整格 + 压暗一个角。
                    // 外转角：几何沿用"侧面朝向"的楼梯，再只在台阶那 1/4 格上压暗。
                    string shape = GetState(entry, "shape");
                    bool innerCorner = shape == "inner_left" || shape == "inner_right";
                    bool outerCorner = shape == "outer_left" || shape == "outer_right";
                    if (innerCorner)
                    {
                        DrawTile(g, bmp, cell, z, tintColor: tintColor);

                        int quadWidth = cell.Width / 2;
                        int quadHeight = cell.Height / 2;
                        bool notchOnLeft = shape == "inner_left";
                        var notch = new Rectangle(
                            notchOnLeft ? cell.X : cell.X + cell.Width - quadWidth,
                            isTop ? cell.Y + cell.Height - quadHeight : cell.Y,
                            quadWidth,
                            quadHeight);

                        DrawTileRegionClipped(g, bmp, cell,
                            new Rectangle(0, 0, bmp.Width, bmp.Height), z,
                            notch, GetStairShadedBrightness(z), tintColor);
                        break;
                    }

                    if (outerCorner)
                    {
                        // 左右决定台阶在哪一侧，几何与 east/west 朝向完全一致。
                        facing = shape == "outer_left" ? "west" : "east";
                        // 仅当这是独立状态时才会走到这里；后续侧面分支会顺带画出 1/4 台阶
                    }


                    // The renderer's front is South; a North-facing stair shows its full back plank.
                    if (facing == "north")
                    {
                        DrawTile(g, bmp, cell, z, tintColor: tintColor);
                        break;
                    }

                    if (facing == "south")
                    {
                        int frontUpperHeight = Math.Max(1, cell.Height / 2);
                        int frontLowerHeight = cell.Height - frontUpperHeight;
                        var upperHalf = new Rectangle(cell.X, cell.Y, cell.Width, frontUpperHeight);
                        var lowerHalf = new Rectangle(cell.X, cell.Y + frontUpperHeight,
                            cell.Width, frontLowerHeight);
                        Rectangle shadedHalf = isTop ? lowerHalf : upperHalf;
                        Rectangle normalHalf = isTop ? upperHalf : lowerHalf;
                        float normalBrightness = _textures.GetBrightnessFactor(z);
                        float shadedBrightness = GetStairShadedBrightness(z);
                        var fullTexture = new Rectangle(0, 0, bmp.Width, bmp.Height);

                        DrawTileRegionClipped(g, bmp, cell, fullTexture, z,
                            normalHalf, normalBrightness, tintColor);
                        DrawTileRegionClipped(g, bmp, cell, fullTexture, z,
                            shadedHalf, shadedBrightness, tintColor);

                        break;
                    }

                    bool stepOnLeft = facing == "west";
                    int leftSourceWidth = Math.Max(1, bmp.Width / 2);
                    int rightSourceWidth = bmp.Width - leftSourceWidth;
                    int rightSourceX = leftSourceWidth;
                    int halfHeight = Math.Max(1, bmp.Height / 2);
                    int left = stepOnLeft ? 0 : rightSourceX;
                    int right = stepOnLeft ? rightSourceX : 0;
                    int leftDestinationWidth = cell.Width / 2;
                    int rightDestinationWidth = cell.Width - leftDestinationWidth;
                    int destinationStepWidth = stepOnLeft
                        ? leftDestinationWidth
                        : rightDestinationWidth;
                    int upperHeight = Math.Max(1, cell.Height / 2);
                    int lowerHeight = cell.Height - upperHeight;
                    int stepX = cell.X + (stepOnLeft ? 0 : leftDestinationWidth);
                    int lowerStepSourceWidth = stepOnLeft ? rightSourceWidth : leftSourceWidth;
                    int upperStepSourceWidth = stepOnLeft ? leftSourceWidth : rightSourceWidth;
                    if (isTop)
                    {
                        var top = new Rectangle(cell.X, cell.Y, cell.Width, upperHeight);
                        DrawTileRegion(g, bmp, top,
                            new Rectangle(0, 0, bmp.Width, halfHeight), z,
                            tintColor: tintColor);
                        var lowerStep = new Rectangle(stepX, cell.Y + upperHeight,
                            destinationStepWidth, lowerHeight);
                        DrawTileRegion(g, bmp, lowerStep,
                            new Rectangle(right, halfHeight, lowerStepSourceWidth,
                                bmp.Height - halfHeight), z, tintColor: tintColor);

                        if (outerCorner)
                            DrawTileRegionClipped(g, bmp, cell,
                                new Rectangle(0, 0, bmp.Width, bmp.Height), z,
                                lowerStep, GetStairShadedBrightness(z), tintColor);
                    }
                    else
                    {
                        var bottom = new Rectangle(cell.X, cell.Y + upperHeight,
                            cell.Width, lowerHeight);
                        DrawTileRegion(g, bmp, bottom,
                            new Rectangle(0, bmp.Height - halfHeight, bmp.Width, halfHeight), z,
                            tintColor: tintColor);
                        var upperStep = new Rectangle(stepX, cell.Y,
                            destinationStepWidth, upperHeight);
                        DrawTileRegion(g, bmp, upperStep,
                            new Rectangle(left, 0, upperStepSourceWidth, halfHeight), z,
                            tintColor: tintColor);

                        if (outerCorner)
                            DrawTileRegionClipped(g, bmp, cell,
                                new Rectangle(0, 0, bmp.Width, bmp.Height), z,
                                upperStep, GetStairShadedBrightness(z), tintColor);
                    }
                }
                break;

            case RenderStyle.ThinPillar:
                {
                    int w = cell.Width / 4;
                    var r = new Rectangle(cell.X + (cell.Width - w) / 2, cell.Y, w, cell.Height);
                    DrawTileCroppedToCell(g, bmp, cell, r, z, tintColor: tintColor);
                }
                break;

            case RenderStyle.SmallObject:
                {
                    int w = cell.Width / 2;
                    int h = cell.Height / 2;
                    var r = new Rectangle(cell.X + (cell.Width - w) / 2,
                                        cell.Y + (cell.Height - h) / 2,
                                        w, h);
                    DrawTileCroppedToCell(g, bmp, cell, r, z, tintColor: tintColor);
                }
                break;

            case RenderStyle.Flat:
                {
                    int h = cell.Height / 8;
                    var r = new Rectangle(cell.X, cell.Y + cell.Height - h, cell.Width, h);
                    DrawTileCroppedToCell(g, bmp, cell, r, z, tintColor: tintColor);
                }
                break;

            case RenderStyle.Liquid:
                // 液体：整格半透明
                DrawTile(g, bmp, cell, z, alphaOverride: 180, tintColor: tintColor);
                break;

            case RenderStyle.Attached:
                {
                    int w = cell.Width / 2;
                    var r = new Rectangle(cell.X + cell.Width / 2, cell.Y, w, cell.Height);
                    DrawTileCroppedToCell(g, bmp, cell, r, z, tintColor: tintColor);
                }
                break;

            case RenderStyle.Carpet:
                {
                    int h = cell.Height / 8;
                    var r = new Rectangle(cell.X, cell.Y + cell.Height - h, cell.Width, h);
                    DrawTileCroppedToCell(g, bmp, cell, r, z, tintColor: tintColor);
                }
                break;

            case RenderStyle.Door:
                DrawDoorHalf(g, entry, cell, z, upperHalf: false, tintColor);
                break;

            case RenderStyle.Trapdoor:
                DrawTrapdoor(g, entry, cell, z, bmp, tintColor: tintColor);
                break;

            case RenderStyle.Bed:
                DrawTile(g, bmp, cell, z, tintColor: tintColor);
                break;

            case RenderStyle.Fence:
                {
                    int w = cell.Width / 6;
                    var r = new Rectangle(cell.X + (cell.Width - w) / 2, cell.Y, w, cell.Height);
                    DrawTileCroppedToCell(g, bmp, cell, r, z, tintColor: tintColor);
                }
                break;

            case RenderStyle.FenceGate:
                {
                    int h = cell.Height / 2;
                    var r = new Rectangle(cell.X, cell.Y + cell.Height - h, cell.Width, h);
                    DrawTileCroppedToCell(g, bmp, cell, r, z, tintColor: tintColor);
                }
                break;

            default:
                {
                    int w = cell.Width * 4 / 5;
                    int h = cell.Height * 4 / 5;
                    var r = new Rectangle(cell.X + (cell.Width - w) / 2,
                                        cell.Y + (cell.Height - h) / 2,
                                        w, h);
                    DrawTileCroppedToCell(g, bmp, cell, r, z, tintColor: tintColor);
                }
                break;
        }
        }

        private void DrawCampfireFlame(
            IRenderContext g, TextureHandle texture, Rectangle cell, int z, float opacity,
            Color tintColor)
        {
            if (texture == null || opacity <= 0f)
                return;

            int alpha = Math.Clamp((int)Math.Round(opacity * 255f), 0, 255);
            DrawTile(g, texture, cell, z, alpha, tintColor);
        }

        private void DrawCampfireLogUnderlay(
            IRenderContext g, TextureHandle texture, Rectangle cell, int z, Color tintColor,
            int leftBleedPixels = 0, int verticalOffsetPixels = 0)
        {
            if (texture == null)
                return;

            int woodOffsetX = 0;
            // 不再额外下移 1 个贴图像素：拼合底座的横木段已经在第 9..12 行，
            // 点亮时的柴堆底层必须与它重合，否则动/静态篝火会错开一格像素。
            int woodOffsetY = verticalOffsetPixels;
            int SourceX(int pixel) => texture.Width * pixel / 16;
            int SourceY(int pixel) => texture.Height * pixel / 16;
            int DestinationX(int pixel) => cell.X + cell.Width * pixel / 16 + woodOffsetX;
            int DestinationY(int pixel) => cell.Y + cell.Height * pixel / 16 + woodOffsetY;

            int sourceTop = SourceY(0);
            int sourceBottom = SourceY(4);
            int destinationTop = DestinationY(9);
            int destinationBottom = destinationTop + sourceBottom - sourceTop;
            int capTop = DestinationY(12);
            int visibleHeight = Math.Clamp(capTop - destinationTop, 0,
                destinationBottom - destinationTop);
            int sourceVisibleBottom = sourceTop + visibleHeight;

            DrawTileRegion(g, texture,
                Rectangle.FromLTRB(
                    DestinationX(3) - leftBleedPixels, destinationTop,
                    DestinationX(13), destinationTop + visibleHeight),
                Rectangle.FromLTRB(
                    SourceX(3), sourceTop,
                    SourceX(13), sourceVisibleBottom), z, tintColor: tintColor);
            DrawTileRegion(g, texture,
                Rectangle.FromLTRB(
                    DestinationX(5), destinationTop + visibleHeight,
                    DestinationX(11), destinationBottom),
                Rectangle.FromLTRB(
                    SourceX(5), sourceVisibleBottom,
                    SourceX(11), sourceBottom), z, tintColor: tintColor);
        }

        /// <summary>篝火底座使用的拼合模型 ID（配置在 CompositeModels.json）。</summary>
        private const string CampfireCompositeModel = "minecraft:campfire_log";
        private const string CampfireFillTexture = "minecraft:campfire_log_fill";

        /// <summary>篝火底座：由 CompositeModels.json 配置的通用拼合模型生成。</summary>
        private TextureHandle GetCampfireBaseTexture(bool reverseFacing)
            => _textures.GetCompositeTexture(CampfireCompositeModel, reverseFacing);

        /// <summary>
        /// 未点燃的篝火：拼合底座在朝 south 朝向时中间缺一条横木（点燃时由柴堆底层的动画贴图补）。
        /// 用外部剪好的 campfire_log_fill 补上。
        /// 位置必须与底座两端横木段完全一致：第 9..12 行、第 3..13 列（16 格坐标）。
        /// 两端 4x4 的截面木纹要整块露出，所以按 16 格缩放整块画，不做任何截断。
        /// </summary>
        private void DrawUnlitCampfireFill(IRenderContext g, Rectangle cell, int z, Color tintColor)
        {
            if (_textures?.HasTexture(CampfireFillTexture) != true) return;
            TextureHandle texture = _textures.Get(CampfireFillTexture);
            if (texture == null) return;

            int DestinationX(int pixel) => cell.X + cell.Width * pixel / 16;
            int DestinationY(int pixel) => cell.Y + cell.Height * pixel / 16;
            int SourceX(int pixel) => texture.Width * pixel / 16;
            int SourceY(int pixel) => texture.Height * pixel / 16;

            DrawTileRegion(g, texture,
                Rectangle.FromLTRB(
                    DestinationX(3), DestinationY(9),
                    DestinationX(13), DestinationY(13)),
                Rectangle.FromLTRB(
                    SourceX(3), SourceY(0),
                    SourceX(13), SourceY(4)),
                z, tintColor: tintColor);
        }

        /// <summary>
        /// 玻璃板渲染（俯视）：
        ///   左右都不连 → 只画 *_pane_top（本身就是一根竖条，按原比例，不拉伸）。
        ///   只连左 → 画对应颜色的完整玻璃左半块，源右边缘多取 1px
        ///   只连右 → 镜像，源左边缘多取 1px
        ///   左右都连 → 画整块玻璃。
        /// 贴图来源复用玻璃的连接纹理逻辑（开启 UseConnectedTextures 时用 _conn 或 ctm 消边图）。
        /// </summary>
        private bool TryDrawGlassPane(IRenderContext g, BlockEntry entry, Rectangle cell,
            int x, int y, int z, Color tintColor)
        {
            if (_registry?.TryGetConnectorKind(entry.Id, out ConnectorKind kind) != true ||
                kind != ConnectorKind.GlassPane)
                return false;

            int mask = ConnectorMask.ComputeFourWayMask(_world, x, y, z, z, entry.Id,
                id => string.Equals(id, entry.Id, StringComparison.OrdinalIgnoreCase) || IsSolidBlockId(id));

            bool west = (mask & ConnectorStateSet.West) != 0;
            bool east = (mask & ConnectorStateSet.East) != 0;

            Rectangle Dest(int x0, int y0, int x1, int y1) => Rectangle.FromLTRB(
                cell.X + cell.Width * x0 / 16, cell.Y + cell.Height * y0 / 16,
                cell.X + cell.Width * x1 / 16, cell.Y + cell.Height * y1 / 16);

            Rectangle Src(TextureHandle t, int x0, int y0, int x1, int y1) => Rectangle.FromLTRB(
                t.Width * x0 / 16, t.Height * y0 / 16,
                t.Width * x1 / 16, t.Height * y1 / 16);

            TextureHandle top = _textures.HasTexture(entry.Id + "_top")
                ? _textures.Get(entry.Id + "_top")
                : null;

            if (!west && !east)
            {
                if (top?.Bitmap == null) return false;

                // 整张贴图按 1:1 铺满格子：贴图本身中间只有一根竖条，看起来就像一根棍子
                DrawTileRegion(g, top, Dest(0, 0, 16, 16), Src(top, 0, 0, 16, 16), z, tintColor: tintColor);
                    DrawPaneJunctionShadow(g, cell, x, y, z);
                return true;
            }

            TextureHandle glass = ResolvePaneGlassTexture(entry, mask, x, y, z);
            if (glass?.Bitmap == null) return false;

            if (west && east)
            {
                DrawTileRegion(g, glass, Dest(0, 0, 16, 16), Src(glass, 0, 0, 16, 16), z, tintColor: tintColor);
            }
            else if (west)
            {
                DrawTileRegion(g, glass, Dest(0, 0, 8, 16), Src(glass, 0, 0, 9, 16), z, tintColor: tintColor);
            }
            else
            {
                DrawTileRegion(g, glass, Dest(8, 0, 16, 16), Src(glass, 7, 0, 16, 16), z, tintColor: tintColor);
            }

            DrawPaneJunctionShadow(g, cell, x, y, z);

            return true;
        }

        /// <summary>
        /// 附魔台：原版模型是 16x12x16 的矮桌，正面 UV 取 enchanting_table_side 的第 4..16 行，
        /// 直接把侧面整张铺满格子会让它顶到格子顶端，红布位置整体上移，看起来不对劲。
        /// </summary>
        private bool TryDrawEnchantingTable(IRenderContext g, BlockEntry entry, Rectangle cell,
            int z, Color tintColor)
        {
            if (entry?.Id == null) return false;
            int colon = entry.Id.IndexOf(':');
            string bare = colon >= 0 ? entry.Id.Substring(colon + 1) : entry.Id;
            if (bare != "enchanting_table") return false;

            TextureHandle texture = _textures.Get("minecraft:enchanting_table_side");
            if (texture?.Bitmap == null) texture = ResolveTexture(entry);
            if (texture?.Bitmap == null) return false;

            int top = cell.Y + cell.Height * 4 / 16;

            DrawTileRegion(g, texture,
                Rectangle.FromLTRB(cell.X, top, cell.Right, cell.Bottom),
                Rectangle.FromLTRB(0, texture.Height * 4 / 16, texture.Width, texture.Height),
                z, tintColor: tintColor);

            return true;
        }

        /// <summary>灯笼（含灵魂灯笼及 4 种铜灯笼）：接受带命名空间的 id。</summary>
        private static bool IsLanternId(string id)
        {
            if (string.IsNullOrEmpty(id)) return false;
            int colon = id.IndexOf(':');
            string bareId = colon >= 0 ? id.Substring(colon + 1) : id;
            return bareId == "lantern" || bareId == "soul_lantern" ||
                   bareId == "copper_lantern" ||
                   bareId.EndsWith("_copper_lantern", StringComparison.Ordinal);
        }

        /// <summary>
        /// 灯笼贴图是 16x48 的 3 帧动画图集，直接铺满格子会被压扁成一块糊图，
        /// 这里按原版 template_lantern 的 UV 拼出正视图：灯身（5x7）、灯帽（4x2）。
        /// </summary>
        private bool TryDrawLantern(IRenderContext g, BlockEntry entry, Rectangle cell, int z,
            Color tintColor)
        {
            if (entry?.Id == null || !IsLanternId(entry.Id)) return false;

            TextureHandle texture = null;
            if (_registry != null &&
                _registry.TryGetAnimation(entry.Id, out AnimationData animation))
            {
                texture = GetAnimationFrameTexture(animation);
            }
            texture ??= ResolveTexture(entry);
            if (texture?.Bitmap == null) return false;

            Rectangle Dest(int x0, int y0, int x1, int y1) => Rectangle.FromLTRB(
                cell.X + cell.Width * x0 / 16, cell.Y + cell.Height * y0 / 16,
                cell.X + cell.Width * x1 / 16, cell.Y + cell.Height * y1 / 16);

            Rectangle Src(int x0, int y0, int x1, int y1) => Rectangle.FromLTRB(
                texture.Width * x0 / 16, texture.Height * y0 / 16,
                texture.Width * x1 / 16, texture.Height * y1 / 16);

            // 灯身：模型 y 0..7、x 5..11，侧面 UV [0,2]-[6,9]
            DrawTileRegion(g, texture, Dest(5, 9, 11, 16), Src(0, 2, 6, 9),
                z, tintColor: tintColor);
            // 灯帽：模型 y 7..9、x 6..10，UV [1,0]-[5,2]
            DrawTileRegion(g, texture, Dest(6, 7, 10, 9), Src(1, 0, 5, 2),
                z, tintColor: tintColor);

            return true;
        }

        /// <summary>
        /// 把 16 格标准坐标系（0..16，左上原点，y 向下）里的矩形按比例换算到
        /// <paramref name="bounds"/> 上的真实像素矩形。
        ///
        /// 裁剪表里的坐标一律按 16×16 标准比例书写，裁剪时再按目标的真实大小算：
        /// 贴图边长约定是 16 的整数倍（16/32/64/128…），所以一格 = 边长/16 像素，
        /// 换算结果是整数，原版 16×16 与高清包 64×64 共用同一份配置；格子一侧同理按 cell 的宽高算。
        /// </summary>
        private static Rectangle ScaleCropRect(Rectangle bounds, float x0, float y0,
            float x1, float y1)
        {
            double unitX = bounds.Width / 16.0;
            double unitY = bounds.Height / 16.0;
            return Rectangle.FromLTRB(
                bounds.X + (int)Math.Round(x0 * unitX),
                bounds.Y + (int)Math.Round(y0 * unitY),
                bounds.X + (int)Math.Round(x1 * unitX),
                bounds.Y + (int)Math.Round(y1 * unitY));
        }

        /// <summary>
        /// 按 RenderRules.json 的 TextureCrops 把贴图的若干区域拼成正视图。
        /// 用于贴图是"原版模型 UV 图集"而不是单张正面图的方块（末地烛、闪电杆、锁链）：
        /// Dest / Src 都是 16 格比例坐标（左上原点、y 向下），Rotate 把源图顺时针旋转再画。
        /// 状态相关（如末地烛 facing 六向）由 BlockRegistry.TryGetTextureCrops 按状态取值。
        /// </summary>
        private bool TryDrawTextureCrops(IRenderContext g, BlockEntry entry, Rectangle cell,
            int z, Color tintColor)
        {
            if (entry?.Id == null || _registry == null) return false;

            if (!_registry.TryGetTextureCrops(entry.Id, GetState(entry, "facing"),
                    out List<TextureCropPiece> pieces) || pieces == null || pieces.Count == 0)
                return false;

            TextureHandle texture = ResolveTexture(entry);
            if (texture?.Bitmap == null) return false;

            bool drew = false;
            foreach (TextureCropPiece piece in pieces)
            {
                Rectangle dest = ScaleCropRect(cell, piece.DestX0, piece.DestY0,
                    piece.DestX1, piece.DestY1);
                if (dest.Width <= 0 || dest.Height <= 0) continue;

                TextureHandle source = piece.Rotate == 0
                    ? texture
                    : GetRotatedTexture(texture, piece.Rotate, entry.Id);
                if (source?.Bitmap == null) source = texture;

                Rectangle src = MapCropSourceRect(texture, piece);
                if (src.Width <= 0 || src.Height <= 0) continue;

                DrawTileRegion(g, source, dest, src, z, tintColor: tintColor);
                drew = true;
            }

            return drew;
        }

        /// <summary>
        /// 把裁剪片段的 Src（16 格比例坐标）换算成"旋转后贴图"上的像素矩形：
        /// 先按贴图真实尺寸做比例换算，再映射到旋转后的坐标系。
        /// 顺时针 90°：(x,y) → (H-y, x)；180°：(W-x, H-y)；270°：(y, W-x)（右/下边界）。
        /// </summary>
        private static Rectangle MapCropSourceRect(TextureHandle texture, TextureCropPiece piece)
        {
            int w = texture.Width, h = texture.Height;
            if (w <= 0 || h <= 0) return Rectangle.Empty;

            Rectangle scaled = ScaleCropRect(new Rectangle(0, 0, w, h),
                piece.SrcX0, piece.SrcY0, piece.SrcX1, piece.SrcY1);
            int sx0 = Math.Clamp(scaled.Left, 0, w);
            int sy0 = Math.Clamp(scaled.Top, 0, h);
            int sx1 = Math.Clamp(scaled.Right, 0, w);
            int sy1 = Math.Clamp(scaled.Bottom, 0, h);
            if (sx1 <= sx0 || sy1 <= sy0) return Rectangle.Empty;

            switch (((piece.Rotate % 360) + 360) % 360)
            {
                case 90: return Rectangle.FromLTRB(h - sy1, sx0, h - sy0, sx1);
                case 180: return Rectangle.FromLTRB(w - sx1, h - sy1, w - sx0, h - sy0);
                case 270: return Rectangle.FromLTRB(sy0, w - sx1, sy1, w - sx0);
                default: return Rectangle.FromLTRB(sx0, sy0, sx1, sy1);
            }
        }

        /// <summary>顺时针 90° 倍数的无损旋转副本（正方形贴图，尺寸不变），与门翻转共用缓存。</summary>
        private TextureHandle GetRotatedTexture(TextureHandle source, int degrees, string key)
        {
            int normalized = ((degrees % 360) + 360) % 360;
            if (source?.Bitmap == null || normalized == 0) return source;

            string cacheKey = (key ?? string.Empty) + "|rot" + normalized;
            if (_doorFlipCache.TryGetValue(cacheKey, out TextureHandle cached) && cached.Bitmap != null)
                return cached;

            var rotated = new Bitmap(source.Bitmap.Width, source.Bitmap.Height,
                System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (var gfx = Graphics.FromImage(rotated))
                gfx.DrawImageUnscaled(source.Bitmap, 0, 0);

            rotated.RotateFlip(normalized switch
            {
                90 => RotateFlipType.Rotate90FlipNone,
                180 => RotateFlipType.Rotate180FlipNone,
                270 => RotateFlipType.Rotate270FlipNone,
                _ => RotateFlipType.RotateNoneFlipNone,
            });

            var handle = new TextureHandle(rotated);
            _doorFlipCache[cacheKey] = handle;
            return handle;
        }

        /// <summary>栅栏类方块（判定实现在 <see cref="BlockOcclusion"/>）。</summary>
        private static bool IsFenceLikeId(string id) => BlockOcclusion.IsFenceLike(id);

        private static bool IsBarsId(string id) => BlockOcclusion.IsBars(id);

        /// <summary>
        /// 阴影（AO）环节要忽略的"透空框架"方块：栅栏 / 铁栏 / 玻璃板 / 墙。
        /// （判定实现在 <see cref="BlockOcclusion.IsOpenFrame"/>）。
        /// </summary>
        private static bool IsShadowExemptId(string id) => BlockOcclusion.IsOpenFrame(id);

        /// <summary>
        /// 栅栏渲染（正视图）：
        ///   *_bars（铁栏/铜栏）贴图本身就是一张完整的正视图（中间一根竖栏 + 左右连接段），
        ///   所以和玻璃板一样按连接状态裁切：左右都连画整张，只连一边画到中栏为止，都不连只画中间那根。
        ///   *_fence（木栅栏）原版直接复用木板贴图，按 fence_post / fence_side 的 UV 拼出
        ///   中间的立柱 + 上下两根横杆。
        /// </summary>
        private bool TryDrawFence(IRenderContext g, BlockEntry entry, Rectangle cell,
            int x, int y, int z, Color tintColor)
        {
            if (!IsFenceLikeId(entry?.Id)) return false;

            int mask = ConnectorMask.ComputeFourWayMask(_world, x, y, z, z, entry.Id,
                id => IsFenceLikeId(id) || IsSolidBlockId(id));

            bool west = (mask & ConnectorStateSet.West) != 0;
            bool east = (mask & ConnectorStateSet.East) != 0;

            Rectangle Dest(int x0, int y0, int x1, int y1) => Rectangle.FromLTRB(
                cell.X + cell.Width * x0 / 16, cell.Y + cell.Height * y0 / 16,
                cell.X + cell.Width * x1 / 16, cell.Y + cell.Height * y1 / 16);

            Rectangle Src(TextureHandle t, int x0, int y0, int x1, int y1) => Rectangle.FromLTRB(
                t.Width * x0 / 16, t.Height * y0 / 16,
                t.Width * x1 / 16, t.Height * y1 / 16);

            if (IsBarsId(entry.Id))
            {
                TextureHandle bars = ResolveTexture(entry);
                if (bars?.Bitmap == null) return false;

                int x0 = west ? 0 : 7;
                int x1 = east ? 16 : 9;
                DrawTileRegion(g, bars, Dest(x0, 0, x1, 16), Src(bars, x0, 0, x1, 16),
                    z, tintColor: tintColor);

                DrawPaneJunctionShadow(g, cell, x, y, z);
                return true;
            }

            TextureHandle planks = ResolveFenceTexture(entry);
            if (planks?.Bitmap == null) return false;

            // 上下两根横杆：模型 y 12..15 / 6..9，north 的 UV [7,1,9,4] / [7,7,9,10]
            Rectangle topRail = Src(planks, 7, 1, 9, 4);
            Rectangle lowerRail = Src(planks, 7, 7, 9, 10);
            if (west)
            {
                DrawTileRegion(g, planks, Dest(0, 1, 9, 4), topRail, z, tintColor: tintColor);
                DrawTileRegion(g, planks, Dest(0, 7, 9, 10), lowerRail, z, tintColor: tintColor);
            }
            if (east)
            {
                DrawTileRegion(g, planks, Dest(7, 1, 16, 4), topRail, z, tintColor: tintColor);
                DrawTileRegion(g, planks, Dest(7, 7, 16, 10), lowerRail, z, tintColor: tintColor);
            }

            // 中间立柱压在最上面
            DrawTileRegion(g, planks, Dest(6, 0, 10, 16), Src(planks, 6, 0, 10, 16),
                z, tintColor: tintColor);

            return true;
        }

        /// <summary>
        /// 木栅栏在原版里没有自己的贴图，直接用对应木板。
        /// oak_fence → oak_planks；nether_brick_fence → nether_bricks。
        /// 资源包若提供了专用贴图则优先用它。
        /// </summary>
        private TextureHandle ResolveFenceTexture(BlockEntry entry)
        {
            string id = entry?.Id;
            if (string.IsNullOrEmpty(id)) return null;

            if (_textures.HasTexture(id)) return _textures.Get(id);

            int colon = id.IndexOf(':');
            string ns = colon > 0 ? id.Substring(0, colon) : "minecraft";
            string bare = colon > 0 ? id.Substring(colon + 1) : id;
            string stem = bare.EndsWith("_fence", StringComparison.Ordinal)
                ? bare.Substring(0, bare.Length - "_fence".Length)
                : bare;

            string[] candidates =
            {
                ns + ":" + stem + "_planks",
                ns + ":" + stem + "_bricks",
                ns + ":" + stem + "s",
                ns + ":" + stem,
            };
            foreach (string candidate in candidates)
                if (_textures.HasTexture(candidate)) return _textures.Get(candidate);

            return ResolveTexture(entry);
        }

        /// <summary>与完整方块相连时，在玻璃板一侧画一条暗边（仅开启平滑光照时）。</summary>
        private void DrawPaneJunctionShadow(IRenderContext g, Rectangle cell, int x, int y, int z)
        {
            if (_world?.IsAllowSmooth != true) return;

            int thickness = Math.Max(1, cell.Width / 16);
            Color shade = Color.FromArgb(56, 0, 0, 0);

            if (IsSolidNeighbor(x - 1, y, z))
                g.DrawRect(new Rectangle(cell.X, cell.Y, thickness, cell.Height), shade);
            if (IsSolidNeighbor(x + 1, y, z))
                g.DrawRect(new Rectangle(cell.Right - thickness, cell.Y, thickness, cell.Height), shade);
            if (IsSolidNeighbor(x, y + 1, z))
                g.DrawRect(new Rectangle(cell.X, cell.Y, cell.Width, thickness), shade);
            if (IsSolidNeighbor(x, y - 1, z))
                g.DrawRect(new Rectangle(cell.X, cell.Bottom - thickness, cell.Width, thickness), shade);
        }

        /// <summary>邻居是否是有实体的方块（非空、非占位符、非玻璃板）。</summary>
        private bool IsSolidNeighbor(int x, int y, int z)
        {
            if (_world?.Layers == null || z < 0 || z >= _world.Layers.Length) return false;

            LayerData layer = _world.Layers[z];
            if (layer?.Blocks == null || x < 0 || x >= layer.Blocks.Length) return false;

            BlockEntry[] column = layer.Blocks[x];
            if (column == null || y < 0 || y >= column.Length) return false;

            string id = column[y]?.Id;
            // 同类相连（栅栏挨栅栏、玻璃板挨玻璃板、墙挨墙）是结构连接，不是遮挡，
            // 鍦ㄨ繖閲岀畻"瀹炰綋"浼氬湪鎺ョ紳涓婂帇鍑轰竴鏉￠粦绾裤€?
            return IsSolidBlockId(id) && !IsShadowExemptId(id);
        }

        /// <summary>该方块的 id 是否算"完整方块"（玻璃板要跟它连接并投影）。</summary>
        private bool IsSolidBlockId(string id)
        {
            if (string.IsNullOrEmpty(id)) return false;
            if (id == "EMPTY" || id == "(door)" || id == "(bed)") return false;
            if (ColorBlockParser.IsColorBlock(id)) return false;

            return _registry?.TryGetConnectorKind(id, out ConnectorKind kind) != true
                || kind != ConnectorKind.GlassPane;
        }

        /// <summary>玻璃板取"对应颜色的完整玻璃"贴图；开启连接纹理时用 _conn 或 ctm 消边版本。</summary>
        private TextureHandle ResolvePaneGlassTexture(BlockEntry entry, int mask, int x, int y, int z)
        {
            string bare = entry.Id;
            int sep = bare.IndexOf(':');
            string ns = sep > 0 ? bare.Substring(0, sep) : "minecraft";
            if (sep > 0) bare = bare.Substring(sep + 1);

            string glassId = ns + ":" + bare.Replace("_pane", string.Empty);

            if (_world?.UseConnectedTextures == true)
            {
                int index = ConnectorStateSet.IndexOf(mask & 0x0F);
                if (index >= 0)
                {
                    TextureHandle ct = ConnectorTextureCache.GetTexture(glassId, "ctm_" + index);
                    if (ct?.Bitmap != null) return ct;
                }
            }

            return _textures.HasTexture(glassId) ? _textures.Get(glassId) : null;
        }
        private static bool IsCampfireBlock(string id)
        {
            if (string.IsNullOrEmpty(id))
                return false;

            int separator = id.IndexOf(':');
            string bareId = separator >= 0 ? id.Substring(separator + 1) : id;
            return bareId == "campfire" || bareId == "soul_campfire";
        }

        private static bool IsStonecutterBlock(string id)
        {
            if (string.IsNullOrEmpty(id))
                return false;

            int separator = id.IndexOf(':');
            string bareId = separator >= 0 ? id.Substring(separator + 1) : id;
            return bareId == "stonecutter";
        }

        /// <summary>所有以火把方式渲染的方块（含贴墙变体）。</summary>
        private static bool IsTorchBareId(ReadOnlySpan<char> bareId)
        {
            return bareId.SequenceEqual("torch".AsSpan()) ||
                   bareId.SequenceEqual("wall_torch".AsSpan()) ||
                   bareId.SequenceEqual("soul_torch".AsSpan()) ||
                   bareId.SequenceEqual("soul_wall_torch".AsSpan()) ||
                   bareId.SequenceEqual("redstone_torch".AsSpan()) ||
                   bareId.SequenceEqual("redstone_wall_torch".AsSpan()) ||
                   bareId.SequenceEqual("copper_torch".AsSpan()) ||
                   bareId.SequenceEqual("copper_wall_torch".AsSpan());
        }

        private bool TryDrawTorch(
            IRenderContext g, BlockEntry entry, Rectangle cell, int z, Color tintColor)
        {
            if (entry == null || _registry == null || _textures == null)
                return false;

            string bareId = entry.Id;
            int separator = bareId.IndexOf(':');
            if (separator >= 0)
                bareId = bareId.Substring(separator + 1);

            if (!IsTorchBareId(bareId)) return false;

            bool isSoul = bareId == "soul_torch" || bareId == "soul_wall_torch";
            bool isRedstone = bareId == "redstone_torch" || bareId == "redstone_wall_torch";
            bool isCopper = bareId == "copper_torch" || bareId == "copper_wall_torch";

            // 贴墙火把：显式的 *_wall_torch，或带 facing 状态的火把（facing=up 表示立着）。
            bool isWallTorch = bareId.IndexOf("wall_torch", StringComparison.Ordinal) >= 0 ||
                               GetState(entry, "facing") != null;

            string fallbackBase;
            if (isSoul)
                fallbackBase = "minecraft:soul_torch";
            else if (isRedstone)
                fallbackBase = string.Equals(GetState(entry, "lit"), "false",
                    StringComparison.OrdinalIgnoreCase)
                    ? "minecraft:redstone_torch_off"
                    : "minecraft:redstone_torch";
            else if (isCopper)
                fallbackBase = "minecraft:copper_torch";
            else
                fallbackBase = "minecraft:torch";
            AnimationData animation = null;
            _registry.TryGetAnimation(entry.Id, out animation);
            string baseTextureId = !string.IsNullOrWhiteSpace(animation?.BaseTexture)
                ? animation.BaseTexture
                : fallbackBase;
            TextureHandle baseTexture = _textures.Get(baseTextureId);
            TextureHandle flameTexture = null;
            if (animation != null && IsAnimationActive(entry, animation))
                flameTexture = GetAnimationFrameTexture(animation);

            int turns = isWallTorch ? GetWallTorchRotation(GetState(entry, "facing")) : 0;
            string rotationKey = "torch:" + bareId + ":" + turns;
            bool refreshFlame = _world?.IsAllowAnimation == true &&
                                animation != null && animation.Frames > 1;
            baseTexture = RotateTexture90(baseTexture, rotationKey + ":base", turns, false);
            flameTexture = RotateTexture90(flameTexture, rotationKey + ":flame", turns, refreshFlame);

            float brightness = _textures.GetBrightnessFactor(z);

            string facing = GetState(entry, "facing");
            bool standing = !isWallTorch || string.IsNullOrEmpty(facing) ||
                            string.Equals(facing, "up", StringComparison.OrdinalIgnoreCase);

            float angle = 0f;
            Rectangle body;
            PointF flameCenter;

            if (standing)
            {
                // 原生比例：整张 16x16 铺满方形格子，不做非等比压缩
                body = new Rectangle(cell.X, cell.Y, cell.Width, cell.Height);
                flameCenter = new PointF(cell.X + cell.Width / 2f, cell.Y + cell.Height * 0.18f);
            }
            else
            {
                // 贴墙火把：木棍底端要贴住墙面，所以 east 向左倾斜、west 向右倾（火焰朝上外方）。
                switch ((facing ?? string.Empty).ToLowerInvariant())
                {
                    case "east": angle = -60f; break;
                    case "west": angle = 60f; break;
                }

                PointF tipUnit = GetTorchTipUnit(facing);
                flameCenter = new PointF(cell.X + cell.Width * tipUnit.X,
                    cell.Y + cell.Height * tipUnit.Y);

                if (angle != 0f)
                {
                    // 贴墙倾斜：旋转后需要上下翻转，否则火把会倒挂
                    // 再水平翻转：让木棍底端落到墙那一侧，火焰朝上外方
                    baseTexture = GetRotatedByAngle(baseTexture, rotationKey + ":base", angle, flipX: true);
                    flameTexture = GetRotatedByAngle(flameTexture, rotationKey + ":flame", angle, flipX: true);

                    // 向墙侧偏移，让倾斜的火把有一截嵌进墙里
                    int shift = Math.Max(1, (int)Math.Round(cell.Width * 0.25f));
                    int dx = string.Equals(facing, "east", StringComparison.OrdinalIgnoreCase) ? shift : -shift;
                    body = new Rectangle(cell.X + dx, cell.Y, cell.Width, cell.Height);
                }
                else
                {
                    // north / south：竖直压缩到 3/4，锚点贴到对应墙面
                    int bodyHeight = Math.Max(1, cell.Height * 3 / 4);
                    int y = facing == "north" ? cell.Bottom - bodyHeight : cell.Y;
                    body = new Rectangle(cell.X, y, cell.Width, bodyHeight);
                }
            }

            g.DrawTexture(baseTexture, body, brightness: brightness, tintColor: tintColor);

            if (!standing)
                DrawTorchWallShadow(g, cell, facing);

            return true;
        }

        /// <summary>贴墙火把：与墙相接的一侧画一条暗边（仅平滑光照时）。</summary>
        private void DrawTorchWallShadow(IRenderContext g, Rectangle cell, string facing)
        {
            if (_world?.IsAllowSmooth != true) return;

            int thickness = Math.Max(1, cell.Width / 12);
            Color shade = Color.FromArgb(70, 0, 0, 0);

            switch ((facing ?? string.Empty).ToLowerInvariant())
            {
                case "east":
                    g.DrawRect(new Rectangle(cell.Right - thickness, cell.Y, thickness, cell.Height), shade);
                    break;
                case "west":
                    g.DrawRect(new Rectangle(cell.X, cell.Y, thickness, cell.Height), shade);
                    break;
                case "north":
                    g.DrawRect(new Rectangle(cell.X, cell.Y, cell.Width, thickness), shade);
                    break;
                case "south":
                    g.DrawRect(new Rectangle(cell.X, cell.Bottom - thickness, cell.Width, thickness), shade);
                    break;
            }
        }

        /// <summary>该格若是火把，返回其尖端归一化坐标；否则 null（只查发射格，不扫世界）。</summary>
        private PointF? TryGetTorchTipUnit(int x, int y, int z, string blockId)
        {
            if (string.IsNullOrEmpty(blockId) || _world?.Layers == null) return null;
            if (z < 0 || z >= _world.Layers.Length) return null;

            ReadOnlySpan<char> bare = blockId.AsSpan();
            int sep = bare.IndexOf(':');
            if (sep >= 0) bare = bare.Slice(sep + 1);
            if (!IsTorchBareId(bare)) return null;

            LayerData layer = _world.Layers[z];
            if (layer?.Blocks == null || x < 0 || x >= layer.Blocks.Length) return null;
            BlockEntry[] column = layer.Blocks[x];
            if (column == null || y < 0 || y >= column.Length) return null;

            return GetTorchTipUnit(GetState(column[y], "facing"));
        }

        /// <summary>火把尖端在格子内的归一化坐标（0..1，左上为原点）；贴墙状态按倾角旋转。</summary>
        private static PointF GetTorchTipUnit(string facing)
        {
            // 原版常量（取自 TorchBlock / WallTorchBlock）：
            //   火焰生成点 = 方块中心 X/Z、Y + 0.7。
            //   贴墙时沿朝向轴再偏移 0.22（X 轴）、0.27（Z 轴）。
            // 本方法返回的是"自上而下"的归一化坐标 v，粒子侧用 1 - v 转回自下而上。
            const float baseV = 1f - 0.7f;   // 0.3
            const float axisX = 0.22f;
            const float axisZ = 0.27f;

            switch ((facing ?? "up").ToLowerInvariant())
            {
                case "east": return new PointF(0.5f + axisX, baseV);
                case "west": return new PointF(0.5f - axisX, baseV);
                case "north": return new PointF(0.5f, baseV - axisZ);
                case "south": return new PointF(0.5f, baseV + axisZ);
                default: return new PointF(0.5f, baseV);
            }
        }

        private static PointF RotateUnit(PointF point, float degrees)
        {
            double rad = degrees * Math.PI / 180.0;
            float dx = point.X - 0.5f, dy = point.Y - 0.5f;
            return new PointF(
                0.5f + (float)(dx * Math.Cos(rad) - dy * Math.Sin(rad)),
                0.5f + (float)(dx * Math.Sin(rad) + dy * Math.Cos(rad)));
        }

        private readonly Dictionary<string, TextureHandle> _angledTextureCache =
            new(StringComparer.Ordinal);

        /// <summary>门朝右（facing=right）时需要水平翻转的贴图副本。</summary>
        private readonly Dictionary<string, TextureHandle> _doorFlipCache =
            new(StringComparer.Ordinal);

        // 发光地衣 / 幽匿网络：这两类贴图是"整面覆盖"用的，但原图可能不是正方形
        // （sculk_vein.png 是 16×64，四块图案各不相同），直接按整张缩放会被压扁，
        // 而 Attached 样式又只画右半边。这里单独取原图左上角的方形块，缩成整格贴图。
        private readonly Dictionary<string, TextureHandle> _fullFaceOverlayCache =
            new(StringComparer.Ordinal);
        private int _fullFaceOverlayTile = -1;

        /// <summary>是否"整格铺满"类覆盖方块（不处理连接状态的发光地衣 / 幽匿网络）。</summary>
        private static bool IsFullFaceOverlayId(string id)
        {
            if (string.IsNullOrEmpty(id)) return false;
            string bare = id;
            int colon = bare.IndexOf(':');
            if (colon >= 0) bare = bare.Substring(colon + 1);
            return string.Equals(bare, "glow_lichen", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(bare, "sculk_vein", StringComparison.OrdinalIgnoreCase);
        }

        private TextureHandle GetFullFaceOverlayTexture(string textureId)
        {
            if (_textures == null || _tile <= 0 || string.IsNullOrEmpty(textureId))
                return null;

            if (_fullFaceOverlayTile != _tile)
            {
                foreach (TextureHandle cached in _fullFaceOverlayCache.Values)
                    cached?.Dispose();
                _fullFaceOverlayCache.Clear();
                _fullFaceOverlayTile = _tile;
            }

            if (_fullFaceOverlayCache.TryGetValue(textureId, out TextureHandle existing) &&
                existing?.Bitmap != null)
                return existing;

            Bitmap original = _textures.GetOriginalBitmap(textureId);
            if (original == null || original.Width <= 0 || original.Height <= 0)
                return null;

            int source = Math.Min(original.Width, original.Height);
            var bitmap = new Bitmap(_tile, _tile, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (var gfx = Graphics.FromImage(bitmap))
            {
                gfx.CompositingMode = CompositingMode.SourceCopy;
                gfx.InterpolationMode = InterpolationMode.NearestNeighbor;
                gfx.PixelOffsetMode = PixelOffsetMode.Half;
                gfx.DrawImage(original, new Rectangle(0, 0, _tile, _tile),
                    0, 0, source, source, GraphicsUnit.Pixel);
            }

            var handle = new TextureHandle(bitmap);
            _fullFaceOverlayCache[textureId] = handle;
            return handle;
        }

        /// <summary>
        /// 发光地衣 / 幽匿网络整格绘制（忽略连接状态与 Attached 的只占右半边）。
        /// 返回 true 表示已画完，调用方不再走样式分支。
        /// </summary>
        private bool TryDrawFullFaceOverlay(IRenderContext g, BlockEntry entry,
            Rectangle cell, int z, Color tintColor)
        {
            if (!IsFullFaceOverlayId(entry?.Id)) return false;

            string textureId = _registry?.ResolveSpecialTexture(entry);
            if (string.IsNullOrWhiteSpace(textureId)) textureId = entry.Id;

            TextureHandle texture = GetFullFaceOverlayTexture(textureId);
            if (texture == null) return false;

            DrawTile(g, texture, cell, z, tintColor: tintColor);
            return true;
        }

        /// <summary>任意角度旋转（用于贴墙火把的 60 度倾斜），结果缓存复用。</summary>
        private TextureHandle GetRotatedByAngle(TextureHandle source, string key, float degrees,
            bool flipY = false, bool flipX = false)
        {
            if (source?.Bitmap == null || (Math.Abs(degrees) < 0.01f && !flipY && !flipX)) return source;

            string cacheKey = key + "|" + degrees.ToString("0.#") + (flipY ? "|fy" : string.Empty) + (flipX ? "|fx" : string.Empty);
            if (_angledTextureCache.TryGetValue(cacheKey, out TextureHandle cached) && cached.Bitmap != null)
                return cached;

            int w = source.Bitmap.Width, h = source.Bitmap.Height;
            var rotated = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (var gfx = Graphics.FromImage(rotated))
            {
                gfx.Clear(Color.Transparent);
                gfx.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                gfx.TranslateTransform(w / 2f, h / 2f);
                gfx.RotateTransform(degrees);
                gfx.TranslateTransform(-w / 2f, -h / 2f);
                gfx.DrawImage(source.Bitmap, 0, 0, w, h);
            }

            if (flipX) rotated.RotateFlip(RotateFlipType.RotateNoneFlipX);
            if (flipY) rotated.RotateFlip(RotateFlipType.RotateNoneFlipY);

            var handle = new TextureHandle(rotated);
            _angledTextureCache[cacheKey] = handle;
            return handle;
        }

        private TextureHandle RotateTexture90(
            TextureHandle texture, string key, int turns, bool refresh)
        {
            if (texture == null || _textures == null)
                return texture;

            TextureHandle rotated = texture;
            for (int turn = 0; turn < turns; turn++)
                rotated = _textures.GetRotated90(
                    key + ":" + turn, rotated, refresh);
            return rotated;
        }

        private static int GetWallTorchRotation(string facing)
        {
            return facing switch
            {
                "east" => 1,
                "south" => 2,
                "west" => 3,
                _ => 0
            };
        }

        private void DrawBlockOverlay(
            IRenderContext g, string blockId, TextureHandle texture, RenderStyle style,
            Rectangle cell, int z, float opacity, Color tintColor)
        {
            if (texture == null || opacity <= 0f)
                return;

            int alpha = Math.Clamp((int)Math.Round(opacity * 255f), 0, 255);
            if (UsesNativeSizePlantTexture(blockId, style))
            {
                DrawTile(g, texture, cell, z, alpha, tintColor);
                return;
            }

            Rectangle destination;
            switch (style)
            {
                case RenderStyle.Attached:
                    {
                        int width = cell.Width / 2;
                        destination = new Rectangle(cell.X + cell.Width / 2,
                            cell.Y, width, cell.Height);
                    }
                    break;
                default:
                    {
                        int width = cell.Width * 4 / 5;
                        int height = cell.Height * 4 / 5;
                        destination = new Rectangle(cell.X + (cell.Width - width) / 2,
                            cell.Y + (cell.Height - height) / 2, width, height);
                    }
                    break;
            }

            DrawTileCroppedToCell(g, texture, cell, destination, z, alpha, tintColor);
        }

        private bool UsesNativeSizePlantTexture(string blockId, RenderStyle style)
        {
            return style == RenderStyle.CenteredPlant ||
                   style == RenderStyle.TallPlant ||
                   style == RenderStyle.Crop ||
                   (_registry?.NativeSizePlantBlocks.Contains(blockId) == true);
        }

        private bool TryGetOverlayTexture(
            BlockEntry entry, out AnimationData animation, out TextureHandle texture)
        {
            animation = null;
            texture = null;
            if (_registry == null || _textures == null ||
                !_registry.TryGetAnimation(entry?.Id, out animation) ||
                !animation.IsOverlay || !IsAnimationActive(entry, animation))
                return false;

            texture = GetAnimationFrameTexture(animation);
            return texture != null;
        }

        private float GetOverlayOpacity(AnimationData animation)
        {
            if (!_world.IsAllowAnimation || !animation.Pulse)
                return 1f;

            double pulse = 0.5 + 0.5 * Math.Sin(
                _renderTimeSeconds * animation.Framerate * Math.PI * 2d);
            return Math.Clamp(1f - animation.PulseAmount +
                animation.PulseAmount * (float)pulse, 0f, 1f);
        }

        private Color GetSystemThemeColor()
        {
            if (_cachedSystemThemeColor.HasValue)
                return _cachedSystemThemeColor.Value;

            try
            {
                if (DwmGetColorizationColor(out uint colorizationColor, out _) >= 0)
                {
                    _cachedSystemThemeColor = Color.FromArgb(
                        255,
                        (int)((colorizationColor >> 16) & 0xFF),
                        (int)((colorizationColor >> 8) & 0xFF),
                        (int)(colorizationColor & 0xFF));
                }
                else
                {
                    Logger.Warn("Tint", "Unable to read the DWM colorization color; using system highlight.");
                    _cachedSystemThemeColor = SystemColors.Highlight;
                }
            }
            catch (DllNotFoundException ex)
            {
                Logger.Warn("Tint", $"DWM colorization API unavailable: {ex.Message}");
                _cachedSystemThemeColor = SystemColors.Highlight;
            }
            catch (EntryPointNotFoundException ex)
            {
                Logger.Warn("Tint", $"DWM colorization API unavailable: {ex.Message}");
                _cachedSystemThemeColor = SystemColors.Highlight;
            }

            return _cachedSystemThemeColor.Value;
        }

        private Color GetBlockTintColor(BlockEntry entry, int x, int y, int z)
        {
            return GetBlockTintColor(entry?.Id, x, y, z);
        }

        private Color GetBlockTintColor(string blockId, int x, int y, int z)
        {
            if (_world == null || !_world.IsAllowTint || string.IsNullOrEmpty(blockId))
                return Color.White;

            TintRuleData rule = _registry?.GetTintRule(blockId);
            if (rule == null)
                return Color.White;

            string mode = NormalizeTintMode(_world.TintMode);
            bool useGlobalGradient = mode != "None";
            if (!useGlobalGradient)
                mode = NormalizeTintMode(rule.Mode);

            switch (mode)
            {
                case "Biome":
                    return rule.DefaultColor ?? DefaultBiomeTint;
                case "SystemTheme":
                    return GetSystemThemeColor();
                case "CustomGradient":
                    Color start = _world.TintGradientStart;
                    Color end = _world.TintGradientEnd;
                    if (!useGlobalGradient && rule.StartColor.HasValue && rule.EndColor.HasValue)
                    {
                        start = rule.StartColor.Value;
                        end = rule.EndColor.Value;
                    }
                    return LerpColor(start, end, GetTintGradientPosition(rule.Axis, x, y, z));
                default:
                    return Color.White;
            }
        }

        /// <summary>
        /// 渐变方向：Diagonal（默认）从画面左下角到右上角，Y 由下至上，X 由左至右，Z 按图层递增。
        /// </summary>
        private float GetTintGradientPosition(string axis, int x, int y, int z)
        {
            if (string.Equals(axis, "X", StringComparison.OrdinalIgnoreCase))
                return NormalizeTintCoordinate(x, _world.SizeX);
            if (string.Equals(axis, "Z", StringComparison.OrdinalIgnoreCase))
                return NormalizeTintCoordinate(z, _world.Layers?.Length ?? _world.LayerCount);
            if (string.Equals(axis, "Y", StringComparison.OrdinalIgnoreCase))
                return NormalizeTintCoordinate(y, _world.SizeY);

            // 世界坐标 y 越大越靠上，因此 (x, y) 同时增大即为屏幕左下到右上。
            return (NormalizeTintCoordinate(x, _world.SizeX) +
                    NormalizeTintCoordinate(y, _world.SizeY)) * 0.5f;
        }

        private static float NormalizeTintCoordinate(int value, int extent)
        {
            return extent <= 1
                ? 0f
                : Math.Clamp((float)value / (extent - 1), 0f, 1f);
        }

        public static string NormalizeTintMode(string mode)
        {
            if (string.Equals(mode, "SystemTheme", StringComparison.OrdinalIgnoreCase))
                return "SystemTheme";
            if (string.Equals(mode, "CustomGradient", StringComparison.OrdinalIgnoreCase))
                return "CustomGradient";
            if (string.Equals(mode, "None", StringComparison.OrdinalIgnoreCase))
                return "None";
            return "Biome";
        }

        private static Color LerpColor(Color start, Color end, float t)
        {
            t = Math.Clamp(t, 0f, 1f);
            return Color.FromArgb(
                (int)Math.Round(start.A + (end.A - start.A) * t),
                (int)Math.Round(start.R + (end.R - start.R) * t),
                (int)Math.Round(start.G + (end.G - start.G) * t),
                (int)Math.Round(start.B + (end.B - start.B) * t));
        }

        public static Color WithTintAlpha(Color color, int alpha)
        {
            return Color.FromArgb(Math.Clamp(alpha, 0, 255), color.R, color.G, color.B);
        }

        public static int ReadTintAlpha(JsonElement msg, string propertyName, int fallback)
        {
            if (msg.TryGetProperty(propertyName, out var value) &&
                value.ValueKind == JsonValueKind.Number &&
                value.TryGetInt32(out int alpha))
            {
                return Math.Clamp(alpha, 0, 255);
            }
            return Math.Clamp(fallback, 0, 255);
        }

        /// <summary>
        /// 苍白树叶与三种杨叶（枫叶）不参与全局树叶着色，改用其贴图整体颜色作为固定色。
        /// </summary>
        private static bool IsSpecialLeafParticleSource(string blockId)
        {
            if (string.IsNullOrWhiteSpace(blockId))
                return false;

            // 每帧每颗叶子粒子都会查：用 span 比较，不做 Substring 分配
            ReadOnlySpan<char> bare = blockId.AsSpan();
            int colon = bare.IndexOf(':');
            if (colon >= 0)
                bare = bare.Slice(colon + 1);

            return bare.Equals("pale_oak_leaves", StringComparison.OrdinalIgnoreCase) ||
                   bare.EndsWith("_poplar_leaves", StringComparison.OrdinalIgnoreCase);
        }

        private Color GetSpecialLeafParticleColor(string blockId)
        {
            if (_specialLeafColorCache.TryGetValue(blockId, out Color cached))
                return cached;

            Color color = Color.Empty;
            if (_textures != null && _textures.TryGetAverageColor(blockId, out Color blockAverage))
                color = blockAverage;

            _specialLeafColorCache[blockId] = color;
            return color;
        }

        private Color GetParticleTextureAverage(string textureName)
        {
            if (string.IsNullOrWhiteSpace(textureName))
                return Color.Empty;
            if (_particleTextureAverageCache.TryGetValue(textureName, out Color cached))
                return cached;

            Color color = Color.Empty;
            if (_textures != null &&
                _textures.TryGetParticleAverageColor(textureName, out Color particleAverage))
                color = particleAverage;

            _particleTextureAverageCache[textureName] = color;
            return color;
        }

        /// <summary>
        /// 求一个乘色，使粒子贴图的整体颜色落到目标色上，避免直接相乘把已有彩色贴图压暗。
        /// </summary>
        private static Color ScaleTintToTarget(Color target, Color textureAverage)
        {
            if (target.A == 0 || textureAverage.A == 0)
                return Color.White;

            return Color.FromArgb(255,
                ScaleTintChannel(target.R, textureAverage.R),
                ScaleTintChannel(target.G, textureAverage.G),
                ScaleTintChannel(target.B, textureAverage.B));
        }

        private static int ScaleTintChannel(int target, int texture)
        {
            if (texture <= 0)
                return 255;
            int value = (int)Math.Round(target * 255.0 / texture);
            return Math.Clamp(value, 0, 255);
        }

        private Color GetParticleTintColor(ParticleInstance particle, string textureName)
        {
            // 碎屑自带方块 tint（树叶/草这类），优先用实例上的
            if (particle.TintColor != Color.White)
                return particle.TintColor;

            if (!particle.IsLeaf || string.IsNullOrWhiteSpace(particle.SourceBlockId))
                return Color.White;

            if (IsSpecialLeafParticleSource(particle.SourceBlockId))
            {
                Color target = GetSpecialLeafParticleColor(particle.SourceBlockId);
                if (target.A == 0)
                    return Color.White;
                return ScaleTintToTarget(target, GetParticleTextureAverage(textureName));
            }

            return GetBlockTintColor(
                particle.SourceBlockId, particle.OriginX, particle.OriginY, particle.OriginZ);
        }

        private void DrawParticles(IRenderContext g)
        {
            if (_world == null || !_world.IsAllowParticles ||
                _registry == null || _textures == null || _particleGrid == null)
                return;

            var obstacleRects = _particleObstacleRects;
            foreach (ParticleInstance particle in _activeParticles)
            {
                ParticleInfo info = _registry.GetParticleInfo(particle.Type);
                if (info == null)
                    continue;

                string textureName = string.IsNullOrWhiteSpace(particle.Texture)
                    ? info.Texture
                    : particle.Texture;

                // 方块碎屑用实例级贴图（按 blockId 缓存的 4×4 小图），不走粒子贴图目录
                TextureHandle texture = particle.TextureOverride ??
                    _textures.GetParticleTexture(textureName);
                if (texture == null &&
                    !string.Equals(textureName, info.Texture, StringComparison.OrdinalIgnoreCase))
                    texture = _textures.GetParticleTexture(info.Texture);
                if (texture == null)
                    continue;

                float opacity = info.Opacity * particle.OpacityScale;
                if (!particle.IsStatic && particle.MaxLife > 0f)
                {
                    float remaining = Math.Clamp(particle.Life / particle.MaxLife, 0f, 1f);
                    float progress = 1f - remaining;
                    float fadeIn = SmoothStep(progress / 0.2f);
                    float fadeOut = SmoothStep(remaining / 0.3f);
                    opacity *= fadeIn * fadeOut;
                }
                if (string.Equals(info.Behavior, "Flicker", StringComparison.OrdinalIgnoreCase))
                {
                    // 火苗逐帧明暗：用寿命当相位，同一团火每秒忽明忽暗若干次
                    float flickerPhase = particle.Life * 43f +
                                         particle.OriginX * 7.1f + particle.OriginZ * 3.7f;
                    opacity *= 0.82f + 0.18f * (float)Math.Abs(Math.Sin(flickerPhase));
                }
                if (particle.IsFadingOut)
                    opacity *= SmoothStep(
                        particle.FadeOutRemaining / PARTICLE_FADE_OUT_SECONDS);

                Rectangle destination = GetParticleInstanceRectangle(particle, info);
                CollectParticleOcclusionRects(particle, destination, obstacleRects);

                float finalOpacity = Math.Clamp(opacity, 0f, 1f);
                Color particleTint = GetParticleTintColor(particle, textureName);

                if (g.SupportsExcludeClip)
                {
                    int pushedClips = 0;
                    try
                    {
                        foreach (Rectangle obstacleRect in obstacleRects)
                        {
                            g.PushExcludeClip(obstacleRect);
                            pushedClips++;
                        }

                        DrawParticleInstance(g, particle, info, texture, destination,
                            finalOpacity, particleTint);
                    }
                    finally
                    {
                        while (pushedClips > 0)
                        {
                            g.PopClip();
                            pushedClips--;
                        }
                    }
                }
                else if (obstacleRects.Count == 0)
                {
                    DrawParticleInstance(g, particle, info, texture, destination,
                        finalOpacity, particleTint);
                }
                else
                {
                    // 后端不支持排他裁剪（OpenGL）：把粒子包围盒减去障碍矩形。
                    // 鍐嶉€愬潡 PushClip + 缁樺埗锛岀瓑浠蜂簬 ExcludeClip 鐨勬晥鏋溿€?
                    // 外扩 1px 以免裁掉叶子粒子的亚像素边缘（多画的区域没有像素，无副作用）。
                    Rectangle bounds = destination;
                    bounds.Inflate(1, 1);

                    List<Rectangle> regions = _particleClipRegions;
                    regions.Clear();
                    regions.Add(bounds);
                    List<Rectangle> scratch = _particleClipScratch;
                    foreach (Rectangle obstacleRect in obstacleRects)
                    {
                        SubtractRectanglesInto(regions, obstacleRect, scratch);
                        List<Rectangle> swap = regions;
                        regions = scratch;
                        scratch = swap;
                    }

                    foreach (Rectangle region in regions)
                    {
                        g.PushClip(region);
                        try
                        {
                            DrawParticleInstance(g, particle, info, texture, destination,
                                finalOpacity, particleTint);
                        }
                        finally
                        {
                            g.PopClip();
                        }
                    }
                }
            }
        }

        /// <summary>
        /// 粒子所在格的光照：暗室里的孢子不该是满亮的。
        /// 返回亮度乘数，并把该格的色温乘进 <paramref name="tint"/>。
        /// </summary>
        private float GetParticleLightBrightness(ParticleInstance particle, ref Color tint)
        {
            if (_lighting == null || !LightingActive || _world?.Layers == null)
                return 1f;

            int cx = (int)Math.Floor(particle.X);
            int cy = (int)Math.Floor(particle.Y);
            // 粒子 Z 是"层 + 0.5 ± 随机偏移"，向下取整才对得上发射方块所在的层
            int cz = (int)Math.Floor(particle.Z);
            if (!_lighting.TryGetCorners(cx, cy, cz, _cornerBuffer)) return 1f;

            tint = MultiplyTint(tint, _lighting.GetTint(cx, cy, cz));
            float light = (_cornerBuffer[0] + _cornerBuffer[1] +
                           _cornerBuffer[2] + _cornerBuffer[3]) * 0.25f;
            return Math.Clamp(light, 0f, 1f);
        }

        /// <summary>画单个粒子实例（叶子用亚像素矩形，其余用整像素矩形）。</summary>
        private void DrawParticleInstance(
            IRenderContext g, ParticleInstance particle, ParticleInfo info,
            TextureHandle texture, Rectangle destination, float opacity, Color tint)
        {
            float brightness = GetParticleLightBrightness(particle, ref tint);

            if (particle.IsLeaf)
            {
                RectangleF smoothDestination = GetParticleInstanceRectangleF(particle, info);
                g.DrawTexture(texture, smoothDestination, opacity: opacity,
                    brightness: brightness, tintColor: tint);
            }
            else
            {
                g.DrawTexture(texture, destination, opacity: opacity,
                    brightness: brightness, tintColor: tint);
            }
        }

        /// <summary>
        /// 把若干矩形减去一个障碍矩形，用于在没有 ExcludeClip 的后端模拟排他裁剪。
        /// 每个相交矩形最多拆成 4 块，完全覆盖的直接丢弃。
        /// 结果写进 <paramref name="result"/>（调用方复用的缓冲），不分配新列表。
        /// </summary>
        private static void SubtractRectanglesInto(
            List<Rectangle> regions, Rectangle obstacle, List<Rectangle> result)
        {
            result.Clear();
            if (regions.Count == 0)
                return;

            foreach (Rectangle region in regions)
            {
                if (!region.IntersectsWith(obstacle))
                {
                    result.Add(region);
                    continue;
                }

                if (obstacle.Top > region.Top)
                    result.Add(Rectangle.FromLTRB(region.Left, region.Top, region.Right, obstacle.Top));
                if (obstacle.Bottom < region.Bottom)
                    result.Add(Rectangle.FromLTRB(region.Left, obstacle.Bottom, region.Right, region.Bottom));

                int bandTop = Math.Max(region.Top, obstacle.Top);
                int bandBottom = Math.Min(region.Bottom, obstacle.Bottom);
                if (bandTop < bandBottom)
                {
                    if (obstacle.Left > region.Left)
                        result.Add(Rectangle.FromLTRB(region.Left, bandTop, obstacle.Left, bandBottom));
                    if (obstacle.Right < region.Right)
                        result.Add(Rectangle.FromLTRB(obstacle.Right, bandTop, region.Right, bandBottom));
                }
            }
        }

        private void CollectParticleOcclusionRects(
            ParticleInstance particle, Rectangle bounds, List<Rectangle> obstacleRects)
        {
            obstacleRects.Clear();
            if (_tile <= 0)
                return;

            int minX = (int)Math.Floor(bounds.Left / (double)_tile);
            int maxX = (int)Math.Floor((bounds.Right - 1) / (double)_tile);
            int minY = _world.SizeY - 1 -
                (int)Math.Floor((bounds.Bottom - 1) / (double)_tile);
            int maxY = _world.SizeY - 1 -
                (int)Math.Floor(bounds.Top / (double)_tile);

            minX = Math.Max(0, minX);
            maxX = Math.Min(_particleGrid.GetLength(0) - 1, maxX);
            minY = Math.Max(0, minY);
            maxY = Math.Min(_particleGrid.GetLength(1) - 1, maxY);
            if (minX > maxX || minY > maxY)
                return;

            int firstLayer = Math.Max(0, particle.OriginZ + 1);
            for (int x = minX; x <= maxX; x++)
            {
                for (int y = minY; y <= maxY; y++)
                {
                    bool isOccluded = false;
                    for (int z = firstLayer; z < _particleGrid.GetLength(2); z++)
                    {
                        if (_particleGrid[x, y, z].IsOccupied)
                        {
                            isOccluded = true;
                            break;
                        }
                    }

                    if (isOccluded)
                    {
                        obstacleRects.Add(new Rectangle(
                            x * _tile,
                            (_world.SizeY - y - 1) * _tile,
                            _tile,
                            _tile));
                    }
                }
            }
        }

        private static float SmoothStep(float t)
        {
            t = Math.Clamp(t, 0f, 1f);
            return t * t * (3f - 2f * t);
        }

        private static int GetParticleCountForQuality(ParticleInfo info, int quality)
        {
            int count = Math.Max(1, info.Count);
            if (quality == 1)
                return Math.Max(2, (count * 3 + 3) / 4);
            if (quality == 3)
                return Math.Min(12, Math.Max(
                    count * 2,
                    count + Math.Max(1, count / 2) + 1));
            return Math.Max(2, (count * 3 + 1) / 2);
        }

        /// <summary>
        /// 画质对生成速率的缩放：低画质 0.3x、中画质 1x、高画质 1.8x。
        /// 画质只影响生成速率，不限制同时存活的粒子数量。
        /// </summary>
        private static float GetParticleRateScale(int quality)
        {
            if (quality <= 1)
                return 0.3f;
            if (quality >= 3)
                return 1.8f;
            return 1f;
        }

        private Rectangle GetParticleInstanceRectangle(
            ParticleInstance particle, ParticleInfo info)
        {
            // 碎屑用实例级尺寸（tile/6 ~ tile/4），其余粒子仍用配置里的 Width/Height
            float width = Math.Max(1f, _tile * (particle.SizeCells > 0f ? particle.SizeCells : info.Width))
                * particle.SizeScale;
            float height = Math.Max(1f, _tile * (particle.SizeCells > 0f ? particle.SizeCells : info.Height))
                * particle.SizeScale;
            float centerX = (particle.X + info.OffsetX) * _tile;
            float centerY = (_world.SizeY - particle.Y + info.OffsetY) * _tile;
            return new Rectangle(
                (int)Math.Round(centerX - width / 2f),
                (int)Math.Round(centerY - height / 2f),
                Math.Max(1, (int)Math.Round(width)),
                Math.Max(1, (int)Math.Round(height)));
        }

        private RectangleF GetParticleInstanceRectangleF(
            ParticleInstance particle, ParticleInfo info)
        {
            float width = Math.Max(1f, _tile * (particle.SizeCells > 0f ? particle.SizeCells : info.Width))
                * particle.SizeScale;
            float height = Math.Max(1f, _tile * (particle.SizeCells > 0f ? particle.SizeCells : info.Height))
                * particle.SizeScale;
            float centerX = (particle.X + info.OffsetX) * _tile;
            float centerY = (_world.SizeY - particle.Y + info.OffsetY) * _tile;
            return new RectangleF(
                centerX - width / 2f,
                centerY - height / 2f,
                width,
                height);
        }

        private void DrawGlowOverlay(IRenderContext g, Rectangle cell)
        {
            float fade = Math.Clamp(_layerFadeAlpha, 0f, 1f);
            if (fade <= 0.02f)
                return;

            g.DrawRect(cell, Color.FromArgb((int)(40 * fade), 255, 240, 200));
            Color border = Color.FromArgb((int)(120 * fade), 255, 240, 200);
            g.DrawLine(new Point(cell.Left, cell.Top), new Point(cell.Right - 1, cell.Top), border, 1f);
            g.DrawLine(new Point(cell.Right - 1, cell.Top), new Point(cell.Right - 1, cell.Bottom - 1), border, 1f);
            g.DrawLine(new Point(cell.Right - 1, cell.Bottom - 1), new Point(cell.Left, cell.Bottom - 1), border, 1f);
            g.DrawLine(new Point(cell.Left, cell.Bottom - 1), new Point(cell.Left, cell.Top), border, 1f);
        }
        /// <summary>
        /// 重建发射器与遮挡网格。方块发生变化时**不会**清理飞行中的粒子，
        /// 它们按自身 Life 继续飞行并用最新网格做碰撞，直到自然消亡。
        /// 带 IsStatic 的常驻粒子（方块自身光效）会随方块重建被替换，避免重复叠加。
        /// </summary>
        public void RebuildParticleGrid()
        {
            // 常驻粒子绑定的是方块本身，方块重建后由扫描重新生成；
            // 这里只回收它们，飞行中的粒子（非 IsStatic）一律保留。
            for (int i = _activeParticles.Count - 1; i >= 0; i--)
            {
                ParticleInstance particle = _activeParticles[i];
                if (!particle.IsStatic)
                    continue;

                _particlePool.Push(particle);
                _activeParticles.RemoveAt(i);
            }

            if (_world == null || !_world.IsAllowParticles || _world.Layers == null ||
                _registry == null || _world.SizeX <= 0 || _world.SizeY <= 0 ||
                _world.Layers.Length == 0)
            {
                _particleGrid = null;
                _particleEmitters.Clear();
                _particleExtent = ParticleExtent.Zero;
                UpdateParticleTimer();
                return;
            }

            int sx = _world.SizeX, sy = _world.SizeY, sz = _world.Layers.Length;
            // 尺寸没变就复用旧的遮挡网格（清零即可），避免每次改方块都分配/丢弃一张三维数组
            ParticleCell[,,] grid = _particleGrid;
            if (grid != null && grid.GetLength(0) == sx && grid.GetLength(1) == sy && grid.GetLength(2) == sz)
                Array.Clear(grid, 0, grid.Length);
            else
                _particleGrid = new ParticleCell[sx, sy, sz];
            _particleEmitters.Clear();

            for (int x = 0; x < sx; x++)
            {
                for (int y = 0; y < sy; y++)
                {
                    for (int z = 0; z < sz; z++)
                    {
                        LayerData layer = _world.Layers[z];
                        if (layer?.Blocks == null || x >= layer.Blocks.Length)
                            continue;

                        BlockEntry[] column = layer.Blocks[x];
                        if (column == null || y >= column.Length)
                            continue;

                        BlockEntry entry = column[y];
                        if (entry == null || IsAirBlock(entry.Id) ||
                            !_registry.TryGetParticleId(entry.Id, out string particleId,
                                out bool requiresWorking) ||
                            (requiresWorking && !IsBlockActive(entry)))
                            continue;

                        if (y > 0 && IsLeafBlock(entry.Id) &&
                            y - 1 < column.Length &&
                            IsLeafBlock(column[y - 1]?.Id))
                            continue;

                        ParticleInfo info = _registry.GetParticleInfo(particleId);
                        if (info == null)
                            continue;

                        // 工作时从顶面冒烟的方块（熔炉类）：正上方被方块压住时不生成粒子。
                        // 篝火不在此列——它的烟雾由 SpawnParticle/UpdateParticleInstances 做遮挡裁断，
                        // 篝火等透明方块的遮挡表现另算。
                        // 火把类也不在此列——火焰是从火把顶端冒的，被压住照样要冒（红石火把的 "lit"
                        // 只是未开启，不该顺带套上熔炉的遮挡规则）。
                        int nameSeparator = entry.Id.IndexOf(':');
                        string bareParticleId = nameSeparator >= 0
                            ? entry.Id.Substring(nameSeparator + 1)
                            : entry.Id;
                        if (requiresWorking &&
                            !IsTorchBareId(bareParticleId) &&
                            !string.Equals(particleId, "CampfireSmoke", StringComparison.OrdinalIgnoreCase) &&
                            IsCellCoveredAbove(x, y, z))
                            continue;

                        var emitter = new ParticleEmitter
                        {
                            ParticleId = particleId,
                            SourceBlockId = entry.Id,
                            X = x,
                            Y = y,
                            Z = z,
                            RequiresWorking = requiresWorking,
                            IsLeaf = IsLeafBlock(entry.Id)
                        };

                        if (string.Equals(info.Behavior, "Static", StringComparison.OrdinalIgnoreCase))
                        {
                            int count = GetParticleCountForQuality(
                                info, Math.Clamp(_world.ParticleQuality, 1, 3));
                            for (int i = 0; i < count; i++)
                                SpawnParticle(emitter, info, true);
                        }
                        else
                        {
                            // 基准速率 = Count / Lifetime（原版基础速率），再按画质缩放。
                            // 这里不再计算同时存活上限，避免达到上限后停止生成造成"断流"。
                            float baseRate = string.Equals(
                                particleId, "CampfireSmoke", StringComparison.OrdinalIgnoreCase)
                                ? CampfireSmokeBaseRate
                                : info.Count / Math.Max(info.Lifetime, 0.1f);

                            emitter.Rate = baseRate * GetParticleRateScale(_world.ParticleQuality);
                            emitter.Accumulator = (float)_particleRandom.NextDouble();
                            _particleEmitters.Add(emitter);
                        }
                    }
                }
            }

            // 遮挡扫描：逐格标记所有非空气方块。
            // 不能"遇到第一个非空气就 break"——那样同一 X/Y 上只有最顶层会被记录，
            // 低层方块在网格中缺失，粒子会从低层方块的格子里穿过去。
            for (int x = 0; x < sx; x++)
            {
                for (int y = 0; y < sy; y++)
                {
                    for (int z = 0; z < sz; z++)
                    {
                        LayerData layer = _world.Layers[z];
                        if (layer?.Blocks == null || x >= layer.Blocks.Length)
                            continue;
                        BlockEntry[] column = layer.Blocks[x];
                        if (column == null || y >= column.Length)
                            continue;

                        BlockEntry entry = column[y];
                        if (entry == null || !BlockOcclusion.BlocksParticles(entry.Id))
                            continue;

                        _particleGrid[x, y, z] = new ParticleCell { IsOccupied = true };
                    }
                }
            }
            RefreshParticleExtent();
            UpdateParticleTimer();
        }

        /// <summary>
        /// 汇总当前世界里所有粒子发射器的"最坏活动范围"（格单位）。
        /// 只依赖粒子参数，缩放变化时不用重算，布局那边直接乘 tile 就是像素 padding。
        /// </summary>
        private void RefreshParticleExtent()
        {
            var union = ParticleExtent.Zero;
            // 同一粒子类型可能有好几个发射器（树冠不同高度）：范围要取它们的并集，
            // 只拿第一个会把高处的叶子算短，叶子飘到一半又被窗口切断。
            var perType = _particleExtentByType;
            perType.Clear();

            foreach (ParticleEmitter emitter in _particleEmitters)
            {
                ParticleInfo info = _registry.GetParticleInfo(emitter.ParticleId);
                if (info == null)
                    continue;

                // 落叶的下落距离取"生成格到下方第一个非空气方块"的格数：
                // 它的寿命由这段距离决定，水平漂移也发生在整段下落里。
                float fallCells = 0f;
                if (emitter.IsLeaf &&
                    string.Equals(info.Behavior, "Falling", StringComparison.OrdinalIgnoreCase))
                {
                    int ground = FindFirstNonAirBlockBelow(emitter.X, emitter.Y, emitter.Z);
                    fallCells = ground < 0 ? emitter.Y : emitter.Y - (ground + 1);
                    if (fallCells < 0f) fallCells = 0f;
                }

                ParticleExtent extent = ParticleExtentPredictor.Predict(info, emitter.ParticleId, fallCells);
                union.Union(extent);

                string key = emitter.ParticleId ?? string.Empty;
                if (perType.TryGetValue(key, out var entry))
                {
                    entry.Extent.Union(extent);
                    entry.Fall = Math.Max(entry.Fall, fallCells);
                    perType[key] = (entry.Extent, entry.Fall, info);
                }
                else
                {
                    perType[key] = (extent, fallCells, info);
                }
            }

            foreach (KeyValuePair<string, (ParticleExtent Extent, float Fall, ParticleInfo Info)> pair in perType)
            {
                ParticleInfo info = pair.Value.Info;
                Logger.Info("ParticleExtent",
                    $"{pair.Key}: {pair.Value.Extent} cells (behavior={info.Behavior ?? "-"}, " +
                    $"life={info.Lifetime:0.##}, travel={info.Travel:0.##}, drift={info.Drift:0.##}, " +
                    $"spread={info.Spread:0.##}" +
                    (pair.Value.Fall > 0f ? $", maxFall={pair.Value.Fall:0.##}" : string.Empty) + ")");
            }

            bool changed = !ExtentEquals(_particleExtent, union);
            _particleExtent = union;

            if (changed)
                Logger.Info("ParticleExtent", $"union = {union} cells");

            if (changed && ParticleExtentChanged != null)
                ParticleExtentChanged();
        }

        private static bool ExtentEquals(in ParticleExtent a, in ParticleExtent b)
            => Math.Abs(a.Left - b.Left) < 0.001f && Math.Abs(a.Right - b.Right) < 0.001f &&
               Math.Abs(a.Up - b.Up) < 0.001f && Math.Abs(a.Down - b.Down) < 0.001f;
        /// <summary>
        /// 破坏方块时抛出的碎屑。贴图按 blockId 缓存（8 张 4×4），缩放变化不重建。
        /// 只在方块真的被移除后调用，此时 <paramref name="state"/> 用来还原门/床的朝向等信息。
        /// </summary>
        public void SpawnBlockDebris(string blockId, Dictionary<string, string> state,
            int x, int y, int z)
        {
            if (_world == null || !_world.IsAllowParticles || _tile <= 0) return;
            if (string.IsNullOrEmpty(blockId)) return;

            // 占位格（门上半/床配对）本身没有贴图，碎屑由锚点格负责
            if (blockId == "EMPTY" || blockId == "(door)" || blockId == "(bed)") return;

            var entry = new BlockEntry { Id = blockId, State = state };
            TextureHandle[] slices = GetDebrisSlices(entry);
            if (slices == null || slices.Length == 0) return;

            int count = _world.ParticleQuality switch
            {
                <= 1 => 4,
                2 => 6,
                _ => 8,
            };

            Color tint = ColorBlockParser.IsColorBlock(blockId)
                ? Color.White
                : GetBlockTintColor(blockId, x, y, z);
            float centerX = x + 0.5f, centerY = y + 0.5f, centerZ = z + 0.5f;

            for (int i = 0; i < count; i++)
            {
                ParticleInstance particle = _particlePool.Count > 0
                    ? _particlePool.Pop()
                    : new ParticleInstance();
                ResetTransientParticleFields(particle);

                float lifetime = RandomRange(0.4f, 0.8f);

                particle.Type = BlockDebrisType;
                particle.SourceBlockId = blockId;
                particle.Texture = null;
                particle.TextureOverride = slices[_particleRandom.Next(slices.Length)];
                particle.TintColor = tint;
                particle.HasGravity = true;
                particle.SizeCells = RandomRange(1f / 6f, 1f / 4f);

                particle.X = centerX + RandomSigned() * 0.2f;
                particle.Y = centerY + RandomSigned() * 0.2f;
                particle.Z = centerZ + RandomSigned() * 0.2f;
                particle.VX = RandomSigned() * 1.6f;
                particle.VY = RandomRange(2.2f, 3.4f);
                particle.VZ = RandomSigned() * 0.8f;

                particle.OriginX = x;
                particle.OriginY = y;
                particle.OriginZ = z;
                particle.IsLeaf = false;
                particle.LeafCollisionY = -1;
                particle.IsStatic = false;
                particle.IsStopped = false;
                particle.IsFadingOut = false;
                particle.FadeOutRemaining = 0f;
                particle.MaxRiseHeight = 0f;
                particle.Life = lifetime;
                particle.MaxLife = lifetime;

                _activeParticles.Add(particle);
            }

            UpdateParticleTimer();
        }

        /// <summary>
        /// 音符盒发声时的临时音符粒子：从方块上方升起，颜色随音高由绿渐变到红（0..24）。
        /// </summary>
        public void SpawnNoteParticle(int x, int y, int z, int note)
        {
            if (_world == null || !_world.IsAllowParticles || _tile <= 0) return;
            if (_registry == null || _textures == null || _particleGrid == null) return;
            if (_activeParticles.Count >= ParticleHardLimit) return;

            ParticleInfo info = _registry.GetParticleInfo(NoteParticleType);
            if (info == null) return;

            ParticleInstance particle = _particlePool.Count > 0
                ? _particlePool.Pop()
                : new ParticleInstance();
            ResetTransientParticleFields(particle);

            float lifetime = RandomRange(1.0f, 1.35f);

            particle.Type = NoteParticleType;
            particle.SourceBlockId = "minecraft:note_block";
            particle.Texture = info.Texture;
            particle.TextureOverride = null;
            particle.TintColor = GetNoteParticleColor(note);
            particle.HasGravity = false;
            particle.SizeCells = 0.5f;

            particle.X = x + 0.5f;
            particle.Y = y + 0.9f;
            particle.Z = z + 0.5f;
            particle.VX = 0f;
            particle.VY = RandomRange(0.45f, 0.65f);
            particle.VZ = 0f;

            particle.OriginX = x;
            particle.OriginY = y;
            particle.OriginZ = z;
            particle.IsLeaf = false;
            particle.LeafCollisionY = -1;
            particle.IsStatic = false;
            particle.IsStopped = false;
            particle.IsFadingOut = false;
            particle.FadeOutRemaining = 0f;
            particle.MaxRiseHeight = 0f;
            particle.Life = lifetime;
            particle.MaxLife = lifetime;

            _activeParticles.Add(particle);
            UpdateParticleTimer();
        }

        private static Color GetNoteParticleColor(int note)
        {
            float t = Math.Clamp(note, 0, 24) / 24f;
            float hue = (1f - t) * 120f; // 低音绿 → 中音黄 → 高音红
            return ColorFromHsv(hue, 0.85f, 1f);
        }

        private static Color ColorFromHsv(float hueDegrees, float saturation, float value)
        {
            float h = (((hueDegrees % 360f) + 360f) % 360f) / 60f;
            float c = value * saturation;
            float x = c * (1f - Math.Abs((h % 2f) - 1f));
            float m = value - c;
            float r = 0f, g = 0f, b = 0f;
            switch ((int)Math.Floor(h) % 6)
            {
                case 0: r = c; g = x; break;
                case 1: r = x; g = c; break;
                case 2: g = c; b = x; break;
                case 3: g = x; b = c; break;
                case 4: r = x; b = c; break;
                default: r = c; b = x; break;
            }
            return Color.FromArgb(255,
                (int)Math.Round((r + m) * 255f),
                (int)Math.Round((g + m) * 255f),
                (int)Math.Round((b + m) * 255f));
        }

        /// <summary>取该方块的碎屑小图；先确认切图源还是同一份 TextureCache，不是就整份重切。</summary>
        private static Bitmap CreateSolidDebrisBitmap(Color color)
        {
            var bitmap = new Bitmap(DebrisTextureCache.SliceSize, DebrisTextureCache.SliceSize,
                PixelFormat.Format32bppArgb);
            using (var graphics = Graphics.FromImage(bitmap))
                graphics.Clear(color);
            return bitmap;
        }

        private bool TryGetColorBlockBrightnessFloor(int x, int y, int z, out float floor)
        {
            floor = 0f;
            if (_world?.Layers == null || z < 0 || z >= _world.Layers.Length)
                return false;
            LayerData layer = _world.Layers[z];
            if (layer?.Blocks == null || x < 0 || x >= layer.Blocks.Length)
                return false;
            BlockEntry[] column = layer.Blocks[x];
            if (column == null || y < 0 || y >= column.Length)
                return false;
            BlockEntry entry = column[y];
            if (entry == null || !ColorBlockParser.IsColorBlock(entry.Id))
                return false;

            ColorBlockParser.TryParse(entry.Id, entry.State, out ColorBlockData colorData);
            floor = Math.Clamp(colorData?.Brightness ?? 0, 0, LightingEngine.MaxLevel) / 15f;
            return floor > 0f;
        }

        private TextureHandle[] GetDebrisSlices(BlockEntry entry)
        {
            if (_textures == null || entry == null) return null;

            if (!ReferenceEquals(_debrisSourceCache, _textures))
            {
                // 换贴图包/换世界会换掉 TextureCache 实例；缩放不会（SetTileSize 沿用同一份）
                _debrisTextures.Clear();
                _debrisSourceCache = _textures;
            }

            int before = _debrisTextures.Count;
            _debrisInUseGuard ??= IsDebrisBlockInUse;
            TextureHandle[] slices;
            if (ColorBlockParser.IsColorBlock(entry.Id))
            {
                ColorBlockParser.TryParse(entry.Id, entry.State, out ColorBlockData colorData);
                using Bitmap solid = CreateSolidDebrisBitmap(colorData?.Color ?? Color.Magenta);
                slices = _debrisTextures.GetOrCreate(entry.Id,
                    () => solid, _debrisInUseGuard);
            }
            else
            {
                slices = _debrisTextures.GetOrCreate(entry.Id,
                    () => ResolveDebrisBitmap(entry), _debrisInUseGuard);
            }

            if (slices != null && _debrisTextures.Count != before)
            {
                Logger.Info("Debris", $"cached {slices.Length}×{DebrisTextureCache.SliceSize}px " +
                    $"slices for {entry.Id} (sets={_debrisTextures.Count})");
            }
            return slices;
        }

        /// <summary>碎屑缓存淘汰守卫：还有活着的碎屑粒子引用这组小图就不淘汰。</summary>
        private bool IsDebrisBlockInUse(string blockId)
        {
            for (int i = 0; i < _activeParticles.Count; i++)
            {
                ParticleInstance particle = _activeParticles[i];
                if (particle.TextureOverride != null &&
                    string.Equals(particle.SourceBlockId, blockId, StringComparison.Ordinal))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// 碎屑的取图源：优先用"未缩放的原始贴图"（GetOriginalBitmap），
        /// 拿不到（合成模型/CTM 这类没有单张原图的）再退回渲染用的那张已缩放位图。
        /// </summary>
        private Bitmap ResolveDebrisBitmap(BlockEntry entry)
        {
            string textureId = ResolveTextureIdForDebris(entry);
            if (!string.IsNullOrEmpty(textureId) && _textures.HasTexture(textureId))
            {
                Bitmap original = _textures.GetOriginalBitmap(textureId);
                if (original != null) return original;
            }

            return ResolveTexture(entry)?.Bitmap;
        }

        /// <summary>
        /// 镜像 <see cref="ResolveTexture"/> 的选图分支，但只返回贴图 id——
        /// 碎屑要的是原图，而 ResolveTexture 给的是按 tile 缩放后的句柄。
        /// </summary>
        private string ResolveTextureIdForDebris(BlockEntry entry)
        {
            if (entry == null || string.IsNullOrEmpty(entry.Id)) return null;

            string bare = entry.Id;
            int colon = bare.IndexOf(':');
            if (colon >= 0) bare = bare.Substring(colon + 1);
            string ns = colon > 0 ? entry.Id.Substring(0, colon + 1) : "minecraft:";

            if (bare.EndsWith("_door", StringComparison.Ordinal))
                return ResolveDoorTextureId(entry, false);

            if (_registry != null && _registry.IsBed(entry.Id))
            {
                string bedTexture = _registry.ResolveBedTexture(entry,
                    GetState(entry, "part") ?? "foot", GetState(entry, "facing") ?? "north");
                if (!string.IsNullOrEmpty(bedTexture)) return bedTexture;
            }

            string specialTexture = _registry?.ResolveSpecialTexture(entry);
            if (_registry != null && _registry.TryGetAnimation(entry.Id, out AnimationData overlayAnimation) &&
                overlayAnimation.IsOverlay)
            {
                if (IsCampfireBlock(entry.Id))
                    return null;   // 篝火底图是合成出来的，走 ResolveTexture 兜底

                if (!string.IsNullOrWhiteSpace(overlayAnimation.BaseTexture))
                    return overlayAnimation.BaseTexture;
                if (!string.IsNullOrWhiteSpace(specialTexture))
                    return specialTexture;
                return entry.Id;
            }

            if (!_textures.HasTexture(entry.Id))
            {
                foreach (string suffix in FaceTextureSuffixes)
                {
                    string candidate = ns + bare + suffix;
                    if (_textures.HasTexture(candidate))
                        return candidate;
                }
            }

            if (!string.IsNullOrEmpty(specialTexture))
                return specialTexture;

            if (bare.EndsWith("_slab", StringComparison.Ordinal) ||
                bare.EndsWith("_stairs", StringComparison.Ordinal) ||
                bare.EndsWith("_wall", StringComparison.Ordinal))
            {
                foreach (string candidate in GetStructuralTextureCandidates(bare))
                {
                    if (_textures.HasTexture(candidate))
                        return candidate;
                }
            }

            return _textures.HasTexture(entry.Id) ? entry.Id : null;
        }

        /// <summary>粒子池复用前清掉实例级覆盖（碎屑专用字段不能泄漏到普通粒子）。</summary>
        private static void ResetTransientParticleFields(ParticleInstance particle)
        {
            particle.TextureOverride = null;
            particle.TintColor = Color.White;
            particle.HasGravity = false;
            particle.SizeCells = 0f;
            particle.SizeScale = 1f;
            particle.OpacityScale = 1f;
        }

        private void SpawnParticle(ParticleEmitter emitter, ParticleInfo info, bool isStatic)
        {
            ParticleInstance particle = _particlePool.Count > 0
                ? _particlePool.Pop()
                : new ParticleInstance();
            ResetTransientParticleFields(particle);
            bool isCampfireSmoke = string.Equals(
                emitter.ParticleId, "CampfireSmoke", StringComparison.OrdinalIgnoreCase);
            bool isFlicker = string.Equals(
                info.Behavior, "Flicker", StringComparison.OrdinalIgnoreCase);
            float travelSpeed = info.Travel / Math.Max(info.Lifetime, 0.1f);
            float lifetime = isCampfireSmoke
                ? 0f
                : info.Lifetime * RandomRange(0.85f, 1.15f);
            if (emitter.IsLeaf &&
                string.Equals(info.Behavior, "Falling", StringComparison.OrdinalIgnoreCase) &&
                travelSpeed > 0f)
            {
                lifetime = Math.Max(lifetime, 16f / travelSpeed);
            }

            float spread = info.Spread;

            particle.Type = emitter.ParticleId;
            particle.SourceBlockId = emitter.SourceBlockId;
            particle.Texture = info.Textures.Count > 0
                ? info.Textures[_particleRandom.Next(info.Textures.Count)]
                : info.Texture;
            particle.OriginX = emitter.X;
            particle.OriginY = emitter.Y;
            particle.OriginZ = emitter.Z;
            particle.IsLeaf = emitter.IsLeaf;
            particle.LeafCollisionY = emitter.IsLeaf
                ? FindFirstNonAirBlockBelow(emitter.X, emitter.Y, emitter.Z)
                : -1;
            particle.IsFadingOut = false;
            particle.FadeOutRemaining = 0f;
            PointF? torchTip = TryGetTorchTipUnit(emitter.X, emitter.Y, emitter.Z, emitter.SourceBlockId);
            particle.X = emitter.X + (torchTip?.X ?? 0.5f) +
                (isCampfireSmoke ? 0f : RandomSigned() * spread);
            // 生成高度：火把用尖端；篝火烟雾从格子顶面；其余按配置的 AnchorY
            // （哭泣黑曜石/滴水石锥/蜂巢这类要贴在方块底面，烟类要贴顶面）。
            particle.Y = torchTip != null
                ? emitter.Y + (1f - torchTip.Value.Y) +
                    (isFlicker ? RandomSigned() * spread * 0.4f : 0f)
                : isCampfireSmoke
                    ? emitter.Y + 1f
                    : emitter.Y + Math.Clamp(info.AnchorY, 0f, 1f);
            particle.Z = emitter.Z + 0.5f +
                (isCampfireSmoke ? 0f : RandomSigned() * spread);
            particle.Life = isStatic ? 1f : lifetime;
            particle.MaxLife = isStatic ? 1f : lifetime;
            particle.MaxRiseHeight = isCampfireSmoke
                ? ResolveCampfireRiseHeight(emitter.X, emitter.Y, emitter.Z)
                : info.Travel;
            particle.IsStopped = isStatic;
            particle.IsStatic = isStatic;
            particle.VX = isStatic || isCampfireSmoke
                ? 0f
                : RandomSigned() * info.Drift;
            particle.VZ = isStatic
                ? 0f
                : RandomSigned() * info.Drift;

            if (isStatic)
            {
                particle.VY = 0f;
            }
            else if (isCampfireSmoke)
            {
                particle.VY = RandomRange(0.8f, 1.2f);
            }
            else if (string.Equals(info.Behavior, "Rising", StringComparison.OrdinalIgnoreCase))
            {
                particle.VY = travelSpeed;
            }
            else if (string.Equals(info.Behavior, "Falling", StringComparison.OrdinalIgnoreCase))
            {
                particle.VY = -travelSpeed;
            }
            else if (string.Equals(
                emitter.ParticleId, "Firefly", StringComparison.OrdinalIgnoreCase))
            {
                particle.VY = RandomSigned() * Math.Max(info.Drift * 0.25f, 0.05f);
            }
            else if (string.Equals(info.Behavior, "Orbit", StringComparison.OrdinalIgnoreCase))
            {
                // 传送门/末地烛/潮涌核心/附魔台这类：缓慢上飘 + 绕圈（圆周在更新里做）。
                particle.VY = travelSpeed > 0f ? travelSpeed : 0.25f;
            }
            else if (string.Equals(info.Behavior, "Drifting", StringComparison.OrdinalIgnoreCase))
            {
                particle.VY = RandomSigned() * travelSpeed * 0.2f;
            }
            else if (isFlicker)
            {
                // 火苗类：每颗粒子各自大小/明暗略有差异，并缓慢上浮，配合短寿命形成抖动感
                particle.SizeScale = RandomRange(0.8f, 1.2f);
                particle.OpacityScale = RandomRange(0.65f, 1f);
                particle.VY = travelSpeed > 0f
                    ? travelSpeed * RandomRange(0.6f, 1f)
                    : RandomRange(0.04f, 0.09f);
            }
            else
            {
                particle.VY = 0f;
            }

            if (isCampfireSmoke && particle.VY > 0f)
            {
                float riseDistance = Math.Max(
                    0f, particle.MaxRiseHeight - (particle.Y - particle.OriginY));
                lifetime = riseDistance / particle.VY;
                particle.Life = lifetime;
                particle.MaxLife = lifetime;
            }

            _activeParticles.Add(particle);
        }

        private bool UpdateParticleInstances(float dt)
        {
            if (_world == null || !_world.IsAllowParticles || _particleGrid == null ||
                _registry == null)
                return false;

            bool changed = false;
            bool refreshParticleTimer = false;
            for (int i = _activeParticles.Count - 1; i >= 0; i--)
            {
                ParticleInstance particle = _activeParticles[i];
                if (particle.IsStatic)
                    continue;

                bool isCampfireSmoke = string.Equals(
                    particle.Type, "CampfireSmoke", StringComparison.OrdinalIgnoreCase);

                // Orbit：把水平速度每帧旋转一点，粒子就会绕着原点打转（原版传送门/末地烛的飘法）。
                if (!particle.IsStopped)
                {
                    ParticleInfo orbitInfo = _registry.GetParticleInfo(particle.Type);
                    if (orbitInfo != null &&
                        string.Equals(orbitInfo.Behavior, "Orbit", StringComparison.OrdinalIgnoreCase))
                    {
                        double angle = ORBIT_ANGULAR_SPEED * dt;
                        float cs = (float)Math.Cos(angle);
                        float sn = (float)Math.Sin(angle);
                        float vx = particle.VX * cs - particle.VZ * sn;
                        particle.VZ = particle.VX * sn + particle.VZ * cs;
                        particle.VX = vx;
                    }
                }

                if (!particle.IsStopped)
                {
                    // 碎屑：受重力（其它粒子没有重力，保持原样）
                    if (particle.HasGravity)
                        particle.VY -= DebrisGravity * dt;

                    particle.X += particle.VX * dt;
                    particle.Y += particle.VY * dt;
                    particle.Z += particle.VZ * dt;

                    if (isCampfireSmoke &&
                        (IsParticleCellOccupied(particle.OriginX, (int)Math.Floor(particle.Y), particle.OriginZ) ||
                         particle.Y > particle.OriginY + particle.MaxRiseHeight))
                    {
                        StopParticleAtWall(particle);
                    }
                    else if (IsParticleOutsideWindow(particle))
                    {
                        // 撞窗口边界等同于撞方块：停住，短暂停留后淡出（不反弹）
                        StopParticleAtWall(particle);
                    }
                    else if (particle.HasGravity &&
                        IsParticleCellOccupied((int)Math.Floor(particle.X),
                            (int)Math.Floor(particle.Y), (int)Math.Floor(particle.Z)))
                    {
                        // 碎屑落地/撞墙：同样是"停住 + 快速淡出"
                        StopParticleAtWall(particle);
                    }
                }

                if (!particle.IsFadingOut && particle.IsLeaf &&
                    particle.LeafCollisionY >= 0 &&
                    particle.Y <= particle.LeafCollisionY + 1f)
                {
                    particle.IsStopped = true;
                    particle.VX = 0f;
                    particle.VY = 0f;
                    particle.VZ = 0f;
                    particle.IsFadingOut = true;
                    particle.FadeOutRemaining = PARTICLE_FADE_OUT_SECONDS;
                }

                if (particle.IsFadingOut)
                {
                    particle.FadeOutRemaining -= dt;
                    changed = true;
                    if (particle.FadeOutRemaining <= 0f)
                    {
                        _activeParticles.RemoveAt(i);
                        _particlePool.Push(particle);
                        refreshParticleTimer = true;
                    }
                    continue;
                }

                particle.Life -= dt;
                changed = true;
                if (particle.Life <= 0f)
                {
                    _activeParticles.RemoveAt(i);
                    _particlePool.Push(particle);
                    refreshParticleTimer = true;
                }
            }

            for (int i = _particleEmitters.Count - 1; i >= 0; i--)
            {
                ParticleEmitter emitter = _particleEmitters[i];
                if (!IsParticleEmitterActive(emitter))
                {
                    _particleEmitters.RemoveAt(i);
                    changed = true;
                    refreshParticleTimer = true;
                    continue;
                }

                ParticleInfo info = _registry.GetParticleInfo(emitter.ParticleId);
                if (info == null)
                    continue;

                // 只按速率生成，不限制同一发射器同时存活的粒子数量
                emitter.Accumulator += emitter.Rate * dt;
                while (emitter.Accumulator >= 1f)
                {
                    // 全局安全上限：仅防极大 dt 造成的瞬间爆发。
                    if (_activeParticles.Count >= ParticleHardLimit)
                    {
                        emitter.Accumulator = 0f;   // 丢弃积压，避免恢复瞬间集中爆发。
                        break;
                    }

                    SpawnParticle(emitter, info, false);
                    emitter.Accumulator -= 1f;
                    changed = true;
                }
            }

            if (refreshParticleTimer)
                UpdateParticleTimer();

            return changed;
        }

        private bool IsParticleEmitterActive(ParticleEmitter emitter)
        {
            if (_world?.Layers == null || emitter.Z < 0 || emitter.Z >= _world.Layers.Length)
                return false;

            LayerData layer = _world.Layers[emitter.Z];
            if (layer?.Blocks == null || emitter.X < 0 || emitter.X >= layer.Blocks.Length)
                return false;

            BlockEntry[] column = layer.Blocks[emitter.X];
            if (column == null || emitter.Y < 0 || emitter.Y >= column.Length)
                return false;

            BlockEntry entry = column[emitter.Y];
            if (entry == null || IsAirBlock(entry.Id) ||
                !_registry.TryGetParticleId(entry.Id, out string particleId,
                    out bool requiresWorking) ||
                !string.Equals(particleId, emitter.ParticleId, StringComparison.OrdinalIgnoreCase))
                return false;

            return !(emitter.RequiresWorking || requiresWorking) || IsBlockActive(entry);
        }

        private bool IsParticleCellOccupied(int x, int y, int z)
        {
            // 世界外没有方块：越界一律当作"不遮挡"（粒子飘到世界外不该被空气挡住）
            if (_particleGrid == null ||
                x < 0 || x >= _particleGrid.GetLength(0) ||
                z < 0 || z >= _particleGrid.GetLength(2))
                return false;

            if (y < 0 || y >= _particleGrid.GetLength(1))
                return false;

            return _particleGrid[x, y, z].IsOccupied;
        }

        /// <summary>撞墙统一行为：停住 + 0.3s 淡出（不反弹）。</summary>
        private void StopParticleAtWall(ParticleInstance particle)
        {
            particle.IsStopped = true;
            particle.VX = 0f;
            particle.VY = 0f;
            particle.VZ = 0f;

            if (!particle.IsFadingOut)
            {
                particle.IsFadingOut = true;
                particle.FadeOutRemaining = PARTICLE_FADE_OUT_SECONDS;
            }
        }

        /// <summary>
        /// 粒子是否已经飘出窗口。窗口 = 世界 + 粒子 padding，
        /// 所以世界外的那圈里还能飞，碰到真正的窗口边界才停。
        /// </summary>
        private bool IsParticleOutsideWindow(ParticleInstance particle)
        {
            if (_tile <= 0 || _windowWidth <= 0 || _windowHeight <= 0)
                return false;

            float wx = particle.X * _tile + _worldOffsetX;
            float wy = (_world.SizeY - particle.Y) * _tile + _worldOffsetY;
            return wx < 0f || wy < 0f || wx >= _windowWidth || wy >= _windowHeight;
        }

        /// <summary>篝火烟雾上升高度：命中 campfire_hay 时用规则里的 ParticleHeight，否则回退默认值。</summary>
        private const float CampfireDefaultRiseHeight = 10f;

        private float ResolveCampfireRiseHeight(int x, int y, int z)
        {
            StructureMatch? match = StructureBootstrap.Detector?.Match("minecraft:campfire", x, y, z);
            StructureResult result = match?.Result;
            if (result != null && string.Equals(result.Type, "ParticleHeight", StringComparison.Ordinal))
                return result.Value;

            return CampfireDefaultRiseHeight;
        }

        private int FindFirstNonAirBlockBelow(int x, int y, int z)
        {
            if (_world?.Layers == null || z < 0 || z >= _world.Layers.Length || y <= 0)
                return -1;

            LayerData layer = _world.Layers[z];
            if (layer?.Blocks == null || x < 0 || x >= layer.Blocks.Length)
                return -1;

            BlockEntry[] column = layer.Blocks[x];
            if (column == null)
                return -1;

            for (int blockY = Math.Min(y - 1, column.Length - 1); blockY >= 0; blockY--)
            {
                if (!IsAirBlock(column[blockY]?.Id))
                    return blockY;
            }

            return -1;
        }

        private float RandomSigned()
            => (float)(_particleRandom.NextDouble() * 2d - 1d);

        private float RandomRange(float min, float max)
            => min + (float)_particleRandom.NextDouble() * (max - min);

        public void RecycleActiveParticles()
        {
            foreach (ParticleInstance particle in _activeParticles)
                _particlePool.Push(particle);
            _activeParticles.Clear();
        }

        private float GetParticleDeltaTime()
        {
            double currentTime = _clock.Elapsed.TotalSeconds;
            float dt = double.IsNaN(_lastParticleTickTimeSeconds)
                ? 0.033f
                : (float)(currentTime - _lastParticleTickTimeSeconds);
            _lastParticleTickTimeSeconds = currentTime;
            return Math.Clamp(dt, 0.01f, 0.1f);
        }

        private static bool IsLeafBlock(string id)
        {
            return !string.IsNullOrWhiteSpace(id) &&
                   id.IndexOf("leaves", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>
        /// 方块是否处于"工作中/点亮"状态（熔炉在烧、篝火点亮、红石火把亮着）。
        /// 用 IsLit 是为了拿到配置里的 DefaultValue（红石火把没有 lit 键时默认是亮的）。
        /// </summary>
        private bool IsBlockActive(BlockEntry entry)
        {
            if (entry == null) return false;
            if (_registry?.IsLit(entry) == true) return true;
            return entry.IsWorking;
        }

        private static bool IsAirBlock(string blockId)
        {
            if (string.IsNullOrWhiteSpace(blockId) ||
                string.Equals(blockId, "EMPTY", StringComparison.OrdinalIgnoreCase))
                return true;

            int separator = blockId.IndexOf(':');
            string bareId = separator >= 0 ? blockId.Substring(separator + 1) : blockId;
            return string.Equals(bareId, "air", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(bareId, "cave_air", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(bareId, "void_air", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>同一图层里，指定格正上方（y+1）是否被非空气方块压住。</summary>
        private bool IsCellCoveredAbove(int x, int y, int z)
        {
            if (_world?.Layers == null || z < 0 || z >= _world.Layers.Length)
                return false;

            LayerData layer = _world.Layers[z];
            if (layer?.Blocks == null || x < 0 || x >= layer.Blocks.Length)
                return false;

            BlockEntry[] column = layer.Blocks[x];
            if (column == null || y < 0 || y + 1 >= column.Length)
                return false;

            BlockEntry above = column[y + 1];
            return above != null && !IsAirBlock(above.Id);
        }

        public void EnsureParticleTimer()
        {
            if (_particleTimer != null) return;

            _particleTimer = new System.Windows.Forms.Timer { Interval = 33 };
            _particleTimer.Tick += (s, e) =>
            {
                if (IsDisposed || !IsHandleCreated || _world == null ||
                    !_world.IsAllowParticles || _particleGrid == null)
                {
                    _particleTimer.Stop();
                    return;
                }

                if (!UpdateParticleInstances(GetParticleDeltaTime()))
                    return;

                ComputeLayout(out int width, out int height, out int x, out int y);
                RenderAndPush(width, height, x, y);
            };
        }

        private void UpdateParticleTimer()
        {
            _hasMovingParticles = false;
            if (_world?.IsAllowParticles == true && _registry != null)
            {
                foreach (ParticleEmitter emitter in _particleEmitters)
                {
                    ParticleInfo info = _registry.GetParticleInfo(emitter.ParticleId);
                    if (info != null &&
                        !string.Equals(info.Behavior, "Static", StringComparison.OrdinalIgnoreCase))
                    {
                        _hasMovingParticles = true;
                        break;
                    }
                }

                if (!_hasMovingParticles)
                {
                    foreach (ParticleInstance particle in _activeParticles)
                    {
                        if (!particle.IsStatic)
                        {
                            _hasMovingParticles = true;
                            break;
                        }
                    }
                }
            }

            RefreshParticleTimer();
        }

        private void RefreshParticleTimer()
        {
            if (_particleTimer == null) return;
            _particleTimer.Enabled = !DriveAnimationInternally &&
                _hasMovingParticles &&
                _animationTimer?.Enabled != true &&
                IsHandleCreated && !IsDisposed;
        }
        /// <summary>
        /// 画一格的空气网格。
        /// 每格内容完全相同（棋盘格 + 点划线边框都相对格子起点定位），
        /// 所以预烘焙成一张 tile 贴图，每格一次 blit。
        /// 避免每格提交 16 个矩形 + 4 条虚线（一屏就是几千个 draw call）。
        /// </summary>
        private void DrawAirCell(IRenderContext g, Rectangle dest, float opacity = 1f)
        {
            opacity = Math.Clamp(opacity, 0f, 1f);
            if (opacity <= 0f) return;

            TextureHandle tile = GetAirGridTile();
            if (tile != null)
            {
                g.DrawTexture(tile, dest, null, opacity);
                return;
            }

            DrawAirCellPrimitives(g, dest, opacity);
        }

        private TextureHandle GetAirGridTile()
        {
            int size = Math.Max(4, _tile);
            if (_airGridTile != null && _airGridTileSize == size)
                return _airGridTile;

            if (_host == null || !_host.IsHandleCreated || IsDisposed)
                return _airGridTile;

            ReleaseAirGridTile();

            // 必须用自己的离屏上下文：本方法可能在空气网格整屏烘焙（RebuildAirGridBackdrop）
            // 的循环里被调用，若共用同一个上下文，Present 会把外层的 Graphics 置空。
            // 外层下一次绘制就会抛 "BeginFrame must be called before drawing"。
            GdiRenderContext localBake = null;
            try
            {
                var bitmap = new Bitmap(size, size, PixelFormat.Format32bppArgb);
                localBake = new GdiRenderContext(_host.Handle);
                localBake.BeginFrame(size, size, bitmap);
                localBake.Clear();
                DrawAirCellPrimitives(localBake, new Rectangle(0, 0, size, size), 1f);
                localBake.Present(0, 0, _alpha);

                _airGridTile = new TextureHandle(bitmap);
                _airGridTileSize = size;
            }
            catch (Exception ex)
            {
                Logger.Warn("Grid", "Failed to bake air grid tile: " + ex.Message);
                _airGridTile = null;
                _airGridTileSize = 0;
            }
            finally
            {
                localBake?.Dispose();
            }

            return _airGridTile;
        }

        private void ReleaseAirGridTile()
        {
            _airGridTile?.Dispose();
            _airGridTile = null;
            _airGridTileSize = 0;
        }

        private void DrawAirCellPrimitives(IRenderContext g, Rectangle dest, float opacity)
        {
            int cell = Math.Max(2, _tile / 4);
            for (int py = dest.Y; py < dest.Bottom; py += cell)
            {
                for (int px = dest.X; px < dest.Right; px += cell)
                {
                    bool dark = ((px - dest.X) / cell + (py - dest.Y) / cell) % 2 == 0;
                    int a = (int)((dark ? 40 : 20) * opacity);
                    int w = Math.Min(cell, dest.Right - px);
                    int h = Math.Min(cell, dest.Bottom - py);

                    g.DrawRect(new Rectangle(px, py, w, h), Color.FromArgb(a, 0, 0, 0));
                }
            }

            // 白色点划线边框（原来为蓝色虚线）
            Color border = Color.FromArgb((int)(100 * opacity), 150, 150, 150);
            g.DrawLine(new Point(dest.Left, dest.Top), new Point(dest.Right - 1, dest.Top), border, 1f, true);
            g.DrawLine(new Point(dest.Right - 1, dest.Top), new Point(dest.Right - 1, dest.Bottom - 1), border, 1f, true);
            g.DrawLine(new Point(dest.Right - 1, dest.Bottom - 1), new Point(dest.Left, dest.Bottom - 1), border, 1f, true);
            g.DrawLine(new Point(dest.Left, dest.Bottom - 1), new Point(dest.Left, dest.Top), border, 1f, true);
        }
        public void EnsureShadowCache()
        {
            int[] alphas = GetShadowAlphaLevels();
            bool alphasUnchanged = _shadowCachePreset == _world.ShadowPreset &&
                AreShadowAlphasEqual(_shadowCacheAlphas, alphas);
            if (_shadowCacheTile == _tile &&
                _shadowCacheWidth == _world.ShadowWidth &&
                _shadowCacheSoftness == _world.Softness &&
                alphasUnchanged &&
                _shadowCache != null)
                return;
            _shadowCacheTile = _tile;
            _shadowCacheWidth = _world.ShadowWidth;
            _shadowCacheSoftness = _world.Softness;
            _shadowCachePreset = _world.ShadowPreset;
            _shadowCacheAlphas = (int[])alphas.Clone();

            if (_shadowCache != null)
            {
                foreach (var row in _shadowCache)
                    if (row != null)
                        foreach (var bmp in row)
                            bmp?.Dispose();
            }
            if (_cornerShadowCache != null)
            {
                foreach (var row in _cornerShadowCache)
                    if (row != null)
                        foreach (var bmp in row)
                            bmp?.Dispose();
            }

            int shadowSize = GetShadowSize();

            _shadowCache = new TextureHandle[4][];
            _cornerShadowCache = new TextureHandle[4][];
            for (int edge = 0; edge < 4; edge++)
            {
                _shadowCache[edge] = new TextureHandle[ShadowStrengthCount];
                _cornerShadowCache[edge] = new TextureHandle[ShadowStrengthCount];
                for (int s = 0; s < ShadowStrengthCount; s++)
                {
                    _shadowCache[edge][s] = new TextureHandle(
                        CreateShadowBitmap(edge, shadowSize, alphas[s]));
                    _cornerShadowCache[edge][s] = new TextureHandle(
                        CreateCornerShadowBitmap(shadowSize, alphas[s], edge));
                }
            }
        }

        private int[] GetShadowAlphaLevels()
        {
            switch (_world.ShadowPreset)
            {
                case "moderate":
                    return ModerateShadowAlphas;
                case "heavy":
                    return HeavyShadowAlphas;
                case "custom":
                    return _world.CustomAlphas ?? McShadowAlphas;
                default:
                    return McShadowAlphas;
            }
        }

        private static bool AreShadowAlphasEqual(int[] first, int[] second)
        {
            if (first == null || second == null || first.Length != second.Length)
                return false;
            for (int i = 0; i < first.Length; i++)
            {
                if (first[i] != second[i])
                    return false;
            }
            return true;
        }

        private int GetShadowSize()
        {
            return Math.Max(2, (int)(_tile * _world.ShadowWidth));
        }

        private Bitmap CreateCornerShadowBitmap(int size, int maxAlpha, int corner)
        {
            var bmp = new Bitmap(size, size);
            var rect = new Rectangle(0, 0, size, size);
            var bmpData = bmp.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            int stride = bmpData.Stride;
            byte[] buffer = new byte[stride * size];
            bool fromRight = corner == CornerNorthEast || corner == CornerSouthEast;
            bool fromBottom = corner == CornerSouthWest || corner == CornerSouthEast;

            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    int dx = fromRight ? size - 1 - x : x;
                    int dy = fromBottom ? size - 1 - y : y;
                    float horizontal = 1f - (float)dx / (size - 1);
                    float vertical = 1f - (float)dy / (size - 1);
                    float ratio = horizontal * vertical;
                    ratio = (float)Math.Pow(ratio, _world.Softness);
                    byte alpha = (byte)(maxAlpha * ratio);
                    int index = y * stride + x * 4;
                    buffer[index] = 0;
                    buffer[index + 1] = 0;
                    buffer[index + 2] = 0;
                    buffer[index + 3] = alpha;
                }
            }

            Marshal.Copy(buffer, 0, bmpData.Scan0, buffer.Length);
            bmp.UnlockBits(bmpData);
            return bmp;
        }
        private Bitmap CreateShadowBitmap(int edge, int shadowSize, int maxAlpha)
        {
            int w, h;
            bool isHorizontal = (edge == EdgeTop || edge == EdgeBottom);
            if (isHorizontal) { w = _tile; h = shadowSize; }
            else { w = shadowSize; h = _tile; }

            var bmp = new Bitmap(w, h);
            var rect = new Rectangle(0, 0, w, h);
            var bmpData = bmp.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            
            int stride = bmpData.Stride;
            byte[] buffer = new byte[stride * h];
            
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int distance = 0;
                    if (edge == EdgeTop) distance = y;
                    else if (edge == EdgeBottom) distance = h - 1 - y;
                    else if (edge == EdgeLeft) distance = x;
                    else if (edge == EdgeRight) distance = w - 1 - x;
                    
                    float ratio = 1.0f - (float)distance / (shadowSize - 1);
                    ratio = ratio * ratio * (3f - 2f * ratio);
                    ratio = (float)Math.Pow(ratio, _world.Softness);
                    byte a = (byte)(maxAlpha * ratio);
                    
                    int idx = y * stride + x * 4;
                    buffer[idx] = 0;     // B
                    buffer[idx + 1] = 0; // G
                    buffer[idx + 2] = 0; // R
                    buffer[idx + 3] = a; // A (Alpha 通道)
                }
            }
            
            Marshal.Copy(buffer, 0, bmpData.Scan0, buffer.Length);
            bmp.UnlockBits(bmpData);
            
            return bmp;
        }

        private void DrawShadow(IRenderContext g, Rectangle cell, int edge, int alpha)
        {
            if (alpha <= 0 || _world.Opacity <= 0f || _shadowCache == null) return;
            int idx = GetShadowCacheIndex(alpha);
            TextureHandle texture = _shadowCache[edge][idx];
            if (texture == null) return;

            Rectangle dest;
            switch (edge)
            {
                case EdgeTop:
                    dest = new Rectangle(cell.X, cell.Y, cell.Width, texture.Height); break;
                case EdgeBottom:
                    dest = new Rectangle(cell.X, cell.Bottom - texture.Height, cell.Width, texture.Height); break;
                case EdgeLeft:
                    dest = new Rectangle(cell.X, cell.Y, texture.Width, cell.Height); break;
                case EdgeRight:
                    dest = new Rectangle(cell.Right - texture.Width, cell.Y, texture.Width, cell.Height); break;
                default: return;
            }

            float shadowOpacity = Math.Clamp(_world.Opacity * _layerFadeAlpha, 0f, 1f);
            if (shadowOpacity <= 0f) return;
            g.DrawTexture(texture, dest, opacity: shadowOpacity);
        }

        private static void DrawShadowBitmap(IRenderContext g, TextureHandle texture, Rectangle dest, float opacity)
        {
            if (opacity <= 0f) return;
            g.DrawTexture(texture, dest, opacity: opacity);
        }

        /// <summary>
        /// 缩放过渡期间为 true：烘焙图层时跳过 AO 阴影，先把画面尺寸/内容换过去，
        /// 阴影留给随后的"质量补帧"（见 RenderHostBase 的缩放补帧定时器）。
        /// </summary>
        public bool SuppressShadowBakes { get; set; }

        private void DrawModelAwareShadows(
            IRenderContext g, int x, int y, int z, Rectangle cell, BlockEntry entry, RenderStyle style)
        {
            // 渐变期间跳过阴影：焦点在透明度变化上，可省下大量逐格阴影计算
            // （烘焙缓存时不跳过，否则阴影会永久缺失在缓存里）
            if (IsLayerTransitionActive && !_bakingLayerBackdrop)
                return;

            if (_world == null || !_world.IsAllowSmooth ||
                _world.Layers == null || z + 1 >= _world.Layers.Length || _shadowCache == null)
                return;

            // 透空框架（栅栏/铁栏/玻璃板/墙）不接收 AO 阴影
            if (ColorBlockParser.IsColorBlock(entry?.Id))
            {
                ColorBlockParser.TryParse(entry.Id, entry.State, out ColorBlockData colorData);
                if (colorData?.RenderEntry != null)
                {
                    entry = colorData.RenderEntry;
                    style = colorData.Style;
                }
            }
            else if (IsShadowExemptId(entry?.Id))
            {
                return;
            }
            // 缩放过渡：第一遍先跳过阴影，让画面立刻出来
            if (SuppressShadowBakes) return;

            // 上方与 8 个邻居都没有可见模型：不会有阴影，直接跳过 9 次邻域查询
            if (!AnyShadowNeighbor(x, y, z)) return;

            ModelRegions current = GetModelRegions(entry, style, cell);
            if (current.Count == 0) return;

            ModelRegions above = GetModelRegionsAt(x, y, z + 1, out var aboveCell);
            if (CoversCell(above, aboveCell)) return;

            DrawSameCellContactShadows(g, current, above);

            ModelRegions north = GetModelRegionsAt(x, y + 1, z + 1, out var northCell);
            ModelRegions south = GetModelRegionsAt(x, y - 1, z + 1, out var southCell);
            ModelRegions west = GetModelRegionsAt(x - 1, y, z + 1, out var westCell);
            ModelRegions east = GetModelRegionsAt(x + 1, y, z + 1, out var eastCell);
            ModelRegions northWest = GetModelRegionsAt(x - 1, y + 1, z + 1, out var northWestCell);
            ModelRegions northEast = GetModelRegionsAt(x + 1, y + 1, z + 1, out var northEastCell);
            ModelRegions southWest = GetModelRegionsAt(x - 1, y - 1, z + 1, out var southWestCell);
            ModelRegions southEast = GetModelRegionsAt(x + 1, y - 1, z + 1, out var southEastCell);
            int northCount = GetConsecutiveBlockCountAt(x, y + 1, z + 1);
            int southCount = GetConsecutiveBlockCountAt(x, y - 1, z + 1);
            int westCount = GetConsecutiveBlockCountAt(x - 1, y, z + 1);
            int eastCount = GetConsecutiveBlockCountAt(x + 1, y, z + 1);
            int northWestCount = GetConsecutiveBlockCountAt(x - 1, y + 1, z + 1);
            int northEastCount = GetConsecutiveBlockCountAt(x + 1, y + 1, z + 1);
            int southWestCount = GetConsecutiveBlockCountAt(x - 1, y - 1, z + 1);
            int southEastCount = GetConsecutiveBlockCountAt(x + 1, y - 1, z + 1);
            int northShadow = GetStackShadowStrength(northCount);
            int southShadow = GetStackShadowStrength(southCount);
            int westShadow = GetStackShadowStrength(westCount);
            int eastShadow = GetStackShadowStrength(eastCount);
            int northWestShadow = GetStackShadowStrength(northWestCount);
            int northEastShadow = GetStackShadowStrength(northEastCount);
            int southWestShadow = GetStackShadowStrength(southWestCount);
            int southEastShadow = GetStackShadowStrength(southEastCount);
            int topAlpha = GetSideShadowStrength(northCount, northWestCount, northEastCount);
            int bottomAlpha = GetSideShadowStrength(southCount, southWestCount, southEastCount);
            int leftAlpha = GetSideShadowStrength(westCount, northWestCount, southWestCount);
            int rightAlpha = GetSideShadowStrength(eastCount, northEastCount, southEastCount);

            for (int i = 0; i < current.Count; i++)
            {
                Rectangle shape = current[i];
                DrawModelEdgeShadow(g, shape, cell, north, northCell, EdgeTop, EdgeBottom, topAlpha);
                DrawModelEdgeShadow(g, shape, cell, south, southCell, EdgeBottom, EdgeTop, bottomAlpha);
                DrawModelEdgeShadow(g, shape, cell, west, westCell, EdgeLeft, EdgeRight, leftAlpha);
                DrawModelEdgeShadow(g, shape, cell, east, eastCell, EdgeRight, EdgeLeft, rightAlpha);

                int northWestCorner = GetCornerShadowStrength(
                    shape, cell, true, true,
                    north, northCell, EdgeBottom, shape.Left, northShadow,
                    west, westCell, EdgeRight, shape.Top, westShadow,
                    northWest, northWestCell, false, false, northWestShadow);
                int northEastCorner = GetCornerShadowStrength(
                    shape, cell, false, true,
                    north, northCell, EdgeBottom, shape.Right - 1, northShadow,
                    east, eastCell, EdgeLeft, shape.Top, eastShadow,
                    northEast, northEastCell, true, false, northEastShadow);
                int southWestCorner = GetCornerShadowStrength(
                    shape, cell, true, false,
                    south, southCell, EdgeTop, shape.Left, southShadow,
                    west, westCell, EdgeRight, shape.Bottom - 1, westShadow,
                    southWest, southWestCell, false, true, southWestShadow);
                int southEastCorner = GetCornerShadowStrength(
                    shape, cell, false, false,
                    south, southCell, EdgeTop, shape.Right - 1, southShadow,
                    east, eastCell, EdgeLeft, shape.Bottom - 1, eastShadow,
                    southEast, southEastCell, true, true, southEastShadow);

                DrawCornerShadow(g, shape, CornerNorthWest, northWestCorner);
                DrawCornerShadow(g, shape, CornerNorthEast, northEastCorner);
                DrawCornerShadow(g, shape, CornerSouthWest, southWestCorner);
                DrawCornerShadow(g, shape, CornerSouthEast, southEastCorner);
            }
        }

        private int GetConsecutiveBlockCountAt(int x, int y, int z)
        {
            int count = 0;
            while (z < _world.Layers.Length && GetModelRegionsAt(x, y, z, out _).Count > 0)
            {
                count++;
                z++;
            }
            return count;
        }

        private static int GetStackShadowStrength(int consecutiveBlocks)
        {
            if (consecutiveBlocks <= 0) return 0;
            return Math.Min(30, 18 + (consecutiveBlocks - 1) * 7);
        }

        private static int GetSideShadowStrength(int neighborCount, int firstDiagonalCount, int secondDiagonalCount)
        {
            int alpha = GetStackShadowStrength(neighborCount);
            if (firstDiagonalCount > 0) alpha += 8;
            if (secondDiagonalCount > 0) alpha += 8;
            return Math.Min(30, alpha);
        }

        private static int GetShadowCacheIndex(int alpha)
        {
            // This selects a tier from the AO score; preset alpha values are the cached output strengths.
            return alpha < 14 ? 0 : (alpha < 22 ? 1 : (alpha < 28 ? 2 : 3));
        }

        private static int GetCornerShadowStrength(
            Rectangle shape, Rectangle cell, bool left, bool top,
            ModelRegions firstNeighbor, Rectangle firstCell, int firstEdge, int firstCoordinate, int firstAlpha,
            ModelRegions secondNeighbor, Rectangle secondCell, int secondEdge, int secondCoordinate, int secondAlpha,
            ModelRegions diagonal, Rectangle diagonalCell, bool diagonalLeft, bool diagonalTop, int diagonalAlpha)
        {
            if (!TouchesCorner(shape, cell, left, top)) return 0;

            int alpha = 0;
            if (firstAlpha > 0 && ModelEdgeCoversCoordinate(
                firstNeighbor, firstCell, firstEdge, firstCoordinate))
                alpha = Math.Max(alpha, firstAlpha);
            if (secondAlpha > 0 && ModelEdgeCoversCoordinate(
                secondNeighbor, secondCell, secondEdge, secondCoordinate))
                alpha = Math.Max(alpha, secondAlpha);
            if (diagonalAlpha > 0 && TouchesCorner(diagonal, diagonalCell, diagonalLeft, diagonalTop))
                alpha = Math.Max(alpha, diagonalAlpha);
            return alpha;
        }

        private static bool ModelEdgeCoversCoordinate(
            ModelRegions regions, Rectangle cell, int edge, int coordinate)
        {
            for (int i = 0; i < regions.Count; i++)
            {
                if (TryGetEdgeSpan(regions[i], cell, edge, out int start, out int end) &&
                    coordinate >= start && coordinate < end)
                    return true;
            }
            return false;
        }

        private void DrawSameCellContactShadows(
            IRenderContext g, ModelRegions current, ModelRegions above)
        {
            for (int currentIndex = 0; currentIndex < current.Count; currentIndex++)
            {
                Rectangle currentShape = current[currentIndex];
                for (int aboveIndex = 0; aboveIndex < above.Count; aboveIndex++)
                {
                    Rectangle aboveShape = above[aboveIndex];
                    if (aboveShape.Bottom == currentShape.Top)
                    {
                        DrawContactShadow(g, currentShape, EdgeTop,
                            Math.Max(currentShape.Left, aboveShape.Left),
                            Math.Min(currentShape.Right, aboveShape.Right));
                    }
                    if (currentShape.Bottom == aboveShape.Top)
                    {
                        DrawContactShadow(g, currentShape, EdgeBottom,
                            Math.Max(currentShape.Left, aboveShape.Left),
                            Math.Min(currentShape.Right, aboveShape.Right));
                    }
                    if (aboveShape.Right == currentShape.Left)
                    {
                        DrawContactShadow(g, currentShape, EdgeLeft,
                            Math.Max(currentShape.Top, aboveShape.Top),
                            Math.Min(currentShape.Bottom, aboveShape.Bottom));
                    }
                    if (currentShape.Right == aboveShape.Left)
                    {
                        DrawContactShadow(g, currentShape, EdgeRight,
                            Math.Max(currentShape.Top, aboveShape.Top),
                            Math.Min(currentShape.Bottom, aboveShape.Bottom));
                    }
                }
            }
        }

        private void DrawContactShadow(
            IRenderContext g, Rectangle shape, int edge, int start, int end)
        {
            if (end <= start) return;
            DrawClippedShadow(g, shape, edge, 25, GetEdgeClip(shape, edge, start, end));
        }

        private ModelRegions GetModelRegionsAt(int x, int y, int z, out Rectangle cell)
        {
            cell = Rectangle.Empty;
            if (x < 0 || x >= _world.SizeX || y < 0 || y >= _world.SizeY ||
                z < 0 || z >= _world.Layers.Length)
                return default;

            var layer = _world.Layers[z];
            if (layer?.Blocks == null || x >= layer.Blocks.Length)
                return default;
            var column = layer.Blocks[x];
            if (column == null || y >= column.Length)
                return default;

            BlockEntry entry = column[y];
            if (entry == null || string.IsNullOrEmpty(entry.Id))
                return default;

            cell = new Rectangle(x * _tile, (_world.SizeY - 1 - y) * _tile, _tile, _tile);
            RenderStyle style;
            if (ColorBlockParser.IsColorBlock(entry.Id))
            {
                ColorBlockParser.TryParse(entry.Id, entry.State, out ColorBlockData colorData);
                if (colorData?.IsTransparent == true)
                    return default;
                style = colorData?.Style ?? RenderStyle.Full;
                if (colorData?.RenderEntry != null)
                    entry = colorData.RenderEntry;
            }
            else if (entry.Id == "(door)")
                style = RenderStyle.Door;
            else if (entry.Id == "(bed)")
            {
                if (!TryGetBedAtAdjacent(layer, x, y, out entry, out _))
                    return default;
                style = RenderStyle.Full;
            }
            else if (entry.Id == "EMPTY")
            {
                if (TryGetDoorBaseBelow(layer, x, y, out entry))
                    style = RenderStyle.Door;
                else if (TryGetBedAtAdjacent(layer, x, y, out entry, out _))
                    style = RenderStyle.Full;
                else
                    return default;
            }
            else
                style = IsBedBlockId(entry.Id)
                    ? RenderStyle.Full
                    : _registry?.GetRenderStyle(entry.Id) ?? RenderStyle.Full;

            // 透空框架不投影：栅栏/铁栏/玻璃板/墙被当成整格会把黑影糊到邻居身上
            if (IsShadowExemptId(entry.Id)) return default;

            return GetModelRegions(entry, style, cell);
        }

        private ModelRegions GetModelRegions(BlockEntry entry, RenderStyle style, Rectangle cell)
        {
            var regions = new ModelRegions();

            // TextureCrops 方块（末地烛/闪电杆/锁链等）：阴影范围直接用裁剪片段的目标矩形，
            // 杆状方块横竖朝向不同，不能让 ThinPillar 的竖条去套横向的杆
            if (entry?.Id != null && _registry != null &&
                _registry.TryGetTextureCrops(entry.Id, GetState(entry, "facing"),
                    out List<TextureCropPiece> cropPieces) &&
                cropPieces != null && cropPieces.Count > 0)
            {
                foreach (TextureCropPiece crop in cropPieces)
                {
                    Rectangle cropRect = ScaleCropRect(cell, crop.DestX0, crop.DestY0,
                        crop.DestX1, crop.DestY1);
                    if (cropRect.Width > 0 && cropRect.Height > 0)
                        regions.Add(cropRect);
                }
                if (regions.Count > 0) return regions;
            }

            int halfWidth = cell.Width / 2;
            int halfHeight = cell.Height / 2;
            int leftHalfWidth = Math.Max(1, halfWidth);
            int rightHalfWidth = Math.Max(1, cell.Width - halfWidth);
            int upperHeight = Math.Max(1, halfHeight);
            int lowerHeight = Math.Max(1, cell.Height - halfHeight);

            switch (style)
            {
                case RenderStyle.Full:
                case RenderStyle.Liquid:
                    regions.Add(cell);
                    break;

                case RenderStyle.Door:
                    // 打开的门只剩铰链侧一条竖条，阴影也按这条算，否则会把整格黑影糊到邻居身上
                    regions.Add(entry != null && IsDoorOpen(entry) ? GetDoorStripRect(entry, cell) : cell);
                    break;

                case RenderStyle.BottomHalf:
                    if (GetState(entry, "type") == "double")
                        regions.Add(cell);
                    else if (GetState(entry, "type") == "top" || GetState(entry, "half") == "top")
                        regions.Add(new Rectangle(cell.X, cell.Y, cell.Width, upperHeight));
                    else
                        regions.Add(new Rectangle(cell.X, cell.Y + upperHeight, cell.Width, lowerHeight));
                    break;

                case RenderStyle.Stair:
                    {
                        // 内转角：缺的那一角是用暗色画的，整格都被覆盖。
                        // 外转角：几何与侧面朝向相同，直接复用下面的 east/west 分支。
                        string stairShape = GetState(entry, "shape");
                        if (stairShape == "inner_left" || stairShape == "inner_right")
                        {
                            regions.Add(cell);
                            break;
                        }

                        string facing = stairShape == "outer_left" ? "west"
                            : stairShape == "outer_right" ? "east"
                            : GetState(entry, "facing");
                        if (facing == "north" || facing == "south")
                        {
                            regions.Add(cell);
                            break;
                        }

                        bool stepOnLeft = facing == "west";
                        int stepX = cell.X + (stepOnLeft ? 0 : halfWidth);
                        int stepWidth = stepOnLeft ? leftHalfWidth : rightHalfWidth;
                        if (GetState(entry, "half") == "top")
                        {
                            regions.Add(new Rectangle(cell.X, cell.Y, cell.Width, upperHeight));
                            regions.Add(new Rectangle(stepX, cell.Y + upperHeight, stepWidth, lowerHeight));
                        }
                        else
                        {
                            regions.Add(new Rectangle(cell.X, cell.Y + upperHeight, cell.Width, lowerHeight));
                            regions.Add(new Rectangle(stepX, cell.Y, stepWidth, upperHeight));
                        }
                        break;
                    }

                case RenderStyle.CenteredPlant:
                    {
                        int width = Math.Max(1, cell.Width * 3 / 4);
                        int height = Math.Max(1, cell.Height * 3 / 4);
                        regions.Add(new Rectangle(cell.X + (cell.Width - width) / 2,
                            cell.Bottom - height, width, height));
                        break;
                    }

                case RenderStyle.TallPlant:
                    {
                        int height = Math.Max(1, cell.Height * 3 / 2);
                        regions.Add(new Rectangle(cell.X, cell.Bottom - height, cell.Width, height));
                        break;
                    }

                case RenderStyle.ThinPillar:
                case RenderStyle.Fence:
                    {
                        int width = style == RenderStyle.Fence
                            ? Math.Max(1, cell.Width / 6)
                            : Math.Max(1, cell.Width / 4);
                        regions.Add(new Rectangle(cell.X + (cell.Width - width) / 2,
                            cell.Y, width, cell.Height));
                        break;
                    }

                case RenderStyle.SmallObject:
                    {
                        int width = Math.Max(1, cell.Width / 2);
                        int height = Math.Max(1, cell.Height / 2);
                        regions.Add(new Rectangle(cell.X + (cell.Width - width) / 2,
                            cell.Y + (cell.Height - height) / 2, width, height));
                        break;
                    }

                case RenderStyle.Flat:
                case RenderStyle.Carpet:
                    {
                        int height = Math.Max(1, cell.Height / 8);
                        regions.Add(new Rectangle(cell.X, cell.Bottom - height, cell.Width, height));
                        break;
                    }

                case RenderStyle.Attached:
                    {
                        int left = halfWidth;
                        int width = Math.Max(1, cell.Width - left);
                        regions.Add(new Rectangle(cell.X + left, cell.Y, width, cell.Height));
                        break;
                    }

                case RenderStyle.Trapdoor:
                    // 打开时只剩铰链侧一条横条，阴影跟着缩窄；关闭时整格（单格高度，不像门分上下半）
                    regions.Add(entry != null && IsDoorOpen(entry) ? GetTrapdoorStripRect(entry, cell) : cell);
                    break;

                case RenderStyle.FenceGate:
                    regions.Add(new Rectangle(cell.X, cell.Bottom - lowerHeight, cell.Width, lowerHeight));
                    break;

                case RenderStyle.Bed:
                    regions.Add(cell);
                    break;

                case RenderStyle.Crop:
                    {
                        int width = Math.Max(1, cell.Width * 3 / 4);
                        int height = Math.Max(1, cell.Height * 4 / 5);
                        regions.Add(new Rectangle(cell.X + (cell.Width - width) / 2,
                            cell.Bottom - height, width, height));
                        break;
                    }

                default:
                    {
                        int width = Math.Max(1, cell.Width * 4 / 5);
                        int height = Math.Max(1, cell.Height * 4 / 5);
                        regions.Add(new Rectangle(cell.X + (cell.Width - width) / 2,
                            cell.Y + (cell.Height - height) / 2, width, height));
                        break;
                    }
            }

            return regions;
        }

        private static bool CoversCell(ModelRegions regions, Rectangle cell)
        {
            if (cell.Width <= 0 || cell.Height <= 0) return false;
            long coveredArea = 0;
            for (int i = 0; i < regions.Count; i++)
            {
                Rectangle intersection = Rectangle.Intersect(regions[i], cell);
                coveredArea += (long)intersection.Width * intersection.Height;
            }
            return coveredArea >= (long)cell.Width * cell.Height;
        }

        private void DrawModelEdgeShadow(
            IRenderContext g, Rectangle shape, Rectangle cell, ModelRegions neighbor, Rectangle neighborCell,
            int edge, int neighborEdge, int alpha)
        {
            if (alpha <= 0) return;
            if (!TryGetEdgeSpan(shape, cell, edge, out int start, out int end))
                return;

            for (int i = 0; i < neighbor.Count; i++)
            {
                if (!TryGetEdgeSpan(neighbor[i], neighborCell, neighborEdge,
                    out int neighborStart, out int neighborEnd))
                    continue;

                int overlapStart = Math.Max(start, neighborStart);
                int overlapEnd = Math.Min(end, neighborEnd);
                if (overlapEnd <= overlapStart) continue;

                Rectangle clip = GetEdgeClip(shape, edge, overlapStart, overlapEnd);
                DrawClippedShadow(g, shape, edge, alpha, clip);
            }
        }

        private static bool TryGetEdgeSpan(
            Rectangle shape, Rectangle cell, int edge, out int start, out int end)
        {
            start = end = 0;
            switch (edge)
            {
                case EdgeTop:
                    if (shape.Top != cell.Top) return false;
                    start = Math.Max(shape.Left, cell.Left);
                    end = Math.Min(shape.Right, cell.Right);
                    break;
                case EdgeBottom:
                    if (shape.Bottom != cell.Bottom) return false;
                    start = Math.Max(shape.Left, cell.Left);
                    end = Math.Min(shape.Right, cell.Right);
                    break;
                case EdgeLeft:
                    if (shape.Left != cell.Left) return false;
                    start = Math.Max(shape.Top, cell.Top);
                    end = Math.Min(shape.Bottom, cell.Bottom);
                    break;
                case EdgeRight:
                    if (shape.Right != cell.Right) return false;
                    start = Math.Max(shape.Top, cell.Top);
                    end = Math.Min(shape.Bottom, cell.Bottom);
                    break;
                default:
                    return false;
            }
            return end > start;
        }

        private Rectangle GetEdgeClip(Rectangle shape, int edge, int start, int end)
        {
            int band = GetShadowSize();
            switch (edge)
            {
                case EdgeTop:
                    return new Rectangle(start, shape.Top, end - start, Math.Min(shape.Height, band));
                case EdgeBottom:
                    return new Rectangle(start, shape.Bottom - Math.Min(shape.Height, band),
                        end - start, Math.Min(shape.Height, band));
                case EdgeLeft:
                    return new Rectangle(shape.Left, start, Math.Min(shape.Width, band), end - start);
                case EdgeRight:
                    return new Rectangle(shape.Right - Math.Min(shape.Width, band), start,
                        Math.Min(shape.Width, band), end - start);
                default:
                    return Rectangle.Empty;
            }
        }

        private static bool TouchesCorner(ModelRegions regions, Rectangle cell, bool left, bool top)
        {
            for (int i = 0; i < regions.Count; i++)
            {
                if (TouchesCorner(regions[i], cell, left, top))
                    return true;
            }
            return false;
        }

        private static bool TouchesCorner(Rectangle region, Rectangle cell, bool left, bool top)
        {
            int x = left ? cell.Left : cell.Right;
            int y = top ? cell.Top : cell.Bottom;
            bool touchesX = left ? region.Left == x : region.Right == x;
            bool touchesY = top ? region.Top == y : region.Bottom == y;
            return touchesX && touchesY;
        }

        private void DrawCornerShadow(IRenderContext g, Rectangle shape, int corner, int alpha)
        {
            float opacity = _world.Opacity * _world.CornerWeight *
                            Math.Clamp(_layerFadeAlpha, 0f, 1f);
            if (alpha <= 0 || opacity <= 0f || _cornerShadowCache == null) return;

            TextureHandle texture = _cornerShadowCache[corner][GetShadowCacheIndex(alpha)];
            if (texture == null) return;
            int width = Math.Min(shape.Width, texture.Width);
            int height = Math.Min(shape.Height, texture.Height);
            int x = corner == CornerNorthWest || corner == CornerSouthWest
                ? shape.Left
                : shape.Right - width;
            int y = corner == CornerNorthWest || corner == CornerNorthEast
                ? shape.Top
                : shape.Bottom - height;
            var dest = new Rectangle(x, y, width, height);

            DrawShadowBitmap(g, texture, dest, opacity);
        }

        private void DrawClippedShadow(IRenderContext g, Rectangle shape, int edge, int alpha, Rectangle clip)
        {
            if (clip.Width <= 0 || clip.Height <= 0) return;
            g.PushClip(clip);
            try
            {
                DrawShadow(g, shape, edge, alpha);
            }
            finally
            {
                g.PopClip();
            }
        }

        private void DrawTileRegionClipped(
            IRenderContext g, TextureHandle bmp, Rectangle dest, Rectangle source, int z,
            Rectangle clip, float brightness, Color tintColor = default)
        {
            g.PushClip(clip);
            try
            {
                DrawTileRegion(g, bmp, dest, source, z, brightnessOverride: brightness,
                    tintColor: tintColor);
            }
            finally
            {
                g.PopClip();
            }
        }

        private void DrawHoverCorners(IRenderContext g, Rectangle cell, float opacity)
        {
            // 只画四角 L 形标记，中间完全无遮挡。
            int arm = Math.Max(3, _tile / 4);
            int alpha = Math.Clamp((int)Math.Round(230f * opacity), 0, 230);
            if (alpha == 0) return;
            Color color = Color.FromArgb(alpha, 255, 255, 255);

            float l = cell.Left;
            float t = cell.Top;
            float r = cell.Right - 1;
            float b = cell.Bottom - 1;

            // 左上
            g.DrawLine(new Point((int)l, (int)t), new Point((int)(l + arm), (int)t), color, 2f);
            g.DrawLine(new Point((int)l, (int)t), new Point((int)l, (int)(t + arm)), color, 2f);

            // 右上
            g.DrawLine(new Point((int)(r - arm), (int)t), new Point((int)r, (int)t), color, 2f);
            g.DrawLine(new Point((int)r, (int)t), new Point((int)r, (int)(t + arm)), color, 2f);

            // 左下
            g.DrawLine(new Point((int)l, (int)(b - arm)), new Point((int)l, (int)b), color, 2f);
            g.DrawLine(new Point((int)l, (int)b), new Point((int)(l + arm), (int)b), color, 2f);

            // 右下
            g.DrawLine(new Point((int)(r - arm), (int)b), new Point((int)r, (int)b), color, 2f);
            g.DrawLine(new Point((int)r, (int)(b - arm)), new Point((int)r, (int)b), color, 2f);
        }
        private readonly HashSet<string> _connectorFallbackWarned = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// 连接方块的贴图单点解析：玻璃系受 UseConnectedTextures 控制，栅栏/墙不看开关。
        /// 返回 null 表示调用方回退 ResolveTexture。
        /// </summary>
        private TextureHandle ResolveConnectorTexture(BlockEntry entry, int x, int y, int z, int layer)
        {
            if (entry?.Id == null || _registry == null || _world == null) return null;
            if (!_registry.TryGetConnectorKind(entry.Id, out ConnectorKind kind)) return null;

            bool enabled = _world.UseConnectedTextures;
            string selfId = entry.Id;
            bool SameGroup(string id) => string.Equals(id, selfId, StringComparison.OrdinalIgnoreCase);

            string stateName;
            switch (kind)
            {
                case ConnectorKind.Glass:
                case ConnectorKind.StainedGlass:
                {
                    if (!enabled) return null;
                    int mask = ConnectorMask.ComputeGlassMask(_world, x, y, z, layer, selfId, SameGroup);
                    int index = ConnectorStateSet.IndexOf(mask);
                    if (index < 0) return null;
                    stateName = "ctm_" + index;
                    break;
                }

                case ConnectorKind.GlassPane:
                {
                    if (!enabled) return null;
                    int mask = ConnectorMask.ComputeFourWayMask(_world, x, y, z, layer, selfId, SameGroup);
                    stateName = "pane_" + ConnectorStateSet.Compact5Name(mask);
                    break;
                }

                case ConnectorKind.Fence:
                {
                    int mask = ConnectorMask.ComputeFourWayMask(_world, x, y, z, layer, selfId, SameGroup);
                    string lr = ConnectorStateSet.Compact5Name(false,
                        (mask & ConnectorStateSet.East) != 0, false,
                        (mask & ConnectorStateSet.West) != 0);
                    string ud = ConnectorStateSet.FenceVerticalName(
                        (mask & ConnectorStateSet.North) != 0,
                        (mask & ConnectorStateSet.South) != 0);
                    stateName = "fence_" + lr + "_" + ud;
                    break;
                }

                case ConnectorKind.Wall:
                {
                    int mask = ConnectorMask.ComputeFourWayMask(_world, x, y, z, layer, selfId, SameGroup);
                    string lr = ConnectorStateSet.Compact5Name(false,
                        (mask & ConnectorStateSet.East) != 0, false,
                        (mask & ConnectorStateSet.West) != 0);
                    string height = ConnectorStateSet.WallHeightName(
                        ConnectorMask.ComputeWallTall(_world, x, y, z, layer));
                    stateName = "wall_" + lr + "_" + height;
                    break;
                }

                default:
                    return null;
            }

            TextureHandle handle = ConnectorTextureCache.GetTexture(entry.Id, stateName);
            if (handle == null && _connectorFallbackWarned.Add(entry.Id))
                Logger.Info("Renderer", $"{entry.Id} 连接贴图缺失（{stateName}），回退原版纹理");

            return handle;
        }

        private static readonly string[] FaceTextureSuffixes = { "_front", "_side", "_top" };

        private TextureHandle ResolveTexture(BlockEntry entry)
        {
            if (entry == null || string.IsNullOrEmpty(entry.Id))
                return _textures.Get("minecraft:air");

            string bare = entry.Id;
            int colon = bare.IndexOf(':');
            if (colon >= 0) bare = bare.Substring(colon + 1);

            // 配置了 CompositeModels 的方块（信标、展示架等）：按配置把多张来源贴图
            // 裁剪拼合为正视图。优先于单张贴图/动画，避免被同名整图覆盖；
            // 部件来源自身带动画帧时走可原地重绘的动画拼合贴图。
            if (_registry != null &&
                _registry.TryGetCompositeModel(entry.Id, false, out CompositeModelData compositeModel))
            {
                if (CompositeModelHasAnimation(compositeModel))
                {
                    return _textures.GetAnimatedCompositeTexture(entry.Id, false,
                        sourceId => ResolveCompositePartFrame(entry, sourceId));
                }
                return _textures.GetCompositeTexture(entry.Id);
            }

            if (bare.EndsWith("_door", StringComparison.Ordinal))
                return _textures.Get(ResolveDoorTextureId(entry, false));

            string specialTexture = _registry?.ResolveSpecialTexture(entry);
            if (_registry != null &&
                _registry.TryGetAnimation(entry.Id, out AnimationData overlayAnimation) &&
                overlayAnimation.IsOverlay)
            {
                if (IsCampfireBlock(entry.Id))
                    return GetCampfireBaseTexture(
                        _registry.IsCampfireReverseFacing(entry));

                string baseTexture = !string.IsNullOrWhiteSpace(overlayAnimation.BaseTexture)
                    ? overlayAnimation.BaseTexture
                    : specialTexture ?? entry.Id;
                return _textures.Get(baseTexture);
            }

            if (TryGetAnimatedTexture(entry, specialTexture, out TextureHandle animatedTexture))
                return animatedTexture;

            // 只给了分面贴图、没有单张 <id>.png 的方块（工作台/蜂巢/附魔台/熔炉族等）。
            // 2D 正视图取正面那张（没有正面就退到侧面、顶面），否则会渲染成缺失贴图。
            if (!_textures.HasTexture(entry.Id))
            {
                string ns = colon > 0 ? entry.Id.Substring(0, colon + 1) : "minecraft:";
                foreach (string suffix in FaceTextureSuffixes)
                {
                    string candidate = ns + bare + suffix;
                    if (!_textures.HasTexture(candidate))
                        continue;

                    // 熔炉族点亮时正面对应 *_front_on；这里若仍取 *_front，会出现
                    // "正面看着没在烧、粒子却一直冒"的错位（朝向为背面/侧面时尤其明显）。
                    if (suffix == "_front" && _registry?.IsLit(entry) == true)
                    {
                        if (_registry.TryGetAnimation(entry.Id, out AnimationData litAnimation) &&
                            string.Equals(GetBareTextureId(litAnimation?.Texture),
                                bare + "_front_on", StringComparison.OrdinalIgnoreCase))
                        {
                            TextureHandle litFrame = GetAnimationFrameTexture(litAnimation);
                            if (litFrame != null)
                                return litFrame;
                        }

                        if (_textures.HasTexture(candidate + "_on"))
                            return _textures.Get(candidate + "_on");
                    }

                    return _textures.Get(candidate);
                }

                // 滴水石锥之类只有分部件贴图（up/down_base…）：退到母岩，至少不是缺失贴图
                if (bare.EndsWith("dripstone", StringComparison.Ordinal) &&
                    _textures.HasTexture(ns + "dripstone_block"))
                    return _textures.Get(ns + "dripstone_block");
            }

            if (!string.IsNullOrEmpty(specialTexture))
            {
                return _textures.Get(specialTexture);
            }

            if (bare.EndsWith("_slab", StringComparison.Ordinal) ||
                bare.EndsWith("_stairs", StringComparison.Ordinal) ||
                bare.EndsWith("_wall", StringComparison.Ordinal))
            {
                foreach (string candidate in GetStructuralTextureCandidates(bare))
                {
                    if (_textures.HasTexture(candidate))
                        return _textures.Get(candidate);
                }
            }

            return _textures.Get(entry.Id);
        }

        private bool TryGetAnimatedTexture(
            BlockEntry entry, string specialTexture, out TextureHandle animatedTexture)
        {
            animatedTexture = null;
            if (_world == null || _registry == null || _textures == null ||
                !_registry.TryGetAnimation(entry.Id, out AnimationData animation))
                return false;

            if (animation.IsOverlay || !IsAnimationActive(entry, animation))
                return false;

            string animationTexture = ResolveAnimationTexture(specialTexture, entry, animation);
            if (string.IsNullOrEmpty(animationTexture))
                return false;

            animatedTexture = GetAnimationFrameTexture(animation, animationTexture);
            return animatedTexture != null;
        }

        private TextureHandle GetAnimationFrameTexture(
            AnimationData animation, string textureId = null, int? frameCount = null)
        {
            if (animation == null || _textures == null || _world == null)
                return null;

            textureId ??= animation.Texture;
            int frames = frameCount ?? animation.Frames;
            if (string.IsNullOrWhiteSpace(textureId))
                return null;
            if (frames <= 0)
                return null;
            if (!_world.IsAllowAnimation)
                return _textures.GetAnimatedFrame(textureId, frames, 0);

            AnimationFrameState frameState = GetAnimationFrameState(animation, frames);
            return _textures.GetBlendedAnimationFrame(
                textureId, frames,
                frameState.FrameA, frameState.FrameB, frameState.Blend);
        }

        private static bool IsAnimationActive(BlockEntry entry, AnimationData animation)
        {
            if (entry == null || animation == null ||
                (animation.IsWorking && !entry.IsWorking))
                return false;

            return string.IsNullOrWhiteSpace(animation.StateKey) ||
                   string.Equals(GetState(entry, animation.StateKey),
                       animation.StateValue, StringComparison.OrdinalIgnoreCase);
        }

        private static bool ShouldAnimateTexture(
            BlockEntry entry, string specialTexture, AnimationData animation)
        {
            if (!IsAnimationActive(entry, animation))
                return false;

            if (animation.IsOverlay)
                return animation.Frames > 1 || animation.Pulse;

            if (string.IsNullOrEmpty(specialTexture))
                return true;

            return !string.IsNullOrEmpty(
                ResolveAnimationTexture(specialTexture, entry, animation));
        }

        private static string ResolveAnimationTexture(
            string specialTexture, BlockEntry entry, AnimationData animation)
        {
            if (animation == null || string.IsNullOrEmpty(animation.Texture))
                return null;

            if (string.IsNullOrEmpty(specialTexture))
                return animation.Texture;

            if (animation.FaceTextures != null)
            {
                foreach (string faceTexture in animation.FaceTextures.Values)
                {
                    if (TexturesMatch(specialTexture, faceTexture))
                        return faceTexture;
                }
            }

            if (TexturesMatch(specialTexture, animation.Texture))
                return animation.Texture;

            string animatedName = GetBareTextureId(animation.Texture);
            if (!animatedName.EndsWith("_front_on", StringComparison.Ordinal))
                return null;

            string staticFrontName = animatedName.Substring(0, animatedName.Length - 3);
            return string.Equals(GetBareTextureId(specialTexture), staticFrontName,
                       StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(GetState(entry, "lit"), "true", StringComparison.OrdinalIgnoreCase)
                ? animation.Texture
                : null;
        }

        private static bool TexturesMatch(string first, string second)
        {
            return string.Equals(GetBareTextureId(first), GetBareTextureId(second),
                StringComparison.OrdinalIgnoreCase);
        }

        private static string GetBareTextureId(string id)
        {
            int separator = id?.IndexOf(':') ?? -1;
            return separator >= 0 ? id.Substring(separator + 1) : id;
        }

        private AnimationFrameState GetAnimationFrameState(
            AnimationData animation, int? frameCount = null)
        {
            int frames = frameCount ?? animation.Frames;
            double framePosition = _renderTimeSeconds * animation.Framerate;
            if (animation.Loop)
            {
                framePosition %= frames;
                if (framePosition < 0d)
                    framePosition += frames;
            }
            else
            {
                framePosition = Math.Min(framePosition, frames - 1d);
            }

            int frameA = (int)Math.Floor(framePosition);
            int frameB = animation.Loop
                ? (frameA + 1) % frames
                : Math.Min(frameA + 1, frames - 1);
            float blend = animation.Interpolate && frameA != frameB
                ? (float)(framePosition - frameA)
                : 0f;
            return new AnimationFrameState
            {
                FrameA = frameA,
                FrameB = frameB,
                Blend = blend
            };
        }

        public void EnsureAnimationTimer()
        {
            if (_animationTimer != null) return;

            _animationTimer = new System.Windows.Forms.Timer { Interval = 33 };
            _animationTimer.Tick += (s, e) =>
            {
                if (IsDisposed || !IsHandleCreated || _world == null)
                {
                    _animationTimer.Stop();
                    return;
                }

                if (_world.IsAllowParticles && _particleGrid != null)
                    UpdateParticleInstances(GetParticleDeltaTime());

                ComputeLayout(out int width, out int height, out int x, out int y);
                RenderAndPush(width, height, x, y);
            };
        }

        /// <summary>
        /// 重新判定“世界里有没有需要逐帧动画的方块”，并按需开关动画计时器。
        /// 扫描只在 <see cref="_animationScanDirty"/> 置位时真正执行：换世界、换资源、改方块都会置位，
        /// 帧末与各命令入口都调这个方法，谁先谁后都不会读到半旧的数据。
        /// </summary>
        public void UpdateAnimationTimer()
        {
            if (_animationScanDirty)
            {
                _animationScanDirty = false;
                _hasAnimatedBlocks = ScanAnimatedBlocks();
            }

            RefreshAnimationTimer();
        }

        private bool ScanAnimatedBlocks()
        {
            if (_world?.Layers == null || _registry == null) return false;

            int sx = _world.SizeX;
            int sy = _world.SizeY;
            LayerData[] layers = _world.Layers;

            // 带动画的方块本身就是动态格，所以只可能出现在 zmin 及以上的层；
            // 表与当前世界一致时用它裁掉绝大多数格子（表过期就退回全扫，结论一样，只是慢一点）。
            bool useDynamicTable = _dynamicMinLayerValid &&
                ReferenceEquals(_dynamicMinLayerWorld, _world) &&
                _dynamicMinLayerLayers == layers.Length &&
                _dynamicMinLayer != null &&
                _dynamicMinLayer.GetLength(0) == sx && _dynamicMinLayer.GetLength(1) == sy;

            for (int y = 0; y < sy; y++)
            {
                for (int x = 0; x < sx; x++)
                {
                    int fromLayer = 0;
                    if (useDynamicTable)
                    {
                        fromLayer = _dynamicMinLayer[x, y];
                        if (fromLayer < 0) continue;
                    }

                    for (int z = fromLayer; z < layers.Length; z++)
                    {
                        LayerData layer = layers[z];
                        if (layer?.Blocks == null || x >= layer.Blocks.Length) continue;
                        BlockEntry[] column = layer.Blocks[x];
                        if (column == null || y >= column.Length) continue;

                        BlockEntry entry = column[y];
                        if (entry == null || string.IsNullOrEmpty(entry.Id))
                            continue;

                        if (_registry.TryGetCompositeModel(entry.Id, false,
                                out CompositeModelData compositeModel))
                        {
                            if (CompositeModelShouldAnimate(entry, compositeModel))
                                return true;
                            continue;
                        }

                        if (!_registry.TryGetAnimation(entry.Id, out AnimationData animation) ||
                            (animation.Frames <= 1 && !animation.Pulse))
                            continue;

                        string specialTexture = _registry.ResolveSpecialTexture(entry);
                        if (ShouldAnimateTexture(entry, specialTexture, animation))
                            return true;
                    }
                }
            }
            return false;
        }

        private void RefreshAnimationTimer()
        {
            if (_animationTimer != null)
                _animationTimer.Enabled = !DriveAnimationInternally &&
                _world?.IsAllowAnimation == true &&
                _hasAnimatedBlocks &&
                IsHandleCreated && !IsDisposed;
            RefreshParticleTimer();
        }

        private string ResolveDoorTextureId(BlockEntry entry, bool upperHalf)
        {
            string textureId = _registry?.ResolveDoorTexture(entry, upperHalf);
            if (!string.IsNullOrEmpty(textureId))
                return textureId;

            string bare = entry.Id;
            int colon = bare.IndexOf(':');
            string blockNamespace = colon >= 0
                ? bare.Substring(0, colon + 1)
                : "minecraft:";
            if (colon >= 0)
                bare = bare.Substring(colon + 1);
            return blockNamespace + bare + (upperHalf ? "_top" : "_bottom");
        }

        private static bool TryGetDoorBaseBelow(LayerData layer, int x, int y, out BlockEntry door)
        {
            door = null;
            if (y <= 0 || layer?.Blocks == null || x >= layer.Blocks.Length)
                return false;

            var column = layer.Blocks[x];
            if (column == null || y - 1 >= column.Length)
                return false;

            var candidate = column[y - 1];
            if (candidate == null || string.IsNullOrEmpty(candidate.Id))
                return false;

            string bare = candidate.Id;
            int colon = bare.IndexOf(':');
            if (colon >= 0)
                bare = bare.Substring(colon + 1);
            if (!bare.EndsWith("_door", StringComparison.Ordinal))
                return false;

            door = candidate;
            return true;
        }

        private bool TryGetBedAtAdjacent(
            LayerData layer, int x, int y, out BlockEntry bed, out string otherPart)
        {
            bed = null;
            otherPart = null;
            if (layer?.Blocks == null) return false;

            for (int candidateX = x - 1; candidateX <= x + 1; candidateX += 2)
            {
                if (candidateX < 0 || candidateX >= layer.Blocks.Length) continue;
                var column = layer.Blocks[candidateX];
                if (column == null || y < 0 || y >= column.Length) continue;

                var candidate = column[y];
                if (candidate == null || !IsBedBlockId(candidate.Id))
                    continue;
                if (!TryGetBedOtherCell(candidate, candidateX, out int otherX, out string part) ||
                    otherX != x)
                    continue;

                bed = candidate;
                otherPart = part;
                return true;
            }

            return false;
        }

        private bool IsBedBlockId(string id)
        {
            if (string.IsNullOrEmpty(id)) return false;
            if (_registry?.IsBed(id) == true) return true;

            int colon = id.IndexOf(':');
            string bare = colon >= 0 ? id.Substring(colon + 1) : id;
            return bare == "bed" || bare.EndsWith("_bed", StringComparison.Ordinal);
        }

        private static bool TryGetBedOtherCell(
            BlockEntry bed, int x, out int otherX, out string otherPart)
        {
            otherX = x;
            otherPart = null;
            string facing = GetState(bed, "facing") ?? "north";
            string part = GetState(bed, "part") ?? "foot";
            if (part != "head" && part != "foot") return false;

            int offset;
            if (facing == "east")
                offset = part == "head" ? 1 : -1;
            else if (facing == "west")
                offset = part == "head" ? -1 : 1;
            else
                return false;

            otherX = x + offset;
            otherPart = part == "head" ? "foot" : "head";
            return true;
        }

        private void DrawBedTexture(
            IRenderContext g, BlockEntry bed, string part, string facing, Rectangle cell, int z,
            Color tintColor)
        {
            string textureId = _registry?.ResolveBedTexture(bed, part, facing);
            TextureHandle texture = _textures.TryGetExisting(textureId);
            if (texture != null)
            {
                if (textureId == "minecraft:straw_bed")
                {
                    DrawTile(g, texture, cell, z, tintColor: tintColor);
                }
                else
                {
                    const int texturePixels = 16;
                    const int bedBodyPixels = 13;
                    const int bedFootPixels = 2;
                    int bodyHeight = Math.Max(
                        1, (int)((long)cell.Height * bedBodyPixels / texturePixels));
                    var body = new Rectangle(cell.X, cell.Y, cell.Width, bodyHeight);
                    DrawTileCroppedToCell(g, texture, cell, body, z, tintColor: tintColor);

                    int footTop = body.Bottom;
                    int footHeight = cell.Bottom - footTop;
                    int footWidth = Math.Max(
                        1, (int)((long)cell.Width * bedFootPixels / texturePixels));
                    var leftFoot = new Rectangle(cell.X, footTop, footWidth, footHeight);
                    var rightFoot = new Rectangle(
                        cell.Right - footWidth, footTop, footWidth, footHeight);
                    DrawTileCroppedToCell(g, texture, cell, leftFoot, z,
                        tintColor: tintColor);
                    DrawTileCroppedToCell(g, texture, cell, rightFoot, z,
                        tintColor: tintColor);
                }
                return;
            }

            string bare = bed?.Id ?? string.Empty;
            int colon = bare.IndexOf(':');
            if (colon >= 0) bare = bare.Substring(colon + 1);
            Color color = bare switch
            {
                "black_bed" => Color.FromArgb(29, 29, 33),
                "blue_bed" => Color.FromArgb(60, 68, 170),
                "brown_bed" => Color.FromArgb(131, 84, 50),
                "cyan_bed" => Color.FromArgb(22, 156, 156),
                "gray_bed" => Color.FromArgb(71, 79, 82),
                "green_bed" => Color.FromArgb(94, 124, 22),
                "light_blue_bed" => Color.FromArgb(58, 179, 218),
                "light_gray_bed" => Color.FromArgb(157, 157, 151),
                "lime_bed" => Color.FromArgb(128, 199, 31),
                "magenta_bed" => Color.FromArgb(199, 78, 189),
                "orange_bed" => Color.FromArgb(249, 128, 29),
                "pink_bed" => Color.FromArgb(243, 139, 170),
                "purple_bed" => Color.FromArgb(137, 50, 184),
                "straw_bed" => Color.FromArgb(197, 163, 97),
                "white_bed" => Color.FromArgb(240, 240, 240),
                "yellow_bed" => Color.FromArgb(254, 216, 61),
                _ => Color.FromArgb(176, 46, 38)
            };
            float brightness = _textures.GetBrightnessFactor(z);
            color = ApplyTintColor(color, tintColor, brightness);
            g.DrawRect(cell, color);
        }

        private static Color ApplyTintColor(Color color, Color tintColor, float brightness = 1f)
        {
            if (tintColor == default)
                tintColor = Color.White;
            return Color.FromArgb(
                color.A,
                Math.Clamp((int)(color.R * brightness * tintColor.R / 255f), 0, 255),
                Math.Clamp((int)(color.G * brightness * tintColor.G / 255f), 0, 255),
                Math.Clamp((int)(color.B * brightness * tintColor.B / 255f), 0, 255));
        }

        private static string GetState(BlockEntry entry, string key)
        {
            return entry?.State != null && entry.State.TryGetValue(key, out var value)
                ? value?.ToLowerInvariant()
                : null;
        }

        // ---------- 门 ----------
        // 状态：open（开/关，已有）+ facing（left/right，铰链侧）+ inside（里/外）。
        // 关闭：整格画完整门面（facing=right 时水平翻转）；
        // 打开：只在铰链侧画原材质左边 2px 的竖条（上/下半格用同一张底部门贴图）；
        // inside=true 且关闭时：门面上叠一层暗色，和接触阴影用同一套 alpha。

        /// <summary>门是否打开。缺省按关闭处理。</summary>
        private static bool IsDoorOpen(BlockEntry entry) => GetState(entry, "open") == "true";

        /// <summary>门的铰链是否在右侧（facing=right）。缺省 = 左侧，与未翻转的原材质一致。</summary>
        private static bool IsDoorHingeRight(BlockEntry entry) => GetState(entry, "facing") == "right";

        /// <summary>门的正面是否朝向完整方块的"里面"（关闭时要额外压暗）。</summary>
        private static bool IsDoorInside(BlockEntry entry) => GetState(entry, "inside") == "true";

        /// <summary>门的铰链侧竖条宽度（原材质 2px 换算到像素）；活板门横条厚度同此值。</summary>
        private int GetDoorStripWidth() => Math.Max(1, (int)Math.Round(_tile * 2.0 / 16.0));

        /// <summary>打开的门只占铰链侧一条竖条，阴影也按这条算。</summary>
        private Rectangle GetDoorStripRect(BlockEntry entry, Rectangle cell)
        {
            int width = Math.Min(cell.Width, GetDoorStripWidth());
            int left = IsDoorHingeRight(entry) ? cell.Right - width : cell.Left;
            return new Rectangle(left, cell.Y, width, cell.Height);
        }

        /// <summary>活板门的铰链是否在上侧（facing=top）。缺省 = 下侧，与未翻转的原材质一致。</summary>
        private static bool IsTrapdoorHingeTop(BlockEntry entry) => GetState(entry, "facing") == "top";

        /// <summary>打开的活板门只占铰链侧一条横条（上边或下边 2px），阴影也按这条算。</summary>
        private Rectangle GetTrapdoorStripRect(BlockEntry entry, Rectangle cell)
        {
            int height = Math.Min(cell.Height, GetDoorStripWidth());
            int top = IsTrapdoorHingeTop(entry) ? cell.Top : cell.Bottom - height;
            return new Rectangle(cell.X, top, cell.Width, height);
        }

        /// <summary>
        /// 翻转副本（缓存）。门按水平翻转（铰链左/右），活板门按垂直翻转（铰链下/上）。
        /// 翻转只依赖贴图本身，与缩放无关。
        /// </summary>
        private TextureHandle GetFlippedTexture(TextureHandle source, string key, bool vertical)
        {
            if (source?.Bitmap == null) return source;

            string cacheKey = (key ?? string.Empty) + (vertical ? "|flipY" : "|flipX");
            if (_doorFlipCache.TryGetValue(cacheKey, out TextureHandle cached) && cached.Bitmap != null)
                return cached;

            var flipped = new Bitmap(source.Bitmap.Width, source.Bitmap.Height,
                System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (var gfx = Graphics.FromImage(flipped))
                gfx.DrawImageUnscaled(source.Bitmap, 0, 0);
            flipped.RotateFlip(vertical ? RotateFlipType.RotateNoneFlipY
                                        : RotateFlipType.RotateNoneFlipX);

            var handle = new TextureHandle(flipped);
            _doorFlipCache[cacheKey] = handle;
            return handle;
        }

        /// <summary>
        /// 画门的上下半格。<paramref name="upperHalf"/> 决定关闭状态下用 Top 还是 Bottom 贴图；
        /// 打开时的竖条统一取 Bottom（"单个材质，上下的区域一样"）。
        /// </summary>
        private void DrawDoorHalf(IRenderContext g, BlockEntry door, Rectangle cell, int z,
            bool upperHalf, Color tintColor)
        {
            if (door == null) return;

            bool open = IsDoorOpen(door);
            bool flip = IsDoorHingeRight(door);

            if (open)
            {
                // 铰链侧 2px 竖条：贴图本身不翻转，靠"取哪一侧的源像素"实现镜像
                // （facing=left 取原材质左边 2px，facing=right 取右边 2px）。
                TextureHandle strip = _textures.Get(ResolveDoorTextureId(door, false));
                if (strip == null) return;

                DrawTileCroppedToCell(g, strip, cell, GetDoorStripRect(door, cell), z,
                    tintColor: tintColor);
                return;
            }

            string textureId = ResolveDoorTextureId(door, upperHalf);
            TextureHandle face = _textures.Get(textureId);
            if (face == null) return;

            if (flip)
                face = GetFlippedTexture(face, textureId, vertical: false);

            DrawTile(g, face, cell, z, tintColor: tintColor);

            if (IsDoorInside(door))
                DrawDoorInsideShade(g, cell);
        }

        /// <summary>
        /// 画活板门。状态语义与门一致（open / facing / inside），但它只占一格，
        /// 而且是水平件：铰链分上/下（facing=top/bottom），关闭时整格铺原材质
        /// （top 时上下翻转、inside 压暗），打开时只留铰链侧一条横条。
        /// </summary>
        private void DrawTrapdoor(IRenderContext g, BlockEntry entry, Rectangle cell, int z,
            TextureHandle texture, Color tintColor)
        {
            if (texture == null) return;

            if (IsDoorOpen(entry))
            {
                DrawTileCroppedToCell(g, texture, cell, GetTrapdoorStripRect(entry, cell), z,
                    tintColor: tintColor);
                return;
            }

            if (IsTrapdoorHingeTop(entry))
                texture = GetFlippedTexture(texture, entry.Id, vertical: true);

            DrawTile(g, texture, cell, z, tintColor: tintColor);

            if (IsDoorInside(entry))
                DrawDoorInsideShade(g, cell);
        }

        /// <summary>门朝向结构内部且关闭时，门面上压一层暗色（强度沿用阴影 preset）。</summary>
        private void DrawDoorInsideShade(IRenderContext g, Rectangle cell)
        {
            int[] alphas = GetShadowAlphaLevels();
            if (alphas == null || alphas.Length == 0) return;

            float scale = Math.Clamp(_world.Opacity * _layerFadeAlpha, 0f, 1f);
            int alpha = (int)Math.Round(alphas[alphas.Length - 1] * scale);
            if (alpha <= 0) return;

            g.DrawRect(cell, Color.FromArgb(Math.Min(255, alpha), 0, 0, 0));
        }


        private void DrawTileCroppedToCell(
            IRenderContext g, TextureHandle bmp, Rectangle cell, Rectangle destination, int z,
            int alphaOverride = 255, Color tintColor = default)
        {
            int sourceX = (int)((long)(destination.X - cell.X) * bmp.Width / cell.Width);
            int sourceY = (int)((long)(destination.Y - cell.Y) * bmp.Height / cell.Height);
            int sourceWidth = Math.Max(1, (int)((long)destination.Width * bmp.Width / cell.Width));
            int sourceHeight = Math.Max(1, (int)((long)destination.Height * bmp.Height / cell.Height));
            sourceX = Math.Max(0, Math.Min(sourceX, bmp.Width - 1));
            sourceY = Math.Max(0, Math.Min(sourceY, bmp.Height - 1));
            sourceWidth = Math.Min(sourceWidth, bmp.Width - sourceX);
            sourceHeight = Math.Min(sourceHeight, bmp.Height - sourceY);
            DrawTileRegion(g, bmp, destination,
                new Rectangle(sourceX, sourceY, sourceWidth, sourceHeight), z,
                alphaOverride, tintColor: tintColor);
        }

        private static IEnumerable<string> GetStructuralTextureCandidates(string bare)
        {
            string baseId = bare
                .Replace("_stairs", "", StringComparison.Ordinal)
                .Replace("_slab", "", StringComparison.Ordinal)
                .Replace("_wall", "", StringComparison.Ordinal);

            if (bare == "smooth_stone_slab")
            {
                yield return "minecraft:smooth_stone_slab_side";
                yield return "minecraft:smooth_stone";
                yield break;
            }

            string material = baseId switch
            {
                "brick" => "bricks",
                "stone_brick" => "stone_bricks",
                "deepslate_brick" => "deepslate_bricks",
                "deepslate_tile" => "deepslate_tiles",
                "nether_brick" => "nether_bricks",
                "red_nether_brick" => "red_nether_bricks",
                "prismarine_brick" => "prismarine_bricks",
                "purpur" => "purpur_block",
                "quartz" => "quartz_block",
                "red_sandstone" => "red_sandstone",
                "sandstone" => "sandstone",
                "smooth_red_sandstone" => "red_sandstone",
                "smooth_sandstone" => "sandstone",
                "smooth_quartz" => "quartz_block",
                "cut_copper" => "cut_copper",
                "exposed_cut_copper" => "exposed_cut_copper",
                "oxidized_cut_copper" => "oxidized_cut_copper",
                "weathered_cut_copper" => "weathered_cut_copper",
                "waxed_cut_copper" => "cut_copper",
                "waxed_exposed_cut_copper" => "exposed_cut_copper",
                "waxed_oxidized_cut_copper" => "oxidized_cut_copper",
                "waxed_weathered_cut_copper" => "weathered_cut_copper",
                "oak" => "oak_planks",
                "spruce" => "spruce_planks",
                "birch" => "birch_planks",
                "jungle" => "jungle_planks",
                "acacia" => "acacia_planks",
                "dark_oak" => "dark_oak_planks",
                "mangrove" => "mangrove_planks",
                "cherry" => "cherry_planks",
                "pale_oak" => "pale_oak_planks",
                "poplar" => "poplar_planks",
                "bamboo" => "bamboo_planks",
                "bamboo_mosaic" => "bamboo_mosaic",
                "crimson" => "crimson_planks",
                "warped" => "warped_planks",
                "tuff_brick" => "tuff_bricks",
                "resin_brick" => "resin_bricks",
                "sulfur_brick" => "sulfur_bricks",
                "cinnabar_brick" => "cinnabar_bricks",
                "cobblestone" => "cobblestone",
                "mossy_cobblestone" => "mossy_cobblestone",
                "mossy_stone_brick" => "mossy_stone_bricks",
                "mud_brick" => "mud_bricks",
                "polished_blackstone_brick" => "polished_blackstone_bricks",
                "polished_blackstone" => "polished_blackstone",
                "polished_deepslate" => "polished_deepslate",
                "polished_andesite" => "polished_andesite",
                "polished_diorite" => "polished_diorite",
                "polished_granite" => "polished_granite",
                "polished_tuff" => "polished_tuff",
                "cobbled_deepslate" => "cobbled_deepslate",
                "end_stone_brick" => "end_stone_bricks",
                "blackstone" => "blackstone",
                "basalt" => "basalt",
                "tuff" => "tuff",
                "prismarine" => "prismarine",
                "dark_prismarine" => "dark_prismarine",
                "andesite" => "andesite",
                "diorite" => "diorite",
                "granite" => "granite",
                "petrified_oak" => "oak_planks",
                _ => baseId
            };

            yield return "minecraft:" + material;
            yield return "minecraft:" + baseId;
        }

        /// <summary>
        /// 缁熶竴鐨勮创鍥剧粯鍒跺叆鍙ｃ€?
        /// 按 z 查亮度因子，按 alphaOverride 决定额外透明度。
        /// </summary>
        private void DrawTile(
            IRenderContext g, TextureHandle bmp, Rectangle dest, int z,
            int alphaOverride = 255, Color tintColor = default)
        {
            DrawTileRegion(g, bmp, dest, new Rectangle(0, 0, bmp.Width, bmp.Height),
                z, alphaOverride, tintColor: tintColor);
        }

        private void DrawTileRegion(
            IRenderContext g, TextureHandle bmp, Rectangle dest, Rectangle source, int z,
            int alphaOverride = 255, float? brightnessOverride = null,
            Color tintColor = default)
        {
            float brightness = brightnessOverride ?? _textures.GetBrightnessFactor(z);
            float alpha = alphaOverride / 255f;
            if (_colorBlockAlphaOverride < 255)
                alpha *= _colorBlockAlphaOverride / 255f;

            // 锁定图层：选中层以上淡出、选中层提亮
            alpha *= GetLayerFadeAlpha(z);
            brightness = GetLayerFadeBrightness(z, brightness);

            // 光照色温：静态层是在烘焙位图时乘进去的，这里只处理"逐帧绘制"的动态格
            // （门/床/动画方块），烘焙期间必须跳过，否则会乘两遍。
            if (UseLightingPath && !_bakingLayerBackdrop && _bakeSingleLayer < 0 &&
                LayerUsesLighting(z))
            {
                tintColor = MultiplyTint(tintColor, _lighting.GetAverageTint(_lightCellX, _lightCellY, z));
            }

            // GL 光照：四角亮度再乘到顶点色上（GDI 后端忽略四角，行为与改前一致）。
            // 四角亮度在光照重建时已经烘焙好，这里只做一次数组拷贝。
            if (UseLightingPath && bmp != null && LayerUsesLighting(z) &&
                _lighting.TryGetCorners(_lightCellX, _lightCellY, z, _cornerBuffer))
            {
                float tl = _cornerBuffer[0], tr = _cornerBuffer[1];
                float bl = _cornerBuffer[2], br = _cornerBuffer[3];
                if (_colorLightFloor > 0f)
                {
                    tl = Math.Max(tl, _colorLightFloor);
                    tr = Math.Max(tr, _colorLightFloor);
                    bl = Math.Max(bl, _colorLightFloor);
                    br = Math.Max(br, _colorLightFloor);
                }
                g.DrawTextureWithCorners(bmp, dest, source, alpha, brightness, tintColor, tl, tr, bl, br);
                return;
            }

            g.DrawTexture(bmp, dest, source, alpha, brightness, tintColor);
        }

        /// <summary>涓や釜涔樼畻鑹茬浉涔橈紙default 瑙嗕负鐧借壊锛夈€?/summary>
        private static Color MultiplyTint(Color a, Color b)
        {
            if (a == default) return b;
            if (b == default) return a;
            return Color.FromArgb(
                a.A * b.A / 255,
                a.R * b.R / 255,
                a.G * b.G / 255,
                a.B * b.B / 255);
        }

        public bool IsAllAirAt(int x, int y)
        {
            if (_world?.Layers == null) return true;
            if (x < 0 || x >= _world.SizeX || y < 0 || y >= _world.SizeY) return true;

            foreach (var layer in _world.Layers)
            {
                if (layer?.Blocks == null) continue;
                if (x >= layer.Blocks.Length) continue;
                var col = layer.Blocks[x];
                if (col == null || y >= col.Length) continue;
                var entry = col[y];
                if (entry != null && !string.IsNullOrEmpty(entry.Id) && entry.Id != "EMPTY")
                    return false;
            }
            return true;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            _layerTransitionRunning = false;
            _layerTransitionTimer?.Stop();
            _layerTransitionTimer?.Dispose();
            _layerTransitionTimer = null;

            _particleTimer?.Stop();
            _particleTimer?.Dispose();
            _particleTimer = null;

            _offscreenBakeContext?.Dispose();
            _offscreenBakeContext = null;

            _debrisTextures.Dispose();
            foreach (TextureHandle solid in _solidColorTextures.Values)
                solid?.Dispose();
            _solidColorTextures.Clear();
            try { _glintTexture?.Dispose(); } catch (Exception) { }
            _glintTexture = null;
            _glintTextureOwner = null;

            ReleaseAirGridTile();

            _animationTimer?.Stop();
            _animationTimer?.Dispose();
            _animationTimer = null;

            ReleaseLayerBackdrops();
            ReleaseAirGridBackdrop();
            RecycleActiveParticles();

            if (_shadowCache != null)
            {
                foreach (var row in _shadowCache)
                    if (row != null)
                        foreach (var bmp in row)
                            bmp?.Dispose();
                _shadowCache = null;
            }
            if (_cornerShadowCache != null)
            {
                foreach (var row in _cornerShadowCache)
                    if (row != null)
                        foreach (var bmp in row)
                            bmp?.Dispose();
                _cornerShadowCache = null;
            }
        }
    }
}
