// Designed & Programmed By Theseus_Xiusi
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MCDesktop
{
    /// <summary>
    /// 快捷栏单格：Type 为 Block / Tool / Empty，Id 为方块或工具 ID（Empty 时为空串）。
    /// 纯色块使用 Type=Block、Id=color:RRGGBB，State 存 style/facing/brightness/istransparent。
    /// </summary>
    public class HotbarSlot
    {
        public string Type { get; set; } = "Empty";
        public string Id { get; set; } = "";

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        [JsonConverter(typeof(HotbarStateConverter))]
        public Dictionary<string, string> State { get; set; }
    }

    /// <summary>
    /// State 字段的容错转换器：缺失/非对象按 null 处理，标量值转字符串，避免坏数据拖垮整份 Hotbar.json。
    /// </summary>
    public sealed class HotbarStateConverter : JsonConverter<Dictionary<string, string>>
    {
        public override Dictionary<string, string> Read(
            ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.Null)
                return null;
            if (reader.TokenType != JsonTokenType.StartObject)
            {
                reader.Skip();
                return null;
            }

            using var doc = JsonDocument.ParseValue(ref reader);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return null;

            var state = new Dictionary<string, string>();
            foreach (JsonProperty property in doc.RootElement.EnumerateObject())
            {
                state[property.Name] = property.Value.ValueKind == JsonValueKind.String
                    ? property.Value.GetString()
                    : property.Value.ToString();
            }
            return state.Count == 0 ? null : state;
        }

        public override void Write(
            Utf8JsonWriter writer, Dictionary<string, string> value, JsonSerializerOptions options)
        {
            writer.WriteStartObject();
            if (value != null)
            {
                foreach (KeyValuePair<string, string> pair in value)
                    writer.WriteString(pair.Key, pair.Value ?? string.Empty);
            }
            writer.WriteEndObject();
        }
    }

    /// <summary>
    /// 快捷栏数据，对应世界目录下的 Hotbar.json。
    /// </summary>
    public class HotbarData
    {
        public int SelectedSlot { get; set; }
        public int LayerSelected { get; set; } = -1;
        public List<HotbarSlot> Slots { get; set; } = new List<HotbarSlot>();
    }

    /// <summary>
    /// 快捷栏内存状态与磁盘读写。渲染端只在编辑模式下使用，退出编辑或关闭时落盘。
    /// </summary>
    public class HotbarManager
    {
        public const int SlotCount = 9;
        public const int DefaultSelectedSlot = 1;

        private static readonly JsonSerializerOptions Options = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            WriteIndented = true,
        };

        /// <summary>当前内存中的快捷栏数据，始终包含 9 个有效槽位。</summary>
        public HotbarData Current { get; private set; } = CreateDefault();

        public static HotbarData CreateDefault()
        {
            var data = new HotbarData { SelectedSlot = DefaultSelectedSlot };
            data.Slots.Add(new HotbarSlot { Type = "Tool", Id = "minecraft:iron_shovel" });
            data.Slots.Add(new HotbarSlot { Type = "Block", Id = "minecraft:stone" });
            while (data.Slots.Count < SlotCount)
                data.Slots.Add(new HotbarSlot { Type = "Empty", Id = "" });
            return data;
        }

        public static string GetHotbarPath(string worldRoot, string worldName)
        {
            return Path.Combine(worldRoot, "WorldData", worldName, "Hotbar.json");
        }

        /// <summary>
        /// 从世界目录读取 Hotbar.json。文件缺失、损坏或被占用时保留默认 9 格，不抛出异常。
        /// </summary>
        public void Load(string worldRoot, string worldName)
        {
            if (string.IsNullOrWhiteSpace(worldRoot) || string.IsNullOrWhiteSpace(worldName))
            {
                Current = CreateDefault();
                return;
            }

            string path = GetHotbarPath(worldRoot, worldName);
            try
            {
                if (!File.Exists(path))
                {
                    Current = CreateDefault();
                    Logger.Warn("Hotbar", $"Hotbar file '{path}' not found; using defaults.");
                    return;
                }

                string json = File.ReadAllText(path, Encoding.UTF8);
                HotbarData loaded = JsonSerializer.Deserialize<HotbarData>(json, Options);
                Current = Normalize(loaded);
                Logger.Info("Hotbar",
                    $"Loaded '{path}' (selected={Current.SelectedSlot}).");
            }
            catch (Exception ex)
            {
                Current = CreateDefault();
                Logger.Warn("Hotbar", $"Failed to load '{path}': {ex.Message}; using defaults.");
            }
        }

        /// <summary>
        /// 归一化当前状态并序列化为 Hotbar.json 文本（在调用线程执行，避免后台读取可变状态）。
        /// </summary>
        public string SerializeForSave()
        {
            Current = Normalize(Current);
            return JsonSerializer.Serialize(Current, Options);
        }

        /// <summary>
        /// 将已经序列化好的 JSON 原子写入目标文件；纯 I/O，不访问内存状态，可在后台线程调用。
        /// </summary>
        public static bool WriteSerialized(string worldRoot, string worldName, string json)
        {
            if (string.IsNullOrWhiteSpace(worldRoot) ||
                string.IsNullOrWhiteSpace(worldName) ||
                json == null)
                return false;

            string path = GetHotbarPath(worldRoot, worldName);
            string tempPath = path + ".tmp";
            try
            {
                string directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory))
                    Directory.CreateDirectory(directory);

                File.WriteAllText(tempPath, json, new UTF8Encoding(false));
                File.Move(tempPath, path, true);
                return true;
            }
            catch (Exception ex)
            {
                Logger.Warn("Hotbar", $"Failed to save '{path}': {ex.Message}");
                try
                {
                    if (File.Exists(tempPath))
                        File.Delete(tempPath);
                }
                catch (Exception)
                {
                    // 临时文件清理失败可以忽略
                }
                return false;
            }
        }

        /// <summary>
        /// 将当前内存数据原子写入 worldRoot/WorldData/worldName/Hotbar.json。
        /// </summary>
        public void Save(string worldRoot, string worldName)
        {
            if (string.IsNullOrWhiteSpace(worldRoot) || string.IsNullOrWhiteSpace(worldName))
                return;

            string json = SerializeForSave();
            WriteSerialized(worldRoot, worldName, json);
        }

        /// <summary>设置指定槽位（仅内存）。索引越界时保持原值并返回 false。</summary>
        public bool SetSlot(int index, string type, string id, Dictionary<string, string> state = null)
        {
            if (Current?.Slots == null || index < 0 || index >= Current.Slots.Count)
                return false;

            string normalizedType = NormalizeType(type);
            string normalizedId = normalizedType == "Empty" ? "" : (id ?? "");
            if (normalizedType != "Empty" && string.IsNullOrWhiteSpace(normalizedId))
            {
                normalizedType = "Empty";
                normalizedId = "";
            }

            Current.Slots[index] = new HotbarSlot
            {
                Type = normalizedType,
                Id = normalizedId,
                State = normalizedType == "Empty" ? null : CloneState(state),
            };
            return true;
        }

        private static Dictionary<string, string> CloneState(Dictionary<string, string> state)
        {
            if (state == null || state.Count == 0)
                return null;
            return new Dictionary<string, string>(state);
        }

        /// <summary>选中指定槽位（仅内存）。索引会被钳制到 0..8。</summary>
        public bool SelectSlot(int index)
        {
            if (Current?.Slots == null || Current.Slots.Count == 0)
                return false;

            Current.SelectedSlot = Math.Clamp(index, 0, Current.Slots.Count - 1);
            return true;
        }

        /// <summary>取当前选中槽位；数据异常时返回 null。</summary>
        public HotbarSlot GetSelectedSlot()
        {
            if (Current?.Slots == null || Current.Slots.Count == 0)
                return null;

            int index = Math.Clamp(Current.SelectedSlot, 0, Current.Slots.Count - 1);
            return Current.Slots[index];
        }

        private static HotbarData Normalize(HotbarData data)
        {
            var result = new HotbarData { SelectedSlot = DefaultSelectedSlot };
            if (data?.Slots == null)
            {
                result.Slots = CreateDefault().Slots;
                return result;
            }

            for (int i = 0; i < SlotCount; i++)
            {
                HotbarSlot slot = i < data.Slots.Count ? data.Slots[i] : null;
                string type = NormalizeType(slot?.Type);
                string id = type == "Empty" ? "" : (slot?.Id ?? "");
                if (type != "Empty" && string.IsNullOrWhiteSpace(id))
                    type = "Empty";
                result.Slots.Add(new HotbarSlot
                {
                    Type = type,
                    Id = type == "Empty" ? "" : id,
                    State = type == "Empty" ? null : CloneState(slot?.State),
                });
            }

            int selected = data.SelectedSlot;
            if (selected < 0 || selected >= SlotCount)
                selected = DefaultSelectedSlot;
            result.SelectedSlot = selected;

            // 图层锁定：旧 JSON 缺失时默认为 -1（不锁定）；非法值同样回落为 -1
            result.LayerSelected = data.LayerSelected < -1 ? -1 : data.LayerSelected;
            return result;
        }

        private static string NormalizeType(string type)
        {
            if (string.Equals(type, "Block", StringComparison.OrdinalIgnoreCase))
                return "Block";
            if (string.Equals(type, "Tool", StringComparison.OrdinalIgnoreCase))
                return "Tool";
            return "Empty";
        }
    }
}
