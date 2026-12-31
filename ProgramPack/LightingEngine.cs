// Designed & Programmed By Theseus_Xiusi
using System;
using System.Collections.Generic;
using System.Drawing;

namespace MCDesktop
{
    /// <summary>
    /// 光照图：与 World.Layers 同维度的 Block/Sky 两套 0..15 原始值。
    /// 内部用一维数组存（索引 = (x*SizeY + y)*Layers + z）：多维数组每次访问都要做
    /// 逐维边界检查与乘法，在每格几十次访问的烘焙流程里是明显开销。
    /// </summary>
    public sealed class LightingVolume
    {
        private readonly byte[] _blockLight;
        private readonly byte[] _skyLight;
        public readonly int SizeX;
        public readonly int SizeY;
        public readonly int Layers;

        public LightingVolume(int sizeX, int sizeY, int layers)
        {
            SizeX = Math.Max(0, sizeX);
            SizeY = Math.Max(0, sizeY);
            Layers = Math.Max(0, layers);
            _blockLight = new byte[SizeX * SizeY * Layers];
            _skyLight = new byte[SizeX * SizeY * Layers];
        }

        public bool InBounds(int x, int y, int z) =>
            x >= 0 && x < SizeX && y >= 0 && y < SizeY && z >= 0 && z < Layers;

        /// <summary>调用方需自行保证坐标在界内。</summary>
        public int Index(int x, int y, int z) => (x * SizeY + y) * Layers + z;

        public byte GetBlock(int x, int y, int z) => InBounds(x, y, z) ? _blockLight[Index(x, y, z)] : (byte)0;
        public byte GetSky(int x, int y, int z) => InBounds(x, y, z) ? _skyLight[Index(x, y, z)] : (byte)0;

        public void SetBlock(int x, int y, int z, byte value) => _blockLight[Index(x, y, z)] = value;
        public void SetSky(int x, int y, int z, byte value) => _skyLight[Index(x, y, z)] = value;
    }

    /// <summary>
    /// 光照 BFS 引擎：纯逻辑，不引用 IRenderContext / TextureCache / GL / GDI。
    /// Block Light 跨 Z 传播（跨一层衰减 LightZAttenuation），Sky Light 不跨 Z。
    /// </summary>
    public sealed class LightingEngine
    {
        public const int MaxLevel = 15;

        private readonly Func<string, bool> _isOpaque;
        private readonly Func<int, int, int, byte> _emissionAt;
        private readonly int _zAttenuation;
        private World _world;

        /// <summary>
        /// 天光强度（0..15）。概念上等价于"最顶层图层之上那一层假想全空气层"的每格亮度。
        /// 以后要做昼夜变化 / 太阳角度 / 设置项影响天光，改这个值再调用
        /// <see cref="SetSkyLightLevel"/> 即可（内部会重建光照图）。
        /// </summary>
        private float _skyLightLevel = MaxLevel;

        /// <param name="isOpaque">按方块 id 判定是否阻挡光照。</param>
        /// <param name="emissionAt">按格坐标查方块亮度（0..15，0 表示不发光），可依赖方块 State。</param>
        /// <param name="zAttenuation">方块光跨层衰减。</param>
        /// <param name="skyLightLevel">天光强度 0..15（顶层之上那层假想空气层的亮度）。</param>
        public LightingEngine(World world, Func<string, bool> isOpaque,
            Func<int, int, int, byte> emissionAt, int zAttenuation = 2,
            float skyLightLevel = MaxLevel)
        {
            _isOpaque = isOpaque ?? (_ => false);
            _emissionAt = emissionAt ?? ((x, y, z) => (byte)0);
            _zAttenuation = Math.Max(1, zAttenuation);
            _skyLightLevel = Math.Clamp(skyLightLevel, 0f, MaxLevel);
            Volume = new LightingVolume(0, 0, 0);
            Rebuild(world);
        }

        public LightingVolume Volume { get; private set; }

        // 不透明网格 / 发光网格：Rebuild 时一次性缓存，BFS 与采样都只看这两张表
        private bool[] _opaqueGrid;
        private byte[] _emissionGrid;

        private byte EmissionAt(int x, int y, int z)
        {
            if (_emissionGrid == null) return 0;
            if (x < 0 || x >= Volume.SizeX || y < 0 || y >= Volume.SizeY) return 0;
            if (z < 0 || z >= Volume.Layers) return 0;
            return _emissionGrid[(x * Volume.SizeY + y) * Volume.Layers + z];
        }

        public bool OpaqueAt(int x, int y, int z)
        {
            if (_opaqueGrid == null) return false;
            if (x < 0 || x >= Volume.SizeX || y < 0 || y >= Volume.SizeY) return false;
            if (z < 0 || z >= Volume.Layers) return false;
            return _opaqueGrid[(x * Volume.SizeY + y) * Volume.Layers + z];
        }
        /// <summary>
        /// 渲染用亮度网格：透明格等于 MaxLight，不透明格是"渗入光"（从相邻格逐格衰减得到）。
        /// 不透明方块自身不存光，直接取会恒为 0，导致整面墙全黑，因此单独算一层用于着色。
        /// </summary>
        private byte[] _shadeGrid;

        public byte ShadeAt(int x, int y, int z)
        {
            if (_shadeGrid == null) return 0;
            if (x < 0 || x >= Volume.SizeX || y < 0 || y >= Volume.SizeY) return 0;
            if (z < 0 || z >= Volume.Layers) return 0;
            return _shadeGrid[(x * Volume.SizeY + y) * Volume.Layers + z];
        }

        /// <summary>
        /// 跨 z-1 / z / z+1 取最大的着色亮度。
        /// 注意：着色采样已经改成只看本层（跨层取最大会把上层亮度漏到下层），
        /// 这个方法保留给需要"看整根柱子"的调试/分析用。
        /// </summary>
        public byte ShadeAcrossLayers(int x, int y, int z)
        {
            byte best = 0;
            for (int dz = -1; dz <= 1; dz++)
            {
                if (z + dz < 0 || z + dz >= Volume.Layers) continue;
                byte v = ShadeAt(x, y, z + dz);
                if (v > best) best = v;
            }
            return best;
        }

        /// <summary>
        /// 逐格四角亮度（左上/右上/左下/右下，0..1）的烘焙结果。
        /// 光照只在重建时算，渲染时逐帧只做一次数组拷贝，不重复做采样数学。
        /// 布局：(x * SizeY + y) * Layers + z 后再乘 4。
        /// </summary>
        private float[] _cornerGrid;

        public bool HasCorners => _cornerGrid != null;

        /// <summary>取某格四角亮度写进 dst（长度 ≥4）。越界返回 false。</summary>
        public bool TryGetCorners(int x, int y, int z, float[] dst)
        {
            if (_cornerGrid == null || dst == null || dst.Length < 4) return false;
            if (x < 0 || x >= Volume.SizeX || y < 0 || y >= Volume.SizeY) return false;
            if (z < 0 || z >= Volume.Layers) return false;

            int i = ((x * Volume.SizeY + y) * Volume.Layers + z) * 4;
            dst[0] = _cornerGrid[i];
            dst[1] = _cornerGrid[i + 1];
            dst[2] = _cornerGrid[i + 2];
            dst[3] = _cornerGrid[i + 3];
            return true;
        }

        public bool IsFrozen { get; private set; }
        public double LastRebuildMs { get; private set; }
        public int ZAttenuation => _zAttenuation;

        /// <summary>当前天光强度（0..15），即顶层之上假想空气层的亮度。</summary>
        public float SkyLightLevel => _skyLightLevel;

        /// <summary>
        /// 设置天光强度并重建光照图（昼夜 / 太阳角度 / 设置项的接入点）。
        /// 取值范围 0..15，0 = 完全无天光。
        /// </summary>
        public void SetSkyLightLevel(World world, float level)
        {
            float clamped = Math.Clamp(level, 0f, MaxLevel);
            if (Math.Abs(clamped - _skyLightLevel) < 0.001f) return;

            _skyLightLevel = clamped;
            if (world != null) Rebuild(world);
        }

        /// <summary>亮度衰减曲线指数（来自 World.LightFalloff）。</summary>
        public float Falloff { get; private set; } = 1.15f;

        /// <summary>
        /// 天光色温（乘算色）。默认略偏冷，让露天区域和火光区分开。
        /// </summary>
        public Color SkyTint { get; set; } = Color.FromArgb(225, 235, 255);

        /// <summary>方块光（火光/灯光）色温，默认偏暖。</summary>
        public Color BlockTint { get; set; } = Color.FromArgb(255, 210, 160);

        /// <summary>
        /// 该格"火光占比" 0..1（纯天光 = 0，纯方块光 = 1），跨层取最大与着色采样保持一致。
        /// </summary>
        public float GetBlockShare(int x, int y, int z)
        {
            if (_shareGrid != null && Volume.InBounds(x, y, z))
                return _shareGrid[(x * Volume.SizeY + y) * Volume.Layers + z];
            return ComputeShare(x, y, z);
        }

        private float ComputeShare(int x, int y, int z)
        {
            if (!Volume.InBounds(x, y, z)) return 0f;

            int block = 0, sky = 0;
            for (int dz = -1; dz <= 1; dz++)
            {
                int zz = z + dz;
                if (zz < 0 || zz >= Volume.Layers) continue;
                block = Math.Max(block, Volume.GetBlock(x, y, zz));
                sky = Math.Max(sky, Volume.GetSky(x, y, zz));
            }

            int sum = block + sky;
            return sum <= 0 ? 0f : (float)block / sum;
        }

        /// <summary>该格的天光/火光混色（作为乘算色用）。</summary>
        public Color GetTint(int x, int y, int z)
        {
            return TintOf(GetBlockShare(x, y, z));
        }

        private Color TintOf(float share)
        {
            if (share <= 0.001f) return SkyTint;
            if (share >= 0.999f) return BlockTint;

            return Color.FromArgb(
                (int)Math.Round(SkyTint.R + (BlockTint.R - SkyTint.R) * share),
                (int)Math.Round(SkyTint.G + (BlockTint.G - SkyTint.G) * share),
                (int)Math.Round(SkyTint.B + (BlockTint.B - SkyTint.B) * share));
        }

        /// <summary>
        /// 逐格四角"火光占比"（与亮度角点同样拓扑）。
        /// 亮度是逐像素插值的，如果色温只按整格取值，相邻格的色温差会在格子边界上
        /// 直接跳变，形成一层方块状的色块（尤其在大面积渐变里很明显）。
        /// </summary>
        private float[] _tintShareGrid;

        /// <summary>每格火光占比（跨层取最大），ComputeShare 的结果缓存。</summary>
        private float[] _shareGrid;

        public bool TryGetTintCorners(int x, int y, int z, float[] dst)
        {
            if (_tintShareGrid == null || dst == null || dst.Length < 4) return false;
            if (!Volume.InBounds(x, y, z)) return false;

            int i = ((x * Volume.SizeY + y) * Volume.Layers + z) * 4;
            dst[0] = _tintShareGrid[i];
            dst[1] = _tintShareGrid[i + 1];
            dst[2] = _tintShareGrid[i + 2];
            dst[3] = _tintShareGrid[i + 3];
            return true;
        }

        /// <summary>四角占比的平均 → 整格一个色温（给逐格绘制/粒子用）。</summary>
        public Color GetAverageTint(int x, int y, int z)
        {
            if (!Volume.InBounds(x, y, z)) return GetTint(x, y, z);

            int i = ((x * Volume.SizeY + y) * Volume.Layers + z) * 4;
            if (_tintShareGrid == null) return GetTint(x, y, z);
            return TintOf((_tintShareGrid[i] + _tintShareGrid[i + 1] +
                           _tintShareGrid[i + 2] + _tintShareGrid[i + 3]) * 0.25f);
        }

        public byte MaxLight(int x, int y, int z) =>
            Math.Max(Volume.GetBlock(x, y, z), Volume.GetSky(x, y, z));

        /// <summary>跨 z-1 / z / z+1 取最大（越界层跳过）。</summary>
        public byte MaxLightAcrossLayers(int x, int y, int z)
        {
            byte best = 0;
            for (int dz = -1; dz <= 1; dz++)
            {
                if (z + dz < 0 || z + dz >= Volume.Layers) continue;
                byte v = MaxLight(x, y, z + dz);
                if (v > best) best = v;
            }
            return best;
        }

        // ---------------- 全量 ----------------

        public void Rebuild(World world)
        {
            _world = world;
            float minBrightness = Math.Clamp(world?.LightMinBrightness ?? 0.05f, 0.01f, 0.9f);
            Falloff = Math.Clamp(world?.LightFalloff ?? 1.15f, 0.4f, 4f);
            var watch = System.Diagnostics.Stopwatch.StartNew();

            int sx = world?.SizeX ?? 0;
            int sy = world?.SizeY ?? 0;
            int layers = world?.Layers?.Length ?? 0;

            // Layers 里实际列长可能不一致，取真实值兜底
            if (layers > 0 && world.Layers[0]?.Blocks != null)
            {
                sx = world.Layers[0].Blocks.Length;
                sy = world.Layers[0].Blocks[0]?.Length ?? sy;
            }

            Volume = new LightingVolume(sx, sy, layers);
            if (Volume.SizeX == 0 || Volume.SizeY == 0 || Volume.Layers == 0)
            {
                watch.Stop();
                LastRebuildMs = watch.Elapsed.TotalMilliseconds;
                return;
            }

            FillCellGrids(world);

            ComputeSkyLight();
            ComputeBlockLight();
            ComputeShade();
            BuildBrightnessTable(minBrightness);
            ComputeShareGrid();
            ComputeCorners();
            ComputeTintCorners();

            watch.Stop();
            LastRebuildMs = watch.Elapsed.TotalMilliseconds;
        }

        /// <summary>
        /// 一次扫描把"发光强度 / 是否挡光"都缓存下来：
        /// 发光方块本身不能算不透明，否则它既发不出光、又会挡住自己。
        /// 挡光判定与"无状态方块的发光强度"都只取决于方块 id，
        /// 按 id 记忆一次即可 —— 一个世界里几十种 id、几万个格子，省下的重复判定很可观。
        /// 带 State 的方块（点亮的营火之类）发光值可能随状态变化，逐格现算。
        /// </summary>
        private void FillCellGrids(World world)
        {
            int sx = Volume.SizeX, sy = Volume.SizeY, layers = Volume.Layers;
            _opaqueGrid = new bool[sx * sy * layers];
            _emissionGrid = new byte[sx * sy * layers];

            var opacityCache = new Dictionary<string, bool>(StringComparer.Ordinal);
            var emissionCache = new Dictionary<string, byte>(StringComparer.Ordinal);

            for (int z = 0; z < layers; z++)
            {
                LayerData layer = world?.Layers != null && z < world.Layers.Length ? world.Layers[z] : null;
                if (layer?.Blocks == null) continue;

                for (int x = 0; x < sx; x++)
                {
                    BlockEntry[] column = x < layer.Blocks.Length ? layer.Blocks[x] : null;
                    if (column == null) continue;

                    for (int y = 0; y < sy; y++)
                    {
                        int i = (x * sy + y) * layers + z;
                        BlockEntry entry = y < column.Length ? column[y] : null;
                        string id = entry?.Id;
                        if (string.IsNullOrEmpty(id) || id == "EMPTY" ||
                            id == "(door)" || id == "(bed)")
                        {
                            continue;
                        }

                        if (ColorBlockParser.IsColorBlock(id))
                        {
                            ColorBlockParser.TryParse(id, entry.State, out ColorBlockData colorData);
                            _emissionGrid[i] = (byte)Math.Clamp(colorData?.Brightness ?? 0, 0, MaxLevel);
                            _opaqueGrid[i] = colorData?.IsTransparent != true;
                            continue;
                        }

                        byte emission;
                        bool hasState = entry.State != null && entry.State.Count > 0;
                        if (!hasState)
                        {
                            if (!emissionCache.TryGetValue(id, out emission))
                            {
                                emission = _emissionAt(x, y, z);
                                emissionCache[id] = emission;
                            }
                        }
                        else
                        {
                            emission = _emissionAt(x, y, z);
                        }

                        bool opaque = false;
                        if (emission == 0)
                        {
                            if (!opacityCache.TryGetValue(id, out opaque))
                            {
                                opaque = _isOpaque(id);
                                opacityCache[id] = opaque;
                            }
                        }

                        _emissionGrid[i] = emission;
                        _opaqueGrid[i] = opaque;
                    }
                }
            }
        }

        private string IdAt(int x, int y, int z)
        {
            if (_world?.Layers == null || z < 0 || z >= _world.Layers.Length) return null;
            LayerData layer = _world.Layers[z];
            if (layer?.Blocks == null || x < 0 || x >= layer.Blocks.Length) return null;
            BlockEntry[] column = layer.Blocks[x];
            if (column == null || y < 0 || y >= column.Length) return null;
            return column[y]?.Id;
        }

        /// <summary>
        /// Sky Light：天空光自上而下逐列传播。
        /// 概念上在最顶层图层之前还有一层"不可见、不可编辑的假想全空气层"，
        /// 它每一格的亮度 = <see cref="_skyLightLevel"/>（天光强度，留给昼夜/角度变化用）。
        /// 规则：
        ///   · 空气格 → 原样透光，把亮度继续传给下一层；
        ///   · 不透明格 → 自身就按"照到它上面的天光"着色（这样地板/墙顶不会被算成全黑），
        ///     但光不再往下传，所以屋顶能正确挡住室内；
        ///   · 同层再做一次 4 向扩散，让侧面漏光自然衰减。
        /// </summary>
        private void ComputeSkyLight()
        {
            int sx = Volume.SizeX, sy = Volume.SizeY, layers = Volume.Layers;
            var queue = new Queue<(int X, int Y, int Z)>();

            byte sky = (byte)Math.Clamp((int)Math.Round(_skyLightLevel), 0, MaxLevel);
            var column = new byte[sx * sy];
            for (int i = 0; i < column.Length; i++)
                column[i] = sky;

            for (int z = layers - 1; z >= 0; z--)
            {
                for (int x = 0; x < sx; x++)
                {
                    for (int y = 0; y < sy; y++)
                    {
                        int ci = x * sy + y;
                        byte fromAbove = column[ci];
                        Volume.SetSky(x, y, z, fromAbove);

                        if (OpaqueAt(x, y, z))
                        {
                            // 不透明：本格吃这份天光，但把它挡住，下面变暗
                            column[ci] = 0;
                        }
                        else if (fromAbove > 1)
                        {
                            queue.Enqueue((x, y, z));
                        }
                    }
                }
            }

            SpreadHorizontal(queue);
        }

        private void SpreadHorizontal(Queue<(int X, int Y, int Z)> queue)
        {
            while (queue.Count > 0)
            {
                (int x, int y, int z) = queue.Dequeue();
                int level = Volume.GetSky(x, y, z);
                if (level <= 1) continue;

                TrySpreadHorizontal(queue, x + 1, y, z, level - 1);
                TrySpreadHorizontal(queue, x - 1, y, z, level - 1);
                TrySpreadHorizontal(queue, x, y + 1, z, level - 1);
                TrySpreadHorizontal(queue, x, y - 1, z, level - 1);
            }
        }

        private void TrySpreadHorizontal(Queue<(int, int, int)> queue, int x, int y, int z, int value)
        {
            if (value <= 0) return;
            if (x < 0 || x >= Volume.SizeX || y < 0 || y >= Volume.SizeY) return;
            if (z < 0 || z >= Volume.Layers) return;
            if (OpaqueAt(x, y, z)) return;
            if (Volume.GetSky(x, y, z) >= value) return;

            Volume.SetSky(x, y, z, (byte)value);
            queue.Enqueue((x, y, z));
        }

        /// <summary>Block Light：3D BFS，同层衰减 1，跨层衰减 zAttenuation。单队列取最大即可（只做全量）。</summary>
        private void ComputeBlockLight()
        {
            var queue = new Queue<(int X, int Y, int Z)>();

            for (int z = 0; z < Volume.Layers; z++)
            {
                for (int x = 0; x < Volume.SizeX; x++)
                {
                    for (int y = 0; y < Volume.SizeY; y++)
                    {
                        byte emission = EmissionAt(x, y, z);
                        if (emission == 0) continue;

                        Volume.SetBlock(x, y, z, emission);
                        queue.Enqueue((x, y, z));
                    }
                }
            }

            while (queue.Count > 0)
            {
                (int x, int y, int z) = queue.Dequeue();
                int level = Volume.GetBlock(x, y, z);
                if (level <= 1) continue;

                TrySpreadBlock(queue, x + 1, y, z, level - 1);
                TrySpreadBlock(queue, x - 1, y, z, level - 1);
                TrySpreadBlock(queue, x, y + 1, z, level - 1);
                TrySpreadBlock(queue, x, y - 1, z, level - 1);
                TrySpreadBlock(queue, x, y, z + 1, level - _zAttenuation);
                TrySpreadBlock(queue, x, y, z - 1, level - _zAttenuation);
            }
        }

        private void TrySpreadBlock(Queue<(int, int, int)> queue, int x, int y, int z, int value)
        {
            if (value <= 0) return;
            if (x < 0 || x >= Volume.SizeX || y < 0 || y >= Volume.SizeY) return;
            if (z < 0 || z >= Volume.Layers) return;
            if (OpaqueAt(x, y, z)) return;
            if (Volume.GetBlock(x, y, z) >= value) return;

            Volume.SetBlock(x, y, z, (byte)value);
            queue.Enqueue((x, y, z));
        }

        /// <summary>
        /// 着色网格：非不透明格直接用光照值；不透明格取"朝向它、且是空气的那一侧"的亮度
        /// （相当于方块的受光面），不再按固定步长向内渗光。
        /// 旧实现每步 -3 一路渗进不透明格，会让厚墙内部、封闭房间深处也带亮度，
        /// 而且那 3 级衰减没有任何物理依据。
        /// 只在重建时算一次。
        /// </summary>
        private void ComputeShade()
        {
            int sx = Volume.SizeX, sy = Volume.SizeY, layers = Volume.Layers;
            _shadeGrid = new byte[sx * sy * layers];

            for (int z = 0; z < layers; z++)
                for (int x = 0; x < sx; x++)
                    for (int y = 0; y < sy; y++)
                        _shadeGrid[(x * sy + y) * layers + z] = MaxLight(x, y, z);

            // 第二遍：不透明格按"裸露面"取相邻空气格的亮度（只取非不透明邻居，不向内扩散）
            for (int z = 0; z < layers; z++)
                for (int x = 0; x < sx; x++)
                    for (int y = 0; y < sy; y++)
                    {
                        if (!OpaqueAt(x, y, z)) continue;

                        int i = (x * sy + y) * layers + z;
                        byte best = _shadeGrid[i];
                        best = Math.Max(best, AirShade(x + 1, y, z));
                        best = Math.Max(best, AirShade(x - 1, y, z));
                        best = Math.Max(best, AirShade(x, y + 1, z));
                        best = Math.Max(best, AirShade(x, y - 1, z));
                        best = Math.Max(best, AirShade(x, y, z + 1));
                        best = Math.Max(best, AirShade(x, y, z - 1));
                        _shadeGrid[i] = best;
                    }
        }

        /// <summary>邻居是非不透明格时返回它的亮度，否则返回 0（光不穿过实体传播）。</summary>
        private byte AirShade(int x, int y, int z)
        {
            if (x < 0 || x >= Volume.SizeX || y < 0 || y >= Volume.SizeY) return 0;
            if (z < 0 || z >= Volume.Layers) return 0;
            if (OpaqueAt(x, y, z)) return 0;
            return _shadeGrid[(x * Volume.SizeY + y) * Volume.Layers + z];
        }

        /// <summary>
        /// 亮度查表：0..15 四格求平均后只可能是 61 种值（sum/4，sum = 0..60），
        /// 每次 Math.Pow 都要几十纳秒，烘焙时每格要算 4 个角，直接查表更划算。
        /// </summary>
        private float[] _brightnessTable;

        private void BuildBrightnessTable(float minBrightness)
        {
            if (_brightnessTable == null) _brightnessTable = new float[61];
            for (int sum = 0; sum <= 60; sum++)
                _brightnessTable[sum] = LightingSampler.Normalize(sum / 4f, minBrightness, Falloff);
        }

        internal float TableBrightness(int sum) =>
            _brightnessTable != null ? _brightnessTable[sum] : LightingSampler.Normalize(sum / 4f);

        /// <summary>
        /// 顶点网格：每格 4 个角要用"落在该顶点上的 4 个格"求和，而每个顶点会被 4 个相邻格共用。
        /// 先把所有顶点的和算一遍（(sx+1)×(sy+1) 个顶点 × 4 次读），再把它们填进格的 4 个角，
        /// 读取次数比"每格各算 4 个角 × 4 格"少 4 倍。
        /// </summary>
        private int[] _vertexBrightnessSum;
        private float[] _vertexShare;

        /// <summary>把每格四角亮度一次算好存起来；渲染时不做任何插值数学。</summary>
        private void ComputeCorners()
        {
            int sx = Volume.SizeX, sy = Volume.SizeY, layers = Volume.Layers;
            ComputeVertexGrids();
            _cornerGrid = new float[sx * sy * layers * 4];

            // 顶点表的行宽是 vh = sy + 1（y 是内层维度），必须和 ComputeVertexGrids 的写法一致。
            // 用 vw 当行宽在 sizeX == sizeY 时碰巧看不出问题，非方形世界会读到别的顶点甚至越界。
            int vh = sy + 1;
            for (int z = 0; z < layers; z++)
                for (int x = 0; x < sx; x++)
                    for (int y = 0; y < sy; y++)
                    {
                        int o = ((x * sy + y) * layers + z) * 4;
                        int vTL = (x * vh + (y + 1)) * layers + z;
                        int vTR = ((x + 1) * vh + (y + 1)) * layers + z;
                        int vBL = (x * vh + y) * layers + z;
                        int vBR = ((x + 1) * vh + y) * layers + z;

                        _cornerGrid[o] = TableBrightness(_vertexBrightnessSum[vTL]);
                        _cornerGrid[o + 1] = TableBrightness(_vertexBrightnessSum[vTR]);
                        _cornerGrid[o + 2] = TableBrightness(_vertexBrightnessSum[vBL]);
                        _cornerGrid[o + 3] = TableBrightness(_vertexBrightnessSum[vBR]);
                    }
        }

        /// <summary>顶点亮度之和 + 顶点火光占比平均，两张表一次算完（角点与色温共用）。</summary>
        private void ComputeVertexGrids()
        {
            int sx = Volume.SizeX, sy = Volume.SizeY, layers = Volume.Layers;
            int vw = sx + 1, vh = sy + 1;
            _vertexBrightnessSum = new int[vw * vh * layers];
            _vertexShare = new float[vw * vh * layers];

            for (int z = 0; z < layers; z++)
                for (int vy = 0; vy < vh; vy++)
                {
                    int y0 = vy - 1 < 0 ? 0 : (vy - 1 >= sy ? sy - 1 : vy - 1);
                    int y1 = vy >= sy ? sy - 1 : vy;
                    for (int vx = 0; vx < vw; vx++)
                    {
                        int x0 = vx - 1 < 0 ? 0 : (vx - 1 >= sx ? sx - 1 : vx - 1);
                        int x1 = vx >= sx ? sx - 1 : vx;

                        int sum = _shadeGrid[(x0 * sy + y0) * layers + z];
                        sum += _shadeGrid[(x1 * sy + y0) * layers + z];
                        sum += _shadeGrid[(x0 * sy + y1) * layers + z];
                        sum += _shadeGrid[(x1 * sy + y1) * layers + z];

                        int vi = (vx * vh + vy) * layers + z;
                        _vertexBrightnessSum[vi] = sum;
                        _vertexShare[vi] = 0.25f * (
                            _shareGrid[(x0 * sy + y0) * layers + z] +
                            _shareGrid[(x1 * sy + y0) * layers + z] +
                            _shareGrid[(x0 * sy + y1) * layers + z] +
                            _shareGrid[(x1 * sy + y1) * layers + z]);
                    }
                }
        }

        /// <summary>每格火光占比（跨层取最大），角点插值直接查这张表。</summary>
        private void ComputeShareGrid()
        {
            int sx = Volume.SizeX, sy = Volume.SizeY, layers = Volume.Layers;
            _shareGrid = new float[sx * sy * layers];

            for (int z = 0; z < layers; z++)
                for (int x = 0; x < sx; x++)
                    for (int y = 0; y < sy; y++)
                        _shareGrid[(x * sy + y) * layers + z] = ComputeShare(x, y, z);
        }

        /// <summary>四角火光占比（与亮度角点同拓扑），供逐像素色温插值。</summary>
        private void ComputeTintCorners()
        {
            int sx = Volume.SizeX, sy = Volume.SizeY, layers = Volume.Layers;
            _tintShareGrid = new float[sx * sy * layers * 4];

            // 同 ComputeCorners：顶点表行宽是 vh = sy + 1
            int vh = sy + 1;
            for (int z = 0; z < layers; z++)
                for (int x = 0; x < sx; x++)
                    for (int y = 0; y < sy; y++)
                    {
                        int o = ((x * sy + y) * layers + z) * 4;
                        _tintShareGrid[o] = _vertexShare[(x * vh + (y + 1)) * layers + z];
                        _tintShareGrid[o + 1] = _vertexShare[((x + 1) * vh + (y + 1)) * layers + z];
                        _tintShareGrid[o + 2] = _vertexShare[(x * vh + y) * layers + z];
                        _tintShareGrid[o + 3] = _vertexShare[((x + 1) * vh + y) * layers + z];
                    }
        }

        // ---------------- 增量 / 冻结 ----------------

        /// <summary>
        /// 增量更新。冻结（编辑模式）时直接返回。
        /// 目前仍是全量重算（已经做到 6912 格 ≈ 5ms 量级），
        /// 但会返回"这次改动可能影响到的格矩形"，渲染器据此只需重烘那一块，
        /// 不必整幅重建位图 —— 大画布上这一条比省掉重算本身更值钱。
        /// </summary>
        public void ApplyChanges(World world, int layer, IReadOnlyList<BlockChange> changes,
            List<(int Layer, Rectangle Cells)> outRegions = null, bool force = false)
        {
            if (IsFrozen && !force) return;
            if (changes == null || changes.Count == 0) return;
            Rebuild(world);

            if (outRegions != null)
                GetChangeRegions(layer, changes, outRegions);
        }

        /// <summary>
        /// 一次方块变化在光照上的影响范围（保守上界，只会大不会小）：
        ///   · 同层光最远传 MaxLevel 格 → 平面 ±MaxLevel；
        ///   · 方块光跨层衰减 zAttenuation → 层向 ±ceil(MaxLevel / zAttenuation)；
        ///   · 天空光逐列向下传播 → 变化层以下的每一层都可能变；
        ///   · 接触阴影 / 角点插值还要读邻格 → 再各扩 1 格（合计 +2）。
        /// 调用方可以按这个矩形只重画一小块，矩形外的像素保证不受影响。
        /// </summary>
        public void GetChangeRegions(int layer, IReadOnlyList<BlockChange> changes,
            List<(int Layer, Rectangle Cells)> outRegions)
        {
            if (outRegions == null) return;
            outRegions.Clear();
            if (changes == null || changes.Count == 0) return;
            if (_opaqueGrid == null || Volume.Layers <= 0) return;
            if (layer < 0 || layer >= Volume.Layers) return;

            int sx = Volume.SizeX, sy = Volume.SizeY, top = Volume.Layers - 1;
            int margin = MaxLevel + 2;
            int zSpread = (MaxLevel + _zAttenuation - 1) / _zAttenuation + 2;
            int zLow = 0;                                       // 天光向下传播
            int zHigh = Math.Min(top, layer + zSpread);

            var worldCells = new Rectangle(0, 0, sx, sy);
            var byLayer = new Rectangle?[zHigh - zLow + 1];

            for (int i = 0; i < changes.Count; i++)
            {
                BlockChange change = changes[i];
                if (change == null) continue;

                var cells = new Rectangle(change.X - margin, change.Y - margin,
                    margin * 2 + 1, margin * 2 + 1);
                cells.Intersect(worldCells);
                if (cells.Width <= 0 || cells.Height <= 0) continue;

                for (int z = zLow; z <= zHigh; z++)
                {
                    int k = z - zLow;
                    byLayer[k] = byLayer[k].HasValue
                        ? Rectangle.Union(byLayer[k].Value, cells)
                        : cells;
                }
            }

            for (int z = zLow; z <= zHigh; z++)
                if (byLayer[z - zLow].HasValue)
                    outRegions.Add((z, byLayer[z - zLow].Value));
        }

        public void Freeze() => IsFrozen = true;

        public void Unfreeze(World world)
        {
            IsFrozen = false;
            Rebuild(world);
        }
    }

    /// <summary>角采样：每个 tile 的 4 个角，各自对 4 个格 × z-1/z/z+1 取最大值后平均。</summary>
    public static class LightingSampler
    {
        /// <summary>
        /// 返回 [左上, 右上, 左下, 右下]，0..1。
        /// 每个角取"落在该顶点上的 4 个格"平均（与 MC 平滑光照一致）：
        /// 相邻两个 tile 共享顶点时算出来的值必然相同，画面才不会出现硬接缝。
        /// </summary>
        public static float[] SampleTileCorners(LightingEngine engine, int x, int y, int z, float minBrightness = 0.05f)
        {
            var corners = new float[4];
            if (engine != null) SampleTileCorners(engine, x, y, z, minBrightness, corners, 0);
            return corners;
        }

        /// <summary>写入 dst[offset..offset+3]（烘焙与渲染都走这个重载，避免每格一次分配）。</summary>
        public static void SampleTileCorners(LightingEngine engine, int x, int y, int z,
            float[] dst, int offset)
        {
            // 左上顶点 (x, y+1) / 右上 (x+1, y+1) / 左下 (x, y) / 右下 (x+1, y)
            dst[offset] = Average(engine, x, y, z, x - 1, y, x, y + 1, x - 1, y + 1);
            dst[offset + 1] = Average(engine, x, y, z, x + 1, y, x, y + 1, x + 1, y + 1);
            dst[offset + 2] = Average(engine, x, y, z, x - 1, y, x, y - 1, x - 1, y - 1);
            dst[offset + 3] = Average(engine, x, y, z, x + 1, y, x, y - 1, x + 1, y - 1);
        }

        /// <summary>保留旧签名（不带 engine 的查表），供外部一次性采样用。</summary>
        public static void SampleTileCorners(LightingEngine engine, int x, int y, int z,
            float minBrightness, float[] dst, int offset)
        {
            if (engine == null || dst == null) return;
            float falloff = engine.Falloff;
            dst[offset] = AverageSlow(engine, x, y, z, x - 1, y, x, y + 1, x - 1, y + 1, minBrightness, falloff);
            dst[offset + 1] = AverageSlow(engine, x, y, z, x + 1, y, x, y + 1, x + 1, y + 1, minBrightness, falloff);
            dst[offset + 2] = AverageSlow(engine, x, y, z, x - 1, y, x, y - 1, x - 1, y - 1, minBrightness, falloff);
            dst[offset + 3] = AverageSlow(engine, x, y, z, x + 1, y, x, y - 1, x + 1, y - 1, minBrightness, falloff);
        }

        private static float Average(LightingEngine engine, int sx, int sy, int sz,
            int ax, int ay, int bx, int by, int cx, int cy)
        {
            int total = CellLight(engine, sx, sy, sz);
            total += CellLight(engine, ax, ay, sz);
            total += CellLight(engine, bx, by, sz);
            total += CellLight(engine, cx, cy, sz);
            return engine.TableBrightness(total);
        }

        private static float AverageSlow(LightingEngine engine, int sx, int sy, int sz,
            int ax, int ay, int bx, int by, int cx, int cy, float minBrightness, float falloff)
        {
            int total = CellLight(engine, sx, sy, sz);
            total += CellLight(engine, ax, ay, sz);
            total += CellLight(engine, bx, by, sz);
            total += CellLight(engine, cx, cy, sz);
            return Normalize(total / 4f, minBrightness, falloff);
        }

        /// <summary>
        /// 四角"火光占比"，拓扑与 <see cref="SampleTileCorners"/> 完全一致，
        /// 这样逐像素插值出来的色温和亮度才会在格边连续。
        /// </summary>
        public static void SampleTintCorners(LightingEngine engine, int x, int y, int z,
            float[] dst, int offset)
        {
            if (engine == null || dst == null) return;

            dst[offset] = AverageShare(engine, x, y, z, x - 1, y, x, y + 1, x - 1, y + 1);
            dst[offset + 1] = AverageShare(engine, x, y, z, x + 1, y, x, y + 1, x + 1, y + 1);
            dst[offset + 2] = AverageShare(engine, x, y, z, x - 1, y, x, y - 1, x - 1, y - 1);
            dst[offset + 3] = AverageShare(engine, x, y, z, x + 1, y, x, y - 1, x + 1, y - 1);
        }

        private static float AverageShare(LightingEngine engine, int sx, int sy, int sz,
            int ax, int ay, int bx, int by, int cx, int cy)
        {
            float total = ShareAt(engine, sx, sy, sz);
            total += ShareAt(engine, ax, ay, sz);
            total += ShareAt(engine, bx, by, sz);
            total += ShareAt(engine, cx, cy, sz);
            return total * 0.25f;
        }

        /// <summary>单格占比；越界夹到边界格（与 <see cref="CellLight"/> 同规则）。</summary>
        private static float ShareAt(LightingEngine engine, int x, int y, int z)
        {
            if (x < 0) x = 0;
            else if (x >= engine.Volume.SizeX) x = engine.Volume.SizeX - 1;
            if (y < 0) y = 0;
            else if (y >= engine.Volume.SizeY) y = engine.Volume.SizeY - 1;
            return engine.GetBlockShare(x, y, z);
        }

        /// <summary>
        /// 单格采样值：直接用着色网格（不透明方块已经算好渗入光）。
        /// 越界坐标夹到边界格，而不是补 0/补自身：
        /// 夹取是"同一个虚拟格"，相邻两块算出来的共享顶点亮度才会完全相等，
        /// 否则世界边缘和每块交界处都会出现一条硬接缝。
        /// 只取本层：跨层取最大会让上层的亮度直接漏到下层（屋顶/地板形同不存在）。
        /// </summary>
        private static byte CellLight(LightingEngine engine, int x, int y, int z)
        {
            if (x < 0) x = 0;
            else if (x >= engine.Volume.SizeX) x = engine.Volume.SizeX - 1;
            if (y < 0) y = 0;
            else if (y >= engine.Volume.SizeY) y = engine.Volume.SizeY - 1;
            return engine.ShadeAt(x, y, z);
        }

        /// <summary>默认衰减指数（可被 GlobalConfig.Settings.LightFalloff 覆盖）。</summary>
        public const float DefaultFalloff = 1.15f;

        /// <summary>0..15 → 0..1；0 映射到 minBrightness，15 映射到 1.0。</summary>
        public static float Normalize(float level, float minBrightness = 0.05f,
            float falloff = DefaultFalloff)
        {
            if (level <= 0f) return minBrightness;
            float t = Math.Min(1f, level / LightingEngine.MaxLevel);
            return minBrightness + (1f - minBrightness) * (float)Math.Pow(t, falloff);
        }
    }
}
