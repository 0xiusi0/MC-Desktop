// Designed & Programmed By Theseus_Xiusi
using System;
using System.Collections.Generic;

namespace MCDesktop
{
    /// <summary>
    /// 连接状态的邻域推导：纯静态函数，不缓存、不跨 Z 轴、不碰渲染。
    /// 位定义与 <see cref="ConnectorStateSet"/> 完全一致。
    /// </summary>
    public static class ConnectorMask
    {
        private static readonly HashSet<string> Placeholders = new(StringComparer.Ordinal)
        {
            "EMPTY",
            "(door)",
            "(bed)",
        };

        /// <summary>
        /// 玻璃 / 染色玻璃的 8 位掩码。y+1 视为上(N)、y-1 视为下(S)；
        /// 角位只有两条邻边都连接才置 1。
        /// </summary>
        public static int ComputeGlassMask(World world, int x, int y, int z, int layer,
            string selfId, Func<string, bool> isSameGroup)
        {
            int layerIndex = ResolveLayer(z, layer);
            bool n = Connects(world, x, y + 1, layerIndex, selfId, isSameGroup);
            bool s = Connects(world, x, y - 1, layerIndex, selfId, isSameGroup);
            bool e = Connects(world, x + 1, y, layerIndex, selfId, isSameGroup);
            bool w = Connects(world, x - 1, y, layerIndex, selfId, isSameGroup);

            int mask = 0;
            if (n) mask |= ConnectorStateSet.North;
            if (e) mask |= ConnectorStateSet.East;
            if (s) mask |= ConnectorStateSet.South;
            if (w) mask |= ConnectorStateSet.West;
            if (n && e) mask |= ConnectorStateSet.NorthEast;
            if (s && e) mask |= ConnectorStateSet.SouthEast;
            if (s && w) mask |= ConnectorStateSet.SouthWest;
            if (n && w) mask |= ConnectorStateSet.NorthWest;
            return mask;
        }

        /// <summary>玻璃板 / 栅栏 / 墙的四方向掩码（不含角位）。</summary>
        public static int ComputeFourWayMask(World world, int x, int y, int z, int layer,
            string selfId, Func<string, bool> isSameGroup)
        {
            int layerIndex = ResolveLayer(z, layer);
            int mask = 0;
            if (Connects(world, x, y + 1, layerIndex, selfId, isSameGroup)) mask |= ConnectorStateSet.North;
            if (Connects(world, x + 1, y, layerIndex, selfId, isSameGroup)) mask |= ConnectorStateSet.East;
            if (Connects(world, x, y - 1, layerIndex, selfId, isSameGroup)) mask |= ConnectorStateSet.South;
            if (Connects(world, x - 1, y, layerIndex, selfId, isSameGroup)) mask |= ConnectorStateSet.West;
            return mask;
        }

        /// <summary>墙帽：上方 (x, y+1) 非空气且非占位符时为 tall。</summary>
        public static bool ComputeWallTall(World world, int x, int y, int z, int layer)
        {
            int layerIndex = ResolveLayer(z, layer);
            return TryGetBlockId(world, x, y + 1, layerIndex, out string id) && !Placeholders.Contains(id);
        }

        private static bool Connects(World world, int x, int y, int layer,
            string selfId, Func<string, bool> isSameGroup)
        {
            if (!TryGetBlockId(world, x, y, layer, out string id)) return false;
            if (Placeholders.Contains(id)) return false;
            if (isSameGroup == null) return string.Equals(id, selfId, StringComparison.OrdinalIgnoreCase);
            return isSameGroup(id);
        }

        private static bool TryGetBlockId(World world, int x, int y, int layer, out string id)
        {
            id = null;
            if (world?.Layers == null || layer < 0 || layer >= world.Layers.Length) return false;

            LayerData data = world.Layers[layer];
            if (data?.Blocks == null || x < 0 || x >= data.Blocks.Length) return false;

            BlockEntry[] column = data.Blocks[x];
            if (column == null || y < 0 || y >= column.Length) return false;

            id = column[y]?.Id;
            return !string.IsNullOrEmpty(id);
        }

        private static int ResolveLayer(int z, int layer) => layer >= 0 ? layer : z;
    }
}
