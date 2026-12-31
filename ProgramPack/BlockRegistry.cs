// Designed & Programmed By Theseus_Xiusi
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Text.Json;

namespace MCDesktop
{
    public class AnimationData
    {
        public int Frames { get; set; }
        public float Framerate { get; set; }
        public bool Loop { get; set; }
        public bool Interpolate { get; set; } = true;
        public bool IsWorking { get; set; }
        public bool IsOverlay { get; set; }
        public bool Pulse { get; set; }
        public float PulseAmount { get; set; } = 0.25f;
        public string BaseTexture { get; set; }
        public string UnderlayTexture { get; set; }
        public int UnderlayFrames { get; set; }
        public string StateKey { get; set; }
        public string StateValue { get; set; }
        public string Texture { get; set; }
        public Dictionary<string, string> FaceTextures { get; set; } = new();

        /// <summary>浅拷贝 + FaceTextures 复制一份：材质包字段级覆盖时先克隆全局条目再改。</summary>
        public AnimationData Clone()
        {
            AnimationData copy = (AnimationData)MemberwiseClone();
            copy.FaceTextures = FaceTextures == null
                ? new Dictionary<string, string>()
                : new Dictionary<string, string>(FaceTextures);
            return copy;
        }
    }

    public class ParticleBlockRule
    {
        public string ParticleId { get; set; }
        public bool IsWorking { get; set; }
    }

    public class ParticleInfo
    {
        public string Texture { get; set; }
        public List<string> Textures { get; set; } = new();
        public string Behavior { get; set; }
        public float Width { get; set; }
        public float Height { get; set; }
        public float OffsetX { get; set; }
        /// <summary>OffsetY：贴图中心相对粒子位置的偏移（负值=向上）。
        /// 注意与 AnchorY 不同，AnchorY 决定粒子从格子里的哪个高度生成。</summary>
        public float OffsetY { get; set; }
        /// <summary>生成高度：0=格子底边，0.5=中心，1=顶边。</summary>
        public float AnchorY { get; set; } = 0.5f;
        public int Count { get; set; } = 1;
        public float Lifetime { get; set; } = 2.4f;
        public float Travel { get; set; } = 1.1f;
        public float Drift { get; set; } = 0.1f;
        public float Spread { get; set; }
        public float Growth { get; set; }
        public float Opacity { get; set; } = 0.85f;
    }

    public class TintRuleData
    {
        public string Mode { get; set; } = "Biome";
        public Color? DefaultColor { get; set; }
        public string Axis { get; set; } = "Diagonal";
        public Color? StartColor { get; set; }
        public Color? EndColor { get; set; }
    }

    // ---------- CompositeModels 的数据结构 ----------

    /// <summary>
    /// 拼合模型中的一块部件。UV / Dest 均为 0~CanvasSize 的基准坐标（通常 0~16），
    /// 由渲染端按实际像素尺寸换算。
    /// </summary>
    public class CompositePart
    {
        public string Source { get; set; }
        /// <summary>x, y, w, h —— 从源贴图上裁切的区域。</summary>
        public float[] UV { get; set; }
        /// <summary>x, y, w, h —— 绘制到画布上的目标位置。</summary>
        public float[] Dest { get; set; }
        /// <summary>可选：[左边界, 右边界]。给定后本部件会在两边界之间居中。</summary>
        public float[] CenterAlign { get; set; }
    }

    /// <summary>一张拼合模型（如篝火原木底座）的完整描述。</summary>
    public class CompositeModelData
    {
        /// <summary>UV / Dest 使用的基准画布尺寸，缺省 16。</summary>
        public int CanvasSize { get; set; } = 16;
        public List<CompositePart> Parts { get; set; } = new();
    }

    // ---------- TagProperties 的数据结构 ----------

    public class TagPropertyEntry
    {
        public string ReferenceBlock;
        public float Hardness;
        public float BlastResistance;
        public List<TagPropertyOverride> Overrides = new();
    }

    public class TagPropertyOverride
    {
        public HashSet<string> Blocks = new();
        public float? Hardness;
        public float? BlastResistance;
    }

    // ---------- TagSoundEvents 的数据结构 ----------

    public class TagSoundEntry
    {
        public string ReferenceBlock;
        public Dictionary<string, string> Events = new();
        public List<TagSoundOverride> Overrides = new();
        public List<TagSoundOverride> ActionOverrides = new();
    }

    public class TagSoundOverride
    {
        public HashSet<string> Blocks = new();
        public Dictionary<string, string> Events = new();
    }

    // ---------- TextureCrops 的数据结构 ----------

    /// <summary>
    /// TextureCrops 里的一个裁剪块：把贴图的 Src 区域画到格子里的 Dest 区域。
    /// 两个矩形都按 16×16 标准比例书写（0..16，左上原点、y 向下），不写死像素：
    /// 真正裁剪时按贴图/格子的真实大小等比换算（贴图边长是 16 的整数倍，一格 = 边长/16 像素），
    /// 所以同一份配置在原版 16×16 与高清包 64×64 上都成立。
    /// Rotate 是顺时针旋转角度（0/90/180/270），用来把竖着的杆转成横的
    /// （杆身贴图的渐变沿长度方向，不转直接拉伸会糊）。
    /// </summary>
    public sealed class TextureCropPiece
    {
        public float DestX0, DestY0, DestX1, DestY1;
        public float SrcX0, SrcY0, SrcX1, SrcY1;
        public int Rotate;
    }

    /// <summary>
    /// 一个方块的裁剪表：数组形式填 <see cref="Any"/>（不分状态），
    /// 对象形式按 facing 状态值分别填 <see cref="ByFacing"/>（up/down/east/west/north/south）。
    /// </summary>
    public sealed class TextureCropSet
    {
        public List<TextureCropPiece> Any;
        public Dictionary<string, List<TextureCropPiece>> ByFacing;
    }

    // ---------- 注册表本体 ----------

    public class BlockRegistry
    {
        /// <summary>包内所有方块（不带命名空间前缀）。</summary>
        public HashSet<string> Whole { get; private set; } = new();

        /// <summary>六面同纹理、完整方块、无动画且无交互功能的方块。</summary>
        public HashSet<string> Normal { get; private set; } = new();

        /// <summary>标签名 → 该标签下的方块集合。</summary>
        public Dictionary<string, HashSet<string>> Tag { get; private set; } = new();

        // 保持 JSON 中的出现顺序，同一个 block 命中多个 tag 时按此顺序取第一个
        private readonly List<(string Name, TagPropertyEntry Entry)> _tagProps = new();
        private readonly List<(string Name, TagSoundEntry Entry)> _tagSounds = new();

        // TextureCrops：方块 id → 裁剪片段（RenderRules.json 的 TextureCrops）
        private readonly Dictionary<string, TextureCropSet> _textureCrops =
            new(StringComparer.OrdinalIgnoreCase);

        /// <summary>方块不属于任何音效 tag 时使用的默认组（Blocks.json 的 SoundDefaults.DefaultTag）。</summary>
        public string SoundDefaultTag { get; private set; } = "Stone";

        private float _breakPitchMin = 0.9f, _breakPitchMax = 1.1f;
        private float _placePitchMin = 0.9f, _placePitchMax = 1.1f;

        public Dictionary<string, RenderStyle> RenderStyles = new();
        public HashSet<string> NativeSizePlantBlocks = new();

        /// <summary>RenderRules.json 的 Connectors 段：方块 id → 连接种类。</summary>
        public Dictionary<string, ConnectorKind> Connectors =
            new(StringComparer.OrdinalIgnoreCase);

        public bool TryGetConnectorKind(string blockId, out ConnectorKind kind)
        {
            kind = default;
            return !string.IsNullOrEmpty(blockId) && Connectors.TryGetValue(blockId, out kind);
        }
        public Dictionary<string, Dictionary<string, string>> Textures = new();
        public Dictionary<string, Dictionary<string, string>> Functional = new();
        /// <summary>Functional.json 里的 State 映射：方块 id → 状态键 → 可取值列表。</summary>
        public Dictionary<string, Dictionary<string, List<string>>> FunctionalStates =
            new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, AnimationData> AnimatedBlocks =
            new(StringComparer.OrdinalIgnoreCase);

        // 动画表重载：材质包 Animated.json 的配置目录、日志去重集合
        private readonly string _configPackDir;
        // 按动画条目自身的 Texture 字段反查（贴图 id 裸名 → 动画），
        // 供拼合模型部件等“按贴图取动画”的场景使用
        private readonly Dictionary<string, AnimationData> _animationByTexture =
            new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _reportedPackAnimationKeys =
            new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _reportedPackAnimationPacks =
            new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> TransparentBlocks = new();
        /// <summary>
        /// 透明但仍挡光的方块（如遮光玻璃）：在 TransparentBlocks 的基础上覆盖，
        /// 光照重建时按不透明处理；其它透明方块不受影响（透光）。
        /// </summary>
        public HashSet<string> LightBlockingBlocks = new();
        private readonly Dictionary<string, ParticleInfo> _particles = new();
        private readonly Dictionary<string, ParticleBlockRule> _blockParticleMap = new();
        private readonly Dictionary<string, TintRuleData> _tintRules =
            new(StringComparer.OrdinalIgnoreCase);

        // 发光方块：方块裸 ID → 发光信息
        private readonly Dictionary<string, LightInfo> _lightInfo = new();
        private readonly HashSet<string> _textureAxisBlocks = new();
        private readonly Dictionary<string, Dictionary<string, string>> _doorTextures = new();
        private readonly Dictionary<string, Dictionary<string, string>> _bedTextures = new();
        private readonly Dictionary<string, string> _campfireReverseFacing = new();

        // 拼合模型：模型 ID → ("Normal" / "Reverse") → 模型数据
        private readonly Dictionary<string, Dictionary<string, CompositeModelData>> _compositeModels =
            new(StringComparer.OrdinalIgnoreCase);

        public const string CompositeNormal = "Normal";
        public const string CompositeReverse = "Reverse";

        public BlockRegistry(string configPackDir)
        {
            _configPackDir = configPackDir;
            LoadBlocks(Path.Combine(configPackDir, "Blocks.json"));
            LoadRenderRules(Path.Combine(configPackDir, "RenderRules.json"));
            LoadFunctional(Path.Combine(configPackDir, "Functional.json"));
            ReloadAnimations(null);
            LoadParticles(Path.Combine(configPackDir, "Particle.json"));
            LoadCompositeModels(Path.Combine(configPackDir, "CompositeModels.json"));
        }

        private void LoadBlocks(string path)
        {
            if (!File.Exists(path)) return;
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                                              FileShare.ReadWrite | FileShare.Delete);
                using var doc = JsonDocument.Parse(fs);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return;

                if (root.TryGetProperty("Whole", out var whole)) Whole = ReadSet(whole);
                if (root.TryGetProperty("Normal", out var normal)) Normal = ReadSet(normal);
                if (root.TryGetProperty("Tag", out var tags) && tags.ValueKind == JsonValueKind.Object)
                {
                    foreach (var p in tags.EnumerateObject()) Tag[p.Name] = ReadSet(p.Value);
                }
                if (root.TryGetProperty("TagProperties", out var properties) &&
                    properties.ValueKind == JsonValueKind.Object)
                {
                    foreach (var p in properties.EnumerateObject())
                        _tagProps.Add((p.Name, ParseTagProperty(p.Value)));
                }
                if (root.TryGetProperty("TagSoundEvents", out var sounds) &&
                    sounds.ValueKind == JsonValueKind.Object)
                {
                    foreach (var p in sounds.EnumerateObject())
                        _tagSounds.Add((p.Name, ParseTagSound(p.Value)));
                }
                if (root.TryGetProperty("SoundDefaults", out var soundDefaults) &&
                    soundDefaults.ValueKind == JsonValueKind.Object)
                {
                    if (soundDefaults.TryGetProperty("DefaultTag", out var defaultTag) &&
                        defaultTag.ValueKind == JsonValueKind.String &&
                        !string.IsNullOrWhiteSpace(defaultTag.GetString()))
                    {
                        SoundDefaultTag = defaultTag.GetString().Trim();
                    }

                    ReadPitchRange(soundDefaults, "BreakPitchRange",
                        ref _breakPitchMin, ref _breakPitchMax);
                    ReadPitchRange(soundDefaults, "PlacePitchRange",
                        ref _placePitchMin, ref _placePitchMax);
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is JsonException)
            {
                Logger.Error("Registry", $"Failed to load '{path}': {ex.Message}");
            }
        }

        private void LoadRenderRules(string path)
        {
            if (!File.Exists(path)) return;
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                                              FileShare.ReadWrite | FileShare.Delete);
                using var doc = JsonDocument.Parse(fs);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return;

                if (root.TryGetProperty("RenderStyles", out var styles) &&
                    styles.ValueKind == JsonValueKind.Object)
                {
                    foreach (var p in styles.EnumerateObject())
                    {
                        if (p.Value.ValueKind == JsonValueKind.String &&
                            Enum.TryParse(p.Value.GetString(), true, out RenderStyle style))
                            RenderStyles[p.Name] = style;
                        else
                            Logger.Warn("Registry", $"Ignoring invalid RenderStyle for '{p.Name}'.");
                    }
                }

                if (root.TryGetProperty("TintRules", out var tintRules))
                    LoadTintRules(tintRules);

                if (root.TryGetProperty("Connectors", out var connectors) &&
                    connectors.ValueKind == JsonValueKind.Object)
                {
                    foreach (var p in connectors.EnumerateObject())
                    {
                        if (p.Value.ValueKind == JsonValueKind.Object &&
                            p.Value.TryGetProperty("Kind", out var kindElement) &&
                            kindElement.ValueKind == JsonValueKind.String &&
                            Enum.TryParse(kindElement.GetString(), true, out ConnectorKind kind) &&
                            Enum.IsDefined(typeof(ConnectorKind), kind))
                        {
                            Connectors[p.Name] = kind;
                        }
                        else
                        {
                            Logger.Warn("Registry", $"Ignoring invalid Connectors entry for '{p.Name}'.");
                        }
                    }
                }

                if (root.TryGetProperty("NativeSizePlantBlocks", out var plantBlocks))
                    NativeSizePlantBlocks = ReadSet(plantBlocks);

                if (root.TryGetProperty("Textures", out var textures))
                    ReadBlockStringMaps(textures, Textures);
                if (root.TryGetProperty("TextureCrops", out var textureCrops))
                    ReadTextureCrops(textureCrops);
                if (root.TryGetProperty("CampfireReverseFacing", out var campfireReverseFacing) &&
                    campfireReverseFacing.ValueKind == JsonValueKind.Object)
                {
                    foreach (var block in campfireReverseFacing.EnumerateObject())
                    {
                        if (block.Value.ValueKind == JsonValueKind.String &&
                            !string.IsNullOrWhiteSpace(block.Value.GetString()))
                        {
                            _campfireReverseFacing[BareId(block.Name)] =
                                block.Value.GetString();
                        }
                        else
                        {
                            Logger.Warn("Registry",
                                $"Ignoring invalid CampfireReverseFacing for '{block.Name}'.");
                        }
                    }
                }
                if (root.TryGetProperty("DoorsTexture", out var doors))
                    ReadBlockStringMaps(doors, _doorTextures);

                if (root.TryGetProperty("BedsTexture", out var beds) &&
                    beds.ValueKind == JsonValueKind.Object)
                {
                    foreach (var bed in beds.EnumerateObject())
                    {
                        if (bed.Value.ValueKind != JsonValueKind.Object) continue;
                        var bedTextures = new Dictionary<string, string>();
                        foreach (string key in new[] { "Head", "Foot", "HeadEnd", "FootEnd" })
                        {
                            if (bed.Value.TryGetProperty(key, out var texture) &&
                                texture.ValueKind == JsonValueKind.String)
                                bedTextures[key] = texture.GetString();
                        }

                        if (bed.Value.TryGetProperty("Side", out var side) &&
                            side.ValueKind == JsonValueKind.Object)
                        {
                            foreach (string key in new[] { "Head", "Foot" })
                            {
                                if (!side.TryGetProperty(key, out var texture)) continue;
                                if (texture.ValueKind == JsonValueKind.String)
                                {
                                    bedTextures["Side" + key + "East"] = texture.GetString();
                                    bedTextures["Side" + key + "West"] = texture.GetString();
                                }
                                else if (texture.ValueKind == JsonValueKind.Object)
                                {
                                    foreach (string direction in new[] { "East", "West" })
                                    {
                                        if (texture.TryGetProperty(direction, out var directional) &&
                                            directional.ValueKind == JsonValueKind.String)
                                            bedTextures["Side" + key + direction] = directional.GetString();
                                    }
                                }
                            }
                            foreach (string key in new[] { "HeadEast", "HeadWest", "FootEast", "FootWest" })
                            {
                                if (side.TryGetProperty(key, out var texture) &&
                                    texture.ValueKind == JsonValueKind.String)
                                    bedTextures["Side" + key] = texture.GetString();
                            }
                        }
                        _bedTextures[bed.Name] = bedTextures;
                    }
                }

                if (root.TryGetProperty("TransparentBlocks", out var transparent) &&
                    transparent.ValueKind == JsonValueKind.Object)
                {
                    foreach (var p in transparent.EnumerateObject())
                    {
                        if (p.Value.ValueKind == JsonValueKind.True)
                            TransparentBlocks.Add(p.Name);
                    }
                }

                if (root.TryGetProperty("LightBlockingBlocks", out var lightBlocking) &&
                    lightBlocking.ValueKind == JsonValueKind.Object)
                {
                    foreach (var p in lightBlocking.EnumerateObject())
                    {
                        if (p.Value.ValueKind == JsonValueKind.True)
                            LightBlockingBlocks.Add(p.Name);
                    }
                }

                if (root.TryGetProperty("TextureAxes", out var textureAxes) &&
                    textureAxes.ValueKind == JsonValueKind.Object)
                {
                    foreach (var p in textureAxes.EnumerateObject())
                    {
                        if (p.Value.ValueKind == JsonValueKind.True)
                            _textureAxisBlocks.Add(BareId(p.Name));
                    }
                }

                if (root.TryGetProperty("LightEmittingBlocks", out var lightBlocks) &&
                    lightBlocks.ValueKind == JsonValueKind.Object)
                {
                    if (lightBlocks.TryGetProperty("AlwaysLit", out var always) &&
                        always.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in always.EnumerateArray())
                        {
                            if (item.ValueKind == JsonValueKind.String &&
                                !string.IsNullOrEmpty(item.GetString()))
                                _lightInfo[BareId(item.GetString())] = new LightInfo { AlwaysLit = true };
                        }
                    }
                    if (lightBlocks.TryGetProperty("Conditional", out var conditional) &&
                        conditional.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var p in conditional.EnumerateObject())
                        {
                            if (p.Value.ValueKind != JsonValueKind.Object) continue;
                            var info = new LightInfo { AlwaysLit = false };
                            if (p.Value.TryGetProperty("StateKey", out var stateKey) &&
                                stateKey.ValueKind == JsonValueKind.String)
                                info.StateKey = stateKey.GetString();
                            if (p.Value.TryGetProperty("StateValue", out var stateValue) &&
                                stateValue.ValueKind == JsonValueKind.String)
                                info.StateValue = stateValue.GetString();
                            if (p.Value.TryGetProperty("DefaultValue", out var defaultValue) &&
                                defaultValue.ValueKind == JsonValueKind.String)
                                info.DefaultValue = defaultValue.GetString();
                            _lightInfo[BareId(p.Name)] = info;
                        }
                    }
                    if (lightBlocks.TryGetProperty("Levels", out var levels) &&
                        levels.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var p in levels.EnumerateObject())
                        {
                            if (p.Value.ValueKind != JsonValueKind.Number ||
                                !p.Value.TryGetInt32(out int level))
                            {
                                Logger.Warn("Registry",
                                    $"Ignoring invalid light Level for '{p.Name}'.");
                                continue;
                            }

                            string bareId = BareId(p.Name);
                            if (!_lightInfo.TryGetValue(bareId, out var info))
                            {
                                // Levels 里单独列出的方块当成常亮光源，省得两处重复配置
                                info = new LightInfo { AlwaysLit = true };
                                _lightInfo[bareId] = info;
                            }

                            info.Level = Math.Clamp(level, 1, LightingEngine.MaxLevel);
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is JsonException)
            {
                Logger.Error("Registry", $"Failed to load '{path}': {ex.Message}");
            }
        }

        private void LoadFunctional(string path)
        {
            if (!File.Exists(path)) return;
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                                              FileShare.ReadWrite | FileShare.Delete);
                using var doc = JsonDocument.Parse(fs);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return;
                foreach (var block in root.EnumerateObject())
                {
                    Functional[block.Name] = ReadStringMap(block.Value);
                    if (block.Value.ValueKind != JsonValueKind.Object ||
                        !block.Value.TryGetProperty("State", out var stateElement) ||
                        stateElement.ValueKind != JsonValueKind.Object)
                        continue;
                    var stateMap = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                    foreach (var keyEntry in stateElement.EnumerateObject())
                    {
                        if (keyEntry.Value.ValueKind != JsonValueKind.Array)
                            continue;
                        var values = new List<string>();
                        foreach (var v in keyEntry.Value.EnumerateArray())
                        {
                            if (v.ValueKind == JsonValueKind.String)
                                values.Add(v.GetString());
                        }
                        if (values.Count > 0)
                            stateMap[keyEntry.Name] = values;
                    }
                    if (stateMap.Count > 0)
                        FunctionalStates[block.Name] = stateMap;
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is JsonException)
            {
                Logger.Error("Registry", $"Failed to load '{path}': {ex.Message}");
            }
        }

        /// <summary>
        /// 重新加载动画表：先读全局 ConfigPack/minecraft/Animated.json，
        /// 再叠加材质包根目录的 Animated.json（<paramref name="packRoot"/>，字段级覆盖、按方块 key 合并）。
        /// <paramref name="packRoot"/> 为空、材质包没有该文件或解析失败时只用全局（打日志，不抛异常）。
        /// </summary>
        public void ReloadAnimations(string packRoot)
        {
            AnimatedBlocks.Clear();
            ReadAnimationFile(Path.Combine(_configPackDir, "Animated.json"), isPack: false);

            if (string.IsNullOrWhiteSpace(packRoot))
            {
                RebuildAnimationTextureIndex();
                return;
            }

            string packFile = Path.Combine(packRoot, "Animated.json");
            if (!File.Exists(packFile))
            {
                if (_reportedPackAnimationPacks.Add(packRoot))
                {
                    Logger.Info("Registry",
                        $"材质包没有 Animated.json（{packRoot}），动画配置使用全局");
                }
                RebuildAnimationTextureIndex();
                return;
            }

            ReadAnimationFile(packFile, isPack: true);
            RebuildAnimationTextureIndex();
        }

        /// <summary>重建“贴图 id → 动画”的反查表（取该贴图第一次出现的动画条目）。</summary>
        private void RebuildAnimationTextureIndex()
        {
            _animationByTexture.Clear();
            foreach (var pair in AnimatedBlocks)
            {
                AnimationData animation = pair.Value;
                if (animation == null || string.IsNullOrWhiteSpace(animation.Texture))
                    continue;

                string textureKey = BareId(animation.Texture);
                if (!string.IsNullOrWhiteSpace(textureKey) &&
                    !_animationByTexture.ContainsKey(textureKey))
                {
                    _animationByTexture[textureKey] = animation;
                }
            }
        }

        /// <summary>
        /// 读一份动画表。isPack=false 是全局表（新条目）；isPack=true 是材质包（字段级覆盖）：
        /// 全局已有的 key 先克隆全局条目再只改材质包写了的字段，未写字段保持全局值；
        /// 全局没有的 key 用默认值起一条新条目并接受（Info 一次，按 key 去重）。
        /// </summary>
        private void ReadAnimationFile(string path, bool isPack)
        {
            if (!File.Exists(path)) return;
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                                              FileShare.ReadWrite | FileShare.Delete);
                using var doc = JsonDocument.Parse(fs);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return;
                foreach (var block in root.EnumerateObject())
                {
                    if (block.Value.ValueKind != JsonValueKind.Object) continue;
                    string key = BareId(block.Name);

                    if (isPack && AnimatedBlocks.TryGetValue(key, out AnimationData existing))
                    {
                        AnimationData merged = existing.Clone();
                        ApplyAnimationFields(block.Value, merged);
                        if (!IsCompleteAnimation(merged))
                        {
                            Logger.Warn("Registry",
                                $"Ignoring incomplete animation override from pack for '{block.Name}'.");
                            continue;
                        }
                        AnimatedBlocks[key] = merged;
                        continue;
                    }

                    var animation = new AnimationData();
                    ApplyAnimationFields(block.Value, animation);
                    if (!IsCompleteAnimation(animation))
                    {
                        Logger.Warn("Registry", $"Ignoring incomplete animation metadata for '{block.Name}'.");
                        continue;
                    }
                    AnimatedBlocks[key] = animation;

                    if (isPack && _reportedPackAnimationKeys.Add(key))
                    {
                        Logger.Info("Registry",
                            $"材质包动画条目 '{block.Name}' 不在全局配置中，已接受");
                    }
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is JsonException)
            {
                if (isPack)
                    Logger.Warn("Registry",
                        $"材质包 Animated.json 解析失败，已回退到全局动画配置：{path}（{ex.Message}）");
                else
                    Logger.Error("Registry", $"Failed to load '{path}': {ex.Message}");
            }
        }

        private static bool IsCompleteAnimation(AnimationData animation)
            => animation.Frames > 0 && animation.Framerate > 0 &&
               !string.IsNullOrWhiteSpace(animation.Texture);

        /// <summary>只读 <paramref name="value"/> 里出现的动画字段（字段级合并：没写的不动）。</summary>
        private static void ApplyAnimationFields(JsonElement value, AnimationData animation)
        {
            if (value.TryGetProperty("Frames", out var frames) &&
                frames.ValueKind == JsonValueKind.Number && frames.TryGetInt32(out int frameCount))
                animation.Frames = frameCount;
            if (value.TryGetProperty("Framerate", out var framerate) &&
                framerate.ValueKind == JsonValueKind.Number)
                animation.Framerate = (float)framerate.GetDouble();
            if (value.TryGetProperty("Loop", out var loop) &&
                (loop.ValueKind == JsonValueKind.True || loop.ValueKind == JsonValueKind.False))
                animation.Loop = loop.GetBoolean();
            if (value.TryGetProperty("Interpolate", out var interpolate) &&
                (interpolate.ValueKind == JsonValueKind.True ||
                 interpolate.ValueKind == JsonValueKind.False))
                animation.Interpolate = interpolate.GetBoolean();
            if (value.TryGetProperty("IsWorking", out var isWorking) &&
                (isWorking.ValueKind == JsonValueKind.True ||
                 isWorking.ValueKind == JsonValueKind.False))
                animation.IsWorking = isWorking.GetBoolean();
            if (value.TryGetProperty("IsOverlay", out var isOverlay) &&
                (isOverlay.ValueKind == JsonValueKind.True ||
                 isOverlay.ValueKind == JsonValueKind.False))
                animation.IsOverlay = isOverlay.GetBoolean();
            if (value.TryGetProperty("Pulse", out var pulse) &&
                (pulse.ValueKind == JsonValueKind.True ||
                 pulse.ValueKind == JsonValueKind.False))
                animation.Pulse = pulse.GetBoolean();
            animation.PulseAmount = ReadFloatProperty(value, "PulseAmount", animation.PulseAmount);
            if (value.TryGetProperty("BaseTexture", out var baseTexture) &&
                baseTexture.ValueKind == JsonValueKind.String)
                animation.BaseTexture = baseTexture.GetString();
            if (value.TryGetProperty("UnderlayTexture", out var underlayTexture) &&
                underlayTexture.ValueKind == JsonValueKind.String)
                animation.UnderlayTexture = underlayTexture.GetString();
            if (value.TryGetProperty("UnderlayFrames", out var underlayFrames) &&
                underlayFrames.ValueKind == JsonValueKind.Number &&
                underlayFrames.TryGetInt32(out int underlayFrameCount))
                animation.UnderlayFrames = underlayFrameCount;
            if (value.TryGetProperty("StateKey", out var stateKey) &&
                stateKey.ValueKind == JsonValueKind.String)
                animation.StateKey = stateKey.GetString();
            if (value.TryGetProperty("StateValue", out var stateValue) &&
                stateValue.ValueKind == JsonValueKind.String)
                animation.StateValue = stateValue.GetString();
            if (value.TryGetProperty("Texture", out var texture) &&
                texture.ValueKind == JsonValueKind.String)
                animation.Texture = texture.GetString();
            if (value.TryGetProperty("FaceTextures", out var faceTextures))
                animation.FaceTextures = ReadStringMap(faceTextures);
        }

        /// <summary>
        /// 读取 CompositeModels.json：模型 ID → 变体（Normal / Reverse）→ 部件列表。
        /// 缺失文件时保持空表，渲染端会回退到方块自身贴图。
        /// </summary>
        private void LoadCompositeModels(string path)
        {
            if (!File.Exists(path)) return;
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                                              FileShare.ReadWrite | FileShare.Delete);
                using var doc = JsonDocument.Parse(fs, new JsonDocumentOptions
                {
                    CommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true,
                });

                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return;

                foreach (var modelEntry in root.EnumerateObject())
                {
                    if (modelEntry.Value.ValueKind != JsonValueKind.Object)
                    {
                        Logger.Warn("Registry",
                            $"Ignoring composite model '{modelEntry.Name}': not an object.");
                        continue;
                    }

                    var variants = new Dictionary<string, CompositeModelData>(
                        StringComparer.OrdinalIgnoreCase);

                    foreach (var variantEntry in modelEntry.Value.EnumerateObject())
                    {
                        CompositeModelData model = ParseCompositeModel(
                            modelEntry.Name, variantEntry.Name, variantEntry.Value);
                        if (model != null)
                            variants[variantEntry.Name] = model;
                    }

                    if (variants.Count > 0)
                        _compositeModels[modelEntry.Name] = variants;
                }

                Logger.Info("Registry",
                    $"Composite models loaded: {_compositeModels.Count}.");
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is JsonException)
            {
                Logger.Error("Registry", $"Failed to load '{path}': {ex.Message}");
            }
        }

        private static CompositeModelData ParseCompositeModel(
            string modelId, string variantName, JsonElement source)
        {
            if (source.ValueKind != JsonValueKind.Object)
            {
                Logger.Warn("Registry",
                    $"Ignoring composite model '{modelId}/{variantName}': not an object.");
                return null;
            }

            var model = new CompositeModelData();
            if (source.TryGetProperty("CanvasSize", out var canvas) &&
                canvas.ValueKind == JsonValueKind.Number &&
                canvas.TryGetInt32(out int canvasSize) &&
                canvasSize > 0)
                model.CanvasSize = canvasSize;

            if (!source.TryGetProperty("Parts", out var parts) ||
                parts.ValueKind != JsonValueKind.Array)
            {
                Logger.Warn("Registry",
                    $"Composite model '{modelId}/{variantName}' has no Parts array.");
                return null;
            }

            foreach (var partElement in parts.EnumerateArray())
            {
                if (partElement.ValueKind != JsonValueKind.Object) continue;

                var part = new CompositePart();
                if (partElement.TryGetProperty("Source", out var sourceElement) &&
                    sourceElement.ValueKind == JsonValueKind.String)
                    part.Source = sourceElement.GetString();

                part.UV = ReadFloatQuad(partElement, "UV");
                part.Dest = ReadFloatQuad(partElement, "Dest");
                part.CenterAlign = ReadFloatQuad(partElement, "CenterAlign");

                if (string.IsNullOrWhiteSpace(part.Source) ||
                    part.UV == null || part.Dest == null)
                {
                    Logger.Warn("Registry",
                        $"Composite model '{modelId}/{variantName}': skipping part without Source/UV/Dest.");
                    continue;
                }

                model.Parts.Add(part);
            }

            if (model.Parts.Count == 0)
            {
                Logger.Warn("Registry",
                    $"Composite model '{modelId}/{variantName}' has no usable parts.");
                return null;
            }

            return model;
        }

        private static float[] ReadFloatQuad(JsonElement element, string name)
        {
            if (!element.TryGetProperty(name, out var array) ||
                array.ValueKind != JsonValueKind.Array)
                return null;

            int length = array.GetArrayLength();
            if (length != 4 && !(length == 2 && name == "CenterAlign"))
                return null;

            var values = new float[length];
            int index = 0;
            foreach (var item in array.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Number ||
                    !item.TryGetDouble(out double value))
                    return null;
                values[index++] = (float)value;
            }
            return values;
        }

        /// <summary>
        /// 查询拼合模型。reverse 请求 Reverse 变体，缺失时回退到 Normal。
        /// </summary>
        public bool TryGetCompositeModel(string id, bool reverse, out CompositeModelData model)
        {
            model = null;
            if (string.IsNullOrWhiteSpace(id) || _compositeModels.Count == 0)
                return false;

            if (!_compositeModels.TryGetValue(id, out var variants))
            {
                if (!_compositeModels.TryGetValue(BareId(id), out variants))
                    return false;
            }

            string wanted = reverse ? CompositeReverse : CompositeNormal;
            if (variants.TryGetValue(wanted, out model) && model != null)
                return true;

            // 只提供了一种变体时按它渲染，避免模组作者漏写 Reverse 直接不可见
            return variants.TryGetValue(CompositeNormal, out model) && model != null;
        }

        private void LoadParticles(string path)
        {            if (!File.Exists(path)) return;
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                                              FileShare.ReadWrite | FileShare.Delete);
                using var doc = JsonDocument.Parse(fs);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return;

                if (root.TryGetProperty("Particles", out var particles) &&
                    particles.ValueKind == JsonValueKind.Object)
                {
                    foreach (var particle in particles.EnumerateObject())
                    {
                        if (particle.Value.ValueKind != JsonValueKind.Object) continue;
                        var info = new ParticleInfo();
                        if (particle.Value.TryGetProperty("Texture", out var texture) &&
                            texture.ValueKind == JsonValueKind.String)
                            info.Texture = texture.GetString();
                        if (particle.Value.TryGetProperty("Textures", out var textures) &&
                            textures.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var textureOption in textures.EnumerateArray())
                            {
                                if (textureOption.ValueKind != JsonValueKind.String)
                                    continue;

                                string textureName = textureOption.GetString();
                                if (!string.IsNullOrWhiteSpace(textureName) &&
                                    !info.Textures.Contains(textureName))
                                    info.Textures.Add(textureName);
                            }
                        }
                        if (string.IsNullOrWhiteSpace(info.Texture) &&
                            info.Textures.Count > 0)
                            info.Texture = info.Textures[0];
                        if (info.Textures.Count == 0 &&
                            !string.IsNullOrWhiteSpace(info.Texture))
                            info.Textures.Add(info.Texture);
                        if (particle.Value.TryGetProperty("Behavior", out var behavior) &&
                            behavior.ValueKind == JsonValueKind.String)
                            info.Behavior = behavior.GetString();
                        if (particle.Value.TryGetProperty("Width", out var width) &&
                            width.ValueKind == JsonValueKind.Number)
                            info.Width = (float)width.GetDouble();
                        if (particle.Value.TryGetProperty("Height", out var height) &&
                            height.ValueKind == JsonValueKind.Number)
                            info.Height = (float)height.GetDouble();
                        if (particle.Value.TryGetProperty("OffsetX", out var offsetX) &&
                            offsetX.ValueKind == JsonValueKind.Number)
                            info.OffsetX = (float)offsetX.GetDouble();
                        if (particle.Value.TryGetProperty("OffsetY", out var offsetY) &&
                            offsetY.ValueKind == JsonValueKind.Number)
                            info.OffsetY = (float)offsetY.GetDouble();
                        if (particle.Value.TryGetProperty("AnchorY", out var anchorY) &&
                            anchorY.ValueKind == JsonValueKind.Number)
                            info.AnchorY = Math.Clamp((float)anchorY.GetDouble(), 0f, 1f);
                        if (particle.Value.TryGetProperty("Count", out var count) &&
                            count.ValueKind == JsonValueKind.Number &&
                            count.TryGetInt32(out int particleCount))
                            info.Count = particleCount;
                        info.Lifetime = ReadFloatProperty(
                            particle.Value, "Lifetime", info.Lifetime);
                        info.Travel = ReadFloatProperty(
                            particle.Value, "Travel", info.Travel);
                        info.Drift = ReadFloatProperty(
                            particle.Value, "Drift", info.Drift);
                        info.Spread = ReadFloatProperty(
                            particle.Value, "Spread", info.Spread);
                        info.Growth = ReadFloatProperty(
                            particle.Value, "Growth", info.Growth);
                        info.Opacity = ReadFloatProperty(
                            particle.Value, "Opacity", info.Opacity);

                        if (string.IsNullOrWhiteSpace(info.Texture) ||
                            !IsSupportedParticleBehavior(info.Behavior) ||
                            !float.IsFinite(info.Width) || !float.IsFinite(info.Height) ||
                            info.Width <= 0 || info.Width > 4 ||
                            info.Height <= 0 || info.Height > 4 ||
                            !float.IsFinite(info.OffsetX) || Math.Abs(info.OffsetX) > 4 ||
                            !float.IsFinite(info.OffsetY) || Math.Abs(info.OffsetY) > 4 ||
                            info.Count < 1 || info.Count > 8 ||
                            !float.IsFinite(info.Lifetime) ||
                            info.Lifetime <= 0 || info.Lifetime > 60 ||
                            !float.IsFinite(info.Travel) || info.Travel < 0 || info.Travel > 8 ||
                            !float.IsFinite(info.Drift) || info.Drift < 0 || info.Drift > 4 ||
                            !float.IsFinite(info.Spread) || info.Spread < 0 || info.Spread > 4 ||
                            !float.IsFinite(info.Growth) || info.Growth < 0 || info.Growth > 4 ||
                            !float.IsFinite(info.Opacity) ||
                            info.Opacity < 0 || info.Opacity > 1)
                        {
                            Logger.Warn("Registry", $"Ignoring invalid particle metadata for '{particle.Name}'.");
                            continue;
                        }
                        _particles[particle.Name] = info;
                    }
                }

                if (root.TryGetProperty("BlockMap", out var blockMap) &&
                    blockMap.ValueKind == JsonValueKind.Object)
                {
                    foreach (var block in blockMap.EnumerateObject())
                    {
                        if (block.Value.ValueKind == JsonValueKind.String)
                        {
                            _blockParticleMap[block.Name] = new ParticleBlockRule
                            {
                                ParticleId = block.Value.GetString()
                            };
                        }
                        else if (block.Value.ValueKind == JsonValueKind.Object)
                        {
                            var rule = new ParticleBlockRule();
                            if (block.Value.TryGetProperty("ParticleId", out var particleId) &&
                                particleId.ValueKind == JsonValueKind.String)
                                rule.ParticleId = particleId.GetString();
                            if (block.Value.TryGetProperty("IsWorking", out var isWorking) &&
                                (isWorking.ValueKind == JsonValueKind.True ||
                                 isWorking.ValueKind == JsonValueKind.False))
                                rule.IsWorking = isWorking.GetBoolean();
                            if (!string.IsNullOrWhiteSpace(rule.ParticleId))
                                _blockParticleMap[block.Name] = rule;
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is JsonException)
            {
                Logger.Error("Registry", $"Failed to load '{path}': {ex.Message}");
            }
        }

        private static float ReadFloatProperty(JsonElement element, string name, float fallback)
        {
            return element.TryGetProperty(name, out var value) &&
                   value.ValueKind == JsonValueKind.Number &&
                   value.TryGetSingle(out float parsed) &&
                   float.IsFinite(parsed)
                ? parsed
                : fallback;
        }

        private static bool IsSupportedParticleBehavior(string behavior)
        {
            return string.Equals(behavior, "Static", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(behavior, "Rising", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(behavior, "Falling", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(behavior, "Drifting", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(behavior, "Orbit", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(behavior, "Flicker", StringComparison.OrdinalIgnoreCase) ||
                   // 方块碎屑：物理（重力/撞墙）挂在 ParticleInstance 上由渲染端驱动，
                   // 这里只是让配置能通过校验、渲染时能查到 ParticleInfo
                   string.Equals(behavior, "Debris", StringComparison.OrdinalIgnoreCase);
        }

        // ---------- 基础查询 ----------

        public bool Contains(string id) => Whole.Contains(BareId(id));
        public bool IsNormal(string id) => Normal.Contains(BareId(id));

        /// <summary>
        /// 根据 RenderRules.json 的材质表和方块状态解析贴图 ID。
        /// </summary>
        public string ResolveSpecialTexture(BlockEntry entry)
        {
            if (entry == null || string.IsNullOrEmpty(entry.Id)) return null;
            string bare = BareId(entry.Id);

            if (!TryGetBlockValue(Textures, entry.Id, out var textureMap)) return null;

            string face;
            if (_textureAxisBlocks.Contains(bare))
            {
                string axis = GetStateValue(entry, "axis")?.ToLowerInvariant();
                face = axis == "z" ? "Top" : "South";
            }
            else
            {
                // JSON records the default North-facing model; the renderer looks from South.
                face = GetStateValue(entry, "facing")?.ToLowerInvariant() switch
                {
                    "north" => "South",
                    "east" => "East",
                    "south" => "North",
                    "west" => "West",
                    "up" => "Top",
                    "down" => "Bottom",
                    _ => null
                };

                if (face == null)
                {
                    string axis = GetStateValue(entry, "axis")?.ToLowerInvariant();
                    bool isCommandBlock =
                        bare == "command_block" ||
                        bare == "chain_command_block" ||
                        bare == "repeating_command_block";
                    face = isCommandBlock &&
                        string.IsNullOrEmpty(GetStateValue(entry, "facing"))
                            ? "North"
                            : axis == "y" ? "Top" : "South";
                }
            }

            if (textureMap.TryGetValue(face, out var textureId) &&
                !string.IsNullOrEmpty(textureId))
            {
                if (IsLit(entry) &&
                    textureMap.TryGetValue(face + "On", out var litTexture) &&
                    !string.IsNullOrEmpty(litTexture))
                    return litTexture;
                return textureId;
            }

            if (textureMap.TryGetValue("South", out var south) &&
                !string.IsNullOrEmpty(south))
                return south;

            foreach (string fallbackFace in new[] { "North", "East", "West", "Top", "Bottom" })
            {
                if (textureMap.TryGetValue(fallbackFace, out var fallback) &&
                    !string.IsNullOrEmpty(fallback))
                    return fallback;
            }

            return null;
        }

        public bool ShouldRotateAxisTexture(BlockEntry entry)
        {
            if (entry == null || string.IsNullOrEmpty(entry.Id)) return false;
            return _textureAxisBlocks.Contains(BareId(entry.Id)) &&
                string.Equals(GetStateValue(entry, "axis"), "x", StringComparison.OrdinalIgnoreCase);
        }

        public bool IsCampfireReverseFacing(BlockEntry entry)
        {
            if (entry == null || string.IsNullOrEmpty(entry.Id) ||
                !_campfireReverseFacing.TryGetValue(BareId(entry.Id), out string reverseFacing))
                return false;

            return string.Equals(
                GetStateValue(entry, "facing"), reverseFacing,
                StringComparison.OrdinalIgnoreCase);
        }

        public string ResolveDoorTexture(BlockEntry entry, bool upperHalf)
        {
            if (entry == null || string.IsNullOrEmpty(entry.Id)) return null;

            string bare = BareId(entry.Id);
            string face = upperHalf ? "Top" : "Bottom";
            if (TryGetBlockValue(_doorTextures, entry.Id, out var textures) &&
                textures.TryGetValue(face, out var texture) &&
                !string.IsNullOrEmpty(texture))
                return texture;

            string blockNamespace = entry.Id.Contains(":")
                ? entry.Id.Substring(0, entry.Id.IndexOf(':') + 1)
                : "minecraft:";
            return blockNamespace + bare + (upperHalf ? "_top" : "_bottom");
        }

        public bool IsBed(string id)
        {
            string bare = BareId(id);
            return bare == "bed" || (!string.IsNullOrEmpty(bare) &&
                (bare.EndsWith("_bed", StringComparison.Ordinal) ||
                 TryGetBlockValue(_bedTextures, id, out _)));
        }

        public string ResolveBedTexture(BlockEntry entry, string part, string facing)
        {
            if (entry == null || string.IsNullOrEmpty(entry.Id)) return null;

            if (!TryGetBlockValue(_bedTextures, entry.Id, out var textures)) return null;

            part = string.Equals(part, "head", StringComparison.OrdinalIgnoreCase) ? "Head" : "Foot";
            facing = facing?.ToLowerInvariant();
            string key;
            if (facing == "south")
                key = "FootEnd";
            else if (facing == "north")
                key = "HeadEnd";
            else if (facing == "east" || facing == "west")
            {
                string oppositePart = part == "Head" ? "Foot" : "Head";
                key = "Side" + oppositePart + char.ToUpperInvariant(facing[0]) + facing.Substring(1);
            }
            else
                return null;

            if (!textures.TryGetValue(key, out var texture) || string.IsNullOrEmpty(texture))
                return null;
            return texture;
        }

        /// <summary>
        /// 取床图标左右拼接用的两个侧面贴图：优先西侧（床头在左、床尾在右）。
        /// 缺少侧面贴图或两侧为同一贴图（如草席床）时返回 false。
        /// </summary>
        public bool TryResolveBedSideTextures(BlockEntry entry, out string headSide, out string footSide)
        {
            headSide = null;
            footSide = null;
            if (entry == null || string.IsNullOrEmpty(entry.Id) ||
                !TryGetBlockValue(_bedTextures, entry.Id, out var textures))
                return false;

            string Resolve(params string[] keys)
            {
                foreach (string key in keys)
                {
                    if (textures.TryGetValue(key, out string texture) &&
                        !string.IsNullOrWhiteSpace(texture))
                        return texture;
                }
                return null;
            }

            headSide = Resolve("SideHeadWest", "SideHeadEast");
            footSide = Resolve("SideFootWest", "SideFootEast");
            if (string.IsNullOrWhiteSpace(headSide) || string.IsNullOrWhiteSpace(footSide))
                return false;
            return !string.Equals(headSide, footSide, StringComparison.OrdinalIgnoreCase);
        }

        private static string GetStateValue(BlockEntry entry, string key)
        {
            if (entry?.State == null) return null;
            foreach (var state in entry.State)
            {
                if (string.Equals(state.Key, key, StringComparison.OrdinalIgnoreCase))
                    return state.Value;
            }
            return null;
        }

        public bool HasTag(string id, string tag)
            => Tag.TryGetValue(tag, out var set) && set.Contains(BareId(id));

        /// <summary>返回该 ID 所属的全部标签名。无标签时返回空序列。</summary>
        public IEnumerable<string> GetTags(string id)
        {
            string bare = BareId(id);
            foreach (var kv in Tag)
                if (kv.Value.Contains(bare))
                    yield return kv.Key;
        }

        // ---------- TagProperties 查询 ----------

        public float? GetHardness(string id) => GetProperty(id)?.Hardness;
        public float? GetBlastResistance(string id) => GetProperty(id)?.BlastResistance;

        /// <summary>
        /// 返回该方块命中的第一个标签属性条目。
        /// Override 命中时，返回一个把 override 值合并到基础值上的新对象，不修改原始数据。
        /// </summary>
        private TagPropertyEntry GetProperty(string id)
        {
            string bare = BareId(id);

            foreach (var (name, entry) in _tagProps)
            {
                if (!Tag.TryGetValue(name, out var set) || !set.Contains(bare))
                    continue;

                foreach (var ov in entry.Overrides)
                {
                    if (!ov.Blocks.Contains(bare)) continue;
                    return new TagPropertyEntry
                    {
                        ReferenceBlock = entry.ReferenceBlock,
                        Hardness = ov.Hardness ?? entry.Hardness,
                        BlastResistance = ov.BlastResistance ?? entry.BlastResistance,
                    };
                }

                return entry;
            }
            return null;
        }

        // ---------- TagSoundEvents 查询 ----------

        /// <summary>
        /// 返回方块在指定动作下应播放的事件 ID（如 "minecraft:block.wood.break"）。
        /// action 取值：Break / Step / Place / Hit / Fall / Open / Close 等。
        /// 优先级：ActionOverrides → Overrides → 基础 Events。
        /// </summary>
        public string GetSoundEvent(string id, string action)
        {
            string bare = BareId(id);

            foreach (var (name, entry) in _tagSounds)
            {
                if (!Tag.TryGetValue(name, out var set) || !set.Contains(bare))
                    continue;

                foreach (var ov in entry.ActionOverrides)
                {
                    if (ov.Blocks.Contains(bare) && ov.Events.TryGetValue(action, out var evt))
                        return evt;
                }

                foreach (var ov in entry.Overrides)
                {
                    if (ov.Blocks.Contains(bare) && ov.Events.TryGetValue(action, out var evt))
                        return evt;
                }

                if (entry.Events.TryGetValue(action, out var baseEvt))
                    return baseEvt;
            }
            return null;
        }

        /// <summary>
        /// 默认组的该动作事件。默认组缺这个动作时退到第一个定义了它的 tag；
        /// 一个都没有则返回 null（调用方静默跳过）。
        /// </summary>
        public string GetDefaultSoundEvent(string action)
        {
            if (string.IsNullOrEmpty(action)) return null;

            foreach (var (name, entry) in _tagSounds)
            {
                if (!string.Equals(name, SoundDefaultTag, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (entry.Events.TryGetValue(action, out var evt)) return evt;
            }

            foreach (var (_, entry) in _tagSounds)
            {
                if (entry.Events.TryGetValue(action, out var evt)) return evt;
            }
            return null;
        }

        /// <summary>该动作的 pitch 随机范围（SoundDefaults），越小越低沉、越大越尖。</summary>
        public void GetSoundPitchRange(string action, out float min, out float max)
        {
            if (string.Equals(action, "Place", StringComparison.OrdinalIgnoreCase))
            {
                min = _placePitchMin;
                max = _placePitchMax;
                return;
            }

            min = _breakPitchMin;
            max = _breakPitchMax;
        }

        /// <summary>读取 [min, max] 形式的 pitch 区间；格式不对就保持原来的值。</summary>
        private static void ReadPitchRange(JsonElement parent, string property,
            ref float min, ref float max)
        {
            if (!parent.TryGetProperty(property, out var range) ||
                range.ValueKind != JsonValueKind.Array)
                return;

            int index = 0;
            float low = min, high = max;
            foreach (var item in range.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Number) return;
                float value = item.GetSingle();
                if (value <= 0f) return;

                if (index == 0) low = value;
                else if (index == 1) high = value;
                else break;
                index++;
            }

            if (index < 2) return;
            if (high < low) (low, high) = (high, low);
            min = low;
            max = high;
        }
        // ---------- 解析辅助 ----------

        /// <summary>
        /// 返回方块的渲染方式。没有直接匹配时返回 Full。
        /// </summary>
        public RenderStyle GetRenderStyle(string id)
        {
            return TryGetBlockValue(RenderStyles, id, out var style) ? style : RenderStyle.Full;
        }

        public TintRuleData GetTintRule(string blockId)
        {
            return TryGetBlockValue(_tintRules, blockId, out var rule) ? rule : null;
        }

        public static bool TryParseHexColor(string value, out Color color)
        {
            color = Color.Empty;
            if (string.IsNullOrWhiteSpace(value))
                return false;

            string hex = value.Trim();
            if (hex.StartsWith("#", StringComparison.Ordinal))
                hex = hex.Substring(1);

            if (hex.Length == 6 &&
                uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture,
                    out uint rgb))
            {
                color = Color.FromArgb(
                    (int)((rgb >> 16) & 0xFF),
                    (int)((rgb >> 8) & 0xFF),
                    (int)(rgb & 0xFF));
                return true;
            }

            if (hex.Length == 8 &&
                uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture,
                    out uint argb))
            {
                color = Color.FromArgb(
                    (int)((argb >> 24) & 0xFF),
                    (int)((argb >> 16) & 0xFF),
                    (int)((argb >> 8) & 0xFF),
                    (int)(argb & 0xFF));
                return true;
            }

            return false;
        }

        public bool TryGetAnimation(string blockId, out AnimationData data)
            => AnimatedBlocks.TryGetValue(BareId(blockId), out data);

        /// <summary>
        /// 按贴图 id 取动画：先按 key 直接匹配（Animated.json 的 key 通常就是方块 id，
        /// 拼合模型部件来源也常与方块同名），再按条目的 Texture 字段反查，
        /// 兼容贴图名与方块 id 不同、或动画条目直接以贴图名作 key 的材质包配置。
        /// </summary>
        public bool TryGetAnimationForTexture(string textureId, out AnimationData data)
        {
            data = null;
            if (string.IsNullOrWhiteSpace(textureId))
                return false;

            string bare = BareId(textureId);
            if (string.IsNullOrWhiteSpace(bare))
                return false;

            if (AnimatedBlocks.TryGetValue(bare, out data) && data != null)
                return true;

            return _animationByTexture.TryGetValue(bare, out data) && data != null;
        }

        public bool TryGetParticleId(string blockId, out string particleId)
            => TryGetParticleId(blockId, out particleId, out _);

        public bool TryGetParticleId(string blockId, out string particleId, out bool isWorking)
        {
            particleId = null;
            isWorking = false;
            if (!TryGetBlockValue(_blockParticleMap, blockId, out var rule) || rule == null)
                return false;

            particleId = rule.ParticleId;
            isWorking = rule.IsWorking;
            return !string.IsNullOrWhiteSpace(particleId);
        }

        public ParticleInfo GetParticleInfo(string particleId)
            => particleId != null && _particles.TryGetValue(particleId, out var info) ? info : null;

        /// <summary>
        /// 返回方块的发光信息。null 表示不发光。
        /// </summary>
        public LightInfo GetLightInfo(string id)
        {
            return _lightInfo.TryGetValue(BareId(id), out var info) ? info : null;
        }

        /// <summary>
        /// 方块当前的发光强度（0 = 不发光，1..15 = 亮度级别）。
        /// 级别来自 RenderRules 的 Levels 段，没配的发光方块按 15 处理。
        /// </summary>
        public byte GetLightLevel(BlockEntry entry)
        {
            if (!IsLit(entry)) return 0;

            var info = GetLightInfo(entry.Id);
            int level = info?.Level ?? LightingEngine.MaxLevel;
            return (byte)Math.Clamp(level, 1, LightingEngine.MaxLevel);
        }

        /// <summary>
        /// 判断方块当前是否应该发光。
        /// 条件发光需要 entry.State 里有对应的键值对。
        /// </summary>
        public bool IsLit(BlockEntry entry)
        {
            if (entry == null || string.IsNullOrEmpty(entry.Id)) return false;

            var info = GetLightInfo(entry.Id);
            if (info == null) return false;

            if (info.AlwaysLit) return true;

            if (string.IsNullOrEmpty(info.StateKey)) return false;

            string actual = entry.State != null ? GetStateValue(entry, info.StateKey) : null;
            if (actual == null)
            {
                // State 里没写这个键时用 DefaultValue（红石火把缺省是点亮的）
                return info.DefaultValue != null &&
                       string.Equals(info.DefaultValue, info.StateValue,
                           StringComparison.OrdinalIgnoreCase);
            }

            return string.Equals(actual, info.StateValue, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 返回方块在当前 State 下的交互动作。
        /// </summary>



        public string GetFuncAction(string id, string action)
        {
            if (!TryGetBlockValue(Functional, id, out var entry)) return null;
            return entry.TryGetValue(action, out var value) ? value : null;
        }

        public bool IsTextureAxisBlock(string id)
        {
            return !string.IsNullOrEmpty(id) && _textureAxisBlocks.Contains(BareId(id));
        }

        public bool TryGetTextureMap(string id, out Dictionary<string, string> map)
        {
            map = null;
            return !string.IsNullOrEmpty(id) && TryGetBlockValue(Textures, id, out map) && map != null;
        }

        public bool TryGetFunctionalStates(string id, out Dictionary<string, List<string>> states)
        {
            states = null;
            if (string.IsNullOrEmpty(id))
                return false;
            if (FunctionalStates.TryGetValue(id, out states))
                return true;
            return FunctionalStates.TryGetValue("minecraft:" + BareId(id), out states);
        }

        private static bool TryGetBlockValue<T>(
            Dictionary<string, T> values,
            string blockId,
            out T value)
        {
            if (string.IsNullOrEmpty(blockId))
            {
                value = default;
                return false;
            }
            if (values.TryGetValue(blockId, out value)) return true;
            if (blockId.Contains(":"))
            {
                value = default;
                return false;
            }
            return values.TryGetValue("minecraft:" + blockId, out value);
        }

        private void LoadTintRules(JsonElement source)
        {
            if (source.ValueKind != JsonValueKind.Object)
            {
                Logger.Warn("Registry", "Ignoring invalid TintRules section.");
                return;
            }

            foreach (JsonProperty block in source.EnumerateObject())
            {
                if (block.Value.ValueKind != JsonValueKind.Object)
                {
                    Logger.Warn("Registry", $"Ignoring invalid TintRule for '{block.Name}'.");
                    continue;
                }

                string mode = block.Value.TryGetProperty("Mode", out var modeValue) &&
                              modeValue.ValueKind == JsonValueKind.String
                    ? modeValue.GetString()
                    : "Biome";
                if (!TryNormalizeTintMode(mode, out mode))
                {
                    Logger.Warn("Registry", $"Ignoring invalid TintRule mode for '{block.Name}'.");
                    continue;
                }

                string axis = block.Value.TryGetProperty("Axis", out var axisValue) &&
                              axisValue.ValueKind == JsonValueKind.String
                    ? axisValue.GetString()
                    : "Diagonal";
                if (!TryNormalizeTintAxis(axis, out axis))
                {
                    Logger.Warn("Registry", $"Invalid TintRule axis for '{block.Name}', using Diagonal.");
                    axis = "Diagonal";
                }

                _tintRules[block.Name] = new TintRuleData
                {
                    Mode = mode,
                    Axis = axis,
                    DefaultColor = ReadTintColor(block.Value, "DefaultColor", block.Name),
                    StartColor = ReadTintColor(block.Value, "StartColor", block.Name),
                    EndColor = ReadTintColor(block.Value, "EndColor", block.Name),
                };
            }
        }

        private static bool TryNormalizeTintAxis(string axis, out string normalized)
        {
            normalized = null;
            if (string.Equals(axis, "X", StringComparison.OrdinalIgnoreCase))
                normalized = "X";
            else if (string.Equals(axis, "Y", StringComparison.OrdinalIgnoreCase))
                normalized = "Y";
            else if (string.Equals(axis, "Z", StringComparison.OrdinalIgnoreCase))
                normalized = "Z";
            else if (string.Equals(axis, "Diagonal", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(axis, "XY", StringComparison.OrdinalIgnoreCase))
                normalized = "Diagonal";
            return normalized != null;
        }

        private static bool TryNormalizeTintMode(string mode, out string normalized)
        {
            normalized = null;
            if (string.Equals(mode, "Biome", StringComparison.OrdinalIgnoreCase))
                normalized = "Biome";
            else if (string.Equals(mode, "SystemTheme", StringComparison.OrdinalIgnoreCase))
                normalized = "SystemTheme";
            else if (string.Equals(mode, "CustomGradient", StringComparison.OrdinalIgnoreCase))
                normalized = "CustomGradient";
            else if (string.Equals(mode, "None", StringComparison.OrdinalIgnoreCase))
                normalized = "None";
            return normalized != null;
        }

        private static Color? ReadTintColor(JsonElement rule, string propertyName, string blockId)
        {
            if (!rule.TryGetProperty(propertyName, out var colorValue))
                return null;

            if (colorValue.ValueKind == JsonValueKind.String &&
                TryParseHexColor(colorValue.GetString(), out Color color))
                return color;

            Logger.Warn("Registry",
                $"Ignoring invalid TintRule {propertyName} for '{blockId}'.");
            return null;
        }

        private static void ReadBlockStringMaps(
            JsonElement source,
            Dictionary<string, Dictionary<string, string>> destination)
        {
            if (source.ValueKind != JsonValueKind.Object) return;
            foreach (var block in source.EnumerateObject())
                destination[block.Name] = ReadStringMap(block.Value);
        }

        /// <summary>
        /// 读 RenderRules.json 的 TextureCrops。两种写法都收：
        ///   "minecraft:end_rod": { "up": [ { "Dest": [..], "Src": [..] }, ... ], ... }   // 按 facing 分
        ///   "minecraft:lightning_rod": [ { "Dest": [..], "Src": [..], "Rotate": 90 }, ... ]   // 不分状态
        /// </summary>
        private void ReadTextureCrops(JsonElement source)
        {
            if (source.ValueKind != JsonValueKind.Object) return;

            foreach (JsonProperty block in source.EnumerateObject())
            {
                TextureCropSet set = null;

                if (block.Value.ValueKind == JsonValueKind.Array)
                {
                    List<TextureCropPiece> pieces = ReadTextureCropPieces(block.Value);
                    if (pieces.Count > 0) set = new TextureCropSet { Any = pieces };
                }
                else if (block.Value.ValueKind == JsonValueKind.Object)
                {
                    var byFacing = new Dictionary<string, List<TextureCropPiece>>(
                        StringComparer.OrdinalIgnoreCase);
                    foreach (JsonProperty variant in block.Value.EnumerateObject())
                    {
                        if (variant.Value.ValueKind != JsonValueKind.Array) continue;
                        List<TextureCropPiece> pieces = ReadTextureCropPieces(variant.Value);
                        if (pieces.Count > 0) byFacing[variant.Name] = pieces;
                    }
                    if (byFacing.Count > 0) set = new TextureCropSet { ByFacing = byFacing };
                }

                if (set != null)
                    _textureCrops[block.Name] = set;
                else
                    Logger.Warn("Registry", $"Ignoring invalid TextureCrops entry for '{block.Name}'.");
            }
        }

        private static List<TextureCropPiece> ReadTextureCropPieces(JsonElement array)
        {
            var pieces = new List<TextureCropPiece>();
            foreach (JsonElement item in array.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;

                if (!TryReadCropRect(item, "Dest", out float dx0, out float dy0, out float dx1, out float dy1) ||
                    !TryReadCropRect(item, "Src", out float sx0, out float sy0, out float sx1, out float sy1))
                    continue;

                int rotate = 0;
                if (item.TryGetProperty("Rotate", out JsonElement rotateElement) &&
                    rotateElement.ValueKind == JsonValueKind.Number &&
                    rotateElement.TryGetInt32(out int rawRotate))
                    rotate = ((rawRotate % 360) + 360) % 360;

                var piece = new TextureCropPiece
                {
                    DestX0 = Math.Clamp(Math.Min(dx0, dx1), 0f, 16f),
                    DestY0 = Math.Clamp(Math.Min(dy0, dy1), 0f, 16f),
                    DestX1 = Math.Clamp(Math.Max(dx0, dx1), 0f, 16f),
                    DestY1 = Math.Clamp(Math.Max(dy0, dy1), 0f, 16f),
                    SrcX0 = Math.Clamp(Math.Min(sx0, sx1), 0f, 16f),
                    SrcY0 = Math.Clamp(Math.Min(sy0, sy1), 0f, 16f),
                    SrcX1 = Math.Clamp(Math.Max(sx0, sx1), 0f, 16f),
                    SrcY1 = Math.Clamp(Math.Max(sy0, sy1), 0f, 16f),
                    Rotate = rotate,
                };

                if (piece.DestX1 <= piece.DestX0 || piece.DestY1 <= piece.DestY0 ||
                    piece.SrcX1 <= piece.SrcX0 || piece.SrcY1 <= piece.SrcY0)
                    continue;

                pieces.Add(piece);
            }
            return pieces;
        }

        private static bool TryReadCropRect(JsonElement parent, string property,
            out float x0, out float y0, out float x1, out float y1)
        {
            x0 = y0 = x1 = y1 = 0f;
            if (!parent.TryGetProperty(property, out JsonElement rect) ||
                rect.ValueKind != JsonValueKind.Array)
                return false;

            int index = 0;
            foreach (JsonElement value in rect.EnumerateArray())
            {
                if (value.ValueKind != JsonValueKind.Number || !value.TryGetSingle(out float number))
                    return false;

                switch (index++)
                {
                    case 0: x0 = number; break;
                    case 1: y0 = number; break;
                    case 2: x1 = number; break;
                    case 3: y1 = number; break;
                    default: return false;
                }
            }
            return index == 4;
        }

        // ---------- TextureCrops 查询 ----------

        /// <summary>
        /// 取该方块的贴图裁剪片段。facing 为空或表里没有该状态时用 "default"，再退到 "up"
        /// （原版末地烛默认朝向就是 up）。配置了裁剪表的方块直接按片段绘制，不走 RenderStyle。
        /// </summary>
        public bool TryGetTextureCrops(string blockId, string facing,
            out List<TextureCropPiece> pieces)
        {
            pieces = null;
            if (!TryGetBlockValue(_textureCrops, blockId, out TextureCropSet set) || set == null)
                return false;

            if (set.Any != null && set.Any.Count > 0)
            {
                pieces = set.Any;
                return true;
            }

            if (set.ByFacing == null) return false;

            if (!string.IsNullOrEmpty(facing) && set.ByFacing.TryGetValue(facing, out pieces) &&
                pieces.Count > 0)
                return true;
            if (set.ByFacing.TryGetValue("default", out pieces) && pieces.Count > 0)
                return true;
            if (set.ByFacing.TryGetValue("up", out pieces) && pieces.Count > 0)
                return true;

            pieces = null;
            return false;
        }

        private static HashSet<string> ReadSet(JsonElement arr)
        {
            var set = new HashSet<string>();
            if (arr.ValueKind != JsonValueKind.Array) return set;
            foreach (var e in arr.EnumerateArray())
            {
                string s = e.GetString();
                if (!string.IsNullOrEmpty(s)) set.Add(s);
            }
            return set;
        }

        private static Dictionary<string, string> ReadStringMap(JsonElement obj)
        {
            var map = new Dictionary<string, string>();
            if (obj.ValueKind != JsonValueKind.Object) return map;
            foreach (var p in obj.EnumerateObject())
            {
                if (p.Value.ValueKind == JsonValueKind.String)
                    map[p.Name] = p.Value.GetString();
            }
            return map;
        }

        private static TagPropertyEntry ParseTagProperty(JsonElement el)
        {
            var entry = new TagPropertyEntry
            {
                ReferenceBlock = el.TryGetProperty("ReferenceBlock", out var rb) ? rb.GetString() : null,
                Hardness = el.TryGetProperty("Hardness", out var h) ? (float)h.GetDouble() : 0f,
                BlastResistance = el.TryGetProperty("BlastResistance", out var b) ? (float)b.GetDouble() : 0f,
            };

            if (el.TryGetProperty("Overrides", out var ovs) && ovs.ValueKind == JsonValueKind.Array)
            {
                foreach (var ov in ovs.EnumerateArray())
                {
                    var o = new TagPropertyOverride();
                    if (ov.TryGetProperty("Blocks", out var bs)) o.Blocks = ReadSet(bs);
                    if (ov.TryGetProperty("Hardness", out var oh)) o.Hardness = (float)oh.GetDouble();
                    if (ov.TryGetProperty("BlastResistance", out var ob)) o.BlastResistance = (float)ob.GetDouble();
                    entry.Overrides.Add(o);
                }
            }

            return entry;
        }

        private static TagSoundEntry ParseTagSound(JsonElement el)
        {
            var entry = new TagSoundEntry
            {
                ReferenceBlock = el.TryGetProperty("ReferenceBlock", out var rb) ? rb.GetString() : null,
            };

            if (el.TryGetProperty("Events", out var ev))
                entry.Events = ReadStringMap(ev);

            if (el.TryGetProperty("Overrides", out var ovs) && ovs.ValueKind == JsonValueKind.Array)
            {
                foreach (var ov in ovs.EnumerateArray())
                {
                    var o = new TagSoundOverride();
                    if (ov.TryGetProperty("Blocks", out var bs)) o.Blocks = ReadSet(bs);
                    if (ov.TryGetProperty("Events", out var es)) o.Events = ReadStringMap(es);
                    entry.Overrides.Add(o);
                }
            }

            if (el.TryGetProperty("ActionOverrides", out var aos) && aos.ValueKind == JsonValueKind.Array)
            {
                foreach (var ov in aos.EnumerateArray())
                {
                    var o = new TagSoundOverride();
                    if (ov.TryGetProperty("Blocks", out var bs)) o.Blocks = ReadSet(bs);
                    if (ov.TryGetProperty("Events", out var es)) o.Events = ReadStringMap(es);
                    entry.ActionOverrides.Add(o);
                }
            }

            return entry;
        }

        /// <summary>去掉 "minecraft:" 等命名空间前缀，让 JSON 里的裸 ID 可以直接匹配。</summary>
        private static string BareId(string id)
        {
            if (string.IsNullOrEmpty(id)) return id;
            int idx = id.IndexOf(':');
            return idx >= 0 ? id.Substring(idx + 1) : id;
        }
    }
}