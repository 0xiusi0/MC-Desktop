// Designed & Programmed By Theseus_Xiusi
namespace MCDesktop
{
    public class LightInfo
    {
        public bool AlwaysLit;
        public string StateKey;      // 条件发光的 State 键，null 表示无条件
        public string StateValue;    // 条件发光的期望值
        public string DefaultValue;  // State 里没有该键时的默认值（如红石火把缺省是亮的）

        /// <summary>
        /// 发光强度（0..15）。没在 RenderRules 的 Levels 里单独配置的方块按 15 处理，
        /// 所以老配置不用改；0 也按 15 兜底。
        /// </summary>
        public int Level = LightingEngine.MaxLevel;
    }
}