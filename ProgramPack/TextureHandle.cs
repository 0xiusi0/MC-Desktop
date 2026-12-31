// Designed & Programmed By Theseus_Xiusi
using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace MCDesktop
{
    /// <summary>
    /// 代表一张贴图资源。在 GDI+ 模式下包裹 Bitmap，未来在 OpenGL 模式下将替换为 Texture ID。
    /// </summary>
    public class TextureHandle : IDisposable
    {
        // 当前 GDI+ 模式下使用 Bitmap，未来可能改为 public int GlTextureId;
        public Bitmap Bitmap { get; private set; }
        public int Width => Bitmap?.Width ?? 0;
        public int Height => Bitmap?.Height ?? 0;

        /// <summary>
        /// 内容版本号。位图被原地重绘（例如动画插值帧复用同一张位图）时必须调用
        /// <see cref="MarkContentDirty"/>，硬件后端据此重新上传纹理，
        /// 否则会一直显示第一次上传的那一帧。
        /// </summary>
        public int ContentVersion { get; private set; }

        // 32bppArgb 原始像素快照，供 CPU 逐像素 copy 使用（避免每次 LockBits）。
        // 与 ContentVersion / 尺寸一起做失效判断。
        private byte[] _pixelCache;
        private int _pixelCacheStride;
        private int _pixelCacheWidth;
        private int _pixelCacheHeight;
        private int _pixelCacheVersion = -1;

        public TextureHandle(Bitmap bitmap)
        {
            Bitmap = bitmap ?? throw new ArgumentNullException(nameof(bitmap));
        }

        public void MarkContentDirty()
        {
            ContentVersion++;
        }

        /// <summary>
        /// 取 32bppArgb 像素（B,G,R,A 顺序，行跨度为 <paramref name="stride"/>）。
        /// 结果按 ContentVersion 缓存；位图原地改动后必须调用 <see cref="MarkContentDirty"/> 才会刷新。
        /// </summary>
        public bool TryGetPixels(out byte[] pixels, out int width, out int height, out int stride)
        {
            Bitmap bitmap = Bitmap;
            if (bitmap == null)
            {
                pixels = null;
                width = height = stride = 0;
                return false;
            }

            if (_pixelCache != null && _pixelCacheVersion == ContentVersion &&
                _pixelCacheWidth == bitmap.Width && _pixelCacheHeight == bitmap.Height)
            {
                pixels = _pixelCache;
                width = _pixelCacheWidth;
                height = _pixelCacheHeight;
                stride = _pixelCacheStride;
                return true;
            }

            Bitmap source = bitmap;
            Bitmap converted = null;
            try
            {
                if (bitmap.PixelFormat != PixelFormat.Format32bppArgb)
                {
                    converted = new Bitmap(bitmap.Width, bitmap.Height, PixelFormat.Format32bppArgb);
                    using (Graphics graphics = Graphics.FromImage(converted))
                        graphics.DrawImageUnscaled(bitmap, 0, 0);
                    source = converted;
                }

                BitmapData data = source.LockBits(
                    new Rectangle(0, 0, source.Width, source.Height),
                    ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                try
                {
                    int length = data.Stride * source.Height;
                    var buffer = new byte[length];
                    Marshal.Copy(data.Scan0, buffer, 0, length);

                    _pixelCache = buffer;
                    _pixelCacheStride = data.Stride;
                    _pixelCacheWidth = source.Width;
                    _pixelCacheHeight = source.Height;
                    _pixelCacheVersion = ContentVersion;
                }
                finally
                {
                    source.UnlockBits(data);
                }
            }
            finally
            {
                converted?.Dispose();
            }

            pixels = _pixelCache;
            width = _pixelCacheWidth;
            height = _pixelCacheHeight;
            stride = _pixelCacheStride;
            return true;
        }

        public void Dispose()
        {
            Bitmap?.Dispose();
            Bitmap = null;
            _pixelCache = null;
            _pixelCacheVersion = -1;
        }
    }
}
