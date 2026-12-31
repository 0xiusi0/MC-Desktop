// Designed & Programmed By Theseus_Xiusi
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace MCDesktop
{
    /// <summary>sounds.json 里的一条声音条目。</summary>
    public sealed class SoundEntry
    {
        /// <summary>声音名（相对 Sound/ 的路径，如 "dig/stone1"）；<see cref="IsEvent"/> 时是另一个事件名。</summary>
        public string Name;
        /// <summary>"file"（缺省）或 "event"（指向另一个事件，如 block.cave_vines.pick_berries）。</summary>
        public string Type = "file";
        public float Volume = 1f;
        public float Pitch = 1f;
        public int Weight = 1;

        public bool IsEvent => string.Equals(Type, "event", StringComparison.OrdinalIgnoreCase);
    }

    public sealed class SoundEvent
    {
        public List<SoundEntry> Sounds = new();
    }

    /// <summary>
    /// 原版的事件 → 声音名表（TexturePack 里 assets/&lt;namespace&gt;/Sound/sounds.json）。
    /// 事件名与 <see cref="BlockRegistry"/> 的 TagSoundEvents 直接对应（去掉命名空间前缀后比较）：
    /// TagSoundEvents 里的 "minecraft:block.stone.break" → 这里的 "block.stone.break" →
    /// 声音名 "dig/stone1" → 磁盘上的 Sound/dig/stone1.ogg。
    /// 文件不存在或损坏时得到空表，调用方自行回退（不抛异常）。
    /// </summary>
    public sealed class SoundLibrary
    {
        private readonly Dictionary<string, SoundEvent> _events =
            new(StringComparer.OrdinalIgnoreCase);

        public int EventCount => _events.Count;

        public bool TryGetEvent(string bareEvent, out SoundEvent evt)
            => _events.TryGetValue(bareEvent, out evt);

        public static SoundLibrary Load(string path)
        {
            var library = new SoundLibrary();
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return library;

            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                using var doc = JsonDocument.Parse(stream);
                if (doc.RootElement.ValueKind != JsonValueKind.Object) return library;

                foreach (JsonProperty eventProperty in doc.RootElement.EnumerateObject())
                {
                    if (eventProperty.Value.ValueKind != JsonValueKind.Object) continue;
                    if (!eventProperty.Value.TryGetProperty("sounds", out var soundsElement) ||
                        soundsElement.ValueKind != JsonValueKind.Array)
                        continue;

                    var soundEvent = new SoundEvent();
                    foreach (JsonElement item in soundsElement.EnumerateArray())
                    {
                        SoundEntry entry = ParseEntry(item);
                        if (entry != null) soundEvent.Sounds.Add(entry);
                    }

                    if (soundEvent.Sounds.Count > 0)
                        library._events[eventProperty.Name] = soundEvent;
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException ||
                                       ex is JsonException)
            {
                Logger.Warn("Audio", $"Failed to load sounds table '{path}': {ex.Message}");
            }

            return library;
        }

        private static SoundEntry ParseEntry(JsonElement item)
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                string text = item.GetString();
                return string.IsNullOrWhiteSpace(text)
                    ? null
                    : new SoundEntry { Name = text.Trim() };
            }

            if (item.ValueKind != JsonValueKind.Object) return null;

            string name = item.TryGetProperty("name", out var nameElement) &&
                          nameElement.ValueKind == JsonValueKind.String
                ? nameElement.GetString()
                : null;
            if (string.IsNullOrWhiteSpace(name)) return null;

            var entry = new SoundEntry { Name = name.Trim() };

            if (item.TryGetProperty("type", out var typeElement) &&
                typeElement.ValueKind == JsonValueKind.String)
                entry.Type = typeElement.GetString();

            if (item.TryGetProperty("volume", out var volumeElement) &&
                volumeElement.ValueKind == JsonValueKind.Number &&
                volumeElement.TryGetSingle(out float volume))
                entry.Volume = volume;

            if (item.TryGetProperty("pitch", out var pitchElement) &&
                pitchElement.ValueKind == JsonValueKind.Number &&
                pitchElement.TryGetSingle(out float pitch))
                entry.Pitch = pitch;

            if (item.TryGetProperty("weight", out var weightElement) &&
                weightElement.ValueKind == JsonValueKind.Number &&
                weightElement.TryGetInt32(out int weight) && weight > 0)
                entry.Weight = weight;

            return entry;
        }
    }
}
