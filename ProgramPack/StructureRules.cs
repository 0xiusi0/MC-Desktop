// Designed & Programmed By Theseus_Xiusi
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace MCDesktop
{
    /// <summary>结构谓词类型（第一版三种）。</summary>
    public enum StructurePredicateType
    {
        BlockId,
        BlockTag,
        BlockIdPrefix,
    }

    public sealed class StructurePredicate
    {
        public StructurePredicateType Type;
        public string Value;
    }

    public sealed class StructureOffset
    {
        public int Dx;
        public int Dy;
        public int Dz;
        public StructurePredicate Expect;
    }

    /// <summary>匹配结果，第一版只透传给调用方，不驱动渲染。</summary>
    public sealed class StructureResult
    {
        public string Type;
        public float Value;
    }

    public sealed class StructureRule
    {
        public string Id;
        public string Anchor;
        public readonly List<StructureOffset> Offsets = new();

        /// <summary>依赖的层偏移范围（相对锚点，闭区间）。</summary>
        public int ZRangeMin;
        public int ZRangeMax;

        /// <summary>依赖的 XY 偏移范围（相对锚点，闭区间）。</summary>
        public int XYRangeMin;
        public int XYRangeMax;

        public StructureResult Result;
    }

    /// <summary>Structures.json 的数据模型与解析。解析失败只 Warn + 跳过该条，不抛异常。</summary>
    public static class StructureRules
    {
        public const string FileName = "Structures.json";

        public static List<StructureRule> Load(string configPackDir)
        {
            var rules = new List<StructureRule>();
            if (string.IsNullOrEmpty(configPackDir)) return rules;

            string path = Path.Combine(configPackDir, FileName);
            if (!File.Exists(path))
            {
                Logger.Info("Structures", $"未找到 {path}，跳过结构规则加载");
                return rules;
            }

            try
            {
                return Parse(File.ReadAllText(path), path);
            }
            catch (Exception ex)
            {
                Logger.Warn("Structures", $"读取 {path} 失败：{ex.GetType().Name} {ex.Message}");
                return rules;
            }
        }

        public static List<StructureRule> Parse(string json, string source)
        {
            var rules = new List<StructureRule>();
            if (string.IsNullOrWhiteSpace(json)) return rules;

            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(json);
            }
            catch (Exception ex)
            {
                Logger.Warn("Structures", $"{source} JSON 解析失败：{ex.Message}");
                return rules;
            }

            using (doc)
            {
                if (!doc.RootElement.TryGetProperty("Structures", out JsonElement structures)
                    || structures.ValueKind != JsonValueKind.Object)
                {
                    Logger.Warn("Structures", $"{source} 缺少 Structures 根节点");
                    return rules;
                }

                foreach (JsonProperty entry in structures.EnumerateObject())
                {
                    StructureRule rule = ParseRule(entry.Name, entry.Value, source);
                    if (rule != null) rules.Add(rule);
                }
            }

            return rules;
        }

        private static StructureRule ParseRule(string id, JsonElement element, string source)
        {
            if (element.ValueKind != JsonValueKind.Object)
            {
                Logger.Warn("Structures", $"{source}: 条目 {id} 不是对象，忽略");
                return null;
            }

            if (!element.TryGetProperty("Anchor", out JsonElement anchorElement)
                || anchorElement.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(anchorElement.GetString()))
            {
                Logger.Warn("Structures", $"{source}: 条目 {id} 缺少 Anchor，忽略");
                return null;
            }

            var rule = new StructureRule
            {
                Id = id,
                Anchor = anchorElement.GetString().Trim(),
            };

            if (element.TryGetProperty("Offsets", out JsonElement offsets))
            {
                if (offsets.ValueKind != JsonValueKind.Array)
                {
                    Logger.Warn("Structures", $"{source}: 条目 {id} 的 Offsets 不是数组，忽略");
                    return null;
                }

                foreach (JsonElement offsetElement in offsets.EnumerateArray())
                {
                    StructureOffset offset = ParseOffset(id, offsetElement, source);
                    if (offset == null) return null;
                    rule.Offsets.Add(offset);
                }
            }

            if (!element.TryGetProperty("Dependencies", out JsonElement deps)
                || deps.ValueKind != JsonValueKind.Object)
            {
                Logger.Warn("Structures", $"{source}: 条目 {id} 缺少 Dependencies，忽略");
                return null;
            }

            if (!TryReadRange(id, deps, "ZRange", source, out rule.ZRangeMin, out rule.ZRangeMax)) return null;
            if (!TryReadRange(id, deps, "XYRange", source, out rule.XYRangeMin, out rule.XYRangeMax)) return null;

            if (!element.TryGetProperty("Result", out JsonElement result)
                || result.ValueKind != JsonValueKind.Object
                || !result.TryGetProperty("Type", out JsonElement resultType)
                || resultType.ValueKind != JsonValueKind.String)
            {
                Logger.Warn("Structures", $"{source}: 条目 {id} 的 Result 缺少 Type，忽略");
                return null;
            }

            rule.Result = new StructureResult
            {
                Type = resultType.GetString().Trim(),
                Value = result.TryGetProperty("Value", out JsonElement valueElement)
                        && valueElement.ValueKind == JsonValueKind.Number
                    ? (float)valueElement.GetDouble()
                    : 0f,
            };

            return rule;
        }

        private static StructureOffset ParseOffset(string ruleId, JsonElement element, string source)
        {
            if (element.ValueKind != JsonValueKind.Object)
            {
                Logger.Warn("Structures", $"{source}: 条目 {ruleId} 的 Offset 不是对象，忽略整条");
                return null;
            }

            var offset = new StructureOffset
            {
                Dx = ReadInt(element, "dx"),
                Dy = ReadInt(element, "dy"),
                Dz = ReadInt(element, "dz"),
            };

            if (!element.TryGetProperty("Expect", out JsonElement expect)
                || expect.ValueKind != JsonValueKind.Object
                || !expect.TryGetProperty("Type", out JsonElement typeElement)
                || typeElement.ValueKind != JsonValueKind.String)
            {
                Logger.Warn("Structures", $"{source}: 条目 {ruleId} 的 Expect 缺少 Type，忽略整条");
                return null;
            }

            string typeText = typeElement.GetString().Trim();
            if (!TryParsePredicateType(typeText, out StructurePredicateType type))
            {
                Logger.Warn("Structures", $"{source}: 条目 {ruleId} 的谓词类型 '{typeText}' 不受支持，忽略整条");
                return null;
            }

            if (!expect.TryGetProperty("Value", out JsonElement valueElement)
                || valueElement.ValueKind != JsonValueKind.String)
            {
                Logger.Warn("Structures", $"{source}: 条目 {ruleId} 的 Expect 缺少 Value，忽略整条");
                return null;
            }

            offset.Expect = new StructurePredicate
            {
                Type = type,
                Value = valueElement.GetString(),
            };
            return offset;
        }

        private static bool TryParsePredicateType(string text, out StructurePredicateType type)
        {
            switch (text)
            {
                case "BlockId": type = StructurePredicateType.BlockId; return true;
                case "BlockTag": type = StructurePredicateType.BlockTag; return true;
                case "BlockIdPrefix": type = StructurePredicateType.BlockIdPrefix; return true;
                default: type = default; return false;
            }
        }

        private static bool TryReadRange(string ruleId, JsonElement deps, string name, string source, out int min, out int max)
        {
            min = 0;
            max = 0;
            if (!deps.TryGetProperty(name, out JsonElement range)
                || range.ValueKind != JsonValueKind.Array
                || range.GetArrayLength() != 2)
            {
                Logger.Warn("Structures", $"{source}: 条目 {ruleId} 的 Dependencies.{name} 格式错误，忽略整条");
                return false;
            }

            if (range[0].ValueKind != JsonValueKind.Number || range[1].ValueKind != JsonValueKind.Number)
            {
                Logger.Warn("Structures", $"{source}: 条目 {ruleId} 的 Dependencies.{name} 必须是数字，忽略整条");
                return false;
            }

            min = range[0].GetInt32();
            max = range[1].GetInt32();
            if (min > max)
            {
                Logger.Warn("Structures", $"{source}: 条目 {ruleId} 的 Dependencies.{name} 下界大于上界，忽略整条");
                return false;
            }
            return true;
        }

        private static int ReadInt(JsonElement element, string name) =>
            element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Number
                ? value.GetInt32()
                : 0;
    }
}
