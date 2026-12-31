// Designed & Programmed By Theseus_Xiusi
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace MCDesktop
{
    /// <summary>
    /// 连接贴图生成器：纯函数。输入基础纹理 + 种类 + 状态名，输出 16×16 Bitmap。
    /// 不读 World、不读配置、不碰 GL/GDI；失败一律返回 null 并记 Logger.Info。
    /// </summary>
    public static class ConnectorTextureGenerator
    {
        public const int GeneratorVersion = 2;
        private const int Size = 16;
        private const int Pixels = Size * Size;
        private const int EdgeThreshold = 32;

        /// <summary>按状态名生成一张贴图；失败返回 null。</summary>
        public static Bitmap Generate(Bitmap baseTex, ConnectorKind kind, string stateName)
        {
            if (baseTex == null)
            {
                Logger.Info("ConnGen", $"生成跳过：基础纹理为 null（{kind}/{stateName}）");
                return null;
            }
            if (baseTex.Width < Size || baseTex.Height < Size)
            {
                Logger.Info("ConnGen", $"生成跳过：基础纹理尺寸异常 {baseTex.Width}×{baseTex.Height}（{kind}/{stateName}）");
                return null;
            }
            if (string.IsNullOrWhiteSpace(stateName))
            {
                Logger.Info("ConnGen", $"生成跳过：状态名为空（{kind}）");
                return null;
            }

            try
            {
                switch (kind)
                {
                    case ConnectorKind.Glass:
                    case ConnectorKind.StainedGlass:
                        {
                            int mask = ResolveCtmMask(stateName);
                            if (mask < 0)
                            {
                                Logger.Info("ConnGen", $"生成跳过：非法状态名 {stateName}（{kind}）");
                                return null;
                            }
                            return GenerateCutout(baseTex, mask);
                        }
                    case ConnectorKind.GlassPane:
                        return GeneratePane(baseTex, stateName);
                    case ConnectorKind.Fence:
                        return GenerateFence(baseTex, stateName);
                    case ConnectorKind.Wall:
                        return GenerateWall(baseTex, stateName);
                    default:
                        Logger.Info("ConnGen", $"生成跳过：未知种类 {kind}");
                        return null;
                }
            }
            catch (Exception ex)
            {
                Logger.Info("ConnGen", $"生成失败 {kind}/{stateName}：{ex.GetType().Name} {ex.Message}");
                return null;
            }
        }

        // ---------------- 消边型：玻璃 / 染色玻璃 / 玻璃板 ----------------

        private static int ResolveCtmMask(string stateName)
        {
            if (!stateName.StartsWith("ctm_", StringComparison.Ordinal)) return -1;
            if (!int.TryParse(stateName.Substring(4), out int index)) return -1;
            if (index < 0 || index >= ConnectorStateSet.Masks.Count) return -1;
            return ConnectorStateSet.Masks[index];
        }

        private static Bitmap GenerateCutout(Bitmap baseTex, int mask)
        {
            int[] src = ReadFlat(Normalize(baseTex));
            int[] dst = EraseEdges(src, mask);
            return ToBitmap(dst);
        }

        private static Bitmap GeneratePane(Bitmap baseTex, string stateName)
        {
            string shape = stateName.StartsWith("pane_", StringComparison.Ordinal)
                ? stateName.Substring(5)
                : stateName;
            if (!IsCompact5(shape))
            {
                Logger.Info("ConnGen", $"生成跳过：非法玻璃板状态 {stateName}");
                return null;
            }

            // 玻璃板：上边永远不消（顶部框是视觉必须），左右按连接消，下边仅在存在向下连接时消
            int mask = 0;
            if (shape != "isolated")
                mask |= ConnectorStateSet.West | ConnectorStateSet.East;
            if (shape == "t" || shape == "cross")
                mask |= ConnectorStateSet.South;
            if (shape == "cross")
                mask |= ConnectorStateSet.SouthWest | ConnectorStateSet.SouthEast;

            int[] src = ReadFlat(Normalize(baseTex));
            return ToBitmap(EraseEdges(src, mask));
        }

        /// <summary>
        /// 按掩码消边：连接边把边框像素用内侧镜像替换，有效角用对角线内侧像素替换。
        /// 不连接的边、角一字不动。
        /// </summary>
        private static int[] EraseEdges(int[] src, int mask)
        {
            var dst = (int[])src.Clone();

            int tTop = DetectThickness(src, 0);
            int tRight = DetectThickness(src, 1);
            int tBottom = DetectThickness(src, 2);
            int tLeft = DetectThickness(src, 3);

            if ((mask & ConnectorStateSet.North) != 0) MirrorEdge(dst, src, 0, tTop);
            if ((mask & ConnectorStateSet.East) != 0) MirrorEdge(dst, src, 1, tRight);
            if ((mask & ConnectorStateSet.South) != 0) MirrorEdge(dst, src, 2, tBottom);
            if ((mask & ConnectorStateSet.West) != 0) MirrorEdge(dst, src, 3, tLeft);

            // 角位方向：sx/sy 是"向内"的方向，corner 落在相反一侧
            if ((mask & ConnectorStateSet.NorthEast) != 0) MirrorCorner(dst, src, -1, 1, Math.Max(tTop, tRight));
            if ((mask & ConnectorStateSet.SouthEast) != 0) MirrorCorner(dst, src, -1, -1, Math.Max(tBottom, tRight));
            if ((mask & ConnectorStateSet.SouthWest) != 0) MirrorCorner(dst, src, 1, -1, Math.Max(tBottom, tLeft));
            if ((mask & ConnectorStateSet.NorthWest) != 0) MirrorCorner(dst, src, 1, 1, Math.Max(tTop, tLeft));

            return dst;
        }

        /// <summary>边框厚度检测：1 或 2 像素，不假设固定厚度。</summary>
        private static int DetectThickness(int[] src, int edge)
        {
            int along = Size / 2;
            int p0 = EdgePixel(src, edge, along, 0);
            int p1 = EdgePixel(src, edge, along, 1);
            int p2 = EdgePixel(src, edge, along, 2);

            if (Diff(p0, p1) <= EdgeThreshold && Diff(p1, p2) > EdgeThreshold) return 2;
            return 1;
        }

        private static int EdgePixel(int[] src, int edge, int along, int step)
        {
            int x, y;
            switch (edge)
            {
                case 0: x = along; y = step; break;
                case 1: x = Size - 1 - step; y = along; break;
                case 2: x = along; y = Size - 1 - step; break;
                default: x = step; y = along; break;
            }
            return src[Index(x, y)];
        }

        /// <summary>
        /// 边框像素整体替换为检测厚度之外的第一圈内侧像素：
        /// 厚度 1 时即规范里的 edge[0]=inner[1]，厚度 2 时 edge[0]=inner[2]、edge[1]=inner[3]。
        /// </summary>
        private static void MirrorEdge(int[] dst, int[] src, int edge, int thickness)
        {
            for (int k = 0; k < thickness; k++)
            {
                int from = Math.Min(k + thickness, Size - 1);
                for (int along = 0; along < Size; along++)
                {
                    int x, y, fx, fy;
                    switch (edge)
                    {
                        case 0: x = along; y = k; fx = along; fy = from; break;
                        case 1: x = Size - 1 - k; y = along; fx = Size - 1 - from; fy = along; break;
                        case 2: x = along; y = Size - 1 - k; fx = along; fy = Size - 1 - from; break;
                        default: x = k; y = along; fx = from; fy = along; break;
                    }
                    dst[Index(x, y)] = src[Index(fx, fy)];
                }
            }
        }

        /// <summary>角块（t×t）用对角线内侧像素填充。sx/sy 为向内方向。</summary>
        private static void MirrorCorner(int[] dst, int[] src, int sx, int sy, int thickness)
        {
            int t = Math.Max(1, Math.Min(2, thickness));
            int cornerX = sx > 0 ? 0 : Size - 1;
            int cornerY = sy > 0 ? 0 : Size - 1;
            int srcX = Math.Max(0, Math.Min(Size - 1, cornerX + sx * t));
            int srcY = Math.Max(0, Math.Min(Size - 1, cornerY + sy * t));
            int color = src[Index(srcX, srcY)];

            for (int a = 0; a < t; a++)
            {
                for (int b = 0; b < t; b++)
                {
                    int x = Math.Max(0, Math.Min(Size - 1, cornerX + sx * a));
                    int y = Math.Max(0, Math.Min(Size - 1, cornerY + sy * b));
                    dst[Index(x, y)] = color;
                }
            }
        }

        // ---------------- 延伸型：栅栏 / 墙 ----------------

        private static Bitmap GenerateFence(Bitmap baseTex, string stateName)
        {
            if (!TryParseComposite(stateName, "fence_", out string lr, out string ud)
                || !IsCompact5(lr) || (ud != "none" && ud != "top" && ud != "bottom" && ud != "both"))
            {
                Logger.Info("ConnGen", $"生成跳过：非法栅栏状态 {stateName}");
                return null;
            }

            const int postX0 = 6, postX1 = 9;
            const int railY0 = 6, railY1 = 8;
            int postY0, postY1;
            switch (ud)
            {
                case "none": postY0 = 4; postY1 = 12; break;
                case "top": postY0 = 0; postY1 = 12; break;
                case "bottom": postY0 = 4; postY1 = 15; break;
                default: postY0 = 0; postY1 = 15; break;
            }

            int[] src = ReadFlat(Normalize(baseTex));
            var dst = new int[Pixels];
            int avg = AverageArgb(baseTex);
            int centerX = (postX0 + postX1) / 2;

            RailSides(lr, out bool left, out bool right);
            if (left) DrawRail(dst, src, 0, postX0 - 1, railY0, railY1, centerX, avg);
            if (right) DrawRail(dst, src, postX1 + 1, Size - 1, railY0, railY1, centerX, avg);
            DrawPost(dst, src, postX0, postX1, postY0, postY1, avg);

            return ToBitmap(dst);
        }

        private static Bitmap GenerateWall(Bitmap baseTex, string stateName)
        {
            if (!TryParseComposite(stateName, "wall_", out string lr, out string height)
                || !IsCompact5(lr) || (height != "short" && height != "tall"))
            {
                Logger.Info("ConnGen", $"生成跳过：非法墙状态 {stateName}");
                return null;
            }

            const int postX0 = 5, postX1 = 10;
            const int capX0 = 4, capX1 = 11;
            const int railY0 = 6, railY1 = 9;
            bool tall = height == "tall";
            int postY0 = tall ? 0 : 4;
            int capY0 = tall ? 0 : 2;
            int capY1 = tall ? 2 : 4;

            int[] src = ReadFlat(Normalize(baseTex));
            var dst = new int[Pixels];
            int avg = AverageArgb(baseTex);
            int centerX = (postX0 + postX1) / 2;

            RailSides(lr, out bool left, out bool right);
            if (left) DrawRail(dst, src, 0, postX0 - 1, railY0, railY1, centerX, avg);
            if (right) DrawRail(dst, src, postX1 + 1, Size - 1, railY0, railY1, centerX, avg);
            DrawPost(dst, src, postX0, postX1, postY0, Size - 1, avg);
            DrawCap(dst, src, capX0, capX1, capY0, capY1, avg);

            return ToBitmap(dst);
        }

        /// <summary>Compact5 → 横杆出现在哪几侧（end 只有一侧，朝向由渲染层翻转）。</summary>
        private static void RailSides(string shape, out bool left, out bool right)
        {
            switch (shape)
            {
                case "isolated": left = false; right = false; break;
                case "end": left = true; right = false; break;
                default: left = true; right = true; break;
            }
        }

        private static bool TryParseComposite(string stateName, string prefix, out string first, out string second)
        {
            first = null;
            second = null;
            if (stateName == null || !stateName.StartsWith(prefix, StringComparison.Ordinal)) return false;
            string[] parts = stateName.Substring(prefix.Length).Split('_');
            if (parts.Length != 2 || parts[0].Length == 0 || parts[1].Length == 0) return false;
            first = parts[0];
            second = parts[1];
            return true;
        }

        private static bool IsCompact5(string shape) =>
            shape == "isolated" || shape == "end" || shape == "straight" || shape == "t" || shape == "cross";

        /// <summary>横杆：取柱体中心竖带的像素横向复制到 tile 边缘。</summary>
        private static void DrawRail(int[] dst, int[] src, int x0, int x1, int y0, int y1, int sampleX, int fallback)
        {
            bool empty = true;
            for (int y = y0; y <= y1; y++)
            {
                if (src[Index(sampleX, y)] != 0) { empty = false; break; }
            }

            for (int y = y0; y <= y1; y++)
            {
                int color = empty ? fallback : src[Index(sampleX, y)];
                for (int x = x0; x <= x1; x++) dst[Index(x, y)] = color;
            }

            if (empty) Logger.Info("ConnGen", $"横杆采样为空，降级为平均色 x={x0}..{x1}");
        }

        /// <summary>柱体：同 x 范围的中心竖带，按 ud 决定竖直延伸。</summary>
        private static void DrawPost(int[] dst, int[] src, int x0, int x1, int y0, int y1, int fallback)
        {
            bool empty = true;
            for (int y = y0; y <= y1 && empty; y++)
            {
                for (int x = x0; x <= x1; x++)
                {
                    if (src[Index(x, y)] != 0) { empty = false; break; }
                }
            }

            for (int y = y0; y <= y1; y++)
            {
                for (int x = x0; x <= x1; x++)
                    dst[Index(x, y)] = empty ? fallback : src[Index(x, y)];
            }

            if (empty) Logger.Info("ConnGen", $"柱体采样为空，降级为平均色 y={y0}..{y1}");
        }

        /// <summary>墙帽：基础纹理顶部 2~3 行横向复制到帽宽。</summary>
        private static void DrawCap(int[] dst, int[] src, int x0, int x1, int y0, int y1, int fallback)
        {
            int height = y1 - y0;
            bool empty = true;
            for (int y = 0; y < height && empty; y++)
            {
                for (int x = x0; x <= x1; x++)
                {
                    if (src[Index(x, y)] != 0) { empty = false; break; }
                }
            }

            for (int y = y0; y <= y1 && y < Size; y++)
            {
                int srcY = Math.Min(Size - 1, y - y0);
                for (int x = x0; x <= x1 && x < Size; x++)
                    dst[Index(x, y)] = empty ? fallback : src[Index(x, srcY)];
            }

            if (empty) Logger.Info("ConnGen", $"墙帽采样为空，降级为平均色 y={y0}..{y1}");
        }

        // ---------------- 单测（合成纹理逐像素断言） ----------------

        /// <summary>返回 null 表示全部通过，否则返回第一条失败原因。</summary>
        public static string SelfTest()
        {
            int checks = 0;

            using (Bitmap bordered = SyntheticFrame(2))
            {
                using (Bitmap iso = Generate(bordered, ConnectorKind.Glass, "ctm_0"))
                {
                    if (iso == null) return "glass ctm_0 生成失败";
                    if (!AllEdges(iso, Color.Black))
                        return "glass ctm_0 孤立态边框应完整保留";
                    checks++;
                }

                using (Bitmap full = Generate(bordered, ConnectorKind.Glass, "ctm_46"))
                {
                    if (full == null) return "glass ctm_46 生成失败";
                    if (!AllEdges(full, Color.White))
                        return "glass ctm_46 全连态边框应完全消失";
                    if (full.GetPixel(0, 0).ToArgb() != Color.White.ToArgb())
                        return "glass ctm_46 角块应被内侧像素替换";
                    checks++;
                }

                using (Bitmap north = Generate(bordered, ConnectorKind.Glass, "ctm_1"))
                {
                    if (north == null) return "glass ctm_1 生成失败";
                    if (north.GetPixel(8, 0).ToArgb() != Color.White.ToArgb() || north.GetPixel(8, 1).ToArgb() != Color.White.ToArgb())
                        return "glass ctm_1 顶边（连接边）应消边";
                    if (north.GetPixel(0, 8).ToArgb() != Color.Black.ToArgb()
                        || north.GetPixel(15, 8).ToArgb() != Color.Black.ToArgb()
                        || north.GetPixel(8, 15).ToArgb() != Color.Black.ToArgb())
                        return "glass ctm_1 未连接边应一字不动";
                    checks++;
                }

                using (Bitmap paneIso = Generate(bordered, ConnectorKind.GlassPane, "pane_isolated"))
                {
                    if (paneIso == null) return "pane_isolated 生成失败";
                    if (paneIso.GetPixel(0, 8).ToArgb() != Color.Black.ToArgb()
                        || paneIso.GetPixel(15, 8).ToArgb() != Color.Black.ToArgb())
                        return "pane isolated 左右边框应保留";
                    checks++;
                }

                using (Bitmap paneCross = Generate(bordered, ConnectorKind.GlassPane, "pane_cross"))
                {
                    if (paneCross == null) return "pane_cross 生成失败";
                    Logger.Info("ConnGen", $"pane_cross 顶行 (0,0)={PaneCrossTopLeft(paneCross)} " +
                                           $"(15,0)={PaneCrossTopRight(paneCross)} (8,0)={PaneCrossTopMiddle(paneCross)} " +
                                           $"底行(8,15)={PaneCrossBottom(paneCross)}");
                    if (paneCross.GetPixel(0, 8).ToArgb() != Color.White.ToArgb()
                        || paneCross.GetPixel(15, 8).ToArgb() != Color.White.ToArgb())
                        return "pane cross 左右边框应消掉";
                    if (paneCross.GetPixel(8, 0).ToArgb() != Color.Black.ToArgb())
                        return "pane 上边框应始终保留";
                    if (paneCross.GetPixel(8, 15).ToArgb() != Color.White.ToArgb())
                        return "pane cross 下边框应消掉（存在向下连接）";
                    if (paneCross.GetPixel(0, 0).ToArgb() != Color.Black.ToArgb())
                        return "pane 左上角不应消（顶部框连续）";
                    checks++;
                }

                using (Bitmap paneStraight = Generate(bordered, ConnectorKind.GlassPane, "pane_straight"))
                {
                    if (paneStraight == null) return "pane_straight 生成失败";
                    if (paneStraight.GetPixel(8, 0).ToArgb() != Color.Black.ToArgb())
                        return "pane straight 顶部 1~2 行边框应可见";
                    if (paneStraight.GetPixel(0, 8).ToArgb() != Color.White.ToArgb())
                        return "pane straight 左右边框应消掉";
                    if (paneStraight.GetPixel(8, 15).ToArgb() != Color.Black.ToArgb())
                        return "pane straight 下边框应保留（无向下连接）";
                    checks++;
                }
            }

            using (Bitmap wood = SyntheticSolid(Color.FromArgb(255, 140, 96, 48)))
            {
                // 栅栏 20 态全覆盖：柱体竖直范围 + 横杆有无
                foreach (string state in ConnectorStateSet.StateNames(ConnectorKind.Fence))
                {
                    using Bitmap fence = Generate(wood, ConnectorKind.Fence, state);
                    if (fence == null) return $"{state} 生成失败";

                    string ud = state.Substring(state.LastIndexOf('_') + 1);
                    string lr = state.Substring(6, state.LastIndexOf('_') - 6);
                    bool topFilled = fence.GetPixel(7, 0).A != 0;
                    bool bottomFilled = fence.GetPixel(7, 15).A != 0;

                    switch (ud)
                    {
                        case "none": if (topFilled || bottomFilled) return $"{state} 柱体应只在 y=4..12"; break;
                        case "top": if (!topFilled || bottomFilled) return $"{state} 柱体应到 y=0、底部留空"; break;
                        case "bottom": if (topFilled || !bottomFilled) return $"{state} 柱体应到 y=15、顶部留空"; break;
                        default: if (!topFilled || !bottomFilled) return $"{state} 柱体应满高"; break;
                    }

                    bool hasLeftRail = lr != "isolated";
                    bool hasRightRail = lr != "isolated" && lr != "end";
                    if ((fence.GetPixel(0, 7).A != 0) != hasLeftRail) return $"{state} 左侧横杆有无不符";
                    if ((fence.GetPixel(15, 7).A != 0) != hasRightRail) return $"{state} 右侧横杆有无不符";
                    checks++;
                }

                // 墙 10 态全覆盖：柱体 + 墙帽位置
                foreach (string state in ConnectorStateSet.StateNames(ConnectorKind.Wall))
                {
                    using Bitmap wall = Generate(wood, ConnectorKind.Wall, state);
                    if (wall == null) return $"{state} 生成失败";

                    bool tall = state.EndsWith("_tall", StringComparison.Ordinal);
                    string lr = state.Substring(5, state.LastIndexOf('_') - 5);

                    if (tall)
                    {
                        if (wall.GetPixel(7, 0).A == 0) return $"{state} 柱体应从 y=0 起";
                        if (wall.GetPixel(4, 1).A == 0) return $"{state} 墙帽应在 y=0..2";
                    }
                    else
                    {
                        if (wall.GetPixel(7, 0).A != 0 || wall.GetPixel(7, 1).A != 0) return $"{state} 顶部应留空";
                        if (wall.GetPixel(4, 3).A == 0) return $"{state} 墙帽应在 y=2..4";
                    }
                    if (wall.GetPixel(7, 15).A == 0) return $"{state} 柱体应到 y=15";

                    bool hasRail = lr != "isolated";
                    if ((wall.GetPixel(0, 7).A != 0) != hasRail) return $"{state} 左侧横杆有无不符";
                    checks++;
                }
                using (Bitmap none = Generate(wood, ConnectorKind.Fence, "fence_isolated_none"))
                {
                    if (none == null) return "fence_isolated_none 生成失败";
                    if (none.GetPixel(7, 0).A != 0) return "fence ud=none 顶部应保留（不画柱体）";
                    if (none.GetPixel(7, 8).ToArgb() != Color.FromArgb(255, 140, 96, 48).ToArgb())
                        return "fence ud=none 柱体段应采样到木板色";
                    checks++;
                }

                using (Bitmap crossBoth = Generate(wood, ConnectorKind.Fence, "fence_cross_both"))
                {
                    if (crossBoth == null) return "fence_cross_both 生成失败";
                    if (crossBoth.GetPixel(7, 0).A == 0) return "fence ud=both 柱体应满高";
                    if (crossBoth.GetPixel(0, 7).A == 0 || crossBoth.GetPixel(15, 7).A == 0)
                        return "fence cross 两侧都应有横杆";
                    checks++;
                }

                using (Bitmap isolated = Generate(wood, ConnectorKind.Fence, "fence_isolated_both"))
                {
                    if (isolated == null) return "fence_isolated_both 生成失败";
                    if (isolated.GetPixel(0, 7).A != 0 || isolated.GetPixel(15, 7).A != 0)
                        return "fence isolated 不应有横杆";
                    checks++;
                }

                using (Bitmap tall = Generate(wood, ConnectorKind.Wall, "wall_isolated_tall"))
                {
                    if (tall == null) return "wall_isolated_tall 生成失败";
                    if (tall.GetPixel(7, 0).A == 0) return "wall tall 柱体应从 y=0 起";
                    if (tall.GetPixel(4, 1).A == 0) return "wall tall 墙帽应在 y=0..2、宽 x=4..11";
                    checks++;
                }

                using (Bitmap shortWall = Generate(wood, ConnectorKind.Wall, "wall_isolated_short"))
                {
                    if (shortWall == null) return "wall_isolated_short 生成失败";
                    if (shortWall.GetPixel(7, 0).A != 0) return "wall short 顶部 y=0 应留空";
                    if (shortWall.GetPixel(4, 3).A == 0) return "wall short 墙帽应在 y=2..4";
                    if (shortWall.GetPixel(7, 15).A == 0) return "wall short 柱体应到 y=15";
                    checks++;
                }
            }

            using (Bitmap empty = SyntheticSolid(Color.FromArgb(0, 0, 0, 0)))
            {
                using (Bitmap fenceEmpty = Generate(empty, ConnectorKind.Fence, "fence_cross_both"))
                {
                    if (fenceEmpty == null) return "全透明纹理应降级而非抛异常";
                    if (fenceEmpty.GetPixel(7, 8).A != 0) return "全透明纹理降级后不应画出部件";
                    checks++;
                }
            }

            Logger.Info("ConnGen", $"SelfTest passed: {checks} 组断言（消边/柱体/横杆/墙帽/降级）");
            return null;
        }

        private static string PaneCrossTopLeft(Bitmap bmp) => bmp.GetPixel(0, 0).ToArgb().ToString("X8");
        private static string PaneCrossTopRight(Bitmap bmp) => bmp.GetPixel(Size - 1, 0).ToArgb().ToString("X8");
        private static string PaneCrossTopMiddle(Bitmap bmp) => bmp.GetPixel(8, 0).ToArgb().ToString("X8");
        private static string PaneCrossBottom(Bitmap bmp) => bmp.GetPixel(8, Size - 1).ToArgb().ToString("X8");

        private static Bitmap SyntheticFrame(int thickness)
        {
            var bmp = new Bitmap(Size, Size, PixelFormat.Format32bppArgb);
            for (int y = 0; y < Size; y++)
            {
                for (int x = 0; x < Size; x++)
                {
                    bool border = x < thickness || y < thickness || x >= Size - thickness || y >= Size - thickness;
                    bmp.SetPixel(x, y, border ? Color.Black : Color.White);
                }
            }
            return bmp;
        }

        private static Bitmap SyntheticSolid(Color color)
        {
            var bmp = new Bitmap(Size, Size, PixelFormat.Format32bppArgb);
            for (int y = 0; y < Size; y++)
                for (int x = 0; x < Size; x++)
                    bmp.SetPixel(x, y, color);
            return bmp;
        }

        private static bool AllEdges(Bitmap bmp, Color expected)
        {
            int want = expected.ToArgb();
            for (int i = 0; i < Size; i++)
            {
                if (bmp.GetPixel(i, 0).ToArgb() != want) return false;
                if (bmp.GetPixel(i, Size - 1).ToArgb() != want) return false;
                if (bmp.GetPixel(0, i).ToArgb() != want) return false;
                if (bmp.GetPixel(Size - 1, i).ToArgb() != want) return false;
            }
            return true;
        }

        // ---------------- 像素工具 ----------------

        private static int Index(int x, int y) => y * Size + x;

        private static int Diff(int a, int b)
        {
            int da = Math.Abs(((a >> 24) & 0xFF) - ((b >> 24) & 0xFF));
            int dr = Math.Abs(((a >> 16) & 0xFF) - ((b >> 16) & 0xFF));
            int dg = Math.Abs(((a >> 8) & 0xFF) - ((b >> 8) & 0xFF));
            int db = Math.Abs((a & 0xFF) - (b & 0xFF));
            return Math.Max(da, Math.Max(dr, Math.Max(dg, db)));
        }

        private static int AverageArgb(Bitmap baseTex)
        {
            try
            {
                Color c = TextureCache.ComputeAverageColor(baseTex);
                return c.ToArgb();
            }
            catch
            {
                return 0;
            }
        }

        /// <summary>统一到 16×16；已是 16×16 直接返回原图。</summary>
        private static Bitmap Normalize(Bitmap baseTex)
        {
            if (baseTex.Width == Size && baseTex.Height == Size) return baseTex;

            var scaled = new Bitmap(Size, Size, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(scaled))
            {
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor;
                g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
                g.DrawImage(baseTex, new Rectangle(0, 0, Size, Size));
            }
            return scaled;
        }

        private static int[] ReadFlat(Bitmap bmp)
        {
            var px = new int[Pixels];
            BitmapData data = bmp.LockBits(new Rectangle(0, 0, Size, Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                var row = new int[Size];
                for (int y = 0; y < Size; y++)
                {
                    Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), row, 0, Size);
                    for (int x = 0; x < Size; x++) px[Index(x, y)] = row[x];
                }
            }
            finally
            {
                bmp.UnlockBits(data);
            }
            return px;
        }

        private static Bitmap ToBitmap(int[] px)
        {
            var bmp = new Bitmap(Size, Size, PixelFormat.Format32bppArgb);
            BitmapData data = bmp.LockBits(new Rectangle(0, 0, Size, Size), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            try
            {
                var row = new int[Size];
                for (int y = 0; y < Size; y++)
                {
                    for (int x = 0; x < Size; x++) row[x] = px[Index(x, y)];
                    Marshal.Copy(row, 0, IntPtr.Add(data.Scan0, y * data.Stride), Size);
                }
            }
            finally
            {
                bmp.UnlockBits(data);
            }
            return bmp;
        }
    }
}
