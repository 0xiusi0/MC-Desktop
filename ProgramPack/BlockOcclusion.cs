// Designed & Programmed By Theseus_Xiusi
using System;
using System.Collections.Generic;

namespace MCDesktop
{
    /// <summary>
    /// 遮挡判定的唯一入口。
    /// 以前"挡光"和"挡接触阴影"是两套分散的实现
    /// （<c>RenderHostBase.IsOpaqueBlockId</c> 与 <c>Renderer.IsShadowExemptId</c>），
    /// 加新方块时很容易只改一头，出现"挡光却不投影"或反过来的矛盾。
    /// 这里把三种语义放在一起，改规则只改一处：
    ///   · <see cref="BlocksLight"/>       —— 参与光照（天空光列遮挡 / 方块光传播）；
    ///   · <see cref="CastsContactShadow"/> —— 参与接触阴影（AO）的投受光；
    ///   · <see cref="BlocksParticles"/>   —— 粒子是否被挡住。
    /// </summary>
    public static class BlockOcclusion
    {
        /// <summary>空格子：空串 / EMPTY 占位 / 三种空气。</summary>
        public static bool IsAir(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) return true;
            ReadOnlySpan<char> bare = BareSpan(id);
            return bare.Equals("EMPTY", StringComparison.OrdinalIgnoreCase) ||
                   bare.Equals("air", StringComparison.OrdinalIgnoreCase) ||
                   bare.Equals("cave_air", StringComparison.OrdinalIgnoreCase) ||
                   bare.Equals("void_air", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>去掉命名空间前缀（会分配；热路径请用 <see cref="BareSpan"/>）。</summary>
        public static string BareId(string id)
        {
            if (string.IsNullOrEmpty(id)) return id;
            int colon = id.IndexOf(':');
            return colon >= 0 ? id.Substring(colon + 1) : id;
        }

        /// <summary>去掉命名空间前缀（零分配）。</summary>
        public static ReadOnlySpan<char> BareSpan(string id)
        {
            if (string.IsNullOrEmpty(id)) return ReadOnlySpan<char>.Empty;
            int colon = id.IndexOf(':');
            return colon >= 0 ? id.AsSpan(colon + 1) : id.AsSpan();
        }

        /// <summary>栅栏类：各种 *_fence（不含栅栏门）与 *_bars（铁栏/铜栏）。</summary>
        public static bool IsFenceLike(string id) => IsFenceLike(BareSpan(id));

        private static bool IsFenceLike(ReadOnlySpan<char> bare)
        {
            if (bare.IsEmpty) return false;
            if (bare.EndsWith("_fence_gate", StringComparison.Ordinal)) return false;
            return bare.EndsWith("_fence", StringComparison.Ordinal) ||
                   bare.EndsWith("_bars", StringComparison.Ordinal);
        }

        public static bool IsBars(string id)
        {
            ReadOnlySpan<char> bare = BareSpan(id);
            return !bare.IsEmpty && bare.EndsWith("_bars", StringComparison.Ordinal);
        }

        /// <summary>
        /// 透空框架：栅栏 / 栅栏门 / 铁栏 / 玻璃板 / 墙。
        /// 它们的模型只是一根柱子加连接段，被当成"整格实体"投受光时，
        /// 相邻两块之间会沿格子边画出一条横贯的黑边（栅栏黑色条纹就是这么来的）。
        /// </summary>
        public static bool IsOpenFrame(string id)
        {
            ReadOnlySpan<char> bare = BareSpan(id);
            if (bare.IsEmpty) return false;
            return IsFenceLike(bare) ||
                   bare.EndsWith("_fence_gate", StringComparison.Ordinal) ||
                   bare.EndsWith("_pane", StringComparison.Ordinal) ||
                   bare.EndsWith("_wall", StringComparison.Ordinal);
        }

        /// <summary>
        /// 是否挡光（影响光照重建：天空光列遮挡 / 水平扩散 / 方块光传播 / 明暗网格）。
        /// 规则：
        ///   · RenderRules.LightBlockingBlocks 里的方块无条件挡光——用于"透明但挡光"的方块
        ///     （如遮光玻璃），优先级高于透明判定；
        ///   · RenderRules.TransparentBlocks 里的其它透明方块（玻璃/玻璃板/染色玻璃/水/岩浆…）透光；
        ///   · 其余只有铺满整格的实体方块（RenderStyle.Full）挡光。
        /// 这是重建光照时每格都要走一遍的热路径，集合用 span 查询避免为每格分配子串。
        /// </summary>
        public static bool BlocksLight(BlockRegistry registry, string id)
        {
            if (string.IsNullOrEmpty(id)) return false;
            if (registry == null) return false;
            if (id.Length == 6 && (id == "(door)" || id == "(bed)")) return false;
            if (IsAir(id)) return false;

            if (ContainsBlockId(registry.LightBlockingBlocks, id)) return true;
            if (ContainsBlockId(registry.TransparentBlocks, id)) return false;

            return registry.GetRenderStyle(id) == RenderStyle.Full;
        }

        /// <summary>按完整 id / 裸 id / 自动补 minecraft: 前缀三种写法查集合（零分配）。</summary>
        private static bool ContainsBlockId(HashSet<string> set, string id)
        {
            if (set == null || set.Count == 0) return false;

            var lookup = set.GetAlternateLookup<ReadOnlySpan<char>>();
            ReadOnlySpan<char> span = id.AsSpan();
            if (lookup.Contains(span)) return true;

            int sep = id.IndexOf(':');
            if (sep >= 0) return lookup.Contains(span.Slice(sep + 1));

            // 无命名空间的 id：等价于查 "minecraft:" + id，用栈上拼接避免分配
            Span<char> prefixed = stackalloc char[id.Length + 10];
            "minecraft:".AsSpan().CopyTo(prefixed);
            span.CopyTo(prefixed.Slice(10));
            return lookup.Contains(prefixed);
        }

        /// <summary>粒子是否被挡住：目前任何非空气方块都挡（与历史行为一致）。</summary>
        public static bool BlocksParticles(string id) => !IsAir(id);
    }
}
