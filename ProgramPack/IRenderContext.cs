// Designed & Programmed By Theseus_Xiusi
using System;
using System.Drawing;

namespace MCDesktop
{
    public interface IRenderContext : IDisposable
    {
        /// <summary>
        /// 开始新的一帧，准备绘制。
        /// </summary>
        /// <param name="width">帧宽度</param>
        /// <param name="height">帧高度</param>
        /// <param name="targetBitmap">
        /// 非 null 时进入离屏模式，直接绘制到该 Bitmap（调用方持有，上下文不会释放）；
        /// 为 null 时使用/分配内部缓冲并允许 Present 推送。
        /// </param>
        void BeginFrame(int width, int height, Bitmap targetBitmap = null);

        /// <summary>
        /// 清空当前帧的绘制缓冲区（通常设为全透明）。
        /// </summary>
        void Clear();

        /// <summary>
        /// 将当前帧推送到屏幕上（GDI+ 下是 UpdateLayeredWindow，OpenGL 下是 SwapBuffers）。
        /// </summary>
        void Present(int x, int y, byte globalAlpha);

        /// <summary>
        /// 绘制一张纹理的指定区域。
        /// </summary>
        /// <param name="texture">纹理句柄</param>
        /// <param name="dest">目标矩形（画在屏幕的哪个位置）</param>
        /// <param name="source">源矩形（从贴图的哪个位置抠图），如果为 null 则画整张图</param>
        /// <param name="opacity">不透明度 (0.0 ~ 1.0)</param>
        /// <param name="brightness">亮度因子 (1.0 为原色，>1 变亮，<1 变暗)</param>
        void DrawTexture(
            TextureHandle texture, Rectangle dest, Rectangle? source = null,
            float opacity = 1f, float brightness = 1f, Color tintColor = default);

        /// <summary>
        /// 以亚像素位置绘制纹理，用于平滑移动的粒子。
        /// </summary>
        void DrawTexture(
            TextureHandle texture, RectangleF dest, Rectangle? source = null,
            float opacity = 1f, float brightness = 1f, Color tintColor = default);

        /// <summary>
        /// 四角亮度渐变绘制（光照系统用）。tl/tr/bl/br 为 0..1 的角亮度，
        /// 后端不支持时（GDI）直接忽略四角、等价于 DrawTexture。
        /// </summary>
        void DrawTextureWithCorners(
            TextureHandle texture, Rectangle dest, Rectangle? source,
            float opacity, float brightness, Color tintColor,
            float tl, float tr, float bl, float br);

        /// <summary>
        /// 绘制一个纯色矩形（用于空气格、阴影块、背景遮罩）。
        /// </summary>
        void DrawRect(Rectangle rect, Color color);

        /// <summary>
        /// 在目标矩形上叠加附魔光效（通用组件）。GL 后端用独立 shader 做滚动/旋转 + 加法混合；
        /// GDI+ 后端降级为静态半透明紫色叠加。
        /// </summary>
        void DrawGlintOverlay(Rectangle dest, TextureHandle glintTexture, float timeSeconds);

        /// <summary>
        /// 绘制一条线段（用于悬停高亮边框、空气格虚线框）。
        /// </summary>
        void DrawLine(Point start, Point end, Color color, float thickness, bool isDashed = false);

        /// <summary>
        /// 将后续的绘制限制在指定矩形区域内（用于阴影局部绘制），类似于 GDI+ 的 SetClip。
        /// </summary>
        void PushClip(Rectangle rect);

        /// <summary>
        /// 从后续绘制区域中排除指定矩形。
        /// </summary>
        void PushExcludeClip(Rectangle rect);

        /// <summary>
        /// 本后端是否原生支持排他裁剪（<see cref="PushExcludeClip"/>）。
        /// 为 false 时调用方需要自己把"裁剪区域减去障碍矩形"，再用 <see cref="PushClip"/> 逐块绘制。
        /// </summary>
        bool SupportsExcludeClip { get; }

        /// <summary>
        /// 恢复上一次的裁剪区域。
        /// </summary>
        void PopClip();

        /// <summary>
        /// 设置整帧的坐标平移（像素）。世界绘制与粒子都用同一套世界坐标，
        /// 窗口比世界多出一圈粒子 padding 时，靠它把世界挪到窗口中间。
        /// 裁剪矩形同样按这个平移解释，<see cref="Clear"/> 不受影响。
        /// </summary>
        void SetOffset(int x, int y);
    }
}