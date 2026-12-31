// Designed & Programmed By Theseus_Xiusi
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace MCDesktop
{
    /// <summary>
    /// 快捷栏悬浮窗图标解析：优先 item 贴图（Texture/Items/{bare}.png），
    /// 没有 item 贴图再按方块贴图 + RenderRules 风格裁剪并整体等比缩小居中；纯色方块直接画纯色。
    /// 结果按 type|id|state|size 缓存，贴图包/世界切换时 Clear()。
    /// </summary>
    public sealed class HotbarIconResolver : IDisposable
    {
        private const int Canvas = 16;
        private const int MaxCacheEntries = 4096;
        // 方块贴图回退成物品栏图标时整体缩到 14/16 并居中，留出物品图标感的透明边距，样式不裁剪。
        private const double BlockDerivedIconScale = 0.875;
        private static readonly Color MissingColor = Color.FromArgb(255, 255, 0, 255);

        // 物品只有状态贴图（时钟/指南针/弩等）时，用对应状态贴图作为静态物品图标。
        private static readonly Dictionary<string, string> ItemTextureFallbacks =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["clock"] = "clock_00",
                ["compass"] = "compass_00",
                ["recovery_compass"] = "recovery_compass_00",
                ["light"] = "light_00",
                ["crossbow"] = "crossbow_standby",
                ["tipped_arrow"] = "tipped_arrow_base",
                ["debug_stick"] = "stick",
            };

        // 方块没有同名贴图时，用最接近的静态帧/阶段贴图作为物品栏图标。
        private static readonly Dictionary<string, string> BlockTextureFallbacks =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["beetroots"] = "beetroots_stage0",
                ["carrots"] = "carrots_stage0",
                ["potatoes"] = "potatoes_stage0",
                ["wheat"] = "wheat_stage0",
                ["nether_wart"] = "nether_wart_stage0",
                ["cocoa"] = "cocoa_stage0",
                ["sweet_berry_bush"] = "sweet_berry_bush_stage0",
                ["torchflower_crop"] = "torchflower_crop_stage0",
                ["shelf_mushroom"] = "shelf_mushroom_stage0",
                ["frosted_ice"] = "frosted_ice_0",
                ["suspicious_gravel"] = "suspicious_gravel_0",
                ["suspicious_sand"] = "suspicious_sand_0",
                ["powder"] = "powder_snow",
                ["mushroom_block"] = "brown_mushroom_block",
                ["redstone_wire"] = "redstone_dust_dot",
                ["sculk_shrieker_can_summon"] = "sculk_shrieker_top",
                ["test_block"] = "test_block_start",
                ["trial_spawner"] = "trial_spawner_side_inactive",
            };

        private readonly Func<TextureCache> _texturesProvider;
        private readonly Func<BlockRegistry> _registryProvider;
        private readonly object _sync = new object();
        private readonly Dictionary<string, LinkedListNode<CacheEntry>> _cache =
            new(StringComparer.OrdinalIgnoreCase);
        private readonly LinkedList<CacheEntry> _lru = new LinkedList<CacheEntry>();
        private readonly List<Bitmap> _retired = new List<Bitmap>();
        private readonly HashSet<string> _missingLogged = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private int _generation;
        private Bitmap _glintBitmap;
        private TextureCache _glintOwner;
        private volatile bool _disposed;

        private sealed class CacheEntry
        {
            public string Key;
            public Bitmap Bitmap;
        }

        public HotbarIconResolver(Func<TextureCache> texturesProvider, Func<BlockRegistry> registryProvider)
        {
            _texturesProvider = texturesProvider ?? throw new ArgumentNullException(nameof(texturesProvider));
            _registryProvider = registryProvider ?? throw new ArgumentNullException(nameof(registryProvider));
        }

        public Bitmap Resolve(string type, string id, Dictionary<string, string> state, int iconSize)
        {
            if (_disposed) return null;
            if (string.IsNullOrWhiteSpace(id) ||
                string.Equals(type, "Empty", StringComparison.OrdinalIgnoreCase))
                return null;

            iconSize = Math.Clamp(iconSize, 1, 512);
            string key = BuildKey(type, id, state, iconSize);
            Bitmap cached = TryGetCached(key);
            if (cached != null)
                return cached;

            Bitmap icon = BuildIconSafe(id, state, iconSize);
            lock (_sync)
            {
                if (_disposed)
                {
                    icon?.Dispose();
                    return null;
                }
                if (_cache.TryGetValue(key, out LinkedListNode<CacheEntry> existing))
                {
                    TouchLocked(existing);
                    icon?.Dispose();
                    return existing.Value.Bitmap;
                }
                AddLocked(key, icon);
            }
            return icon;
        }

        /// <summary>后台预加载：只填充缓存，失败静默，不阻塞 UI 线程。</summary>
        public bool Prefetch(string type, string id, Dictionary<string, string> state, int iconSize)
        {
            if (_disposed)
                return false;
            if (string.IsNullOrWhiteSpace(id) ||
                string.Equals(type, "Empty", StringComparison.OrdinalIgnoreCase))
                return false;

            iconSize = Math.Clamp(iconSize, 1, 512);
            string key = BuildKey(type, id, state, iconSize);
            int generation;
            lock (_sync)
            {
                if (_disposed)
                    return false;
                if (_cache.ContainsKey(key))
                    return true;
                generation = _generation;
            }

            Bitmap icon = BuildIconSafe(id, state, iconSize);
            lock (_sync)
            {
                if (_disposed || generation != _generation)
                {
                    icon?.Dispose();
                    return false;
                }
                if (_cache.ContainsKey(key))
                {
                    icon?.Dispose();
                    return true;
                }
                AddLocked(key, icon);
            }
            return true;
        }

        private Bitmap BuildIconSafe(string id, Dictionary<string, string> state, int iconSize)
        {
            Bitmap icon = null;
            try
            {
                icon = BuildIcon(id, state, iconSize);
            }
            catch (Exception ex)
            {
                LogMissingOnce(id, "图标生成失败：" + ex.Message);
            }

            if (icon == null)
            {
                LogMissingOnce(id, "缺少 item 与方块贴图");
                icon = CreateMissingIcon(iconSize);
            }
            return icon;
        }

        private Bitmap TryGetCached(string key)
        {
            lock (_sync)
            {
                if (_disposed)
                    return null;
                if (!_cache.TryGetValue(key, out LinkedListNode<CacheEntry> node))
                    return null;
                TouchLocked(node);
                return node.Value.Bitmap;
            }
        }

        private void TouchLocked(LinkedListNode<CacheEntry> node)
        {
            if (node == null || node.List == null || node.List.First == node)
                return;
            _lru.Remove(node);
            _lru.AddFirst(node);
        }

        private void AddLocked(string key, Bitmap icon)
        {
            if (icon == null)
                return;
            var node = _lru.AddFirst(new CacheEntry { Key = key, Bitmap = icon });
            _cache[key] = node;
            while (_cache.Count > MaxCacheEntries && _lru.Last != null)
            {
                LinkedListNode<CacheEntry> last = _lru.Last;
                _lru.RemoveLast();
                _cache.Remove(last.Value.Key);
                _retired.Add(last.Value.Bitmap);
            }
        }

        public void Clear()
        {
            List<Bitmap> dispose;
            lock (_sync)
            {
                _generation++;
                dispose = new List<Bitmap>(_cache.Count + _retired.Count + 1);
                foreach (CacheEntry entry in _lru)
                {
                    if (entry?.Bitmap != null)
                        dispose.Add(entry.Bitmap);
                }
                dispose.AddRange(_retired);
                _cache.Clear();
                _lru.Clear();
                _retired.Clear();
                if (_glintBitmap != null)
                    dispose.Add(_glintBitmap);
                _glintBitmap = null;
                _glintOwner = null;
            }
            foreach (Bitmap bitmap in dispose)
            {
                try { bitmap?.Dispose(); } catch (Exception) { }
            }
        }

        private Bitmap EnsureGlintBitmap()
        {
            TextureCache textures = _texturesProvider?.Invoke();
            lock (_sync)
            {
                if (_disposed)
                    return null;
                if (textures == null)
                    return _glintBitmap;
                if (_glintBitmap != null && ReferenceEquals(_glintOwner, textures))
                    return _glintBitmap;
                try { _glintBitmap?.Dispose(); } catch (Exception) { }
                _glintBitmap = null;
                _glintOwner = textures;
                _glintBitmap = GlintTexture.Load(textures);
                return _glintBitmap;
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Clear();
        }

        private string BuildKey(string type, string id, Dictionary<string, string> state, int size)
        {
            var sb = new StringBuilder();
            sb.Append(type ?? string.Empty).Append('|').Append(id ?? string.Empty).Append('|');
            if (state != null && state.Count > 0)
            {
                foreach (KeyValuePair<string, string> pair in state.OrderBy(p => p.Key, StringComparer.Ordinal))
                    sb.Append(pair.Key).Append('=').Append(pair.Value).Append(';');
            }
            sb.Append('|').Append(size);
            return sb.ToString();
        }

        private Bitmap BuildIcon(string id, Dictionary<string, string> state, int size)
        {
            if (ColorBlockParser.IsColorBlock(id))
            {
                ColorBlockParser.TryParse(id, state, out ColorBlockData colorData);
                Bitmap colorIcon = BuildColorIcon(colorData, state, size);
                ApplyGlintIfNeeded(colorIcon, state);
                return colorIcon;
            }

            string bare = BareId(id);
            string ns = NamespaceOf(id);
            TextureCache textures = _texturesProvider?.Invoke();

            // item 贴图优先（工具、门、告示牌、部分方块的物品图标）
            if (textures != null && !string.IsNullOrEmpty(bare))
            {
                Bitmap item = LoadItemTexture(textures, ns, bare);
                if (item != null)
                {
                    Bitmap result = null;
                    try { result = CenterOpaqueContent(ScaleWhole(item, size), size); }
                    finally { item.Dispose(); }
                    ApplyGlintIfNeeded(result, state);
                    return result;
                }
            }

            // 从 Blocks 贴图生成的图标按 UI 尺寸等比缩小并居中，不裁剪，避免像铺满格子的方块贴图。
            int blockIconSize = GetBlockIconContentSize(size);
            Bitmap blockIcon = BuildBlockIcon(textures, id, ns, bare, state, blockIconSize);
            if (blockIcon == null)
                return null;
            Bitmap centered = CenterBlockIcon(blockIcon, size);
            ApplyGlintIfNeeded(centered, state);
            return centered;
        }

        private void ApplyGlintIfNeeded(Bitmap icon, Dictionary<string, string> state)
        {
            if (icon == null || !GlintTexture.HasGlint(state))
                return;
            try
            {
                Bitmap glint = EnsureGlintBitmap();
                if (glint != null)
                    GlintTexture.ApplyToIcon(icon, glint);
            }
            catch (Exception)
            {
            }
        }

        /// <summary>取与图标画布同奇偶性的缩小尺寸，保证居中后左右/上下留白相等（不出现 1px 偏移）。</summary>
        private static int GetBlockIconContentSize(int size)
        {
            if (size <= 1)
                return 1;
            double target = size * BlockDerivedIconScale;
            int lower = Math.Max(1, (int)Math.Floor(target));
            int best = -1;
            double bestDelta = double.MaxValue;
            for (int candidate = lower; candidate <= Math.Min(size, lower + 2); candidate++)
            {
                if (((size - candidate) & 1) != 0)
                    continue;
                double delta = Math.Abs(candidate - target);
                if (delta < bestDelta)
                {
                    bestDelta = delta;
                    best = candidate;
                }
            }
            if (best > 0)
                return best;
            int fallback = Math.Min(size, lower);
            if (((size - fallback) & 1) != 0 && fallback > 1)
                fallback--;
            return fallback;
        }

        private static Bitmap CenterBlockIcon(Bitmap source, int canvasSize)
        {
            if (source == null)
                return null;
            if (source.Width == canvasSize && source.Height == canvasSize)
                return source;
            try
            {
                var canvas = new Bitmap(canvasSize, canvasSize, PixelFormat.Format32bppArgb);
                using (Graphics g = Graphics.FromImage(canvas))
                {
                    ConfigureGraphics(g);
                    g.DrawImageUnscaled(source,
                        (canvasSize - source.Width) / 2,
                        (canvasSize - source.Height) / 2);
                }
                return canvas;
            }
            finally
            {
                source.Dispose();
            }
        }

        /// <summary>
        /// item 贴图本身带不对称透明边（如工具左侧 2px、右侧 1px），
        /// 放大到高 UiScale 后会表现为整体偏右下；按实际不透明内容包围盒把视觉中心移回画布中心。
        /// </summary>
        private static Bitmap CenterOpaqueContent(Bitmap source, int size)
        {
            if (source == null)
                return null;
            Rectangle bounds = FindOpaqueBounds(source);
            if (bounds.IsEmpty)
                return source;

            int left = bounds.Left;
            int right = source.Width - bounds.Right;
            int top = bounds.Top;
            int bottom = source.Height - bounds.Bottom;
            int dx = (right - left) / 2;
            int dy = (bottom - top) / 2;
            dx = Math.Max(-left, Math.Min(dx, right));
            dy = Math.Max(-top, Math.Min(dy, bottom));
            if (dx == 0 && dy == 0)
                return source;

            try
            {
                var canvas = new Bitmap(size, size, PixelFormat.Format32bppArgb);
                using (Graphics g = Graphics.FromImage(canvas))
                {
                    ConfigureGraphics(g);
                    g.DrawImageUnscaled(source, dx, dy);
                }
                return canvas;
            }
            finally
            {
                source.Dispose();
            }
        }

        private static Rectangle FindOpaqueBounds(Bitmap bitmap)
        {
            if (bitmap == null || bitmap.Width <= 0 || bitmap.Height <= 0)
                return Rectangle.Empty;
            int width = bitmap.Width;
            int height = bitmap.Height;
            BitmapData data = null;
            try
            {
                data = bitmap.LockBits(new Rectangle(0, 0, width, height),
                    ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                int stride = data.Stride;
                int bytes = Math.Abs(stride) * height;
                var buffer = new byte[bytes];
                Marshal.Copy(data.Scan0, buffer, 0, bytes);

                int minX = width, minY = height, maxX = -1, maxY = -1;
                for (int y = 0; y < height; y++)
                {
                    int row = y * stride;
                    if (row < 0 || row + width * 4 > buffer.Length)
                        continue;
                    for (int x = 0; x < width; x++)
                    {
                        if (buffer[row + x * 4 + 3] == 0)
                            continue;
                        if (x < minX) minX = x;
                        if (x > maxX) maxX = x;
                        if (y < minY) minY = y;
                        if (y > maxY) maxY = y;
                    }
                }
                if (maxX < 0)
                    return Rectangle.Empty;
                return Rectangle.FromLTRB(minX, minY, maxX + 1, maxY + 1);
            }
            catch (Exception)
            {
                return Rectangle.Empty;
            }
            finally
            {
                if (data != null)
                {
                    try { bitmap.UnlockBits(data); } catch (Exception) { }
                }
            }
        }

        private Bitmap BuildBlockIcon(TextureCache textures, string id, string ns, string bare,
            Dictionary<string, string> state, int size)
        {
            BlockRegistry registry = _registryProvider?.Invoke();
            var entry = new BlockEntry { Id = id, State = state };
            string facing = GetState(state, "facing");

            if (registry != null)
            {
                // TextureCrops（末地烛/闪电杆/锁链等）：按 16 格比例片段拼正视图像素
                if (registry.TryGetTextureCrops(id, facing, out List<TextureCropPiece> pieces) &&
                    pieces != null && pieces.Count > 0)
                {
                    Bitmap cropSource = null;
                    foreach (string candidate in GetBlockTextureCandidates(id, ns, bare, entry, registry, state))
                    {
                        cropSource = LoadBlockTexture(candidate, ns, textures);
                        if (cropSource != null) break;
                    }
                    if (cropSource != null)
                    {
                        try { return ComposeCrops(cropSource, pieces, size); }
                        finally { cropSource.Dispose(); }
                    }
                }

                // 拼合模型（信标、展示架、篝火原木底座等）
                if (registry.TryGetCompositeModel(id, false, out CompositeModelData model) &&
                    model != null && model.Parts != null && model.Parts.Count > 0)
                {
                    Bitmap composite = ComposeComposite(textures, ns, model, size);
                    if (composite != null)
                        return composite;
                }
            }

            // 门：取上半门贴图；床：左右拼接床头/床尾侧面贴图
            if (bare.EndsWith("_door", StringComparison.Ordinal))
            {
                string doorTex = registry?.ResolveDoorTexture(entry, true);
                if (string.IsNullOrWhiteSpace(doorTex))
                    doorTex = ns + ":" + bare + "_top";
                Bitmap doorBmp = LoadBlockTexture(doorTex, ns, textures);
                if (doorBmp != null)
                {
                    try { return ScaleWhole(doorBmp, size); }
                    finally { doorBmp.Dispose(); }
                }
            }
            if (registry != null && registry.IsBed(id))
            {
                Bitmap bedSideIcon = BuildBedSideIcon(registry, entry, ns, textures, size);
                if (bedSideIcon != null)
                    return bedSideIcon;

                string bedTex = registry.ResolveBedTexture(entry, "head", "north");
                if (!string.IsNullOrWhiteSpace(bedTex))
                {
                    Bitmap bedBmp = LoadBlockTexture(bedTex, ns, textures);
                    if (bedBmp != null)
                    {
                        try { return ScaleWhole(bedBmp, size); }
                        finally { bedBmp.Dispose(); }
                    }
                }
            }

            if (bare.EndsWith("_fence", StringComparison.Ordinal))
            {
                Bitmap fenceIcon = BuildFenceIcon(textures, ns, bare, size);
                if (fenceIcon != null)
                    return fenceIcon;
            }

            RenderStyle style = registry?.GetRenderStyle(id) ?? RenderStyle.Full;
            List<string> candidates = GetBlockTextureCandidates(id, ns, bare, entry, registry, state);
            foreach (string candidate in candidates)
            {
                Bitmap source = LoadBlockTexture(candidate, ns, textures);
                if (source == null)
                    continue;

                try { return DrawStyledSource(source, style, state, size); }
                finally { source.Dispose(); }
            }

            return null;
        }

        /// <summary>
        /// 栅栏图标：与渲染层 TryDrawFence 一致，用木板贴图按柱体 + 上下两根横杆拼成处理后的栅栏，
        /// 而不是直接显示整张木板方块贴图。
        /// </summary>
        private static Bitmap BuildFenceIcon(TextureCache textures, string defaultNs, string bare, int size)
        {
            if (textures == null)
                return null;
            Bitmap source = null;
            foreach (string candidate in GetFenceCandidates(bare))
            {
                source = LoadBlockTexture(candidate, defaultNs, textures);
                if (source != null)
                    break;
            }
            if (source == null)
                return null;
            try
            {
                var canvas = new Bitmap(size, size, PixelFormat.Format32bppArgb);
                try
                {
                    using Graphics g = Graphics.FromImage(canvas);
                    ConfigureGraphics(g);
                    // 上下两根横杆：模型 y 1..4 / 7..10，采样立柱中间竖带 x 7..9
                    DrawFencePiece(g, source, size, 0, 1, 9, 4, 7, 1, 9, 4);
                    DrawFencePiece(g, source, size, 7, 1, 16, 4, 7, 1, 9, 4);
                    DrawFencePiece(g, source, size, 0, 7, 9, 10, 7, 7, 9, 10);
                    DrawFencePiece(g, source, size, 7, 7, 16, 10, 7, 7, 9, 10);
                    // 中间立柱压在最上面
                    DrawFencePiece(g, source, size, 6, 0, 10, 16, 6, 0, 10, 16);
                    return canvas;
                }
                catch (Exception)
                {
                    canvas.Dispose();
                    return null;
                }
            }
            finally
            {
                source.Dispose();
            }
        }

        private static void DrawFencePiece(Graphics g, Bitmap tex, int size,
            double destX0, double destY0, double destX1, double destY1,
            double srcX0, double srcY0, double srcX1, double srcY1)
        {
            Rectangle dest = UnitRect(destX0, destY0, destX1, destY1, size, size);
            Rectangle src = UnitRect(srcX0, srcY0, srcX1, srcY1, tex.Width, tex.Height);
            DrawTex(g, tex, dest, src);
        }

        /// <summary>床图标：把床头/床尾两个侧面贴图左右拼接成完整侧视图，再等比缩放到内容区并居中。</summary>
        private static Bitmap BuildBedSideIcon(BlockRegistry registry, BlockEntry entry,
            string defaultNs, TextureCache textures, int size)
        {
            if (registry == null || textures == null ||
                !registry.TryResolveBedSideTextures(entry, out string headTex, out string footTex))
                return null;

            Bitmap head = LoadBlockTexture(headTex, defaultNs, textures);
            Bitmap foot = LoadBlockTexture(footTex, defaultNs, textures);
            if (head == null || foot == null)
            {
                head?.Dispose();
                foot?.Dispose();
                return null;
            }

            try
            {
                using var sides = new Bitmap(32, 16, PixelFormat.Format32bppArgb);
                using (Graphics sg = Graphics.FromImage(sides))
                {
                    ConfigureGraphics(sg);
                    DrawTex(sg, head, new Rectangle(0, 0, 16, 16),
                        new Rectangle(0, 0, head.Width, head.Height));
                    DrawTex(sg, foot, new Rectangle(16, 0, 16, 16),
                        new Rectangle(0, 0, foot.Width, foot.Height));
                }
                return FitWhole(sides, size);
            }
            finally
            {
                head.Dispose();
                foot.Dispose();
            }
        }

        private static Bitmap FitWhole(Bitmap source, int size)
        {
            if (source == null)
                return null;
            var canvas = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(canvas))
            {
                ConfigureGraphics(g);
                double scale = Math.Min(size / (double)source.Width, size / (double)source.Height);
                int width = Math.Max(1, (int)Math.Round(source.Width * scale));
                int height = Math.Max(1, (int)Math.Round(source.Height * scale));
                var dest = new Rectangle((size - width) / 2, (size - height) / 2, width, height);
                DrawTex(g, source, dest, new Rectangle(0, 0, source.Width, source.Height));
            }
            return canvas;
        }

        private List<string> GetBlockTextureCandidates(string id, string ns, string bare,
            BlockEntry entry, BlockRegistry registry, Dictionary<string, string> state)
        {
            var list = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void Add(string name)
            {
                if (string.IsNullOrWhiteSpace(name)) return;
                string trimmed = name.Trim();
                string full = trimmed.IndexOf(':') > 0 ? trimmed : ns + ":" + trimmed;
                if (seen.Add(full))
                    list.Add(full);
            }

            // 动画：水/熔岩/火/灯笼等取首帧；覆盖层动画取 base 贴图
            if (registry != null && registry.TryGetAnimation(id, out AnimationData animation) &&
                animation != null)
            {
                if (animation.IsOverlay && !string.IsNullOrWhiteSpace(animation.BaseTexture))
                    Add(animation.BaseTexture);
                if (!string.IsNullOrWhiteSpace(animation.Texture))
                    Add(animation.Texture);
            }

            if (IsTorchBareId(bare))
                Add(ResolveTorchTextureName(bare, state));

            if (BlockTextureFallbacks.TryGetValue(bare, out string blockFallback))
                Add(blockFallback);

            if (registry != null && registry.TryGetConnectorKind(id, out ConnectorKind kind))
            {
                if (kind == ConnectorKind.GlassPane)
                {
                    Add(bare + "_top");
                    string glass = bare.EndsWith("_pane", StringComparison.Ordinal)
                        ? bare.Substring(0, bare.Length - "_pane".Length)
                        : bare;
                    Add(glass);
                }
                else if (kind == ConnectorKind.Fence)
                {
                    foreach (string candidate in GetFenceCandidates(bare))
                        Add(candidate);
                }
            }

            // 没有朝向状态（创造物品栏/拖拽图标）时优先正面贴图：发射器、投掷器、熔炉、侦测器等
            // 原版物品图标显示有嘴/炉口那一面；有朝向状态时仍由 ResolveSpecialTexture 按朝向取面。
            bool hasFacingState = !string.IsNullOrWhiteSpace(GetState(state, "facing")) ||
                                  !string.IsNullOrWhiteSpace(GetState(state, "axis"));
            if (!hasFacingState)
            {
                Add(bare);
                Add(bare + "_front");
            }

            string special = registry?.ResolveSpecialTexture(entry);
            if (!string.IsNullOrWhiteSpace(special))
                Add(special);

            Add(bare);
            Add(bare + "_front");
            Add(bare + "_side");
            Add(bare + "_top");

            if (bare.EndsWith("_slab", StringComparison.Ordinal) ||
                bare.EndsWith("_stairs", StringComparison.Ordinal) ||
                bare.EndsWith("_wall", StringComparison.Ordinal))
            {
                foreach (string candidate in GetStructuralCandidates(bare))
                    Add(candidate);
            }

            if (bare.EndsWith("dripstone", StringComparison.Ordinal))
                Add("dripstone_block");

            if (bare == "snow_block")
                Add("snow");

            return list;
        }

        private static Bitmap LoadItemTexture(TextureCache textures, string ns, string bare)
        {
            Bitmap item = textures.LoadAssetBitmap(ns, "Texture/Items/" + bare + ".png");
            if (item != null)
                return item;
            if (ItemTextureFallbacks.TryGetValue(bare, out string fallback))
                return textures.LoadAssetBitmap(ns, "Texture/Items/" + fallback + ".png");
            return null;
        }

        private static Bitmap LoadBlockTexture(string textureId, string defaultNs, TextureCache textures)
        {
            if (textures == null || string.IsNullOrWhiteSpace(textureId))
                return null;

            string ns = defaultNs ?? "minecraft";
            string name = textureId.Trim();
            int colon = name.IndexOf(':');
            if (colon > 0)
            {
                ns = name.Substring(0, colon);
                name = name.Substring(colon + 1);
            }
            if (string.IsNullOrWhiteSpace(name))
                return null;

            Bitmap raw = textures.LoadAssetBitmap(ns, "Texture/Blocks/" + name + ".png");
            if (raw == null)
                return null;

            try
            {
                return NormalizeBlockFrame(raw);
            }
            finally
            {
                raw.Dispose();
            }
        }

        /// <summary>统一转成 32bppArgb；竖排帧条（高为宽整数倍）只取首帧。</summary>
        private static Bitmap NormalizeBlockFrame(Bitmap raw)
        {
            if (raw == null) return null;
            Rectangle rect = new Rectangle(0, 0, raw.Width, raw.Height);
            if (raw.Height > raw.Width && raw.Height % raw.Width == 0)
                rect = new Rectangle(0, 0, raw.Width, raw.Width);
            try
            {
                return raw.Clone(rect, PixelFormat.Format32bppArgb);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private Bitmap BuildColorIcon(ColorBlockData data, Dictionary<string, string> state, int size)
        {
            if (data == null)
                return CreateMissingIcon(size);

            Color color = data.Color;
            if (data.IsTransparent)
                color = Color.FromArgb(128, color.R, color.G, color.B);

            using var solid = new Bitmap(Canvas, Canvas, PixelFormat.Format32bppArgb);
            using (Graphics sg = Graphics.FromImage(solid))
                sg.Clear(color);

            var canvas = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(canvas))
            {
                ConfigureGraphics(g);
                DrawStyled(g, solid, data.Style, state, data.Facing, size);
            }
            return canvas;
        }

        private static Bitmap DrawStyledSource(Bitmap source, RenderStyle style,
            Dictionary<string, string> state, int size)
        {
            var canvas = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(canvas))
            {
                ConfigureGraphics(g);
                DrawStyled(g, source, style, state, null, size, wholeTexture: true);
            }
            return canvas;
        }

        private static Bitmap ScaleWhole(Bitmap source, int size)
        {
            var canvas = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(canvas))
            {
                ConfigureGraphics(g);
                DrawWhole(g, source, size);
            }
            return canvas;
        }

        private static void ConfigureGraphics(Graphics g)
        {
            g.Clear(Color.Transparent);
            g.CompositingMode = CompositingMode.SourceOver;
            g.SmoothingMode = SmoothingMode.None;
            g.InterpolationMode = InterpolationMode.NearestNeighbor;
            g.PixelOffsetMode = PixelOffsetMode.Half;
        }

        private static void DrawStyled(Graphics g, Bitmap tex, RenderStyle style,
            Dictionary<string, string> state, string facingOverride, int size,
            bool wholeTexture = false)
        {
            // 方块贴图图标保留完整贴图（只保留半砖/楼梯的形状裁剪），
            // 避免 Attached/Fence/Flat 等部件样式把梯子、珊瑚扇、铁栏杆等裁成半张或一条。
            if (wholeTexture && style != RenderStyle.BottomHalf && style != RenderStyle.Stair)
            {
                DrawWhole(g, tex, size);
                return;
            }

            string facing = facingOverride ?? GetState(state, "facing") ?? "south";
            string half = GetState(state, "half");
            string type = GetState(state, "type");
            string shape = GetState(state, "shape");

            switch (style)
            {
                case RenderStyle.BottomHalf:
                    if (string.Equals(type, "double", StringComparison.OrdinalIgnoreCase))
                    {
                        DrawWhole(g, tex, size);
                        break;
                    }
                    bool isTop = string.Equals(type, "top", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(half, "top", StringComparison.OrdinalIgnoreCase);
                    if (isTop)
                        DrawCropped(g, tex, 0, 0, 16, 8, size);
                    else
                        DrawCropped(g, tex, 0, 8, 16, 16, size);
                    break;

                case RenderStyle.Stair:
                    if (string.IsNullOrWhiteSpace(GetState(state, "facing")) &&
                        string.IsNullOrWhiteSpace(shape))
                    {
                        // 物品栏/快捷栏里的楼梯没有状态：画侧面阶梯轮廓（下半满宽 + 右上半）。
                        DrawCropped(g, tex, 0, 8, 16, 16, size);
                        DrawCropped(g, tex, 8, 0, 16, 8, size);
                        break;
                    }
                    if (string.Equals(shape, "inner_left", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(shape, "inner_right", StringComparison.OrdinalIgnoreCase))
                    {
                        DrawWhole(g, tex, size);
                        break;
                    }
                    bool stepRight = string.Equals(facing, "east", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(shape, "outer_right", StringComparison.OrdinalIgnoreCase);
                    bool stepLeft = string.Equals(facing, "west", StringComparison.OrdinalIgnoreCase) ||
                                    string.Equals(shape, "outer_left", StringComparison.OrdinalIgnoreCase);
                    if (stepRight || stepLeft)
                    {
                        DrawCropped(g, tex, 0, 8, 16, 16, size);
                        if (stepRight)
                            DrawCropped(g, tex, 8, 0, 16, 8, size);
                        else
                            DrawCropped(g, tex, 0, 0, 8, 8, size);
                    }
                    else
                    {
                        DrawWhole(g, tex, size);
                    }
                    break;

                case RenderStyle.ThinPillar:
                    DrawCropped(g, tex, 6, 0, 10, 16, size);
                    break;

                case RenderStyle.SmallObject:
                    DrawCropped(g, tex, 4, 4, 12, 12, size);
                    break;

                case RenderStyle.Flat:
                case RenderStyle.Carpet:
                    DrawCropped(g, tex, 0, 14, 16, 16, size);
                    break;

                case RenderStyle.Attached:
                    DrawCropped(g, tex, 8, 0, 16, 16, size);
                    break;

                case RenderStyle.Fence:
                    DrawCropped(g, tex, 6.6667, 0, 9.3333, 16, size);
                    break;

                case RenderStyle.FenceGate:
                    DrawCropped(g, tex, 0, 8, 16, 16, size);
                    break;

                case RenderStyle.Default:
                    DrawCropped(g, tex, 1.6, 1.6, 14.4, 14.4, size);
                    break;

                default:
                    DrawWhole(g, tex, size);
                    break;
            }
        }

        private static void DrawWhole(Graphics g, Bitmap tex, int size)
        {
            if (tex == null) return;
            DrawTex(g, tex, new Rectangle(0, 0, size, size),
                new Rectangle(0, 0, tex.Width, tex.Height));
        }

        /// <summary>把 16 格坐标系中的区域同时作为源与目标：等同渲染端 DrawTileCroppedToCell 的裁剪缩放。</summary>
        private static void DrawCropped(Graphics g, Bitmap tex,
            double x0, double y0, double x1, double y1, int size)
        {
            if (tex == null) return;
            Rectangle dest = UnitRect(x0, y0, x1, y1, size, size);
            Rectangle src = UnitRect(x0, y0, x1, y1, tex.Width, tex.Height);
            DrawTex(g, tex, dest, src);
        }

        private static Rectangle UnitRect(double x0, double y0, double x1, double y1,
            int width, int height)
        {
            int left = (int)Math.Round(x0 * width / (double)Canvas);
            int top = (int)Math.Round(y0 * height / (double)Canvas);
            int right = (int)Math.Round(x1 * width / (double)Canvas);
            int bottom = (int)Math.Round(y1 * height / (double)Canvas);
            return Rectangle.FromLTRB(left, top, right, bottom);
        }

        private static void DrawTex(Graphics g, Bitmap tex, Rectangle dest, Rectangle src)
        {
            if (tex == null || dest.Width <= 0 || dest.Height <= 0 ||
                src.Width <= 0 || src.Height <= 0)
                return;

            src = Rectangle.Intersect(src, new Rectangle(0, 0, tex.Width, tex.Height));
            if (src.Width <= 0 || src.Height <= 0)
                return;

            if (dest.Width == src.Width && dest.Height == src.Height)
            {
                using Bitmap piece = tex.Clone(src, PixelFormat.Format32bppArgb);
                g.DrawImageUnscaled(piece, dest.X, dest.Y);
                return;
            }
            g.DrawImage(tex, dest, src, GraphicsUnit.Pixel);
        }

        private Bitmap ComposeCrops(Bitmap source, List<TextureCropPiece> pieces, int size)
        {
            var canvas = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            var rotated = new Dictionary<int, Bitmap>();
            try
            {
                using Graphics g = Graphics.FromImage(canvas);
                ConfigureGraphics(g);
                foreach (TextureCropPiece piece in pieces)
                {
                    Rectangle dest = ScaleCropRect(piece.DestX0, piece.DestY0,
                        piece.DestX1, piece.DestY1, size, size, clamp: false);
                    if (dest.Width <= 0 || dest.Height <= 0) continue;

                    int rotate = ((piece.Rotate % 360) + 360) % 360;
                    Bitmap srcBitmap = source;
                    if (rotate != 0)
                    {
                        if (!rotated.TryGetValue(rotate, out srcBitmap))
                        {
                            srcBitmap = RotateBitmap(source, rotate);
                            rotated[rotate] = srcBitmap;
                        }
                    }

                    Rectangle srcRect = MapCropSourceRect(source, piece, rotate);
                    if (srcRect.Width <= 0 || srcRect.Height <= 0) continue;
                    DrawTex(g, srcBitmap, dest, srcRect);
                }
                return canvas;
            }
            catch (Exception)
            {
                canvas.Dispose();
                return null;
            }
            finally
            {
                foreach (Bitmap bitmap in rotated.Values)
                {
                    try { bitmap.Dispose(); } catch (Exception) { }
                }
            }
        }

        private static Rectangle ScaleCropRect(float x0, float y0, float x1, float y1,
            int width, int height, bool clamp)
        {
            double unitX = width / (double)Canvas;
            double unitY = height / (double)Canvas;
            int left = (int)Math.Round(x0 * unitX);
            int top = (int)Math.Round(y0 * unitY);
            int right = (int)Math.Round(x1 * unitX);
            int bottom = (int)Math.Round(y1 * unitY);
            if (clamp)
            {
                left = Math.Clamp(left, 0, width);
                right = Math.Clamp(right, 0, width);
                top = Math.Clamp(top, 0, height);
                bottom = Math.Clamp(bottom, 0, height);
            }
            return Rectangle.FromLTRB(left, top, right, bottom);
        }

        private static Rectangle MapCropSourceRect(Bitmap source, TextureCropPiece piece, int rotate)
        {
            int w = source.Width, h = source.Height;
            if (w <= 0 || h <= 0) return Rectangle.Empty;
            Rectangle scaled = ScaleCropRect(piece.SrcX0, piece.SrcY0, piece.SrcX1, piece.SrcY1,
                w, h, clamp: true);
            int sx0 = scaled.Left, sy0 = scaled.Top, sx1 = scaled.Right, sy1 = scaled.Bottom;
            if (sx1 <= sx0 || sy1 <= sy0) return Rectangle.Empty;

            switch (rotate)
            {
                case 90: return Rectangle.FromLTRB(h - sy1, sx0, h - sy0, sx1);
                case 180: return Rectangle.FromLTRB(w - sx1, h - sy1, w - sx0, h - sy0);
                case 270: return Rectangle.FromLTRB(sy0, w - sx1, sy1, w - sx0);
                default: return Rectangle.FromLTRB(sx0, sy0, sx1, sy1);
            }
        }

        private static Bitmap RotateBitmap(Bitmap source, int degrees)
        {
            int normalized = ((degrees % 360) + 360) % 360;
            var clone = (Bitmap)source.Clone();
            RotateFlipType type = normalized switch
            {
                90 => RotateFlipType.Rotate90FlipNone,
                180 => RotateFlipType.Rotate180FlipNone,
                270 => RotateFlipType.Rotate270FlipNone,
                _ => RotateFlipType.RotateNoneFlipNone,
            };
            if (type != RotateFlipType.RotateNoneFlipNone)
                clone.RotateFlip(type);
            return clone;
        }

        private Bitmap ComposeComposite(TextureCache textures, string ns,
            CompositeModelData model, int size)
        {
            int canvas = model.CanvasSize > 0 ? model.CanvasSize : Canvas;
            var result = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            try
            {
                using Graphics g = Graphics.FromImage(result);
                ConfigureGraphics(g);
                foreach (CompositePart part in model.Parts)
                {
                    if (part?.UV == null || part.UV.Length < 4 ||
                        part.Dest == null || part.Dest.Length < 4 ||
                        string.IsNullOrWhiteSpace(part.Source))
                        continue;

                    Bitmap partSource = LoadBlockTexture(part.Source, ns, textures);
                    if (partSource == null) continue;
                    try
                    {
                        Rectangle srcRect = MapCompositeRegion(part.UV, partSource.Width,
                            partSource.Height, canvas, clamp: true);
                        Rectangle destRect = MapCompositeRegion(part.Dest, size, size,
                            canvas, clamp: false);
                        if (part.CenterAlign != null && part.CenterAlign.Length >= 2)
                        {
                            int leftAnchor = (int)Math.Round(
                                part.CenterAlign[0] * size / (double)canvas);
                            int rightAnchor = (int)Math.Round(
                                part.CenterAlign[1] * size / (double)canvas);
                            double offset = (leftAnchor + rightAnchor -
                                (destRect.X * 2 + destRect.Width)) / 2.0;
                            destRect.X += (int)Math.Round(offset, MidpointRounding.AwayFromZero);
                        }
                        if (srcRect.Width <= 0 || srcRect.Height <= 0 ||
                            destRect.Width <= 0 || destRect.Height <= 0)
                            continue;
                        DrawTex(g, partSource, destRect, srcRect);
                    }
                    finally
                    {
                        partSource.Dispose();
                    }
                }
                return result;
            }
            catch (Exception)
            {
                result.Dispose();
                return null;
            }
        }

        /// <summary>拼合模型 UV/Dest 是 [x, y, w, h]（基准 0~canvas）。</summary>
        private static Rectangle MapCompositeRegion(float[] quad, int pixelWidth, int pixelHeight,
            int canvas, bool clamp)
        {
            if (quad == null || quad.Length < 4 || canvas <= 0)
                return Rectangle.Empty;

            int x = (int)Math.Round(quad[0] * pixelWidth / (double)canvas);
            int y = (int)Math.Round(quad[1] * pixelHeight / (double)canvas);
            int w = (int)Math.Round(quad[2] * pixelWidth / (double)canvas);
            int h = (int)Math.Round(quad[3] * pixelHeight / (double)canvas);
            if (clamp)
            {
                x = Math.Clamp(x, 0, pixelWidth);
                y = Math.Clamp(y, 0, pixelHeight);
                w = Math.Clamp(w, 0, pixelWidth - x);
                h = Math.Clamp(h, 0, pixelHeight - y);
            }
            return new Rectangle(x, y, w, h);
        }

        private Bitmap CreateMissingIcon(int size)
        {
            var icon = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            using Graphics g = Graphics.FromImage(icon);
            ConfigureGraphics(g);
            using var magenta = new SolidBrush(MissingColor);
            using var black = new SolidBrush(Color.Black);
            g.FillRectangle(magenta, 0, 0, size, size);
            Rectangle q0 = UnitRect(0, 0, 8, 8, size, size);
            Rectangle q1 = UnitRect(8, 8, 16, 16, size, size);
            // 缺失贴图：洋红底 + 黑色棋盘格（块状，保持像素感）
            g.FillRectangle(black, q0);
            g.FillRectangle(black, q1);
            return icon;
        }

        private void LogMissingOnce(string id, string reason)
        {
            if (string.IsNullOrEmpty(id)) return;
            lock (_sync)
            {
                if (!_missingLogged.Add(id)) return;
                if (_missingLogged.Count > 1024)
                    _missingLogged.Clear();
            }
            Logger.Info("HotbarIcon", $"快捷栏图标缺失，使用洋红占位：{id}（{reason}）");
        }

        private static string GetState(Dictionary<string, string> state, string key)
        {
            if (state == null || state.Count == 0) return null;
            if (state.TryGetValue(key, out string value)) return value;
            foreach (KeyValuePair<string, string> pair in state)
                if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
                    return pair.Value;
            return null;
        }

        private static string BareId(string id)
        {
            if (string.IsNullOrEmpty(id)) return id;
            int colon = id.IndexOf(':');
            return colon >= 0 ? id.Substring(colon + 1) : id;
        }

        private static string NamespaceOf(string id)
        {
            if (string.IsNullOrEmpty(id)) return "minecraft";
            int colon = id.IndexOf(':');
            return colon > 0 ? id.Substring(0, colon) : "minecraft";
        }

        private static bool IsTorchBareId(string bare)
        {
            return bare == "torch" || bare == "wall_torch" ||
                   bare == "soul_torch" || bare == "soul_wall_torch" ||
                   bare == "redstone_torch" || bare == "redstone_wall_torch" ||
                   bare == "copper_torch" || bare == "copper_wall_torch";
        }

        private static string ResolveTorchTextureName(string bare, Dictionary<string, string> state)
        {
            if (bare.StartsWith("soul_", StringComparison.Ordinal)) return "soul_torch";
            if (bare.StartsWith("redstone_", StringComparison.Ordinal))
            {
                string lit = GetState(state, "lit");
                return string.Equals(lit, "false", StringComparison.OrdinalIgnoreCase)
                    ? "redstone_torch_off"
                    : "redstone_torch";
            }
            if (bare.StartsWith("copper_", StringComparison.Ordinal)) return "copper_torch";
            return "torch";
        }

        private static IEnumerable<string> GetFenceCandidates(string bare)
        {
            string stem = bare.EndsWith("_fence", StringComparison.Ordinal)
                ? bare.Substring(0, bare.Length - "_fence".Length)
                : bare;
            yield return bare;
            yield return stem + "_planks";
            yield return stem + "_bricks";
            yield return stem + "s";
            yield return stem;
        }

        private static IEnumerable<string> GetStructuralCandidates(string bare)
        {
            string baseId = bare
                .Replace("_stairs", "", StringComparison.Ordinal)
                .Replace("_slab", "", StringComparison.Ordinal)
                .Replace("_wall", "", StringComparison.Ordinal);

            if (bare == "smooth_stone_slab")
            {
                yield return "smooth_stone_slab_side";
                yield return "smooth_stone";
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
                _ => baseId,
            };

            yield return material;
            if (!string.Equals(material, baseId, StringComparison.Ordinal))
                yield return baseId;
            yield return material + "_side";
            yield return material + "_top";
        }
    }
}
