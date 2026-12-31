// Designed & Programmed By Theseus_Xiusi
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;

namespace MCDesktop
{
    /// <summary>
    /// 拼合模型单个部件的当前动画帧状态。Texture 为 null 表示该部件不使用动画帧，
    /// 走普通静态贴图解析；帧号/插值用于判断拼合结果是否需要重绘。
    /// </summary>
    public readonly struct CompositePartFrame
    {
        public CompositePartFrame(TextureHandle texture, int frames, int frameA, int frameB, int blend)
        {
            Texture = texture;
            Frames = frames;
            FrameA = frameA;
            FrameB = frameB;
            Blend = blend;
        }

        public TextureHandle Texture { get; }
        public int Frames { get; }
        public int FrameA { get; }
        public int FrameB { get; }
        public int Blend { get; }
    }

    public class TextureCache : IDisposable
    {
        private readonly string _texturePackRoot;
        private readonly Dictionary<string, string> _namespaceTextures;
        private readonly Dictionary<string, string> _namespaceFallbacks;
        private int _tileSize;

        // id → 已缩放到 TILE×TILE 的贴图
        private readonly Dictionary<string, TextureHandle> _cache = new();
        private readonly Dictionary<string, TextureHandle> _rotated90Cache = new();
        private readonly HashSet<string> _missingTextureIds = new();
        private readonly HashSet<string> _undecodableTextureIds = new();
        private readonly Dictionary<string, Bitmap> _animationSheets = new();
        private readonly Dictionary<string, TextureHandle> _animationFrames = new();
        private readonly Dictionary<string, AnimationBlendCacheEntry> _blendedAnimationFrames = new();
        private readonly HashSet<string> _missingAnimationTextureIds = new();
        private readonly HashSet<string> _invalidAnimationLayouts = new();
        private readonly Dictionary<string, TextureHandle> _particleCache = new();
        private readonly HashSet<string> _missingParticleTextureIds = new();
        private readonly HashSet<string> _fallbackLogged = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// 粒子贴图的按调用方原始名字索引的查表缓存（值 null = 已确认缺失）。
        /// 粒子每帧每颗都要取贴图，这里按传入字符串直接命中，不再每次拼 "ns:name" 制造垃圾。
        /// </summary>
        private readonly Dictionary<string, TextureHandle> _particleLookup = new(StringComparer.Ordinal);
        private readonly Dictionary<string, TextureHandle> _compositeCache = new();
        private readonly HashSet<string> _missingCompositeModels = new();

        private sealed class CompositeAnimatedEntry
        {
            public TextureHandle Texture;
            public CompositePartFrame[] PartFrames;
            public bool Initialized;
        }

        // 含动画部件的拼合模型：每个模型只保留一张可原地重绘的贴图，状态变化时重绘并标记脏
        private readonly Dictionary<string, CompositeAnimatedEntry> _animatedComposites = new();

        /// <summary>
        /// 未缩放的原始位图（id → 原图，通常 16x16）。
        /// 改缩放时只需按新 tile 重新缩放它们，不必重新读盘解码。
        /// </summary>
        private readonly Dictionary<string, Bitmap> _originalCache = new();

        private readonly Dictionary<int, ImageAttributes> _brightness = new();
        private readonly Dictionary<int, float> _brightnessFactors = new();

        private readonly BlockRegistry _registry;

        private sealed class AnimationBlendCacheEntry
        {
            public TextureHandle Texture;
            public int FrameA = -1;
            public int FrameB = -1;
            public byte Blend;
        }

        public TextureCache(
            string texturePackRoot,
            Dictionary<string, string> namespaceTextures,
            Dictionary<string, string> namespaceFallbacks,
            int tileSize,
            int layerCount,
            BlockRegistry registry = null)
        {
            _texturePackRoot = texturePackRoot;
            _namespaceTextures = CopyPackMap(namespaceTextures, nameof(namespaceTextures));
            _namespaceFallbacks = CopyPackMap(namespaceFallbacks, nameof(namespaceFallbacks));
            _tileSize = tileSize;
            _registry = registry;

            // 顶层不暗化，只在字典里存 z=0 到 layerCount-2 的矩阵
            if (layerCount > 1)
            {
                for (int z = 0; z < layerCount - 1; z++)
                {
                    float t = z / (float)(layerCount - 1);
                    float factor = 1.0f - (1.0f - t) * 0.35f;
                    _brightness[z] = CreateBrightnessAttrs(factor);
                    _brightnessFactors[z] = factor;
                }
            }
        }
        
/// <summary>
/// 返回该层的亮度系数（1.0 表示全亮）。顶层及越界返回 1.0。
/// 供 DrawTile 一次性构造"亮度 + alpha"组合矩阵使用。
/// </summary>
        public float GetBrightnessFactor(int z)
        {
            return _brightnessFactors.TryGetValue(z, out var f) ? f : 1.0f;
        }
        public ImageAttributes GetBrightnessAttrs(int z)
        {
            return _brightness.TryGetValue(z, out var attrs) ? attrs : null;
        }

        /// <summary>
        /// 当前 minecraft 命名空间选中贴图包的 Blocks 目录。
        /// 连接纹理缓存（_conn）落在这里，跟着贴图包走。
        /// </summary>
        public string CurrentBlocksRoot
        {
            get
            {
                string pack = GetPackSelection(_namespaceTextures, "minecraft");
                return Path.Combine(_texturePackRoot, pack, "assets", "minecraft", "Texture", "Blocks");
            }
        }
        private Bitmap _errorBitmap;
        /// <summary>
        /// 按方块 ID 取贴图。首次访问时从磁盘加载并缓存；找不到或加载失败时回退到纯色块。
        /// </summary>
        /// <summary>当前贴图边长（= 世界缩放下每格像素数）。改缩放时由 <see cref="SetTileSize"/> 更新。</summary>
        public int TileSize => _tileSize;

        /// <summary>
        /// 取未缩放的原始位图（不转移所有权，调用方不要 Dispose）。
        /// 连接贴图生成用它作为源，这样生成结果与缩放无关、一份缓存通吃所有缩放。
        /// </summary>
        public Bitmap GetOriginalBitmap(string id) => GetOriginal(id);

        /// <summary>
        /// 切换缩放：只按新 tile 重新缩放已解码的原图，不重新读盘、不重建整个缓存。
        /// 生成类缓存（拼合/动画帧/粒子/旋转）按 tile 定型，必须丢弃重建。
        /// </summary>
        public void SetTileSize(int tileSize)
        {
            if (tileSize <= 0 || tileSize == _tileSize) return;

            _tileSize = tileSize;

            foreach (var texture in _cache.Values) texture.Dispose();
            _cache.Clear();
            foreach (var texture in _rotated90Cache.Values) texture.Dispose();
            _rotated90Cache.Clear();
            foreach (var texture in _animationFrames.Values) texture.Dispose();
            _animationFrames.Clear();
            foreach (var entry in _blendedAnimationFrames.Values) entry.Texture.Dispose();
            _blendedAnimationFrames.Clear();
            foreach (var texture in _compositeCache.Values) texture.Dispose();
            _compositeCache.Clear();
            foreach (var entry in _animatedComposites.Values) entry.Texture?.Dispose();
            _animatedComposites.Clear();
            _hasTextureCache.Clear();
        }

        public TextureHandle Get(string id)
        {
            if (_cache.TryGetValue(id, out var cached))
                return cached;

            Bitmap original = GetOriginal(id);
            Bitmap scaled = ScaleToTile(original);
            var texture = new TextureHandle(scaled);
            _cache[id] = texture;
            return texture;
        }

        /// <summary>取（必要时读盘并缓存）未缩放的原始位图。</summary>
        private Bitmap GetOriginal(string id)
        {
            if (_originalCache.TryGetValue(id, out Bitmap cached))
                return cached;

            Bitmap loaded = TryLoadFromDisk(id);
            if (loaded == null)
            {
                _missingTextureIds.Add(id);
                Bitmap error = LoadErrorTexture();
                // 原图缓存必须独占一份：错误图是共享实例，缩放时要新建位图
                loaded = error != null ? (Bitmap)error.Clone() : CreateFallbackOriginal(id);
            }
            else
            {
                _missingTextureIds.Remove(id);
            }

            _originalCache[id] = loaded;
            return loaded;
        }

        private static Bitmap CreateFallbackOriginal(string id)
        {
            var bmp = new Bitmap(16, 16, PixelFormat.Format32bppArgb);
            using var g = Graphics.FromImage(bmp);
            g.Clear(GetFallbackColor(id));
            return bmp;
        }

        /// <summary>按当前 tile 缩放原图（总是返回新位图，原图保留供下次缩放复用）。</summary>
        private Bitmap ScaleToTile(Bitmap source)
        {
            var dst = new Bitmap(_tileSize, _tileSize, PixelFormat.Format32bppArgb);
            using var g = Graphics.FromImage(dst);
            g.CompositingMode = CompositingMode.SourceCopy;
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor;
            g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
            g.DrawImage(source, new Rectangle(0, 0, _tileSize, _tileSize),
                0, 0, source.Width, source.Height, GraphicsUnit.Pixel);
            return dst;
        }

        // HasTexture 会构建路径并做一次 File.Exists —— 逐格调用时就是纯 IO 开销
        // （实测 2304 格一层要 80ms）。贴图是否存在运行期不会变，按 id 缓存即可。
        private readonly Dictionary<string, bool> _hasTextureCache = new(StringComparer.OrdinalIgnoreCase);

        public bool HasTexture(string id)
        {
            if (string.IsNullOrEmpty(id)) return false;
            if (_hasTextureCache.TryGetValue(id, out bool cached))
                return cached;

            string path = GetTexturePath(id);
            bool exists = path != null && File.Exists(path);
            _hasTextureCache[id] = exists;
            return exists;
        }

        public TextureHandle TryGetExisting(string id)
        {
            if (string.IsNullOrEmpty(id) || _missingTextureIds.Contains(id))
                return null;

            if (_cache.TryGetValue(id, out var cached))
                return cached;

            if (!_originalCache.ContainsKey(id))
            {
                Bitmap disk = TryLoadFromDisk(id);
                if (disk == null)
                {
                    _missingTextureIds.Add(id);
                    return null;
                }
                _originalCache[id] = disk;
            }

            var texture = new TextureHandle(ScaleToTile(_originalCache[id]));
            _cache[id] = texture;
            return texture;
        }

        public TextureHandle GetAnimatedFrame(string textureId, int frameCount, int frameIndex)
        {
            if (string.IsNullOrWhiteSpace(textureId) || frameCount <= 0)
                return null;

            frameIndex = Math.Clamp(frameIndex, 0, frameCount - 1);
            string key = $"{textureId}|{frameCount}|{frameIndex}";
            if (_animationFrames.TryGetValue(key, out var cached))
                return cached;

            Bitmap sheet = GetAnimationSheet(textureId);
            if (sheet == null)
                return null;

            Rectangle source;
            if (sheet.Width >= sheet.Height && sheet.Width % frameCount == 0)
            {
                int frameWidth = sheet.Width / frameCount;
                source = new Rectangle(frameIndex * frameWidth, 0, frameWidth, sheet.Height);
            }
            else if (sheet.Height % frameCount == 0)
            {
                int frameHeight = sheet.Height / frameCount;
                source = new Rectangle(0, frameIndex * frameHeight, sheet.Width, frameHeight);
            }
            else if (sheet.Width % frameCount == 0)
            {
                int frameWidth = sheet.Width / frameCount;
                source = new Rectangle(frameIndex * frameWidth, 0, frameWidth, sheet.Height);
            }
            else
            {
                if (_invalidAnimationLayouts.Add($"{textureId}|{frameCount}"))
                    Logger.Warn("Texture",
                        $"Animation texture '{textureId}' size {sheet.Width}x{sheet.Height} cannot be divided into {frameCount} frames.");
                return null;
            }

            var frame = new Bitmap(source.Width, source.Height, PixelFormat.Format32bppArgb);
            try
            {
                using var g = Graphics.FromImage(frame);
                g.CompositingMode = CompositingMode.SourceCopy;
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor;
                g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
                g.DrawImage(sheet,
                    new Rectangle(0, 0, frame.Width, frame.Height),
                    source,
                    GraphicsUnit.Pixel);

                Bitmap scaled = ScaleToTile(frame);
                frame.Dispose();
                var texture = new TextureHandle(scaled);
                _animationFrames[key] = texture;
                return texture;
            }
            catch
            {
                frame.Dispose();
                throw;
            }
        }

        public TextureHandle GetBlendedAnimationFrame(
            string textureId, int frameCount, int frameA, int frameB, float blend)
        {
            if (string.IsNullOrWhiteSpace(textureId) || frameCount <= 0)
                return null;

            frameA = Math.Clamp(frameA, 0, frameCount - 1);
            frameB = Math.Clamp(frameB, 0, frameCount - 1);
            TextureHandle first = GetAnimatedFrame(textureId, frameCount, frameA);
            if (first == null || frameA == frameB)
                return first;

            byte blendByte = (byte)Math.Clamp((int)Math.Round(blend * 255f), 0, 255);
            if (blendByte == 0)
                return first;

            TextureHandle second = GetAnimatedFrame(textureId, frameCount, frameB);
            if (second == null)
                return null;
            if (blendByte == 255)
                return second;

            string key = $"{textureId}|{frameCount}";
            if (!_blendedAnimationFrames.TryGetValue(key, out AnimationBlendCacheEntry entry))
            {
                entry = new AnimationBlendCacheEntry
                {
                    Texture = new TextureHandle(
                        new Bitmap(_tileSize, _tileSize, PixelFormat.Format32bppArgb))
                };
                _blendedAnimationFrames[key] = entry;
            }

            if (entry.FrameA != frameA || entry.FrameB != frameB || entry.Blend != blendByte)
            {
                BlendBitmaps(first.Bitmap, second.Bitmap, entry.Texture.Bitmap, blendByte);
                entry.FrameA = frameA;
                entry.FrameB = frameB;
                entry.Blend = blendByte;
                // 位图是原地重绘的，通知硬件后端重新上传（GDI+ 后端直接读位图，不受影响）
                entry.Texture.MarkContentDirty();
            }

            return entry.Texture;
        }

        private static void BlendBitmaps(Bitmap first, Bitmap second, Bitmap destination, byte blend)
        {
            var bounds = new Rectangle(0, 0, destination.Width, destination.Height);
            BitmapData firstData = null;
            BitmapData secondData = null;
            BitmapData destinationData = null;
            try
            {
                firstData = first.LockBits(bounds, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                secondData = second.LockBits(bounds, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                destinationData = destination.LockBits(bounds, ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);

                int rowBytes = destination.Width * 4;
                byte[] firstRow = new byte[rowBytes];
                byte[] secondRow = new byte[rowBytes];
                byte[] destinationRow = new byte[rowBytes];
                int inverseBlend = 255 - blend;

                for (int y = 0; y < destination.Height; y++)
                {
                    Marshal.Copy(IntPtr.Add(firstData.Scan0, y * firstData.Stride), firstRow, 0, rowBytes);
                    Marshal.Copy(IntPtr.Add(secondData.Scan0, y * secondData.Stride), secondRow, 0, rowBytes);
                    for (int i = 0; i < rowBytes; i++)
                        destinationRow[i] = (byte)((firstRow[i] * inverseBlend +
                            secondRow[i] * blend + 127) / 255);
                    Marshal.Copy(destinationRow, 0,
                        IntPtr.Add(destinationData.Scan0, y * destinationData.Stride), rowBytes);
                }
            }
            finally
            {
                if (destinationData != null) destination.UnlockBits(destinationData);
                if (secondData != null) second.UnlockBits(secondData);
                if (firstData != null) first.UnlockBits(firstData);
            }
        }

        private Bitmap GetAnimationSheet(string textureId)
        {
            if (_animationSheets.TryGetValue(textureId, out var sheet))
                return sheet;
            if (_missingAnimationTextureIds.Contains(textureId))
                return null;

            string path = GetTexturePath(textureId);
            if (path == null || !File.Exists(path))
            {
                _missingAnimationTextureIds.Add(textureId);
                Logger.Warn("Texture", $"Animation texture '{textureId}' was not found.");
                return null;
            }

            try
            {
                sheet = LoadDetachedBitmap(path);
                _animationSheets[textureId] = sheet;
                return sheet;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException ||
                                       ex is ArgumentException || ex is OutOfMemoryException)
            {
                _missingAnimationTextureIds.Add(textureId);
                Logger.Warn("Texture", $"Failed to load animation texture '{textureId}': {ex.Message}");
                return null;
            }
        }

        public TextureHandle GetParticleTexture(string textureName)
        {
            if (string.IsNullOrWhiteSpace(textureName))
                return null;

            // 热路径：粒子每帧每颗都会查一次，直接用调用方字符串查表，零分配。
            if (_particleLookup.TryGetValue(textureName, out TextureHandle known))
                return known;

            TextureHandle texture = LoadParticleTexture(textureName);
            _particleLookup[textureName] = texture;   // null 也缓存：确认缺失后不再走磁盘/日志
            return texture;
        }

        private TextureHandle LoadParticleTexture(string textureName)
        {
            string namespaceName = "minecraft";
            int separator = textureName.IndexOf(':');
            if (separator >= 0)
            {
                namespaceName = textureName.Substring(0, separator);
                textureName = textureName.Substring(separator + 1);
            }
            if (!IsValidPathSegment(namespaceName) || !IsValidPathSegment(textureName))
                return null;

            string cacheKey = namespaceName + ":" + textureName;
            if (_particleCache.TryGetValue(cacheKey, out var cached))
                return cached;
            if (_missingParticleTextureIds.Contains(cacheKey))
                return null;

            string path = ResolveAssetPath(
                namespaceName, Path.Combine("Texture", "Particles", textureName + ".png"));
            if (!File.Exists(path))
            {
                _missingParticleTextureIds.Add(cacheKey);
                Logger.Warn("Texture", $"Particle texture '{textureName}' was not found at '{path}'.");
                return null;
            }

            try
            {
                var texture = new TextureHandle(LoadDetachedBitmap(path));
                _particleCache[cacheKey] = texture;
                return texture;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException ||
                                       ex is ArgumentException || ex is OutOfMemoryException)
            {
                _missingParticleTextureIds.Add(cacheKey);
                Logger.Warn("Texture", $"Failed to load particle texture '{textureName}': {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// 取方块贴图的整体平均色（忽略透明像素）。贴图缺失或损坏时返回 false。
        /// </summary>
        public bool TryGetAverageColor(string id, out Color color)
        {
            color = Color.Empty;
            if (string.IsNullOrWhiteSpace(id))
                return false;

            TextureHandle texture = Get(id);
            if (texture?.Bitmap == null || _missingTextureIds.Contains(id))
                return false;

            color = ComputeAverageColor(texture.Bitmap);
            return color.A > 0;
        }

        /// <summary>
        /// 取粒子贴图的整体平均色（忽略透明像素）。
        /// </summary>
        public bool TryGetParticleAverageColor(string textureName, out Color color)
        {
            color = Color.Empty;
            TextureHandle texture = GetParticleTexture(textureName);
            if (texture?.Bitmap == null)
                return false;

            color = ComputeAverageColor(texture.Bitmap);
            return color.A > 0;
        }

        public static Color ComputeAverageColor(Bitmap bitmap)
        {
            if (bitmap == null)
                return Color.Empty;

            long r = 0, g = 0, b = 0, count = 0;
            for (int y = 0; y < bitmap.Height; y++)
            {
                for (int x = 0; x < bitmap.Width; x++)
                {
                    Color pixel = bitmap.GetPixel(x, y);
                    if (pixel.A < 8)
                        continue;
                    r += pixel.R;
                    g += pixel.G;
                    b += pixel.B;
                    count++;
                }
            }

            if (count == 0)
                return Color.Empty;

            return Color.FromArgb(255,
                (int)(r / count), (int)(g / count), (int)(b / count));
        }

        public TextureHandle GetRotated90(string key, TextureHandle source, bool refresh = false)        {
            if (source?.Bitmap == null)
                throw new ArgumentNullException(nameof(source));

            if (_rotated90Cache.TryGetValue(key, out var rotated))
            {
                if (refresh)
                {
                    using var updated = (Bitmap)source.Bitmap.Clone();
                    updated.RotateFlip(RotateFlipType.Rotate90FlipNone);
                    using var graphics = Graphics.FromImage(rotated.Bitmap);
                    graphics.CompositingMode = CompositingMode.SourceCopy;
                    graphics.DrawImage(updated,
                        new Rectangle(0, 0, rotated.Width, rotated.Height));
                    // 位图是原地重绘的：不标脏，硬件后端会一直用第一次上传的那张纹理
                    rotated.MarkContentDirty();
                }
                return rotated;
            }

            Bitmap rotatedBitmap = (Bitmap)source.Bitmap.Clone();
            try
            {
                rotatedBitmap.RotateFlip(RotateFlipType.Rotate90FlipNone);
            }
            catch
            {
                rotatedBitmap.Dispose();
                throw;
            }
            rotated = new TextureHandle(rotatedBitmap);
            _rotated90Cache[key] = rotated;
            return rotated;
        }

        public TextureHandle GetCompositeTexture(string modelId, bool reverse = false)
        {
            if (string.IsNullOrWhiteSpace(modelId))
                return Get(modelId);

            string cacheKey = modelId + (reverse ? "|reverse" : "|normal");
            if (_compositeCache.TryGetValue(cacheKey, out TextureHandle cachedTexture))
                return cachedTexture;

            if (_registry == null ||
                !_registry.TryGetCompositeModel(modelId, reverse, out CompositeModelData model))
            {
                // 没有配置就回退到原始贴图，保证方块仍然可见
                if (_missingCompositeModels.Add(cacheKey))
                    Logger.Warn("Texture", $"No composite model for '{modelId}', falling back to its texture.");
                return Get(modelId);
            }

            var composite = new Bitmap(_tileSize, _tileSize, PixelFormat.Format32bppArgb);
            try
            {
                RenderCompositeBitmap(composite, model, null);
            }
            catch
            {
                composite.Dispose();
                throw;
            }

            var result = new TextureHandle(composite);
            _compositeCache[cacheKey] = result;
            return result;
        }

        /// <summary>
        /// 含动画部件的拼合模型：逐部件向 <paramref name="partFrameResolver"/> 取当前帧，
        /// 帧状态变化时原地重绘同一张贴图并 <see cref="TextureHandle.MarkContentDirty"/>。
        /// </summary>
        public TextureHandle GetAnimatedCompositeTexture(
            string modelId, bool reverse, Func<string, CompositePartFrame> partFrameResolver)
        {
            if (string.IsNullOrWhiteSpace(modelId) || _registry == null ||
                !_registry.TryGetCompositeModel(modelId, reverse, out CompositeModelData model))
                return GetCompositeTexture(modelId, reverse);

            string cacheKey = modelId + (reverse ? "|reverse" : "|normal");
            if (!_animatedComposites.TryGetValue(cacheKey, out CompositeAnimatedEntry entry))
            {
                entry = new CompositeAnimatedEntry
                {
                    Texture = new TextureHandle(
                        new Bitmap(_tileSize, _tileSize, PixelFormat.Format32bppArgb)),
                    PartFrames = new CompositePartFrame[model.Parts.Count],
                };
                _animatedComposites[cacheKey] = entry;
            }
            else if (entry.Texture == null || entry.Texture.Bitmap == null ||
                     entry.Texture.Width != _tileSize || entry.Texture.Height != _tileSize)
            {
                entry.Texture?.Dispose();
                entry.Texture = new TextureHandle(
                    new Bitmap(_tileSize, _tileSize, PixelFormat.Format32bppArgb));
                entry.Initialized = false;
            }

            bool changed = !entry.Initialized ||
                entry.PartFrames == null || entry.PartFrames.Length != model.Parts.Count;
            if (entry.PartFrames == null || entry.PartFrames.Length != model.Parts.Count)
                entry.PartFrames = new CompositePartFrame[model.Parts.Count];

            for (int i = 0; i < model.Parts.Count; i++)
            {
                CompositePartFrame frame = partFrameResolver != null && model.Parts[i] != null
                    ? partFrameResolver(model.Parts[i].Source)
                    : default;
                if (!changed)
                {
                    CompositePartFrame previous = entry.PartFrames[i];
                    if (!ReferenceEquals(previous.Texture, frame.Texture) ||
                        previous.Frames != frame.Frames || previous.FrameA != frame.FrameA ||
                        previous.FrameB != frame.FrameB || previous.Blend != frame.Blend)
                    {
                        changed = true;
                    }
                }
                entry.PartFrames[i] = frame;
            }

            if (!changed)
                return entry.Texture;

            entry.Initialized = true;
            RenderCompositeBitmap(entry.Texture.Bitmap, model, entry.PartFrames);
            entry.Texture.MarkContentDirty();
            return entry.Texture;
        }

        private void RenderCompositeBitmap(Bitmap target, CompositeModelData model,
            CompositePartFrame[] partFrames)
        {
            int canvas = model.CanvasSize > 0 ? model.CanvasSize : 16;

            using (var graphics = Graphics.FromImage(target))
            {
                graphics.Clear(Color.Transparent);
                graphics.CompositingMode = CompositingMode.SourceOver;
                graphics.InterpolationMode = InterpolationMode.NearestNeighbor;
                graphics.SmoothingMode = SmoothingMode.None;
                graphics.PixelOffsetMode = PixelOffsetMode.None;

                for (int i = 0; i < model.Parts.Count; i++)
                {
                    CompositePart part = model.Parts[i];
                    Bitmap overrideSource = partFrames != null && i < partFrames.Length
                        ? partFrames[i].Texture?.Bitmap
                        : null;
                    DrawCompositePart(graphics, part, canvas, overrideSource);
                }
            }
        }

        /// <summary>把单个部件裁切、可选居中、缩放后绘制到画布上。</summary>
        private void DrawCompositePart(Graphics graphics, CompositePart part, int canvas,
            Bitmap overrideSource = null)
        {
            if (part?.UV == null || part.Dest == null || string.IsNullOrWhiteSpace(part.Source))
                return;

            Bitmap source;
            bool firstFrameOnly = false;
            Bitmap original = null;
            if (overrideSource != null && overrideSource.Width > 0 && overrideSource.Height > 0)
            {
                // 动画帧已由动画管线裁成方形并缩放到 tile 尺寸，直接当普通方形来源裁切
                source = overrideSource;
            }
            else
            {
                original = GetOriginal(part.Source);
                if (original == null || original.Width <= 0 || original.Height <= 0)
                    return;

                // 没有动画配置的竖排帧条（高 = 宽的整数倍，如 Soartex 的 64x128 beacon.png）：
                // 只按首帧的方形范围映射 UV，避免把整条帧条当 16x16 贴图裁切、跨界取样。
                // 方形贴图仍走原有“先缩放到 tile 再裁切”的路径，保持现有拼合结果像素不变。
                firstFrameOnly =
                    original.Height > original.Width && original.Height % original.Width == 0;
                source = firstFrameOnly ? original : Get(part.Source)?.Bitmap;
                if (source == null || source.Width <= 0 || source.Height <= 0)
                    return;
            }

            int regionWidth = firstFrameOnly ? original.Width : source.Width;
            int regionHeight = firstFrameOnly ? original.Width : source.Height;
            Rectangle sourceRect = MapRegion(part.UV, regionWidth, regionHeight, canvas, clamp: true);
            if (sourceRect.Width <= 0 || sourceRect.Height <= 0)
                return;

            // Dest 不裁剪：超出画布的部分由 GDI+ 自然裁掉（与重构前的行为一致）
            Rectangle destination = MapRegion(part.Dest, _tileSize, _tileSize, canvas, clamp: false);

            // CenterAlign：[左边界, 右边界]，让本部件在两边界中线居中
            if (part.CenterAlign != null && part.CenterAlign.Length >= 2)
            {
                int leftAnchor = ScaleCoordinate(part.CenterAlign[0], _tileSize, canvas);
                int rightAnchor = ScaleCoordinate(part.CenterAlign[1], _tileSize, canvas);
                double offset = (leftAnchor + rightAnchor
                                 - (destination.X * 2 + destination.Width)) / 2.0;
                destination.X += (int)Math.Round(offset, MidpointRounding.AwayFromZero);
            }

            if (destination.Width <= 0 || destination.Height <= 0)
                return;

            // 尺寸一致时用精确 blit（DrawImage 的矩形路径会引入半像素偏移，
            // 与重构前的像素结果不一致）；需要缩放时才走 DrawImage。
            if (destination.Width == sourceRect.Width &&
                destination.Height == sourceRect.Height)
            {
                using Bitmap piece = source.Clone(sourceRect, PixelFormat.Format32bppArgb);
                graphics.DrawImageUnscaled(piece, destination.X, destination.Y);
                return;
            }

            graphics.DrawImage(source, destination, sourceRect, GraphicsUnit.Pixel);
        }

        /// <summary>
        /// 把 0~canvas 的基准矩形换算成实际像素矩形。
        /// clamp 为 true 时把结果收进 [0, pixelExtent)（用于源图裁切），
        /// 为 false 时允许越界（用于绘制目标，越界部分交给 GDI+ 裁剪）。
        /// </summary>
        private static Rectangle MapRegion(float[] quad, int pixelWidth, int pixelHeight,
            int canvas, bool clamp)
        {
            if (quad == null || quad.Length < 4 || canvas <= 0)
                return Rectangle.Empty;

            int left = ScaleCoordinate(quad[0], pixelWidth, canvas);
            int top = ScaleCoordinate(quad[1], pixelHeight, canvas);
            int width = Math.Max(1, ScaleCoordinate(quad[0] + quad[2], pixelWidth, canvas) - left);
            int height = Math.Max(1, ScaleCoordinate(quad[1] + quad[3], pixelHeight, canvas) - top);

            if (!clamp)
                return new Rectangle(left, top, width, height);

            left = Math.Clamp(left, 0, Math.Max(0, pixelWidth - 1));
            top = Math.Clamp(top, 0, Math.Max(0, pixelHeight - 1));
            width = Math.Min(width, pixelWidth - left);
            height = Math.Min(height, pixelHeight - top);

            if (width <= 0 || height <= 0)
                return Rectangle.Empty;

            return new Rectangle(left, top, width, height);
        }

        /// <summary>0~canvas 基准坐标 → 像素坐标（与原实现一致，向零截断）。</summary>
        private static int ScaleCoordinate(float coordinate, int pixelExtent, int canvas)
            => (int)(coordinate * pixelExtent / canvas);

        /// <summary>
        /// z=2 返回 null（全亮，不需要颜色矩阵）；z=1 / z=0 返回预创建的 ImageAttributes。
        /// </summary>
    /// <summary>
    /// 把带 alpha 的贴图烘焙到黑色背景上，得到完全不透明的 Bitmap。
    /// 这样 TransparencyKey 才能正确工作，代价是玻璃等半透明方块失去半透明效果。
    /// </summary>

        private Bitmap TryLoadFromDisk(string id)
{
            string path = GetTexturePath(id);
            if (path == null)
                return null;

    if (!File.Exists(path))
        return null;

            try
            {
                return LoadDetachedBitmap(path);
            }
            catch (Exception ex)
            {
                // 文件在但解不出来（下载/同步工具写成全零等），否则只会看到洋红缺失贴图
                if (_undecodableTextureIds.Add(id))
                    Logger.Warn("Texture",
                        $"贴图 {id} 无法解码（{Path.GetFileName(path)}，{new FileInfo(path).Length} 字节）：{ex.Message}");
                return null;
            }
}

private string GetTexturePath(string id)
{
    if (string.IsNullOrEmpty(id))
        return null;

    int separator = id.IndexOf(':');
    if (separator <= 0 || separator == id.Length - 1)
        return null;

    string namespaceName = id.Substring(0, separator);
    string textureName = id.Substring(separator + 1);
    if (!IsValidPathSegment(namespaceName) || !IsValidPathSegment(textureName))
        return null;

    return ResolveAssetPath(
        namespaceName, Path.Combine("Texture", "Blocks", textureName + ".png"));
}

private Bitmap LoadErrorTexture()
{
    if (_errorBitmap != null) return _errorBitmap;

    string path = ResolveAssetPath("-default-", "error.png");
    if (!File.Exists(path)) return null;

    try
    {
        _errorBitmap = LoadDetachedBitmap(path);
        return _errorBitmap;
    }
    catch
    {
        return null;
    }
}

/// <summary>
/// 按当前 minecraft 命名空间选中的材质包（缺失时回退 fallback 包）加载 UI 贴图。
/// relativePath 相对 assets/minecraft，例如 Texture/UI/sprites/hud/hotbar.png。
/// 返回的 Bitmap 由调用方拥有并负责 Dispose；缺失或失败返回 null。
/// </summary>
public Bitmap LoadUiTexture(string relativePath)
{
    if (string.IsNullOrWhiteSpace(relativePath))
        return null;

    string normalized = relativePath.Replace('\\', '/');
    foreach (string segment in normalized.Split('/'))
    {
        if (string.IsNullOrEmpty(segment) || segment == "." || segment == ".." ||
            segment.Contains(":"))
            return null;
    }

    string path = ResolveAssetPath("minecraft", normalized);
    if (string.IsNullOrEmpty(path) || !File.Exists(path))
        return null;

    try
    {
        return LoadDetachedBitmap(path);
    }
    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException ||
                               ex is ArgumentException || ex is OutOfMemoryException)
    {
        Logger.Warn("Texture", $"Failed to load UI texture '{relativePath}': {ex.Message}");
        return null;
    }
}

/// <summary>
/// 按当前 minecraft 命名空间选中的材质包（缺失时回退 fallback 包）读取 assets/minecraft 下的
/// 文本/二进制资源，例如 UI/Font/default.json、UI/Font/glyph_sizes.bin。缺失或失败返回 null。
/// </summary>
public byte[] ReadAssetBytes(string relativePath)
{
    if (string.IsNullOrWhiteSpace(relativePath))
        return null;

    string normalized = relativePath.Replace('\\', '/');
    foreach (string segment in normalized.Split('/'))
    {
        if (string.IsNullOrEmpty(segment) || segment == "." || segment == ".." ||
            segment.Contains(":"))
            return null;
    }

    string path = ResolveAssetPath("minecraft", normalized);
    if (string.IsNullOrEmpty(path) || !File.Exists(path))
        return null;

    try
    {
        return File.ReadAllBytes(path);
    }
    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException ||
                               ex is ArgumentException || ex is OutOfMemoryException)
    {
        Logger.Warn("Texture", $"Failed to read UI asset '{relativePath}': {ex.Message}");
        return null;
    }
}

/// <summary>
/// 按指定命名空间当前选中的材质包（缺失时回退 fallback 包）加载贴图资源。
/// relativePath 相对 assets/{namespace}，例如 Texture/Items/apple.png。
/// 返回的 Bitmap 由调用方拥有并负责 Dispose；缺失或失败返回 null。
/// </summary>
public Bitmap LoadAssetBitmap(string namespaceName, string relativePath)
{
    if (string.IsNullOrWhiteSpace(namespaceName) || string.IsNullOrWhiteSpace(relativePath))
        return null;
    if (!IsValidPathSegment(namespaceName))
        return null;

    string normalized = relativePath.Replace('\\', '/');
    foreach (string segment in normalized.Split('/'))
    {
        if (string.IsNullOrEmpty(segment) || segment == "." || segment == ".." ||
            segment.Contains(":"))
            return null;
    }

    string path = ResolveAssetPath(namespaceName, normalized);
    if (string.IsNullOrEmpty(path) || !File.Exists(path))
        return null;

    try
    {
        return LoadDetachedBitmap(path);
    }
    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException ||
                               ex is ArgumentException || ex is OutOfMemoryException)
    {
        Logger.Warn("Texture", $"Failed to load asset texture '{namespaceName}/{relativePath}': {ex.Message}");
        return null;
    }
}

private string ResolveAssetPath(string namespaceName, string relativePath)
{
    string currentPack = GetPackSelection(_namespaceTextures, namespaceName);
    string fallbackPack = GetPackSelection(_namespaceFallbacks, namespaceName);
    string currentPath = Path.Combine(
        _texturePackRoot, currentPack, "assets", namespaceName, relativePath);
    if (File.Exists(currentPath) ||
        string.Equals(currentPack, fallbackPack, StringComparison.OrdinalIgnoreCase))
        return currentPath;

    string fallbackPath = Path.Combine(
        _texturePackRoot, fallbackPack, "assets", namespaceName, relativePath);
    if (!File.Exists(fallbackPath))
        return currentPath;

    // 当前材质包缺这张图、实际用了 FallbackTexture 兜底：每个相对路径记一次，
    // 避免以后"某方块悄悄退回原版"又只能靠肉眼发现。
    string logKey = currentPack + "|" + namespaceName + "|" + relativePath;
    if (_fallbackLogged.Add(logKey))
    {
        Logger.Info("Texture",
            $"材质包 '{currentPack}' 缺少贴图 {namespaceName}/{relativePath}，回退到 '{fallbackPack}'");
    }
    return fallbackPath;
}

private static string GetPackSelection(
    Dictionary<string, string> selections, string namespaceName)
{
    if (selections.TryGetValue(namespaceName, out string packName))
        return packName;
    if (selections.TryGetValue("*", out packName))
        return packName;
    return "Default";
}

private static Dictionary<string, string> CopyPackMap(
    Dictionary<string, string> source, string parameterName)
{
    var copy = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    if (source == null)
    {
        copy["*"] = "Default";
        return copy;
    }

    foreach (var pair in source)
    {
        if (pair.Key != "*" && !IsValidPathSegment(pair.Key))
            throw new ArgumentException("Namespace keys must be single path segments.", parameterName);
        if (!IsValidPathSegment(pair.Value))
            throw new ArgumentException("Texture pack names must be single path segments.", parameterName);
        copy[pair.Key] = pair.Value;
    }

    if (!copy.ContainsKey("*"))
        copy["*"] = "Default";
    return copy;
}

private static bool IsValidPathSegment(string value)
{
    return !string.IsNullOrWhiteSpace(value) &&
        value != "." && value != ".." &&
        value.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
        !value.Contains("/") && !value.Contains("\\") &&
        string.Equals(Path.GetFileName(value), value, StringComparison.Ordinal);
}

private static Bitmap LoadDetachedBitmap(string path)
{
    using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    using var source = new Bitmap(fs);
    var detached = new Bitmap(source.Width, source.Height, PixelFormat.Format32bppArgb);
    try
    {
        using var g = Graphics.FromImage(detached);
        g.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy;
        g.DrawImage(source, new Rectangle(0, 0, detached.Width, detached.Height),
            0, 0, source.Width, source.Height, GraphicsUnit.Pixel);
        return detached;
    }
    catch
    {
        detached.Dispose();
        throw;
    }
}

        private static ImageAttributes CreateBrightnessAttrs(float factor)
        {
            var matrix = new ColorMatrix(new float[][]
            {
                new float[] { factor, 0, 0, 0, 0 },
                new float[] { 0, factor, 0, 0, 0 },
                new float[] { 0, 0, factor, 0, 0 },
                new float[] { 0, 0, 0, 1, 0 },   // alpha 通道不变
                new float[] { 0, 0, 0, 0, 1 }
            });
            var attrs = new ImageAttributes();
            attrs.SetColorMatrix(matrix);
            return attrs;
        }

        private static Color GetFallbackColor(string id)
        {
            return id switch
            {
                "minecraft:grass_block" => Color.FromArgb(106, 190, 48),
                "minecraft:dirt"        => Color.FromArgb(134, 96, 67),
                "minecraft:stone"       => Color.FromArgb(128, 128, 128),
                "minecraft:oak_planks"  => Color.FromArgb(160, 130, 78),
                "minecraft:chest"       => Color.FromArgb(160, 100, 20),
                _                       => Color.FromArgb(200, 200, 200),
            };
        }

        public void Dispose()
        {
            foreach (var texture in _cache.Values) texture.Dispose();
            _cache.Clear();
            foreach (var texture in _originalCache.Values) texture.Dispose();
            _originalCache.Clear();
            foreach (var texture in _rotated90Cache.Values) texture.Dispose();
            _rotated90Cache.Clear();
            _missingTextureIds.Clear();
            foreach (var b in _animationSheets.Values) b.Dispose();
            _animationSheets.Clear();
            foreach (var texture in _animationFrames.Values) texture.Dispose();
            _animationFrames.Clear();
            foreach (var entry in _blendedAnimationFrames.Values)
                entry.Texture.Dispose();
            _blendedAnimationFrames.Clear();
            _missingAnimationTextureIds.Clear();
            _invalidAnimationLayouts.Clear();
            foreach (var texture in _particleCache.Values) texture.Dispose();
            _particleCache.Clear();
            _missingParticleTextureIds.Clear();
            _particleLookup.Clear();
            foreach (var texture in _compositeCache.Values) texture.Dispose();
            _compositeCache.Clear();
            foreach (var entry in _animatedComposites.Values) entry.Texture?.Dispose();
            _animatedComposites.Clear();
            _missingCompositeModels.Clear();
            _errorBitmap?.Dispose();
            _errorBitmap = null;
            foreach (var a in _brightness.Values) a.Dispose();
            _brightness.Clear();
        }
    }
}