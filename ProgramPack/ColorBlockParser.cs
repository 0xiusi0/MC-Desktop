// Designed & Programmed By Theseus_Xiusi
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;

namespace MCDesktop
{
    /// <summary>
    /// 纯色方块（Id = "color:RRGGBB"）的解析结果。
    /// </summary>
    public sealed class ColorBlockData
    {
        public Color Color;
        public RenderStyle Style;
        public string Facing;
        public int Brightness;
        public bool IsTransparent;

        /// <summary>供现有 RenderStyle 几何代码读取的规范 State（仅含规范化后的 facing）。</summary>
        public BlockEntry RenderEntry;
    }

    /// <summary>
    /// 纯色方块解析器：颜色来自 Id，state 解析 style / facing / brightness / istransparent。
    /// 解析结果按 id + state hash 缓存；非法输入回退默认值并 ILogger.Info 一次（按 id 去重）。
    /// </summary>
    public static class ColorBlockParser
    {
        public const string Prefix = "color:";
        private const int CacheLimit = 4096;

        private readonly struct CacheKey : IEquatable<CacheKey>
        {
            public readonly string Id;
            public readonly long StateHash;

            public CacheKey(string id, long stateHash)
            {
                Id = id;
                StateHash = stateHash;
            }

            public bool Equals(CacheKey other) =>
                StateHash == other.StateHash &&
                string.Equals(Id, other.Id, StringComparison.OrdinalIgnoreCase);

            public override bool Equals(object obj) => obj is CacheKey other && Equals(other);

            public override int GetHashCode()
            {
                unchecked
                {
                    int idHash = Id == null
                        ? 0
                        : StringComparer.OrdinalIgnoreCase.GetHashCode(Id);
                    return (idHash * 397) ^ StateHash.GetHashCode();
                }
            }
        }

        private static readonly Dictionary<string, RenderStyle> StyleNames = BuildStyleNames();
        private static readonly Dictionary<CacheKey, ColorBlockData> Cache = new();
        private static readonly HashSet<string> LoggedInvalidColor =
            new(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> LoggedInvalidState =
            new(StringComparer.OrdinalIgnoreCase);
        private static readonly object Sync = new();

        private static Dictionary<string, RenderStyle> BuildStyleNames()
        {
            var names = new Dictionary<string, RenderStyle>(StringComparer.OrdinalIgnoreCase);
            foreach (RenderStyle style in Enum.GetValues(typeof(RenderStyle)))
                names[style.ToString()] = style;
            return names;
        }

        public static bool IsColorBlock(string id) =>
            !string.IsNullOrEmpty(id) &&
            id.StartsWith(Prefix, StringComparison.Ordinal);

        /// <summary>
        /// 解析纯色方块；颜色十六进制非法时仍返回 false，但 out data 为可用的洋红回退数据。
        /// 非纯色 id 返回 false 且 data 为 null。
        /// </summary>
        public static bool TryParse(string id, Dictionary<string, string> state,
            out ColorBlockData data)
        {
            data = null;
            if (!IsColorBlock(id))
                return false;

            bool validColor = TryParseColor(id, out Color color);
            long hash = ComputeStateHash(state);
            var key = new CacheKey(id, hash);

            lock (Sync)
            {
                if (!Cache.TryGetValue(key, out data))
                {
                    if (Cache.Count >= CacheLimit)
                        Cache.Clear();
                    data = ParseCore(id, state, color, validColor);
                    Cache[key] = data;
                }
            }

            return validColor;
        }

        private static ColorBlockData ParseCore(string id, Dictionary<string, string> state,
            Color color, bool validColor)
        {
            if (!validColor)
                LogInvalidColor(id);

            bool invalidState = false;

            RenderStyle style = RenderStyle.Full;
            string styleText = GetStateValue(state, "style");
            if (!string.IsNullOrWhiteSpace(styleText) &&
                StyleNames.TryGetValue(styleText.Trim(), out RenderStyle parsedStyle))
                style = parsedStyle;
            else
                invalidState = true;

            string facing = "south";
            if (style == RenderStyle.Stair)
            {
                string facingText = GetStateValue(state, "facing")?.Trim();
                if (IsValidFacing(facingText))
                    facing = facingText.ToLowerInvariant();
                else
                    invalidState = true;
            }

            int brightness = 0;
            string brightnessText = GetStateValue(state, "brightness");
            if (brightnessText != null &&
                int.TryParse(brightnessText.Trim(), NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out int parsedBrightness) &&
                parsedBrightness >= 0 && parsedBrightness <= LightingEngine.MaxLevel)
                brightness = parsedBrightness;
            else
                invalidState = true;

            bool isTransparent = false;
            string transparentText = GetStateValue(state, "istransparent")?.Trim();
            if (string.Equals(transparentText, "true", StringComparison.OrdinalIgnoreCase))
                isTransparent = true;
            else if (string.Equals(transparentText, "false", StringComparison.OrdinalIgnoreCase))
                isTransparent = false;
            else
                invalidState = true;

            if (invalidState)
                LogInvalidState(id);

            var renderState = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["facing"] = facing
            };

            return new ColorBlockData
            {
                Color = Color.FromArgb(255, color.R, color.G, color.B),
                Style = style,
                Facing = facing,
                Brightness = brightness,
                IsTransparent = isTransparent,
                RenderEntry = new BlockEntry { Id = id, State = renderState },
            };
        }

        private static bool TryParseColor(string id, out Color color)
        {
            color = Color.Magenta;
            if (!IsColorBlock(id) || id.Length != Prefix.Length + 6)
                return false;

            if (!uint.TryParse(id.AsSpan(Prefix.Length), NumberStyles.HexNumber,
                    CultureInfo.InvariantCulture, out uint rgb))
                return false;

            color = Color.FromArgb(
                255,
                (int)((rgb >> 16) & 0xFF),
                (int)((rgb >> 8) & 0xFF),
                (int)(rgb & 0xFF));
            return true;
        }

        private static bool IsValidFacing(string value)
        {
            if (string.IsNullOrEmpty(value))
                return false;
            return string.Equals(value, "north", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(value, "south", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(value, "east", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(value, "west", StringComparison.OrdinalIgnoreCase);
        }

        private static string GetStateValue(Dictionary<string, string> state, string key)
        {
            if (state == null || state.Count == 0)
                return null;

            if (state.TryGetValue(key, out string value) && value != null)
                return value;

            foreach (KeyValuePair<string, string> pair in state)
            {
                if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
                    return pair.Value;
            }
            return null;
        }

        private static long ComputeStateHash(Dictionary<string, string> state)
        {
            if (state == null || state.Count == 0)
                return 0;

            unchecked
            {
                ulong hash = 1469598103934665603UL;
                foreach (KeyValuePair<string, string> pair in state)
                {
                    hash = HashString(hash, pair.Key);
                    hash = HashString(hash, pair.Value);
                }
                return (long)hash;
            }
        }

        private static ulong HashString(ulong hash, string text)
        {
            if (text == null)
                return hash * 1099511628211UL;
            for (int i = 0; i < text.Length; i++)
            {
                hash ^= text[i];
                hash *= 1099511628211UL;
            }
            return hash;
        }

        private static void LogInvalidColor(string id)
        {
            lock (Sync)
            {
                if (!LoggedInvalidColor.Add(id))
                    return;
            }
            Logger.Info("ColorBlock", $"纯色方块颜色非法，回退洋红：{id}");
        }

        private static void LogInvalidState(string id)
        {
            lock (Sync)
            {
                if (!LoggedInvalidState.Add(id))
                    return;
            }
            Logger.Info("ColorBlock", $"纯色方块 state 缺失或非法，已回退默认：{id}");
        }
    }
}
