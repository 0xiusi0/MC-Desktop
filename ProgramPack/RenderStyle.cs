// Designed & Programmed By Theseus_Xiusi
namespace MCDesktop
{
    /// <summary>
    /// 方块在 2D 正面视角下的绘制方式。
    /// 由 RenderRules.json 的 RenderStyles 字典决定。
    /// </summary>
    public enum RenderStyle
    {
        Full,            // 铺满整格
        BottomHalf,      // 下半格（台阶）
        Stair,           // 楼梯，底部整格叠加顶部半格
        CenteredPlant,   // 植物类型标记：完整纹理铺满单格
        TallPlant,       // 高植株类型标记：完整纹理铺满单格
        ThinPillar,      // 细柱、水平居中
        SmallObject,     // 小方块、中心对齐
        Flat,            // 贴底薄条
        Liquid,          // 液体，半透明覆盖
        Attached,        // 贴墙（火把、藤蔓、梯子）
        Carpet,          // 底部薄片
        Door,            // 上下两段
        Trapdoor,        // 半格
        Bed,             // Head/Foot 两段
        Fence,           // 栏杆
        FenceGate,       // 栅栏门
        Crop,            // 作物类型标记：完整纹理铺满单格
        Default          // 兜底：居中 + 缩小
    }
}