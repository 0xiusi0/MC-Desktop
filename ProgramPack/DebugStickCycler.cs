// Designed & Programmed By Theseus_Xiusi
using System;
using System.Collections.Generic;
using System.Linq;

namespace MCDesktop
{
    /// <summary>
    /// 调试棒状态遍历：按“键顺序固定、值顺序按枚举顺序、最后一个键变化最快”的字典序
    /// 生成所有状态组合，每次调用切换到下一个组合（末尾回到第一个）。
    /// </summary>
    public static class DebugStickCycler
    {
        private static readonly Dictionary<string, string[]> StairFacing =
            new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
            {
                ["facing"] = new[] { "north", "south", "east", "west" },
                ["half"] = new[] { "bottom", "top" },
                ["shape"] = new[] { "straight", "inner_left", "inner_right", "outer_left", "outer_right" },
            };

        private static readonly Dictionary<string, string[]> DoorStates =
            new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
            {
                ["open"] = new[] { "false", "true" },
                ["facing"] = new[] { "left", "right" },
                ["inside"] = new[] { "false", "true" },
            };

        private static readonly Dictionary<string, string[]> TrapdoorStates =
            new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
            {
                ["open"] = new[] { "false", "true" },
                ["facing"] = new[] { "top", "bottom" },
                ["inside"] = new[] { "false", "true" },
            };

        private static readonly Dictionary<string, string[]> SlabStates =
            new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
            {
                ["type"] = new[] { "bottom", "top", "double" },
            };

        private static readonly Dictionary<string, string[]> BedStates =
            new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
            {
                ["part"] = new[] { "head", "foot" },
                ["facing"] = new[] { "north", "south", "east", "west" },
            };

        private static readonly string[] AxisValues = { "x", "y", "z" };

        public static bool TryCycle(BlockEntry entry, BlockRegistry registry,
            out Dictionary<string, string> newState)
        {
            newState = null;
            if (entry == null || string.IsNullOrWhiteSpace(entry.Id))
                return false;

            List<(string Key, string[] Values)> definition = BuildDefinition(entry, registry);
            if (definition.Count == 0)
                return false;

            var combos = new List<Dictionary<string, string>>();
            BuildCombinations(definition, 0, new Dictionary<string, string>(StringComparer.Ordinal),
                combos);
            if (combos.Count <= 1)
                return false;

            int matchIndex = -1;
            for (int i = 0; i < combos.Count; i++)
            {
                if (Matches(entry, definition, combos[i]))
                {
                    matchIndex = i;
                    break;
                }
            }
            int currentIndex = matchIndex >= 0 ? matchIndex : 0;
            int nextIndex = (currentIndex + 1) % combos.Count;
            newState = combos[nextIndex];
            return true;
        }

        public static bool HasStateDefinition(BlockEntry entry, BlockRegistry registry)
        {
            if (entry == null || string.IsNullOrWhiteSpace(entry.Id))
                return false;
            return BuildDefinition(entry, registry).Count > 0;
        }

        private static List<(string Key, string[] Values)> BuildDefinition(
            BlockEntry entry, BlockRegistry registry)
        {
            var defs = new List<(string Key, string[] Values)>();
            RenderStyle style = registry?.GetRenderStyle(entry.Id) ?? RenderStyle.Full;

            switch (style)
            {
                case RenderStyle.Stair:
                    AddDefs(defs, StairFacing);
                    return defs;
                case RenderStyle.Door:
                    AddDefs(defs, DoorStates);
                    return defs;
                case RenderStyle.Trapdoor:
                    AddDefs(defs, TrapdoorStates);
                    return defs;
                case RenderStyle.BottomHalf:
                    AddDefs(defs, SlabStates);
                    return defs;
                case RenderStyle.Bed:
                    AddDefs(defs, BedStates);
                    return defs;
            }

            if (registry != null && registry.TryGetFunctionalStates(entry.Id, out var functionalStates) &&
                functionalStates != null && functionalStates.Count > 0)
            {
                foreach (KeyValuePair<string, List<string>> pair in functionalStates)
                {
                    if (pair.Value == null || pair.Value.Count == 0)
                        continue;
                    defs.Add((pair.Key, pair.Value.Select(Normalize).ToArray()));
                }
            }

            if (defs.Count == 0 && string.Equals(Bare(entry.Id), "note_block",
                    StringComparison.OrdinalIgnoreCase))
            {
                var notes = new string[25];
                for (int i = 0; i < notes.Length; i++)
                    notes[i] = i.ToString();
                defs.Add(("note", notes));
            }

            if (defs.Count == 0 && registry != null && registry.IsTextureAxisBlock(entry.Id))
                defs.Add(("axis", AxisValues));

            if (defs.Count == 0 && registry != null && registry.TryGetTextureMap(entry.Id, out var textureMap))
            {
                var facingValues = BuildFacingValues(textureMap);
                if (facingValues.Count >= 2)
                    defs.Add(("facing", facingValues.ToArray()));
            }

            LightInfo light = registry?.GetLightInfo(entry.Id);
            if (light != null && !light.AlwaysLit && !string.IsNullOrEmpty(light.StateKey))
            {
                string key = light.StateKey;
                if (!defs.Any(d => string.Equals(d.Key, key, StringComparison.OrdinalIgnoreCase)))
                {
                    string on = Normalize(string.IsNullOrEmpty(light.StateValue) ? "true" : light.StateValue);
                    string[] values = string.Equals(on, "false", StringComparison.OrdinalIgnoreCase)
                        ? new[] { "true", "false" }
                        : new[] { "false", on };
                    defs.Add((key, values));
                }
            }

            if (defs.Count == 0 && entry.State != null && entry.State.Count > 0)
            {
                foreach (string key in entry.State.Keys.OrderBy(k => k, StringComparer.Ordinal))
                {
                    string raw = entry.State[key];
                    string value = Normalize(raw);
                    if (string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(value, "false", StringComparison.OrdinalIgnoreCase))
                        defs.Add((key, new[] { "false", "true" }));
                    else
                        defs.Add((key, new[] { value }));
                }
                if (!defs.Any(d => d.Values.Length > 1))
                    defs.Clear();
            }

            return defs;
        }

        private static List<string> BuildFacingValues(Dictionary<string, string> textureMap)
        {
            var values = new List<string>();
            if (textureMap == null)
                return values;
            // Renderer 的映射：facing=north 取 South 面，south 取 North 面，up→Top，down→Bottom。
            if (ContainsKey(textureMap, "South")) values.Add("north");
            if (ContainsKey(textureMap, "North")) values.Add("south");
            if (ContainsKey(textureMap, "East")) values.Add("east");
            if (ContainsKey(textureMap, "West")) values.Add("west");
            if (ContainsKey(textureMap, "Top")) values.Add("up");
            if (ContainsKey(textureMap, "Bottom")) values.Add("down");
            return values;
        }

        private static bool ContainsKey(Dictionary<string, string> map, string key)
        {
            foreach (string candidate in map.Keys)
            {
                if (string.Equals(candidate, key, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        private static void AddDefs(List<(string Key, string[] Values)> defs,
            Dictionary<string, string[]> source)
        {
            foreach (KeyValuePair<string, string[]> pair in source)
            {
                if (pair.Value == null || pair.Value.Length == 0)
                    continue;
                defs.Add((pair.Key, pair.Value.Select(Normalize).ToArray()));
            }
        }

        private static void BuildCombinations(List<(string Key, string[] Values)> defs, int index,
            Dictionary<string, string> current, List<Dictionary<string, string>> output)
        {
            if (index >= defs.Count)
            {
                output.Add(new Dictionary<string, string>(current, StringComparer.Ordinal));
                return;
            }
            (string key, string[] values) = defs[index];
            for (int i = 0; i < values.Length; i++)
            {
                current[key] = values[i];
                BuildCombinations(defs, index + 1, current, output);
            }
            current.Remove(key);
        }

        private static bool Matches(BlockEntry entry,
            List<(string Key, string[] Values)> defs, Dictionary<string, string> combo)
        {
            for (int i = 0; i < defs.Count; i++)
            {
                string key = defs[i].Key;
                string expected = combo[key];
                string actual = ReadCurrentValue(entry, key);
                if (actual == null)
                {
                    // 状态里缺这个键时按枚举的第一个值理解（例如没有 state 的楼梯按默认形态）
                    if (!string.Equals(expected, defs[i].Values[0], StringComparison.OrdinalIgnoreCase))
                        return false;
                }
                else if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }
            return true;
        }

        private static string ReadCurrentValue(BlockEntry entry, string key)
        {
            if (entry?.State == null)
                return null;
            foreach (KeyValuePair<string, string> pair in entry.State)
            {
                if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
                    return Normalize(pair.Value);
            }
            // 旧版半砖状态用 half=top/bottom，兼容它作为 type 的当前值
            if (string.Equals(key, "type", StringComparison.OrdinalIgnoreCase))
            {
                foreach (KeyValuePair<string, string> pair in entry.State)
                {
                    if (string.Equals(pair.Key, "half", StringComparison.OrdinalIgnoreCase))
                        return Normalize(pair.Value);
                }
            }
            return null;
        }

        private static string Normalize(string value)
            => string.IsNullOrWhiteSpace(value) ? string.Empty : value.Trim().ToLowerInvariant();

        private static string Bare(string id)
        {
            if (string.IsNullOrEmpty(id))
                return string.Empty;
            int colon = id.IndexOf(':');
            return colon >= 0 ? id.Substring(colon + 1) : id;
        }
    }
}
