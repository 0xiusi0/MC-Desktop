// Designed & Programmed By Theseus_Xiusi
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows.Forms;

namespace MCDesktop
{
    public enum InteractionButton
    {
        Left,
        Right,
        Both
    }

    public sealed class InteractionRule
    {
        public string BlockId;
        public string Type;
        public string StateKey;
        public InteractionButton Button;
        public bool Manual = true;
    }

    public sealed class InteractionContext
    {
        public World World;
        public WorldManager Worlds;
        public int X, Y, Z;              // 被点击的格子（Z = 层号）
        public int Layer;                // 同 Z，语义化别名
        public int HostX, HostY, HostZ;  // 占位符解析后的宿主方块坐标
        public string HostId;
        public BlockEntry HostEntry;
        public InteractionRule Rule;
        public MouseButtons Button;
        public Action<int, int, int, int> SpawnNoteParticle;
    }

    public interface IInteractionHandler
    {
        string Type { get; }
        bool Handle(InteractionContext ctx);
    }

    /// <summary>
    /// 非编辑模式左/右键交互的唯一入口：占位符宿主解析、规则查找、按键匹配、handler 分发。
    /// 规则来自 ConfigPack/minecraft/Interactions.json；新增交互类型只需实现并注册 IInteractionHandler。
    /// </summary>
    public sealed class InteractionRegistry
    {
        private readonly WorldManager _worlds;
        private readonly Action<int, int, int, int> _spawnNoteParticle;
        private readonly Dictionary<string, InteractionRule> _rules =
            new Dictionary<string, InteractionRule>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, IInteractionHandler> _handlers =
            new Dictionary<string, IInteractionHandler>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _unresolvedLogged =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _handlerMissingLogged =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public InteractionRegistry(WorldManager worlds, Action<int, int, int, int> spawnNoteParticle = null)
        {
            _worlds = worlds;
            _spawnNoteParticle = spawnNoteParticle;
            RegisterHandler(new ToggleStateHandler());
            RegisterHandler(new NoteBlockHandler());
            LoadRules();
        }

        public int RuleCount => _rules.Count;

        public void RegisterHandler(IInteractionHandler handler)
        {
            if (handler == null || string.IsNullOrWhiteSpace(handler.Type))
                return;
            _handlers[handler.Type] = handler;
        }

        public static bool IsPlaceholderId(string id)
            => !string.IsNullOrEmpty(id) && id[0] == '(';

        public bool HasRule(string id) => TryGetRule(id, out _);

        public bool TryGetRule(string id, out InteractionRule rule)
        {
            rule = null;
            if (string.IsNullOrWhiteSpace(id))
                return false;
            if (_rules.TryGetValue(id, out rule))
                return true;

            string bare = BareId(id);
            if (_rules.TryGetValue("minecraft:" + bare, out rule))
                return true;
            return _rules.TryGetValue(bare, out rule);
        }

        private void LoadRules()
        {
            string root = _worlds?.World?.RootPath ?? _worlds?.Root;
            if (string.IsNullOrWhiteSpace(root))
                return;

            string path = Path.Combine(root, "Package", "ConfigPack", "minecraft", "Interactions.json");
            if (!File.Exists(path))
                return;

            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                using var doc = JsonDocument.Parse(fs, new JsonDocumentOptions
                {
                    CommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true,
                });

                if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                    !doc.RootElement.TryGetProperty("Interactions", out var interactions) ||
                    interactions.ValueKind != JsonValueKind.Object)
                {
                    Logger.Warn("Interaction", $"Ignoring invalid '{path}': missing Interactions object.");
                    return;
                }

                foreach (JsonProperty block in interactions.EnumerateObject())
                {
                    if (block.Value.ValueKind != JsonValueKind.Object)
                    {
                        Logger.Warn("Interaction", $"Ignoring invalid interaction rule for '{block.Name}'.");
                        continue;
                    }

                    JsonElement el = block.Value;
                    string type = GetString(el, "Type");
                    string stateKey = GetString(el, "StateKey");
                    string buttonText = GetString(el, "Button");

                    if (string.IsNullOrWhiteSpace(type) ||
                        !TryParseButton(buttonText, out InteractionButton button))
                    {
                        Logger.Warn("Interaction", $"Ignoring invalid interaction rule for '{block.Name}'.");
                        continue;
                    }
                    if (string.Equals(type, "ToggleState", StringComparison.OrdinalIgnoreCase) &&
                        string.IsNullOrWhiteSpace(stateKey))
                    {
                        Logger.Warn("Interaction", $"Ignoring ToggleState rule for '{block.Name}': missing StateKey.");
                        continue;
                    }

                    bool manual = true;
                    if (el.TryGetProperty("Manual", out var manualElement))
                    {
                        if (manualElement.ValueKind == JsonValueKind.True ||
                            manualElement.ValueKind == JsonValueKind.False)
                        {
                            manual = manualElement.GetBoolean();
                        }
                        else
                        {
                            Logger.Warn("Interaction", $"Ignoring invalid interaction rule for '{block.Name}': bad Manual.");
                            continue;
                        }
                    }

                    _rules[block.Name] = new InteractionRule
                    {
                        BlockId = block.Name,
                        Type = type,
                        StateKey = stateKey,
                        Button = button,
                        Manual = manual,
                    };
                }

                Logger.Info("Interaction", $"Interactions loaded: {_rules.Count}.");
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException ||
                                       ex is JsonException)
            {
                Logger.Warn("Interaction", $"Failed to load '{path}': {ex.Message}");
            }
        }

        private static string GetString(JsonElement el, string name)
        {
            if (el.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
                return value.GetString();
            return null;
        }

        private static bool TryParseButton(string text, out InteractionButton button)
        {
            button = InteractionButton.Right;
            if (string.IsNullOrWhiteSpace(text))
                return false;
            if (string.Equals(text, "Left", StringComparison.OrdinalIgnoreCase))
            {
                button = InteractionButton.Left;
                return true;
            }
            if (string.Equals(text, "Right", StringComparison.OrdinalIgnoreCase))
            {
                button = InteractionButton.Right;
                return true;
            }
            if (string.Equals(text, "Both", StringComparison.OrdinalIgnoreCase))
            {
                button = InteractionButton.Both;
                return true;
            }
            return false;
        }

        private static bool ButtonMatches(InteractionButton ruleButton, MouseButtons button)
        {
            if (button == MouseButtons.Left)
                return ruleButton == InteractionButton.Left || ruleButton == InteractionButton.Both;
            if (button == MouseButtons.Right)
                return ruleButton == InteractionButton.Right || ruleButton == InteractionButton.Both;
            return false;
        }

        /// <summary>
        /// 把点击格解析到宿主方块。真实方块返回自身；"(door)" 向上看占位符下方一格；
        /// "(bed)" 扫描左右相邻的床锚点（按 facing/part 反推配对格）。
        /// </summary>
        public bool TryResolveHost(World world, int x, int y, int z,
            out int hx, out int hy, out int hz, out string hostId)
        {
            hx = x;
            hy = y;
            hz = z;
            hostId = null;

            BlockEntry entry = GetEntry(world, z, x, y);
            if (entry == null || string.IsNullOrEmpty(entry.Id) ||
                string.Equals(entry.Id, "EMPTY", StringComparison.OrdinalIgnoreCase))
                return false;

            string id = entry.Id;

            if (id == "(door)")
            {
                BlockEntry below = GetEntry(world, z, x, y - 1);
                if (below != null && !string.IsNullOrEmpty(below.Id) &&
                    BareId(below.Id).EndsWith("_door", StringComparison.Ordinal))
                {
                    hx = x;
                    hy = y - 1;
                    hz = z;
                    hostId = below.Id;
                    return true;
                }
                LogUnresolved("(door)", x, y, z);
                return false;
            }

            if (id == "(bed)")
            {
                for (int candidateX = x - 1; candidateX <= x + 1; candidateX += 2)
                {
                    BlockEntry candidate = GetEntry(world, z, candidateX, y);
                    if (candidate == null || !IsBedId(candidate.Id))
                        continue;
                    if (!TryGetBedOtherCell(candidate, candidateX, out int otherX) || otherX != x)
                        continue;

                    hx = candidateX;
                    hy = y;
                    hz = z;
                    hostId = candidate.Id;
                    return true;
                }
                LogUnresolved("(bed)", x, y, z);
                return false;
            }

            if (IsPlaceholderId(id))
            {
                LogUnresolved(id, x, y, z);
                return false;
            }

            hostId = id;
            return true;
        }

        public bool TryInteract(int x, int y, int z, MouseButtons button)
        {
            World world = _worlds?.World;
            if (world == null)
                return false;

            try
            {
                if (!TryResolveHost(world, x, y, z,
                        out int hx, out int hy, out int hz, out string hostId))
                    return false;

                if (!TryGetRule(hostId, out InteractionRule rule))
                    return false;

                if (!ButtonMatches(rule.Button, button))
                    return false;

                BlockEntry hostEntry = GetEntry(world, hz, hx, hy);
                if (hostEntry == null)
                    return false;

                if (!_handlers.TryGetValue(rule.Type, out IInteractionHandler handler))
                {
                    if (_handlerMissingLogged.Add(rule.Type))
                        Logger.Info("Interaction", $"handler not implemented: {rule.Type} ({rule.BlockId})");
                    return false;
                }

                var context = new InteractionContext
                {
                    World = world,
                    Worlds = _worlds,
                    X = x,
                    Y = y,
                    Z = z,
                    Layer = z,
                    HostX = hx,
                    HostY = hy,
                    HostZ = hz,
                    HostId = hostId,
                    HostEntry = hostEntry,
                    Rule = rule,
                    Button = button,
                    SpawnNoteParticle = _spawnNoteParticle,
                };
                return handler.Handle(context);
            }
            catch (Exception ex)
            {
                Logger.Info("Interaction", $"interaction failed at ({x},{y},{z}): {ex.Message}");
                return false;
            }
        }

        internal static BlockEntry GetEntry(World world, int z, int x, int y)
        {
            if (world?.Layers == null || z < 0 || z >= world.Layers.Length)
                return null;
            LayerData layer = world.Layers[z];
            if (layer?.Blocks == null || x < 0 || x >= layer.Blocks.Length)
                return null;
            BlockEntry[] column = layer.Blocks[x];
            if (column == null || y < 0 || y >= column.Length)
                return null;
            return column[y];
        }

        private bool IsBedId(string id)
        {
            if (string.IsNullOrEmpty(id))
                return false;
            if (_worlds?.Registry?.IsBed(id) == true)
                return true;
            string bare = BareId(id);
            return bare == "bed" || bare.EndsWith("_bed", StringComparison.Ordinal);
        }

        private static bool TryGetBedOtherCell(BlockEntry bed, int x, out int otherX)
        {
            otherX = x;
            string facing = GetStateValue(bed, "facing") ?? "north";
            string part = GetStateValue(bed, "part") ?? "foot";
            if (part != "head" && part != "foot")
                return false;

            int offset;
            if (facing == "east")
                offset = part == "head" ? 1 : -1;
            else if (facing == "west")
                offset = part == "head" ? -1 : 1;
            else
                return false;

            otherX = x + offset;
            return true;
        }

        private void LogUnresolved(string placeholder, int x, int y, int z)
        {
            if (_unresolvedLogged.Add(placeholder))
            {
                Logger.Info("Interaction",
                    $"无法解析占位符 {placeholder} 的宿主方块 ({x},{y},{z})");
            }
        }

        internal static string GetStateValue(BlockEntry entry, string key)
        {
            if (entry?.State == null)
                return null;
            foreach (var pair in entry.State)
            {
                if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
                    return pair.Value?.ToLowerInvariant();
            }
            return null;
        }

        internal static string BareId(string id)
        {
            if (string.IsNullOrEmpty(id))
                return string.Empty;
            int colon = id.IndexOf(':');
            return colon >= 0 ? id.Substring(colon + 1) : id;
        }
    }

    /// <summary>切换方块 state（门/活板门等通用 open 开关）。</summary>
    public sealed class ToggleStateHandler : IInteractionHandler
    {
        private readonly HashSet<string> _manualSkipped =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public string Type => "ToggleState";

        public bool Handle(InteractionContext ctx)
        {
            if (ctx?.HostEntry == null || ctx.Rule == null || ctx.Worlds == null)
                return false;

            string hostId = string.IsNullOrWhiteSpace(ctx.HostId) ? ctx.HostEntry.Id : ctx.HostId;
            if (!ctx.Rule.Manual)
            {
                if (_manualSkipped.Add(hostId))
                    Logger.Info("Interaction", $"{hostId} 不可手动开关（Manual=false），已跳过");
                return false;
            }

            string stateKey = string.IsNullOrWhiteSpace(ctx.Rule.StateKey) ? "open" : ctx.Rule.StateKey;
            bool isOpen = string.Equals(
                InteractionRegistry.GetStateValue(ctx.HostEntry, stateKey), "true",
                StringComparison.OrdinalIgnoreCase);
            bool newOpen = !isOpen;
            string newValue = newOpen ? "true" : "false";

            var newState = ctx.HostEntry.State != null
                ? new Dictionary<string, string>(ctx.HostEntry.State)
                : new Dictionary<string, string>();
            SetStateValue(newState, stateKey, newValue);

            // 复用现有 SetBlock 完成状态替换：Layer.Version / SaveLayer / LayerChanged（渲染、光照、广播）都走原有链路
            List<BlockChange> changes = ctx.Worlds.SetBlock(
                ctx.HostX, ctx.HostY, ctx.HostZ, hostId, newState, isForced: true);
            if (changes == null)
            {
                Logger.Info("Interaction",
                    $"{hostId} 状态更新失败 ({ctx.HostX},{ctx.HostY},{ctx.HostZ})");
                return false;
            }

            ctx.Worlds.Audio?.PlayBlock(hostId, newOpen ? "Open" : "Close");
            return true;
        }

        private static void SetStateValue(Dictionary<string, string> state, string key, string value)
        {
            string existingKey = null;
            foreach (string candidate in state.Keys)
            {
                if (string.Equals(candidate, key, StringComparison.OrdinalIgnoreCase))
                {
                    existingKey = candidate;
                    break;
                }
            }
            state[existingKey ?? key] = value;
        }
    }

    /// <summary>音符盒：右键切换音高（0..24 循环）并播放新音高，左键按下方方块选乐器播放当前音高。</summary>
    public sealed class NoteBlockHandler : IInteractionHandler
    {
        private const int NoteCount = 25;
        private const string DefaultStateKey = "note";

        // 先匹配不受 Tag 覆盖的特殊方块（按裸 id）；再按 Tag 匹配。
        private static readonly (string Instrument, string[] Blocks)[] SpecialInstruments =
        {
            ("didgeridoo", new[] { "pumpkin", "carved_pumpkin", "jack_o_lantern" }),
            ("bit", new[] { "emerald_block" }),
            ("iron_xylophone", new[] { "iron_block" }),
            ("banjo", new[] { "hay_block" }),
            ("pling", new[] { "glowstone" }),
            ("flute", new[] { "clay" }),
            ("chime", new[] { "packed_ice", "ice", "blue_ice", "frosted_ice" }),
            ("xylophone", new[] { "bone_block" }),
            ("bell", new[] { "gold_block" }),
        };

        private static readonly (string Instrument, string[] Tags)[] TagInstruments =
        {
            ("bass", new[] { "Wood", "Log" }),
            ("guitar", new[] { "Wool" }),
            ("basedrum", new[] { "Stone" }),
            ("snare", new[] { "Sand" }),
            ("hat", new[] { "Glass" }),
            ("cow_bell", new[] { "SoulSand" }),
        };

        public string Type => "NoteBlock";

        public bool Handle(InteractionContext ctx)
        {
            if (ctx?.HostEntry == null || ctx.Worlds == null)
                return false;

            string stateKey = string.IsNullOrWhiteSpace(ctx.Rule?.StateKey)
                ? DefaultStateKey
                : ctx.Rule.StateKey;
            int note = ParseNote(InteractionRegistry.GetStateValue(ctx.HostEntry, stateKey));

            if (ctx.Button == MouseButtons.Right)
            {
                int next = (note + 1) % NoteCount;
                if (!Tune(ctx, stateKey, next))
                    return false;
                PlayNote(ctx, next);
                return true;
            }

            if (ctx.Button == MouseButtons.Left)
            {
                PlayNote(ctx, note);
                return true;
            }

            return false;
        }

        private static bool Tune(InteractionContext ctx, string stateKey, int nextNote)
        {
            var newState = ctx.HostEntry.State != null
                ? new Dictionary<string, string>(ctx.HostEntry.State)
                : new Dictionary<string, string>();
            SetStateValue(newState, stateKey, nextNote.ToString(CultureInfo.InvariantCulture));

            List<BlockChange> changes = ctx.Worlds.SetBlock(
                ctx.HostX, ctx.HostY, ctx.HostZ, ctx.HostId, newState, isForced: true);
            if (changes == null)
            {
                Logger.Info("Interaction",
                    $"{ctx.HostId} 音高更新失败 ({ctx.HostX},{ctx.HostY},{ctx.HostZ})");
                return false;
            }
            return true;
        }

        private static void PlayNote(InteractionContext ctx, int note)
        {
            BlockEntry below = InteractionRegistry.GetEntry(
                ctx.World, ctx.HostZ, ctx.HostX, ctx.HostY - 1);
            string instrument = ResolveInstrument(ctx.Worlds.Registry, below?.Id);
            float pitch = (float)Math.Pow(2.0, (note - 12) / 12.0);
            ctx.Worlds.Audio?.PlayEvent("minecraft:block.note_block." + instrument, pitch);
            ctx.SpawnNoteParticle?.Invoke(ctx.HostX, ctx.HostY, ctx.HostZ, note);
        }

        private static int ParseNote(string value)
        {
            if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int note))
                return Math.Clamp(note, 0, NoteCount - 1);
            return 0;
        }

        private static void SetStateValue(Dictionary<string, string> state, string key, string value)
        {
            string existingKey = null;
            foreach (string candidate in state.Keys)
            {
                if (string.Equals(candidate, key, StringComparison.OrdinalIgnoreCase))
                {
                    existingKey = candidate;
                    break;
                }
            }
            state[existingKey ?? key] = value;
        }

        private static string ResolveInstrument(BlockRegistry registry, string blockId)
        {
            if (string.IsNullOrEmpty(blockId))
                return "harp";

            string bare = InteractionRegistry.BareId(blockId).ToLowerInvariant();
            if (bare.Length == 0 || bare == "empty" || bare[0] == '(')
                return "harp";

            foreach (var pair in SpecialInstruments)
            {
                foreach (string candidate in pair.Blocks)
                {
                    if (string.Equals(bare, candidate, StringComparison.Ordinal))
                        return pair.Instrument;
                }
            }

            if (registry != null)
            {
                foreach (var pair in TagInstruments)
                {
                    foreach (string tag in pair.Tags)
                    {
                        if (registry.HasTag(blockId, tag))
                            return pair.Instrument;
                    }
                }
            }

            return "harp";
        }
    }
}
