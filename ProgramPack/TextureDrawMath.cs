// Designed & Programmed By Theseus_Xiusi
using System;
using System.Drawing;

namespace MCDesktop
{
    /// <summary>
    /// 绘制纹理时的"源矩形超出纹理边界"归一化。
    ///
    /// GDI+ 的 <c>Graphics.DrawImage</c> 在源矩形越界时的语义是：
    /// 越界部分不绘制（留空），界内部分保持 原 src→dest 的比例，不会被拉伸去填满整个 dest。
    /// OpenGL 侧必须把目标矩形按同一比例收缩，才能与 GDI+ 逐像素一致。
    /// </summary>
    internal static class TextureDrawMath
    {
        /// <summary>
        /// 把源矩形裁进纹理范围，并按同一比例收缩目标矩形（整数版，结果四舍五入）。
        /// 源矩形完全在界内时原样返回；裁完为空或目标尺寸归零时返回 false（调用方跳过绘制）。
        /// </summary>
        public static bool ClipSourceDest(Size textureSize, Rectangle source, Rectangle dest,
            out Rectangle clippedSource, out Rectangle clippedDest)
        {
            clippedSource = source;
            clippedDest = dest;

            var bounds = new Rectangle(Point.Empty, textureSize);
            if (bounds.Contains(source))
                return true;

            Rectangle clipped = Rectangle.Intersect(source, bounds);
            if (clipped.Width <= 0 || clipped.Height <= 0)
                return false;

            float scaleX = (float)dest.Width / source.Width;
            float scaleY = (float)dest.Height / source.Height;

            clippedSource = clipped;
            clippedDest = Rectangle.FromLTRB(
                Round(dest.Left + (clipped.Left - source.Left) * scaleX),
                Round(dest.Top + (clipped.Top - source.Top) * scaleY),
                Round(dest.Left + (clipped.Right - source.Left) * scaleX),
                Round(dest.Top + (clipped.Bottom - source.Top) * scaleY));

            return clippedDest.Width > 0 && clippedDest.Height > 0;
        }

        /// <summary>
        /// 同 <see cref="ClipSourceDest(Size, Rectangle, Rectangle, out Rectangle, out Rectangle)"/>，
        /// 但目标矩形保留浮点（供 RectangleF 重载使用，避免多重取整累积误差）。
        /// </summary>
        public static bool ClipSourceDest(Size textureSize, Rectangle source, RectangleF dest,
            out Rectangle clippedSource, out RectangleF clippedDest)
        {
            clippedSource = source;
            clippedDest = dest;

            var bounds = new Rectangle(Point.Empty, textureSize);
            if (bounds.Contains(source))
                return true;

            Rectangle clipped = Rectangle.Intersect(source, bounds);
            if (clipped.Width <= 0 || clipped.Height <= 0)
                return false;

            float scaleX = dest.Width / source.Width;
            float scaleY = dest.Height / source.Height;

            clippedSource = clipped;
            clippedDest = new RectangleF(
                dest.Left + (clipped.Left - source.Left) * scaleX,
                dest.Top + (clipped.Top - source.Top) * scaleY,
                clipped.Width * scaleX,
                clipped.Height * scaleY);

            return clippedDest.Width > 0f && clippedDest.Height > 0f;
        }

        private static int Round(float value) =>
            (int)Math.Round(value, MidpointRounding.AwayFromZero);
    }
}
