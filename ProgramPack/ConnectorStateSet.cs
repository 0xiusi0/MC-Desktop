// Designed & Programmed By Theseus_Xiusi
using System;
using System.Collections.Generic;
using System.Text;

namespace MCDesktop
{
    /// <summary>连接类贴图的种类。楼梯、展示架不在其中。</summary>
    public enum ConnectorKind
    {
        Glass,
        StainedGlass,
        GlassPane,
        Fence,
        Wall,
    }

    /// <summary>
    /// 连接状态的契约层：生成器、未来的 Resolver、渲染层三方共用。
    ///
    /// 47 格掩码表完全程序化生成（不硬编码），排序规则固定为
    /// "先按边掩码 0x0F 升序，同边掩码内按角掩码 mask >> 4 升序"，
    /// 因此 0 号索引恒为孤立(0x00)、46 号索引恒为全连接(0xFF)。
    ///
    /// 位定义（8 位）：
    ///   bit0 上(N)  bit1 右(E)  bit2 下(S)  bit3 左(W)
    ///   bit4 右上(NE)  bit5 右下(SE)  bit6 左下(SW)  bit7 左上(NW)
    /// 角位有效的充要条件：其两条邻边都为 1。
    /// </summary>
    public static class ConnectorStateSet
    {
        /// <summary>边掩码位。</summary>
        public const int North = 0x01;
        public const int East = 0x02;
        public const int South = 0x04;
        public const int West = 0x08;
        public const int NorthEast = 0x10;
        public const int SouthEast = 0x20;
        public const int SouthWest = 0x40;
        public const int NorthWest = 0x80;

        /// <summary>47 个有效掩码，索引即状态号。</summary>
        public static IReadOnlyList<int> Masks => _masks;

        private static readonly int[] _masks = BuildMasks();
        private static readonly Dictionary<int, int> _indexOf = BuildIndex();

        /// <summary>掩码 → 索引；无效掩码返回 -1。</summary>
        public static int IndexOf(int mask)
        {
            if (mask < 0 || mask > 0xFF) return -1;
            return _indexOf.TryGetValue(mask, out int index) ? index : -1;
        }

        /// <summary>掩码 → 状态名。无效掩码返回 null。</summary>
        public static string StateNameFor(int mask)
        {
            int index = IndexOf(mask);
            return index < 0 ? null : "ctm_" + index;
        }

        /// <summary>边掩码是否合法（角位不能脱离邻边单独存在）。</summary>
        public static bool IsValidMask(int mask)
        {
            if (mask < 0 || mask > 0xFF) return false;

            bool n = (mask & North) != 0;
            bool e = (mask & East) != 0;
            bool s = (mask & South) != 0;
            bool w = (mask & West) != 0;

            if ((mask & NorthEast) != 0 && !(n && e)) return false;
            if ((mask & SouthEast) != 0 && !(s && e)) return false;
            if ((mask & SouthWest) != 0 && !(s && w)) return false;
            if ((mask & NorthWest) != 0 && !(n && w)) return false;
            return true;
        }

        /// <summary>
        /// Compact5 归并（玻璃板 / 栅栏 / 墙的左右部分共用）：
        /// 0 连接 → isolated，1 → end，2 相对 → straight，2 相邻 → cross（L 形复用十字，缺边不画），
        /// 3 → t，4 → cross。
        /// </summary>
        public static string Compact5Name(bool n, bool e, bool s, bool w)
        {
            int count = (n ? 1 : 0) + (e ? 1 : 0) + (s ? 1 : 0) + (w ? 1 : 0);

            switch (count)
            {
                case 0: return "isolated";
                case 1: return "end";
                case 2: return (n && s) || (e && w) ? "straight" : "cross";
                case 3: return "t";
                default: return "cross";
            }
        }

        public static string Compact5Name(int mask) =>
            Compact5Name((mask & North) != 0, (mask & East) != 0,
                (mask & South) != 0, (mask & West) != 0);

        private static readonly string[] _compact5 = { "isolated", "end", "straight", "t", "cross" };
        private static readonly string[] _fenceUd = { "none", "top", "bottom", "both" };
        private static readonly string[] _wallHeight = { "short", "tall" };
        private static Dictionary<ConnectorKind, string[]> _stateNames;

        /// <summary>某类方块的全部状态名（生成器与缓存共用的唯一来源）。</summary>
        public static IReadOnlyList<string> StateNames(ConnectorKind kind)
        {
            _stateNames ??= BuildStateNames();
            return _stateNames.TryGetValue(kind, out string[] names) ? names : Array.Empty<string>();
        }

        private static Dictionary<ConnectorKind, string[]> BuildStateNames()
        {
            var glass = new string[47];
            for (int i = 0; i < 47; i++) glass[i] = "ctm_" + i;

            var pane = new string[_compact5.Length];
            for (int i = 0; i < _compact5.Length; i++) pane[i] = "pane_" + _compact5[i];

            var fence = new List<string>(20);
            foreach (string lr in _compact5)
                foreach (string ud in _fenceUd)
                    fence.Add("fence_" + lr + "_" + ud);

            var wall = new List<string>(10);
            foreach (string lr in _compact5)
                foreach (string h in _wallHeight)
                    wall.Add("wall_" + lr + "_" + h);

            return new Dictionary<ConnectorKind, string[]>
            {
                [ConnectorKind.Glass] = glass,
                [ConnectorKind.StainedGlass] = glass,
                [ConnectorKind.GlassPane] = pane,
                [ConnectorKind.Fence] = fence.ToArray(),
                [ConnectorKind.Wall] = wall.ToArray(),
            };
        }

        /// <summary>栅栏上下延伸状态（4 态）。</summary>
        public static string FenceVerticalName(bool up, bool down) =>
            up ? (down ? "both" : "top") : (down ? "bottom" : "none");

        /// <summary>墙帽状态（2 态）。</summary>
        public static string WallHeightName(bool hasBlockAbove) => hasBlockAbove ? "tall" : "short";

        private static int[] BuildMasks()
        {
            var valid = new List<int>(47);
            for (int mask = 0; mask <= 0xFF; mask++)
            {
                if (IsValidMask(mask))
                    valid.Add(mask);
            }

            // 边掩码优先、角掩码次之
            valid.Sort(CompareByEdgeThenCorner);
            return valid.ToArray();
        }

        private static int CompareByEdgeThenCorner(int a, int b)
        {
            int edge = (a & 0x0F).CompareTo(b & 0x0F);
            return edge != 0 ? edge : (a >> 4).CompareTo(b >> 4);
        }

        private static Dictionary<int, int> BuildIndex()
        {
            var map = new Dictionary<int, int>(_masks.Length);
            for (int i = 0; i < _masks.Length; i++)
                map[_masks[i]] = i;
            return map;
        }

        // ---------------- 单测 ----------------

        /// <summary>
        /// 自检：有效掩码数 == 47、0 号索引为孤立、46 号索引为全连接、
        /// Compact5 五态正确。返回 null 表示全部通过，否则返回失败原因。
        /// </summary>
        public static string SelfTest()
        {
            var report = new StringBuilder();

            if (_masks.Length != 47)
                return $"mask count expected 47 but was {_masks.Length}";

            if (_masks[0] != 0x00)
                return $"index 0 expected mask 0x00 but was 0x{_masks[0]:X2}";
            if (_masks[46] != 0xFF)
                return $"index 46 expected mask 0xFF but was 0x{_masks[46]:X2}";
            if (StateNameFor(0x00) != "ctm_0")
                return $"StateNameFor(0x00) expected ctm_0 but was {StateNameFor(0x00)}";
            if (StateNameFor(0xFF) != "ctm_46")
                return $"StateNameFor(0xFF) expected ctm_46 but was {StateNameFor(0xFF)}";
            if (IndexOf(0x10) != -1)
                return "IndexOf(0x10) should be -1 (corner without adjacent edges)";

            var expected = new (bool n, bool e, bool s, bool w, string name)[]
            {
                (false, false, false, false, "isolated"),
                (true, false, false, false, "end"),
                (true, false, true, false, "straight"),
                (false, true, false, true, "straight"),
                (true, true, true, false, "t"),
                (true, true, true, true, "cross"),
                (true, true, false, false, "cross"),
            };
            foreach (var c in expected)
            {
                string actual = Compact5Name(c.n, c.e, c.s, c.w);
                if (actual != c.name)
                    return $"Compact5({c.n},{c.e},{c.s},{c.w}) expected {c.name} but was {actual}";
            }

            report.Append("masks=").Append(_masks.Length);
            report.Append(" idx0=0x").Append(_masks[0].ToString("X2"));
            report.Append(" idx46=0x").Append(_masks[46].ToString("X2"));
            report.Append(" compact5=ok");
            Logger.Info("ConnStateSet", "SelfTest passed: " + report);
            return null;
        }
    }
}
