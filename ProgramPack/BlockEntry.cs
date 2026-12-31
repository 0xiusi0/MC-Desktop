// Designed & Programmed By Theseus_Xiusi
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MCDesktop
{
    [JsonConverter(typeof(BlockEntryConverter))]
    public class BlockEntry
    {
        public string Id { get; set; }
        public Dictionary<string, string> State { get; set; }  // null 表示无状态

        public bool HasState => State != null && State.Count > 0;
        public bool IsWorking
        {
            get
            {
                if (State == null) return false;
                foreach (var state in State)
                {
                    if (string.Equals(state.Key, "lit", System.StringComparison.OrdinalIgnoreCase))
                        return string.Equals(state.Value, "true", System.StringComparison.OrdinalIgnoreCase);
                }
                return false;
            }
        }

        public override string ToString() => Id ?? "EMPTY";
    }

    public class BlockEntryConverter : JsonConverter<BlockEntry>
    {
        public override BlockEntry Read(ref Utf8JsonReader reader, System.Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.String)
            {
                return new BlockEntry { Id = reader.GetString(), State = null };
            }

            if (reader.TokenType == JsonTokenType.StartObject)
            {
                using var doc = JsonDocument.ParseValue(ref reader);
                var root = doc.RootElement;

                var entry = new BlockEntry();
                if (root.TryGetProperty("id", out var idProp))
                    entry.Id = idProp.GetString();

                if (root.TryGetProperty("state", out var stateProp) &&
                    stateProp.ValueKind == JsonValueKind.Object)
                {
                    entry.State = new Dictionary<string, string>();
                    foreach (var p in stateProp.EnumerateObject())
                        entry.State[p.Name] = p.Value.ValueKind == JsonValueKind.String
                            ? p.Value.GetString()
                            : p.Value.ToString();
                }

                return entry;
            }

            throw new JsonException($"BlockEntry 不支持的 token: {reader.TokenType}");
        }

        public override void Write(Utf8JsonWriter writer, BlockEntry value, JsonSerializerOptions options)
        {
            // 无状态 → 写成纯字符串，保持 JSON 紧凑
            if (!value.HasState)
            {
                writer.WriteStringValue(value.Id);
                return;
            }

            writer.WriteStartObject();
            writer.WriteString("id", value.Id);
            writer.WriteStartObject("state");
            foreach (var kv in value.State)
                writer.WriteString(kv.Key, kv.Value);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }
    }
}