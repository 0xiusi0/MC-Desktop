// Designed & Programmed By Theseus_Xiusi
using System;

namespace MCDesktop
{
    /// <summary>
    /// 渲染外壳的统一生命周期。两个实现：
    ///   GdiRenderHost — GDI+ / UpdateLayeredWindow（兜底方案）
    ///   GlRenderHost  — OpenGL 离屏 + PBO 回读 + UpdateLayeredWindow（硬件加速）
    ///
    /// 两者都继承自 RenderHostBase(:Form)，因此置顶、焦点检测、编辑模式、
    /// 逐格鼠标穿透、键盘快捷键等窗口行为完全一致，差异只在"怎么画"和"怎么提交"。
    /// </summary>
    public interface IRenderHost : IDisposable
    {
        /// <summary>窗口句柄（分层窗口提交的目标）。</summary>
        IntPtr Handle { get; }

        /// <summary>启动主循环（阻塞到窗口关闭）。</summary>
        void Run();

        /// <summary>更新世界数据引用（换世界后调用）。</summary>
        void UpdateWorld(World world);

        /// <summary>触发静态背景重绘（世界内容/纹理变化后调用）。</summary>
        void InvalidateBackdrop();

        /// <summary>状态机控制：编辑模式 / 置顶 / 半透明。</summary>
        void SetWindowState(bool isEditing, bool isTopMost, bool isTranslucent);

        /// <summary>外部触发一次重绘。</summary>
        void TriggerRender();
    }
}
