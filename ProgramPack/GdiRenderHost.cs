// Designed & Programmed By Theseus_Xiusi
using System;

namespace MCDesktop
{
    /// <summary>
    /// GDI+ 渲染宿主：完全沿用原有的 UpdateLayeredWindow + 按层位图缓存路径。
    /// 硬件加速不可用（或用户在 GlobalConfig 里关掉）时使用。
    /// </summary>
    public sealed class GdiRenderHost : RenderHostBase
    {
        public GdiRenderHost(string root) : base(root)
        {
            Logger.Info("Host", "Renderer backend: GDI+ (software fallback).");
        }

        protected override IRenderContext CreateRenderContext()
        {
            return new GdiRenderContext(Handle);
        }

        // GDI+ 每帧全量重绘太慢，必须依赖按层位图缓存
        protected override bool SupportsBackdropCache => true;
    }
}
