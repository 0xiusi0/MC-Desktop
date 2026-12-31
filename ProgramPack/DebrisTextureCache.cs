// Designed & Programmed By Theseus_Xiusi
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;

namespace MCDesktop
{
    /// <summary>
    /// 方块碎屑贴图缓存：每个方块 id 缓存 8 张 4×4 小图，从**未缩放的原始贴图**上随机切。
    ///
    /// 用原始贴图（而不是按 tile 缩放后的那张）有两个好处：
    ///   1. 和缩放无关，改缩放不用重建；
    ///   2. 4×4 小图放大到碎屑尺寸时是标准 Nearest 采样，保留像素颗粒感。
    ///
    /// 小图是拷贝出来的独立位图，不引用 TextureCache 里的源位图，
    /// 因此粒子只持有 TextureHandle 的引用、不负责 Dispose；缓存整体清理时才释放。
    /// </summary>
    public sealed class DebrisTextureCache : IDisposable
    {
        /// <summary>每个方块切几张。</summary>
        public const int SliceCount = 8;

        /// <summary>碎片边长（原始贴图像素）。</summary>
        public const int SliceSize = 4;

        /// <summary>
        /// 最多缓存多少种方块。碎屑只在破坏瞬间用得上，缓存只是避免同种方块反复切图；
        /// 不设上限的话，长会话里破坏过多少种方块就永久留多少组小图（每组 8 张位图 + GL 贴图）。
        /// </summary>
        public const int MaxSets = 64;

        private readonly Dictionary<string, TextureHandle[]> _cache =
            new Dictionary<string, TextureHandle[]>(StringComparer.OrdinalIgnoreCase);

        /// <summary>插入顺序（FIFO）：超过 <see cref="MaxSets"/> 时从最老的开始淘汰。</summary>
        private readonly Queue<string> _order = new Queue<string>();

        /// <summary>已缓存的方块数（验收用：连续破坏同种方块时不应该增长）。</summary>
        public int Count => _cache.Count;

        /// <summary>
        /// 取该方块的碎屑贴图集合；没有就现切一份。
        /// <paramref name="sourceFactory"/> 只在首次生成时调用，返回原始贴图（调用方不转移所有权）。
        /// <paramref name="isInUse"/> 返回 true 的条目（还有粒子在引用）不会被淘汰，可空。
        /// </summary>
        public TextureHandle[] GetOrCreate(string blockId, Func<Bitmap> sourceFactory,
            Predicate<string> isInUse = null)
        {
            if (string.IsNullOrWhiteSpace(blockId) || sourceFactory == null)
                return null;

            if (_cache.TryGetValue(blockId, out TextureHandle[] cached) && cached != null)
                return cached;

            Bitmap source = sourceFactory();
            if (source == null)
                return null;

            TextureHandle[] slices = Slice(source, blockId);
            if (slices == null)
                return null;

            _cache[blockId] = slices;
            _order.Enqueue(blockId);
            Trim(isInUse);
            return slices;
        }

        /// <summary>超出上限时按 FIFO 淘汰最老的条目；最多扫一圈，全都在用就先超限。</summary>
        private void Trim(Predicate<string> isInUse)
        {
            int remaining = _order.Count;
            while (_cache.Count > MaxSets && remaining > 0)
            {
                string name = _order.Dequeue();
                remaining--;

                if (!_cache.ContainsKey(name))
                    continue;

                if (isInUse != null && isInUse(name))
                {
                    _order.Enqueue(name);   // 还有粒子在用：转到队尾，下一圈再考虑
                    continue;
                }

                if (_cache.TryGetValue(name, out TextureHandle[] slices))
                {
                    _cache.Remove(name);
                    DisposeSlices(slices);
                }
            }
        }

        private static void DisposeSlices(TextureHandle[] slices)
        {
            if (slices == null) return;
            foreach (TextureHandle handle in slices)
                handle?.Dispose();
        }

        private static TextureHandle[] Slice(Bitmap source, string blockId)
        {
            int width = source.Width;
            int height = source.Height;
            if (width <= 0 || height <= 0)
                return null;

            int size = Math.Min(SliceSize, Math.Min(width, height));
            if (size <= 0)
                return null;

            int maxX = Math.Max(0, width - size);
            int maxY = Math.Max(0, height - size);

            // 固定种子：同一个方块每次生成的碎屑图案一致，便于复现与截图对比
            var random = new Random(StableSeed(blockId));

            var result = new TextureHandle[SliceCount];
            for (int i = 0; i < SliceCount; i++)
            {
                Point origin = PickOpaqueOrigin(source, random, maxX, maxY, size);
                result[i] = new TextureHandle(CopyRegion(source, origin.X, origin.Y, size, size));
            }
            return result;
        }

        /// <summary>
        /// 尽量切在有像素的地方：全透明的碎片看起来像"什么都没掉"。
        /// 先随机试几次，实在找不到不透明的就用最后一次的位置（贴图本来就全透明）。
        /// </summary>
        private static Point PickOpaqueOrigin(Bitmap source, Random random,
            int maxX, int maxY, int size)
        {
            Point candidate = new Point(random.Next(maxX + 1), random.Next(maxY + 1));

            for (int attempt = 0; attempt < 16; attempt++)
            {
                if (HasVisiblePixel(source, candidate.X, candidate.Y, size))
                    return candidate;

                candidate = new Point(random.Next(maxX + 1), random.Next(maxY + 1));
            }
            return candidate;
        }

        private static bool HasVisiblePixel(Bitmap source, int x, int y, int size)
        {
            BitmapData data = source.LockBits(new Rectangle(x, y, size, size),
                ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                unsafe
                {
                    byte* scan0 = (byte*)data.Scan0;
                    for (int row = 0; row < size; row++)
                    {
                        byte* line = scan0 + (long)row * data.Stride;
                        for (int col = 0; col < size; col++)
                        {
                            if (line[col * 4 + 3] != 0)
                                return true;
                        }
                    }
                }
            }
            finally
            {
                source.UnlockBits(data);
            }
            return false;
        }

        private static Bitmap CopyRegion(Bitmap source, int x, int y, int width, int height)
        {
            var copy = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            using (var gfx = Graphics.FromImage(copy))
            {
                gfx.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy;
                gfx.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor;
                gfx.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
                gfx.DrawImage(source, new Rectangle(0, 0, width, height),
                    new Rectangle(x, y, width, height), GraphicsUnit.Pixel);
            }
            return copy;
        }

        /// <summary>稳定哈希（FNV-1a）：不用 string.GetHashCode，因为它在进程间不固定。</summary>
        private static int StableSeed(string blockId)
        {
            unchecked
            {
                const uint offset = 2166136261;
                const uint prime = 16777619;
                uint hash = offset;
                for (int i = 0; i < blockId.Length; i++)
                {
                    hash ^= blockId[i];
                    hash *= prime;
                }
                return (int)(hash & 0x7FFFFFFF);
            }
        }

        public void Clear()
        {
            foreach (TextureHandle[] slices in _cache.Values)
                DisposeSlices(slices);
            _cache.Clear();
            _order.Clear();
        }

        public void Dispose() => Clear();
    }
}
