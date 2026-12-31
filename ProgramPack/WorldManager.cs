// Designed & Programmed By Theseus_Xiusi
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Windows.Forms;

namespace MCDesktop
{
    /// <summary>一次方块变更（用于广播 layerChanged）。</summary>
    public sealed class BlockChange
    {
        public int X;
        public int Y;
        public string Id;
        public Dictionary<string, string> State;

        /// <summary>被替换掉的方块 id（原来是空气时为 null）。破坏时靠它知道碎的是什么。</summary>
        public string PreviousId;
        /// <summary>被替换掉方块的状态（门/床的朝向等）。</summary>
        public Dictionary<string, string> PreviousState;

        public BlockChange(int x, int y, string id, Dictionary<string, string> state = null)
        {
            X = x;
            Y = y;
            Id = id;
            State = state;
        }

        public object ToJson()
        {
            if (State == null || State.Count == 0)
                return new { x = X, y = Y, id = Id };
            return new { x = X, y = Y, id = Id, state = State };
        }
    }

    /// <summary>
    /// 世界状态与文件逻辑：持有 World / BlockRegistry / TextureCache / Hotbar / GlobalConfig，
    /// 负责世界初始化、原子写入、图层编辑与快捷栏读写。渲染与窗口交互通过事件通知 MainForm。
    /// </summary>
    public sealed class WorldManager : IDisposable
    {
        public const int BASE_TILE = 16;
        public const int DefaultWorldSize = 16;
        public const int DefaultWorldLayers = 5;
        public const string DefaultWorldName = "Default";

        private const string ConfigVersion = "b202611XX";

        private static readonly JsonSerializerOptions ReadOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            AllowTrailingCommas = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
        };

        private static readonly JsonSerializerOptions WriteOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            WriteIndented = true,
        };

        private static readonly Color DefaultTintStart = Color.FromArgb(0x7F, 0xB2, 0x38);
        private static readonly Color DefaultTintEnd = Color.FromArgb(0x31, 0x5C, 0x29);

        private readonly Control _host;
        private readonly string _root;
        private World _world;
        private BlockRegistry _registry;
        private TextureCache _textures;
        private AudioManager _audio;
        private readonly HotbarManager _hotbar = new HotbarManager();
        private GlobalConfigData _config;

        private string _hotbarWorldName;
        private bool _hotbarLoaded;

        private System.Windows.Forms.Timer _tempHotbarFileWatchTimer;
        private string _tempHotbarFileSnapshot;

        private readonly object _hotbarSaveLock = new object();
        private System.Threading.Thread _hotbarSaveWorkerThread;
        private bool _hotbarSaveWorkerStarted;
        private bool _hotbarSaveWorkerStop;
        private string _pendingHotbarJson;
        private string _pendingHotbarWorldName;
        private bool _hotbarSaveInFlight;
        private readonly AutoResetEvent _hotbarSaveSignal = new AutoResetEvent(false);

        private bool _disposed;

        private bool IsDisposed => _host == null || _host.IsDisposed;

        public WorldManager(string root, Control host)
        {
            _root = root;
            _host = host;
        }

        public string Root => _root;
        public World World => _world;
        public BlockRegistry Registry => _registry;
        public TextureCache Textures { get => _textures; internal set => _textures = value; }
        public AudioManager Audio => _audio;
        public HotbarManager Hotbar => _hotbar;
        public GlobalConfigData Config => _config;

        // ---------- 事件 ----------

        /// <summary>图层锁定/选中层发生变化（需要播放渐变）。</summary>
        public event Action LayerSelectionChanged;
        /// <summary>世界数据变化后需要重绘一帧。</summary>
        public event Action RenderRequested;
        /// <summary>世界整体重载完成（MainForm 需要重排布局、窗口状态）。</summary>
        public event Action WorldReloaded;
        /// <summary>图层方块被修改（layer, changes）。</summary>
        public event Action<int, List<BlockChange>> LayerChanged;
        /// <summary>配置文件（非图层）重载完成。</summary>
        public event Action ConfigReloaded;
        /// <summary>缩放变化。</summary>
        public event Action ZoomChanged;

        // ================= 加载 =================

        /// <summary>
        /// 从磁盘加载世界。读档失败时按顺序回退，而不是直接报错退出：
        ///   1. 选中的世界读不出来 → 改用 Default 世界（并写回 GlobalConfig）
        ///   2. Default 也读不出来（缺失/损坏）→ 备份损坏目录后新建一个 Default 世界
        /// 只有连新建都失败（磁盘不可写等）时才返回 false。
        /// </summary>
        public bool BeginLoad(out string error)
        {
            error = null;
            try
            {
                EnsureGlobalConfig();

                if (TryLoad(out string loadError))
                {
                    EnsureHotbar();
                    return true;
                }

                string selected = _config?.WorldSelected ?? DefaultWorldName;
                Logger.Warn("World", $"Load failed for '{selected}': {loadError}");

                if (!string.Equals(selected, DefaultWorldName, StringComparison.OrdinalIgnoreCase))
                {
                    Logger.Warn("World", $"Falling back to '{DefaultWorldName}'.");
                    if (SwitchSelectionAndLoad(DefaultWorldName, out string fallbackError))
                    {
                        EnsureHotbar();
                        return true;
                    }
                    Logger.Warn("World",
                        $"Fallback to '{DefaultWorldName}' failed: {fallbackError}");
                }

                Logger.Warn("World",
                    $"'{DefaultWorldName}' is unavailable; creating a fresh default world.");
                if (!RecreateDefaultWorld(out string createError))
                {
                    error = createError;
                    return false;
                }

                if (SwitchSelectionAndLoad(DefaultWorldName, out string retryError))
                {
                    EnsureHotbar();
                    return true;
                }

                error = retryError;
                return false;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                Logger.Error("World", "Load failed: " + ex.Message);
                return false;
            }
        }

        /// <summary>按 GlobalConfig 里选中的世界读盘。</summary>
        private bool TryLoad(out string error)
        {
            error = null;
            try
            {
                _world = WorldLoader.Load(_root);
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                Logger.Error("World", "Load failed: " + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// 把选中的世界换成 <paramref name="worldName"/> 并读盘；
        /// 读档失败时把 GlobalConfig 里的选择回滚，不留下指向坏世界的配置。
        /// </summary>
        private bool SwitchSelectionAndLoad(string worldName, out string error)
        {
            error = null;
            if (!File.Exists(ConfigPath(worldName)))
            {
                error = $"世界 '{worldName}' 的 Config.json 不存在";
                return false;
            }

            _config ??= CreateDefaultConfig();
            string previous = _config.WorldSelected;
            _config.WorldSelected = worldName;
            if (!AtomicWriteJson(Path.Combine(_root, "GlobalConfig.json"), _config))
            {
                error = "failed to write GlobalConfig.json";
                return false;
            }

            if (TryLoad(out error)) return true;

            _config.WorldSelected = previous;
            AtomicWriteJson(Path.Combine(_root, "GlobalConfig.json"), _config);
            return false;
        }

        /// <summary>
        /// 新建一个 Default 世界。若 WorldData/Default 已存在（损坏的那个），
        /// 先改名成 "Default(Damaged)" 备份走，避免建出来变成 "Default-"。
        /// </summary>
        private bool RecreateDefaultWorld(out string error)
        {
            error = null;
            string dir = WorldDirectory(DefaultWorldName);

            if (Directory.Exists(dir))
            {
                string backup = dir + "(Damaged)";
                int suffix = 1;
                while (Directory.Exists(backup))
                    backup = $"{dir}(Damaged_{suffix++})";

                try
                {
                    Directory.Move(dir, backup);
                    Logger.Warn("World",
                        $"Damaged '{DefaultWorldName}' moved to '{Path.GetFileName(backup)}'.");
                }
                catch (Exception ex)
                {
                    error = $"无法备份损坏的 Default 世界：{ex.Message}";
                    Logger.Error("World", error);
                    return false;
                }
            }

            string created = CreateNewWorld(DefaultWorldName);
            if (string.IsNullOrEmpty(created))
            {
                error = "无法创建 Default 世界";
                return false;
            }

            Logger.Info("World", $"Fresh default world '{created}' created.");
            return true;
        }

        // ================= 全局配置 =================

        private static GlobalConfigData CreateDefaultConfig()
        {
            return new GlobalConfigData
            {
                Version = ConfigVersion,
                WorldSelected = "Default",
                IsEditing = false,
                Settings = new GlobalSettings(),
                SmoothSettings = new SmoothSettingsData(),
            };
        }

        /// <summary>读取 GlobalConfig.json；缺失时创建，损坏时备份后重建。</summary>
        public void EnsureGlobalConfig()
        {
            string path = Path.Combine(_root, "GlobalConfig.json");

            if (!File.Exists(path))
            {
                _config = CreateDefaultConfig();
                AtomicWriteJson(path, _config);
                Logger.Info("Config", "GlobalConfig.json not found; created defaults.");
                return;
            }

            try
            {
                string json = ReadSharedText(path);
                _config = JsonSerializer.Deserialize<GlobalConfigData>(json, ReadOptions)
                          ?? CreateDefaultConfig();
            }
            catch (JsonException)
            {
                string backup = Path.Combine(_root, "GlobalConfig.bak");
                try
                {
                    if (File.Exists(backup)) File.Delete(backup);
                    File.Move(path, backup);
                }
                catch (Exception ex)
                {
                    Logger.Error("Config", "Failed to back up damaged config: " + ex.Message);
                }

                _config = CreateDefaultConfig();
                AtomicWriteJson(path, _config);
                Logger.Warn("Config", "GlobalConfig.json was damaged; recreated defaults.");
                return;
            }

            NormalizeConfig();
        }

        private void NormalizeConfig()
        {
            _config ??= CreateDefaultConfig();
            if (string.IsNullOrWhiteSpace(_config.Version))
                _config.Version = ConfigVersion;
            _config.Settings ??= new GlobalSettings();
            _config.SmoothSettings = WorldLoader.NormalizeSmoothSettings(_config.SmoothSettings);

            GlobalSettings settings = _config.Settings;
            if (!IsHexColor(settings.TintGradientStartColor))
                settings.TintGradientStartColor = "#7FB238";
            if (!IsHexColor(settings.TintGradientEndColor))
                settings.TintGradientEndColor = "#315C29";
            settings.TintGradientStartAlpha = Math.Clamp(settings.TintGradientStartAlpha, 0, 255);
            settings.TintGradientEndAlpha = Math.Clamp(settings.TintGradientEndAlpha, 0, 255);
            settings.ParticleQuality = Math.Clamp(settings.ParticleQuality, 1, 3);
            settings.TintMode = NormalizeTintMode(settings.TintMode);
            settings.UiScale = WorldLoader.NormalizeUiScale(settings.UiScale);
            string editMaterial = LayerLockForm.NormalizeEditButtonMaterial(settings.EditButtonMaterial);
            settings.EditButtonMaterial = editMaterial ?? LayerLockForm.DefaultEditButtonMaterial;
            if (LayerLockForm.IsEditButtonPositionUnset(
                    settings.EditButtonX, settings.EditButtonY))
            {
                settings.EditButtonX = -1f;
                settings.EditButtonY = -1f;
            }
        }

        private static bool IsHexColor(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return false;
            string text = value.Trim().TrimStart('#');
            if (text.Length != 6) return false;
            return int.TryParse(text, NumberStyles.HexNumber,
                CultureInfo.InvariantCulture, out _);
        }

        private static string NormalizeTintMode(string mode)
        {
            if (string.Equals(mode, "SystemTheme", StringComparison.OrdinalIgnoreCase))
                return "SystemTheme";
            if (string.Equals(mode, "CustomGradient", StringComparison.OrdinalIgnoreCase))
                return "CustomGradient";
            if (string.Equals(mode, "None", StringComparison.OrdinalIgnoreCase))
                return "None";
            return "Biome";
        }

        /// <summary>把内存中的 World 状态回写到 GlobalConfig 模型（不落盘）。</summary>
        public void MirrorWorldToConfig()
        {
            if (_world == null) return;
            _config ??= CreateDefaultConfig();

            _config.WorldSelected = _world.Name;
            _config.IsEditing = _world.IsEditing;

            GlobalSettings settings = _config.Settings ??= new GlobalSettings();
            settings.IsAlwaysOnTop = _world.IsAlwaysOnTop;
            settings.IsAllowTranslucent = _world.IsAllowTranslucent;
            settings.IsAllowSmooth = _world.IsAllowSmooth;
            settings.IsAllowAnimation = _world.IsAllowAnimation;
            settings.IsAllowParticles = _world.IsAllowParticles;
            settings.ParticleQuality = Math.Clamp(_world.ParticleQuality, 1, 3);
            settings.IsAllowTint = _world.IsAllowTint;
            settings.TintMode = NormalizeTintMode(_world.TintMode);
            settings.TintGradientStartColor = ToHex(_world.TintGradientStart);
            settings.TintGradientEndColor = ToHex(_world.TintGradientEnd);
            settings.TintGradientStartAlpha = _world.TintGradientStart.A;
            settings.TintGradientEndAlpha = _world.TintGradientEnd.A;
            settings.IsXRayMode = _world.IsXRayMode;

            _config.SmoothSettings = new SmoothSettingsData
            {
                ShadowWidth = _world.ShadowWidth,
                Softness = _world.Softness,
                CornerWeight = _world.CornerWeight,
                Opacity = _world.Opacity,
                ShadowPreset = _world.ShadowPreset,
                CustomAlphas = (int[])(_world.CustomAlphas ?? new[] { 10, 18, 25, 30 }).Clone(),
            };
        }

        private static string ToHex(Color color) =>
            $"#{color.R:X2}{color.G:X2}{color.B:X2}";

        /// <summary>把内存状态写回 GlobalConfig.json（原子写入）。</summary>
        public bool SaveGlobalConfig()
        {
            MirrorWorldToConfig();
            return AtomicWriteJson(Path.Combine(_root, "GlobalConfig.json"), _config);
        }

        // ================= 资源 =================

        /// <summary>
        /// minecraft 命名空间当前选中的纹理包名（与 TextureCache.GetPackSelection 规则一致：
        /// "minecraft" → "*" → "Default"）。材质包根的 Animated.json 按这个名字定位。
        /// </summary>
        private static string ResolveBlockTexturePack(Dictionary<string, string> selections)
        {
            if (selections != null)
            {
                if (selections.TryGetValue("minecraft", out string pack) &&
                    !string.IsNullOrWhiteSpace(pack))
                    return pack;
                if (selections.TryGetValue("*", out pack) && !string.IsNullOrWhiteSpace(pack))
                    return pack;
            }
            return "Default";
        }

        /// <summary>按当前世界配置创建/重建注册表、纹理缓存与音频管理器。</summary>
        public void EnsureResources(int tile)
        {
            if (_world == null) return;

            if (_registry == null)
            {
                string configPackDir = Path.Combine(
                    _world.RootPath, "Package", "ConfigPack", "minecraft");
                _registry = new BlockRegistry(configPackDir);
                Logger.Info("Layout", $"Registry loaded from '{configPackDir}': " +
                                      $"whole={_registry.Whole.Count}, normal={_registry.Normal.Count}, tags={_registry.Tag.Count}");
            }

            string texturePackRoot = Path.Combine(_world.RootPath, "Package", "TexturePack");
            _audio ??= new AudioManager(
                texturePackRoot, _world.NamespaceTextures, _world.NamespaceFallbacks, _registry,
                _config?.Settings?.UseBlockSounds ?? true);

            if (_textures == null)
            {
                _textures = new TextureCache(
                    texturePackRoot,
                    _world.NamespaceTextures,
                    _world.NamespaceFallbacks,
                    tile,
                    _world.Layers.Length,
                    _registry);
            }
            else if (_textures.TileSize != tile)
            {
                // 改缩放：只按新 tile 重缩放已解码的原图，不重新读盘（原实现会整个重建缓存）
                _textures.SetTileSize(tile);
            }
            else
            {
                // 同一个 tile（换坐标/换屏/纯布局变化）：贴图与连接贴图都不需要重做
                return;
            }

            // 材质包 Animated.json：字段级覆盖全局动画表。BlockRegistry 进程内只建一次，
            // 所以材质包切换/世界切换后在这里重载（PackConfig 变更 → ReleaseResources → 这里重建纹理）。
            _registry.ReloadAnimations(Path.Combine(texturePackRoot,
                ResolveBlockTexturePack(_world.NamespaceTextures)));

            ConnectorBootstrap.Run(
                Path.Combine(_world.RootPath, "Package", "ConfigPack", "minecraft"),
                _textures,
                _world.UseConnectedTextures);

            StructureBootstrap.Configure(
                _world,
                this,
                Path.Combine(_world.RootPath, "Package", "ConfigPack", "minecraft"));
        }

        /// <summary>释放纹理/音频（切换材质包或世界时调用，随后由 EnsureResources 重建）。</summary>
        public void ReleaseResources()
        {
            _textures?.Dispose();
            _textures = null;
            _audio?.Dispose();
            _audio = null;
        }

        // ================= 原子写入 =================

        /// <summary>
        /// 原子写入 JSON：先写同目录的 .tmp 文件并 flush 到磁盘，再整体替换目标文件，
        /// 避免 UI 读到半截内容。
        /// </summary>
        public static bool AtomicWriteJson<T>(string path, T value)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;

            string directory = Path.GetDirectoryName(path);
            if (string.IsNullOrEmpty(directory))
                directory = ".";

            string tempPath = Path.Combine(
                directory, ".tmp_" + Guid.NewGuid().ToString("N") + ".json");

            try
            {
                Directory.CreateDirectory(directory);

                string json = JsonSerializer.Serialize(value, WriteOptions);
                byte[] data = new UTF8Encoding(false).GetBytes(json);

                using (var stream = new FileStream(
                    tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(data, 0, data.Length);
                    stream.Flush(true);
                }

                ReplaceWithRetry(tempPath, path);
                return true;
            }
            catch (Exception ex)
            {
                Logger.Error("File", $"Atomic write failed for '{path}': {ex.Message}");
                return false;
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath))
                        File.Delete(tempPath);
                }
                catch (Exception)
                {
                    // 临时文件清理失败可忽略
                }
            }
        }

        private static void ReplaceWithRetry(string source, string destination, int retries = 3)
        {
            for (int i = 0; ; i++)
            {
                try
                {
                    File.Move(source, destination, true);
                    return;
                }
                catch (IOException) when (i < retries - 1)
                {
                    Thread.Sleep(50);
                }
                catch (UnauthorizedAccessException) when (i < retries - 1)
                {
                    Thread.Sleep(50);
                }
            }
        }

        private static string ReadSharedText(string path)
        {
            for (int i = 0; ; i++)
            {
                try
                {
                    using var stream = new FileStream(
                        path, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete);
                    using var reader = new StreamReader(stream, Encoding.UTF8);
                    return reader.ReadToEnd();
                }
                catch (IOException) when (i < 4)
                {
                    Thread.Sleep(50);
                }
            }
        }

        // ================= 世界文件 =================

        public string WorldDirectory(string worldName = null) =>
            Path.Combine(_root, "WorldData", worldName ?? _world?.Name ?? "Default");

        public string LayerPath(int z) => Path.Combine(WorldDirectory(), $"Layer_{z}.json");

        public string ConfigPath(string worldName = null) =>
            Path.Combine(WorldDirectory(worldName), "Config.json");

        /// <summary>按当前内存世界写出 Config.json。</summary>
        public bool SaveWorldConfig()
        {
            if (_world == null) return false;

            WorldConfigData data = ReadWorldConfigFile() ?? new WorldConfigData
            {
                Version = 0,
                WorldOriginModeX = 2,
                WorldOriginModeY = 2,
            };

            data.WorldName = _world.Name;
            data.WorldSize = new SizeData { X = _world.SizeX, Y = _world.SizeY };
            data.WorldOrigin = (int[])(_world.Origin ?? new[] { 0, 0 }).Clone();
            data.WorldOriginModeX = _world.OriginModeX;
            data.WorldOriginModeY = _world.OriginModeY;
            data.WorldZoom = _world.Zoom;
            data.WorldLayers = _world.Layers?.Length ?? _world.LayerCount;
            if (string.IsNullOrWhiteSpace(data.WorldType))
                data.WorldType = "Default";

            return AtomicWriteJson(ConfigPath(), data);
        }

        private WorldConfigData ReadWorldConfigFile(string worldName = null)
        {
            string path = ConfigPath(worldName);
            if (!File.Exists(path)) return null;

            try
            {
                return JsonSerializer.Deserialize<WorldConfigData>(
                    ReadSharedText(path), ReadOptions);
            }
            catch (Exception ex)
            {
                Logger.Warn("World", $"Failed to read '{path}': {ex.Message}");
                return null;
            }
        }

        /// <summary>写出指定图层。</summary>
        public bool SaveLayer(int z)
        {
            if (_world?.Layers == null || z < 0 || z >= _world.Layers.Length)
                return false;

            LayerData layer = _world.Layers[z];
            layer.LayerSize ??= new SizeData { X = _world.SizeX, Y = _world.SizeY };
            return AtomicWriteJson(LayerPath(z), layer);
        }

        /// <summary>完整保存：Config.json + 所有图层 + GlobalConfig.json + Hotbar.json。</summary>
        public bool SaveWorld()
        {
            if (_world == null) return false;

            bool ok = SaveWorldConfig();

            for (int z = 0; z < (_world.Layers?.Length ?? 0); z++)
                ok &= SaveLayer(z);

            ok &= SaveGlobalConfig();
            ok &= SaveHotbar();

            if (ok)
                Logger.Info("World", $"World '{_world.Name}' saved ({_world.Layers?.Length ?? 0} layers).");
            return ok;
        }

        public sealed class WorldInfo
        {
            public string Name;
            public float Zoom;
            public int SizeX;
            public int SizeY;
            public int Layers;
            public int[] Origin;
            public int OriginModeX;
            public int OriginModeY;
        }

        public IEnumerable<string> ListWorlds()
        {
            string dir = Path.Combine(_root, "WorldData");
            if (!Directory.Exists(dir))
                return Array.Empty<string>();

            return Directory.GetDirectories(dir)
                .Where(d => File.Exists(Path.Combine(d, "Config.json")))
                .Select(d => Path.GetFileName(d))
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }

        /// <summary>列出所有世界的几何/缩放信息，供 UI 免读文件地驱动编辑器控件。</summary>
        public List<WorldInfo> DescribeWorlds()
        {
            var result = new List<WorldInfo>();

            foreach (string name in ListWorlds())
            {
                WorldConfigData config = ReadWorldConfigFile(name);
                if (config == null) continue;

                float zoom = config.WorldZoom <= 0f
                    ? 1.0f
                    : Math.Clamp(config.WorldZoom, 0.25f, 8.0f);

                result.Add(new WorldInfo
                {
                    Name = name,
                    Zoom = zoom,
                    SizeX = config.WorldSize?.X ?? 0,
                    SizeY = config.WorldSize?.Y ?? 0,
                    Layers = config.WorldLayers > 0 ? config.WorldLayers : 1,
                    Origin = config.WorldOrigin ?? new[] { 0, 0 },
                    OriginModeX = config.WorldOriginModeX,
                    OriginModeY = config.WorldOriginModeY ?? 1,
                });
            }

            return result;
        }

        /// <summary>列出 Package/TexturePack 下可用的纹理包名称。</summary>
        public List<string> ListTexturePacks()
        {
            string dir = Path.Combine(_root, "Package", "TexturePack");
            if (!Directory.Exists(dir))
                return new List<string>();

            return Directory.GetDirectories(dir)
                .Select(Path.GetFileName)
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        // ================= 世界创建 =================

        private static bool IsValidWorldName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return false;
            if (name == "." || name == "..") return false;
            foreach (char c in "<>:\"/\\|?*")
            {
                if (name.IndexOf(c) >= 0) return false;
            }
            return true;
        }

        /// <summary>
        /// 创建新世界（重名自动追加 '-'），写 Config.json、各图层与默认 Hotbar。
        /// 返回实际使用的世界名；失败返回 null。
        /// </summary>
        public string CreateNewWorld(string name, int sizeX = DefaultWorldSize,
            int sizeY = DefaultWorldSize, int layers = DefaultWorldLayers)
        {
            if (!IsValidWorldName(name))
            {
                Logger.Warn("World", $"Invalid world name '{name}'.");
                return null;
            }
            if (sizeX < 1 || sizeY < 1 || layers < 1)
            {
                Logger.Warn("World", "World size/layers must be positive.");
                return null;
            }

            string finalName = name.Trim();
            while (Directory.Exists(WorldDirectory(finalName)))
                finalName += "-";

            string dir = WorldDirectory(finalName);
            try
            {
                Directory.CreateDirectory(dir);
            }
            catch (Exception ex)
            {
                Logger.Error("World", $"Failed to create '{dir}': {ex.Message}");
                return null;
            }

            var config = new WorldConfigData
            {
                Version = 0,
                WorldName = finalName,
                WorldSize = new SizeData { X = sizeX, Y = sizeY },
                WorldOrigin = new[] { 0, 0 },
                WorldOriginModeX = 2,
                WorldOriginModeY = 2,
                WorldZoom = 1.0f,
                WorldLayers = layers,
                WorldType = "Default",
            };

            AtomicWriteJson(ConfigPath(finalName), config);

            for (int z = 0; z < layers; z++)
            {
                var blocks = new BlockEntry[sizeX][];
                for (int x = 0; x < sizeX; x++)
                {
                    var column = new BlockEntry[sizeY];
                    for (int y = 0; y < sizeY; y++)
                    {
                        column[y] = new BlockEntry
                        {
                            Id = y == 0 ? "minecraft:grass_block" : "EMPTY",
                        };
                    }
                    blocks[x] = column;
                }

                var layer = new LayerData
                {
                    Version = 0,
                    LayerName = $"Layer_{z}",
                    LayerSize = new SizeData { X = sizeX, Y = sizeY },
                    Blocks = blocks,
                };
                AtomicWriteJson(Path.Combine(dir, $"Layer_{z}.json"), layer);
            }

            string hotbarPath = HotbarManager.GetHotbarPath(_root, finalName);
            if (!File.Exists(hotbarPath))
                AtomicWriteJson(hotbarPath, HotbarManager.CreateDefault());

            Logger.Info("World",
                $"World '{finalName}' created ({sizeX}x{sizeY}, {layers} layers).");
            return finalName;
        }

        // ================= 快捷栏 =================

        /// <summary>确保当前世界的 Hotbar.json 存在；损坏时备份并重建。</summary>
        public void EnsureHotbar()
        {
            if (_world == null || string.IsNullOrWhiteSpace(_world.Name)) return;
            EnsureHotbarFile(_world.Name);
        }

        private void EnsureHotbarFile(string worldName)
        {
            string path = HotbarManager.GetHotbarPath(_root, worldName);

            if (!File.Exists(path))
            {
                AtomicWriteJson(path, HotbarManager.CreateDefault());
                Logger.Info("Hotbar", $"Default Hotbar created for world '{worldName}'.");
                return;
            }

            try
            {
                string json = ReadSharedText(path);
                using var doc = JsonDocument.Parse(json);
            }
            catch (JsonException)
            {
                string damaged = Path.Combine(WorldDirectory(worldName), "Hotbar(Damaged)");
                string target = damaged + ".json";
                int suffix = 1;
                while (File.Exists(target))
                {
                    target = $"{damaged}_{suffix}.json";
                    suffix++;
                }

                try
                {
                    File.Move(path, target);
                    Logger.Warn("Hotbar",
                        $"Hotbar of world '{worldName}' was damaged, backed up to '{Path.GetFileName(target)}'.");
                }
                catch (Exception ex)
                {
                    Logger.Error("Hotbar",
                        $"Hotbar of world '{worldName}' is damaged but backup failed: {ex.Message}");
                    return;
                }

                AtomicWriteJson(path, HotbarManager.CreateDefault());
            }
            catch (Exception ex)
            {
                Logger.Warn("Hotbar", $"Failed to read Hotbar of world '{worldName}': {ex.Message}");
            }
        }

        /// <summary>创建/修复指定世界的 Hotbar.json。</summary>
        public bool CreateHotbar(string worldName = null)
        {
            string name = worldName ?? _world?.Name;
            if (string.IsNullOrWhiteSpace(name)) return false;
            EnsureHotbarFile(name);
            return File.Exists(HotbarManager.GetHotbarPath(_root, name));
        }

        public void LoadHotbar()
        {
            if (_world == null || string.IsNullOrWhiteSpace(_world.Name)) return;
            WaitForHotbarWriterIdle();
            _hotbar.Load(_root, _world.Name);
            SyncHotbarSnapshot();
        }

        /// <summary>
        /// 在调用线程序列化当前快捷栏，然后交给后台线程写盘；不阻塞 UI。
        /// 多次快速调用会合并为最新快照，后台写入完成后自动同步文件轮询快照。
        /// </summary>
        public bool QueueSaveHotbar()
        {
            if (_world == null || string.IsNullOrWhiteSpace(_world.Name))
                return false;

            string worldName = _world.Name;
            string json;
            try
            {
                json = _hotbar.SerializeForSave();
            }
            catch (Exception ex)
            {
                Logger.Warn("Hotbar", $"Failed to serialize hotbar: {ex.Message}");
                return false;
            }

            lock (_hotbarSaveLock)
            {
                if (_hotbarSaveWorkerStop)
                    return false;
                EnsureHotbarSaveWorkerLocked();
                _pendingHotbarJson = json;
                _pendingHotbarWorldName = worldName;
                _hotbarSaveInFlight = true;
                _hotbarSaveSignal.Set();
            }
            return true;
        }

        /// <summary>同步保存（退出/切换状态兜底），会等待并取消尚未写入的排队快照。</summary>
        public bool SaveHotbar()
        {
            if (_world == null || string.IsNullOrWhiteSpace(_world.Name))
                return false;

            string worldName = _world.Name;
            string json;
            try
            {
                json = _hotbar.SerializeForSave();
            }
            catch (Exception ex)
            {
                Logger.Warn("Hotbar", $"Failed to serialize hotbar: {ex.Message}");
                return false;
            }

            lock (_hotbarSaveLock)
            {
                _pendingHotbarJson = null;
                _pendingHotbarWorldName = null;
                DateTime deadline = DateTime.UtcNow.AddMilliseconds(2000);
                while (_hotbarSaveInFlight && DateTime.UtcNow < deadline)
                    Monitor.Wait(_hotbarSaveLock, 50);
            }

            bool ok = HotbarManager.WriteSerialized(_root, worldName, json);
            if (ok)
            {
                lock (_hotbarSaveLock)
                {
                    _tempHotbarFileSnapshot = json;
                }
            }
            return ok;
        }

        private void WaitForHotbarWriterIdle()
        {
            lock (_hotbarSaveLock)
            {
                DateTime deadline = DateTime.UtcNow.AddMilliseconds(1500);
                while ((_pendingHotbarJson != null || _hotbarSaveInFlight) &&
                       DateTime.UtcNow < deadline)
                {
                    Monitor.Wait(_hotbarSaveLock, 50);
                }
            }
        }

        private void EnsureHotbarSaveWorkerLocked()
        {
            if (_hotbarSaveWorkerStarted)
                return;

            _hotbarSaveWorkerStop = false;
            _hotbarSaveWorkerThread = new System.Threading.Thread(HotbarSaveWorkerLoop)
            {
                IsBackground = true,
                Name = "HotbarSaveWorker",
            };
            _hotbarSaveWorkerThread.Start();
            _hotbarSaveWorkerStarted = true;
        }

        private void HotbarSaveWorkerLoop()
        {
            while (true)
            {
                _hotbarSaveSignal.WaitOne();
                while (true)
                {
                    string json;
                    string worldName;
                    lock (_hotbarSaveLock)
                    {
                        if (_pendingHotbarJson == null)
                        {
                            _hotbarSaveInFlight = false;
                            Monitor.PulseAll(_hotbarSaveLock);
                            if (_hotbarSaveWorkerStop)
                                return;
                            break;
                        }

                        json = _pendingHotbarJson;
                        worldName = _pendingHotbarWorldName;
                        _pendingHotbarJson = null;
                        _pendingHotbarWorldName = null;
                    }

                    bool ok = false;
                    try
                    {
                        ok = HotbarManager.WriteSerialized(_root, worldName, json);
                    }
                    catch (Exception ex)
                    {
                        Logger.Warn("Hotbar", $"Background hotbar save failed: {ex.Message}");
                    }

                    lock (_hotbarSaveLock)
                    {
                        if (ok)
                            _tempHotbarFileSnapshot = json;

                        if (_pendingHotbarJson == null)
                        {
                            _hotbarSaveInFlight = false;
                            Monitor.PulseAll(_hotbarSaveLock);
                            if (_hotbarSaveWorkerStop)
                                return;
                            break;
                        }
                    }
                }
            }
        }

        /// <summary>把当前 Hotbar.json 内容记为已读快照，避免轮询把刚加载的数据当成外部改动。</summary>
        public void SyncHotbarSnapshot()
        {
            string text = ReadTempHotbarFileText();
            lock (_hotbarSaveLock)
            {
                if (_hotbarSaveInFlight || _pendingHotbarJson != null)
                    return;
                _tempHotbarFileSnapshot = text;
            }
        }

        /// <summary>
        /// 每个世界只加载一次快捷栏；世界切换（名称变化）时重新加载。
        /// </summary>
        public void EnsureHotbarLoaded()
        {
            if (_world == null) return;
            if (_hotbarLoaded &&
                string.Equals(_hotbarWorldName, _world.Name, StringComparison.Ordinal))
                return;

            EnsureHotbarFile(_world.Name);
            _hotbar.Load(_root, _world.Name);
            _hotbarWorldName = _world.Name;
            _hotbarLoaded = true;

            // ===== TEMP-BEGIN: UI 与渲染端快捷栏临时对接（轮询 Hotbar.json，后续改为 TCP 广播）=====
            SyncHotbarSnapshot();
            StartTempHotbarFileWatch();
            // ===== TEMP-END =====
        }

        /// <summary>
        /// 启动快捷栏文件轮询：UI 直接改写 Hotbar.json 后，渲染端在 250ms 内重新读取。
        /// </summary>
        public void StartTempHotbarFileWatch()
        {
            if (_tempHotbarFileWatchTimer != null)
                return;

            _tempHotbarFileWatchTimer = new System.Windows.Forms.Timer { Interval = 250 };
            _tempHotbarFileWatchTimer.Tick += (s, e) => PollTempHotbarFileChange();
            _tempHotbarFileWatchTimer.Start();
        }

        /// <summary>读取当前世界 Hotbar.json 的文本内容；文件缺失或读取失败时返回 null。</summary>
        public string ReadTempHotbarFileText()
        {
            if (_world == null || string.IsNullOrWhiteSpace(_world.Name))
                return null;

            try
            {
                string path = HotbarManager.GetHotbarPath(_root, _world.Name);
                if (!File.Exists(path))
                    return null;

                using var stream = new FileStream(
                    path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                if (stream.Length == 0)
                    return null;

                using var reader = new StreamReader(stream, Encoding.UTF8);
                return reader.ReadToEnd();
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>轮询比对文件内容，发现 UI 写入的新内容后重新加载。</summary>
        public void PollTempHotbarFileChange()
        {
            if (IsDisposed || _world == null || string.IsNullOrWhiteSpace(_world.Name))
                return;

            lock (_hotbarSaveLock)
            {
                if (_hotbarSaveInFlight || _pendingHotbarJson != null)
                    return;
            }

            string text = ReadTempHotbarFileText();
            if (text == null)
                return;

            lock (_hotbarSaveLock)
            {
                if (_hotbarSaveInFlight || _pendingHotbarJson != null)
                    return;
                if (string.Equals(text, _tempHotbarFileSnapshot, StringComparison.Ordinal))
                    return;
                _tempHotbarFileSnapshot = text;
            }

            int previousLayerSelected = _hotbar.Current?.LayerSelected ?? -1;
            _hotbar.Load(_root, _world.Name);
            Logger.Info("Hotbar",
                $"Hotbar file changed externally (TEMP poll), reloaded for world '{_world.Name}'.");

            if ((_hotbar.Current?.LayerSelected ?? -1) != previousLayerSelected)
                LayerSelectionChanged?.Invoke();

            RenderRequested?.Invoke();
        }

        // ================= 材质包配置 =================

        public PackConfigData GetPackConfig(string ns = "minecraft")
        {
            string path = Path.Combine(_root, "Package", "ConfigPack", ns, "PackConfig.json");
            try
            {
                if (!File.Exists(path))
                    return new PackConfigData { TextureSelected = "Default", FallbackTexture = "Default" };

                PackConfigData data = JsonSerializer.Deserialize<PackConfigData>(
                    ReadSharedText(path), ReadOptions);
                data ??= new PackConfigData();
                if (string.IsNullOrWhiteSpace(data.TextureSelected)) data.TextureSelected = "Default";
                if (string.IsNullOrWhiteSpace(data.FallbackTexture)) data.FallbackTexture = "Default";
                return data;
            }
            catch (Exception ex)
            {
                Logger.Warn("TexturePack", $"Failed to read '{path}': {ex.Message}");
                return new PackConfigData { TextureSelected = "Default", FallbackTexture = "Default" };
            }
        }

        public bool SetTexturePack(string ns, string textureSelected)
        {
            if (string.IsNullOrWhiteSpace(ns) || string.IsNullOrWhiteSpace(textureSelected))
                return false;

            PackConfigData existing = GetPackConfig(ns);
            var data = new PackConfigData
            {
                TextureSelected = textureSelected,
                FallbackTexture = existing.FallbackTexture,
            };

            string path = Path.Combine(_root, "Package", "ConfigPack", ns, "PackConfig.json");
            if (!AtomicWriteJson(path, data))
                return false;

            if (_world != null)
            {
                _world.NamespaceTextures[ns] = data.TextureSelected;
                _world.NamespaceFallbacks[ns] = data.FallbackTexture;
            }
            Logger.Info("TexturePack", $"Namespace '{ns}' now uses '{textureSelected}'.");
            return true;
        }

        // ================= 世界级操作 =================

        public bool ChangeWorld(string target)
        {
            if (string.IsNullOrWhiteSpace(target)) return false;
            if (!File.Exists(ConfigPath(target)))
            {
                Logger.Warn("World", $"World '{target}' is unavailable.");
                return false;
            }

            _config ??= CreateDefaultConfig();
            string previous = _config.WorldSelected;
            _config.WorldSelected = target;
            if (!AtomicWriteJson(Path.Combine(_root, "GlobalConfig.json"), _config))
                return false;

            if (ReloadWorld())
                return true;

            // 读档失败：回滚选择，否则下次启动又会选中这个坏世界
            _config.WorldSelected = previous;
            AtomicWriteJson(Path.Combine(_root, "GlobalConfig.json"), _config);
            Logger.Warn("World", $"Failed to load '{target}', kept '{previous}'.");
            return false;
        }

        public bool SetZoom(float zoom)
        {
            if (_world == null) return false;
            zoom = zoom <= 0f ? 1.0f : Math.Clamp(zoom, 0.25f, 8.0f);
            if (Math.Abs(zoom - _world.Zoom) < 0.0001f) return false;

            _world.Zoom = zoom;
            SaveWorldConfig();
            ZoomChanged?.Invoke();
            Logger.Info("Zoom", $"Zoom applied: {_world.Zoom}");
            return true;
        }

        public bool SetWorldOrigin(int[] origin, int modeX, int modeY)
        {
            if (_world == null) return false;
            if (origin == null || origin.Length != 2) return false;
            if (modeX < 0 || modeX > 2 || modeY < 0 || modeY > 2) return false;

            _world.Origin = origin;
            _world.OriginModeX = modeX;
            _world.OriginModeY = modeY;
            SaveWorldConfig();
            Logger.Info("WorldOrigin",
                $"Origin={origin[0]},{origin[1]} modes=({modeX},{modeY}).");
            return true;
        }

        public bool RenameWorld(string newName)
        {
            if (_world == null || !IsValidWorldName(newName)) return false;
            newName = newName.Trim();
            if (string.Equals(newName, _world.Name, StringComparison.Ordinal)) return false;

            string oldDir = WorldDirectory(_world.Name);
            string newDir = WorldDirectory(newName);
            if (Directory.Exists(newDir))
            {
                Logger.Warn("World", $"Cannot rename to '{newName}': directory exists.");
                return false;
            }

            try
            {
                Directory.Move(oldDir, newDir);
            }
            catch (Exception ex)
            {
                Logger.Error("World", $"Rename failed: {ex.Message}");
                return false;
            }

            // 目录已改名，后续写盘要落在新目录里
            _world.Name = newName;
            SaveWorldConfig();

            _config ??= CreateDefaultConfig();
            _config.WorldSelected = newName;
            SaveGlobalConfig();

            _hotbarLoaded = false;
            Logger.Info("World", $"World renamed to '{newName}'.");
            return true;
        }

        public bool AddLayer()
        {
            if (_world?.Layers == null || _world.Layers.Length == 0) return false;

            int layers = _world.Layers.Length + 1;

            var blocks = new BlockEntry[_world.SizeX][];
            for (int x = 0; x < _world.SizeX; x++)
            {
                var column = new BlockEntry[_world.SizeY];
                for (int y = 0; y < _world.SizeY; y++)
                    column[y] = new BlockEntry { Id = "EMPTY" };
                blocks[x] = column;
            }

            var newLayer = new LayerData
            {
                Version = 0,
                LayerName = $"Layer_{layers - 1}",
                LayerSize = new SizeData { X = _world.SizeX, Y = _world.SizeY },
                Blocks = blocks,
            };

            var all = new LayerData[layers];
            Array.Copy(_world.Layers, all, _world.Layers.Length);
            all[layers - 1] = newLayer;

            _world.Layers = all;
            _world.LayerCount = layers;

            AtomicWriteJson(LayerPath(layers - 1), newLayer);
            SaveWorldConfig();
            Logger.Info("World", $"Layer added: now {layers} layers.");
            return true;
        }

        public bool CopyLayer(int chosen, int target)
        {
            if (_world?.Layers == null) return false;
            if (chosen < 0 || chosen >= _world.Layers.Length) return false;
            if (target < 0 || target >= _world.Layers.Length) return false;
            if (chosen == target) return false;

            LayerData source = _world.Layers[chosen];
            if (source?.Blocks == null) return false;

            var copy = new BlockEntry[source.Blocks.Length][];
            for (int x = 0; x < source.Blocks.Length; x++)
            {
                BlockEntry[] column = source.Blocks[x];
                var clone = new BlockEntry[column.Length];
                for (int y = 0; y < column.Length; y++)
                {
                    BlockEntry entry = column[y];
                    clone[y] = entry == null
                        ? new BlockEntry { Id = "EMPTY" }
                        : new BlockEntry
                        {
                            Id = entry.Id,
                            State = entry.State == null
                                ? null
                                : new Dictionary<string, string>(entry.State),
                        };
                }
                copy[x] = clone;
            }

            _world.Layers[target] = new LayerData
            {
                Version = 0,
                LayerName = source.LayerName ?? $"Layer_{target}",
                LayerSize = new SizeData { X = _world.SizeX, Y = _world.SizeY },
                Blocks = copy,
            };

            SaveLayer(target);
            Logger.Info("World", $"Layer_{chosen} copied to Layer_{target}.");
            return true;
        }

        /// <summary>
        /// 直接采用一个已经在内存里的世界对象（供 IRenderHost.UpdateWorld 使用），
        /// 不重新读盘，只广播"世界已切换"。
        /// </summary>
        public void AdoptWorld(World world)
        {
            if (world == null) return;
            _world = world;
            _hotbarLoaded = false;
            WorldReloaded?.Invoke();
        }

        public bool ReloadWorld()
        {
            if (IsDisposed) return false;

            World newWorld;
            try
            {
                newWorld = WorldLoader.Load(_root);
            }
            catch (Exception ex)
            {
                Logger.Error("Reload", "Load failed: " + ex.Message);
                return false;
            }

            bool texturePacksChanged =
                !PackMapsEqual(newWorld.NamespaceTextures, _world.NamespaceTextures) ||
                !PackMapsEqual(newWorld.NamespaceFallbacks, _world.NamespaceFallbacks);
            if (texturePacksChanged)
                ReleaseResources();

            _world = newWorld;
            _hotbarLoaded = false;

            // MainForm 负责布局、窗口状态与渐变复位
            WorldReloaded?.Invoke();
            return true;
        }

        /// <summary>
        /// 只重读 GlobalConfig + Config.json，图层数据保持内存原样（用于世界改名/设置同步）。
        /// </summary>
        public bool ReloadConfigKeepLayers()
        {
            if (_world == null) return false;

            World cfg;
            try
            {
                cfg = WorldLoader.LoadConfigOnly(_root);
            }
            catch (Exception ex)
            {
                Logger.Error("Rename", "Load config failed: " + ex.Message);
                return ReloadWorld();
            }

            if (cfg.LayerCount != _world.Layers.Length ||
                cfg.SizeX != _world.SizeX ||
                cfg.SizeY != _world.SizeY)
            {
                Logger.Warn("Rename", "Size/layer mismatch, falling back to full reload.");
                return ReloadWorld();
            }

            _world.Name = cfg.Name;
            _world.Zoom = cfg.Zoom;
            _world.Origin = cfg.Origin;
            _world.OriginModeX = cfg.OriginModeX;
            _world.OriginModeY = cfg.OriginModeY;
            _world.IsAlwaysOnTop = cfg.IsAlwaysOnTop;
            _world.IsAllowTranslucent = cfg.IsAllowTranslucent;
            _world.IsAllowSmooth = cfg.IsAllowSmooth;
            _world.IsAllowAnimation = cfg.IsAllowAnimation;
            _world.IsAllowParticles = cfg.IsAllowParticles;
            _world.ParticleQuality = cfg.ParticleQuality;
            _world.IsAllowTint = cfg.IsAllowTint;
            _world.TintMode = cfg.TintMode;
            _world.TintGradientStart = cfg.TintGradientStart;
            _world.TintGradientEnd = cfg.TintGradientEnd;
            _world.ShadowWidth = cfg.ShadowWidth;
            _world.Softness = cfg.Softness;
            _world.CornerWeight = cfg.CornerWeight;
            _world.Opacity = cfg.Opacity;
            _world.IsEditing = cfg.IsEditing;
            _world.LayerCount = cfg.LayerCount;

            bool texturePacksChanged =
                !PackMapsEqual(_world.NamespaceTextures, cfg.NamespaceTextures) ||
                !PackMapsEqual(_world.NamespaceFallbacks, cfg.NamespaceFallbacks);
            if (texturePacksChanged)
                ReleaseResources();

            _world.NamespaceTextures = cfg.NamespaceTextures;
            _world.NamespaceFallbacks = cfg.NamespaceFallbacks;

            ConfigReloaded?.Invoke();
            Logger.Info("Rename", $"Config reloaded for '{_world.Name}', layers preserved.");
            return true;
        }

        private static bool PackMapsEqual(
            Dictionary<string, string> first, Dictionary<string, string> second)
        {
            if (ReferenceEquals(first, second)) return true;
            if (first == null || second == null || first.Count != second.Count)
                return false;

            foreach (var pair in first)
            {
                if (!second.TryGetValue(pair.Key, out string value) ||
                    !string.Equals(pair.Value, value, StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            return true;
        }

        // ================= 方块编辑 =================

        private static string BareId(string id)
        {
            if (string.IsNullOrEmpty(id)) return "";
            int colon = id.IndexOf(':');
            return colon >= 0 ? id.Substring(colon + 1) : id;
        }

        private static bool IsAirEntry(BlockEntry entry) =>
            entry == null || string.IsNullOrEmpty(entry.Id) || entry.Id == "EMPTY";

        private static bool IsDoorId(string id)
        {
            if (string.IsNullOrEmpty(id)) return false;
            return BareId(id).EndsWith("_door", StringComparison.Ordinal);
        }

        private static bool IsBedId(string id)
        {
            if (string.IsNullOrEmpty(id)) return false;
            string bare = BareId(id);
            return bare == "bed" || bare.EndsWith("_bed", StringComparison.Ordinal);
        }

        private static int BedPartnerX(int x, Dictionary<string, string> state)
        {
            string facing = GetState(state, "facing", "north").ToLowerInvariant();
            string part = GetState(state, "part", "foot").ToLowerInvariant();
            if (part != "head" && part != "foot") return -1;

            if (facing == "east") return part == "head" ? x + 1 : x - 1;
            if (facing == "west") return part == "head" ? x - 1 : x + 1;
            return -1;
        }

        private static string GetState(Dictionary<string, string> state, string key, string fallback)
        {
            if (state == null) return fallback;
            return state.TryGetValue(key, out string value) && !string.IsNullOrEmpty(value)
                ? value
                : fallback;
        }

        private BlockEntry GetBlock(int z, int x, int y)
        {
            if (_world?.Layers == null || z < 0 || z >= _world.Layers.Length) return null;
            LayerData layer = _world.Layers[z];
            if (layer?.Blocks == null || x < 0 || x >= layer.Blocks.Length) return null;
            BlockEntry[] column = layer.Blocks[x];
            if (column == null || y < 0 || y >= column.Length) return null;
            return column[y];
        }

        private bool SetCell(int z, int x, int y, BlockEntry entry)
        {
            if (_world?.Layers == null || z < 0 || z >= _world.Layers.Length) return false;
            LayerData layer = _world.Layers[z];
            if (layer?.Blocks == null || x < 0 || x >= layer.Blocks.Length) return false;
            BlockEntry[] column = layer.Blocks[x];
            if (column == null || y < 0 || y >= column.Length) return false;

            column[y] = entry ?? new BlockEntry { Id = "EMPTY" };
            return true;
        }

        private static BlockEntry CreateEntry(string id, Dictionary<string, string> state)
        {
            return new BlockEntry
            {
                Id = string.IsNullOrWhiteSpace(id) ? "EMPTY" : id,
                State = state != null && state.Count > 0
                    ? new Dictionary<string, string>(state)
                    : null,
            };
        }

        private bool InBounds(int x, int y, int z)
        {
            return _world != null &&
                   x >= 0 && x < _world.SizeX &&
                   y >= 0 && y < _world.SizeY &&
                   z >= 0 && z < (_world.Layers?.Length ?? 0);
        }

        /// <summary>
        /// 在指定坐标写入方块（含门/床的占位格处理）。返回该层的变更列表；失败返回 null。
        /// </summary>
        public List<BlockChange> SetBlock(int x, int y, int z, string blockId,
            Dictionary<string, string> state = null, bool isForced = false)
        {
            if (!InBounds(x, y, z) || string.IsNullOrWhiteSpace(blockId))
                return null;

            var changes = new List<BlockChange>();
            BlockEntry current = GetBlock(z, x, y);
            string currentId = current?.Id ?? "EMPTY";

            if (IsDoorId(blockId))
            {
                if (y <= 0) return null;
                BlockEntry below = GetBlock(z, x, y - 1);
                if (IsAirEntry(below) || IsDoorId(below?.Id)) return null;
                if (!isForced && currentId != "EMPTY" && currentId != "(door)") return null;
                if (y + 1 >= _world.SizeY) return null;

                BlockEntry above = GetBlock(z, x, y + 1);
                string aboveId = above?.Id ?? "EMPTY";
                bool replaceSameDoor = IsDoorId(currentId) && aboveId == "(door)";
                if (aboveId != "EMPTY" && !replaceSameDoor) return null;

                ClearBedAt(z, x, y, current, changes);
                if (currentId == "(door)" && IsDoorId(GetBlock(z, x, y - 1)?.Id))
                {
                    RemoveCell(z, x, y - 1, changes);
                }

                SetCell(z, x, y, CreateEntry(blockId, state));
                SetCell(z, x, y + 1, CreateEntry("(door)", null));
                var hostChange = new BlockChange(x, y, blockId, state);
                if (!IsAirEntry(current))
                {
                    hostChange.PreviousId = currentId;
                    hostChange.PreviousState = current.State;
                }
                changes.Add(hostChange);
                var placeholderChange = new BlockChange(x, y + 1, "(door)");
                if (!IsAirEntry(above))
                {
                    placeholderChange.PreviousId = aboveId;
                    placeholderChange.PreviousState = above.State;
                }
                changes.Add(placeholderChange);
                return Commit(z, changes, $"door ({x},{y},{z}) -> '{blockId}'");
            }

            if (IsBedId(blockId))
            {
                string facing = GetState(state, "facing", "north").ToLowerInvariant();
                string part = GetState(state, "part", "foot").ToLowerInvariant();
                if (facing != "north" && facing != "south" &&
                    facing != "east" && facing != "west")
                    return null;
                if (part != "head" && part != "foot") return null;

                int partnerX = BedPartnerX(x, state);
                if (!isForced && currentId != "EMPTY" && currentId != "(bed)" &&
                    !IsBedId(currentId))
                    return null;

                if (partnerX >= 0)
                {
                    if (partnerX >= _world.SizeX) return null;

                    BlockEntry partner = GetBlock(z, partnerX, y);
                    string partnerId = partner?.Id ?? "EMPTY";
                    bool partnerPlaceholder = partnerId == "(bed)";
                    bool sameBed = IsBedId(currentId) &&
                                   BedPartnerX(x, current.State) == partnerX;
                    if (partnerId != "EMPTY" && !partnerPlaceholder && !sameBed)
                        return null;
                    if (partnerPlaceholder && !sameBed)
                    {
                        int baseX = FindBedBaseX(z, partnerX, y);
                        if (baseX >= 0 && baseX != x) return null;
                    }
                }

                ClearBedAt(z, x, y, current, changes);
                if (currentId == "(door)" && IsDoorId(GetBlock(z, x, y - 1)?.Id))
                {
                    RemoveCell(z, x, y - 1, changes);
                }

                SetCell(z, x, y, CreateEntry(blockId, state));
                var bedHostChange = new BlockChange(x, y, blockId, state);
                if (!IsAirEntry(current))
                {
                    bedHostChange.PreviousId = currentId;
                    bedHostChange.PreviousState = current.State;
                }
                changes.Add(bedHostChange);

                if (partnerX >= 0)
                {
                    BlockEntry partnerBefore = GetBlock(z, partnerX, y);
                    SetCell(z, partnerX, y, CreateEntry("(bed)", null));
                    var bedPartnerChange = new BlockChange(partnerX, y, "(bed)");
                    if (!IsAirEntry(partnerBefore))
                    {
                        bedPartnerChange.PreviousId = partnerBefore.Id;
                        bedPartnerChange.PreviousState = partnerBefore.State;
                    }
                    changes.Add(bedPartnerChange);
                }
                return Commit(z, changes, $"bed ({x},{y},{z}) -> '{blockId}'");
            }

            if (!isForced && currentId != "EMPTY") return null;

            ClearCompanionOfRemoved(z, x, y, current, changes);
            SetCell(z, x, y, CreateEntry(blockId, state));
            var blockChange = new BlockChange(x, y, blockId, state);
            if (!IsAirEntry(current))
            {
                blockChange.PreviousId = currentId;
                blockChange.PreviousState = current.State;
            }
            changes.Add(blockChange);
            return Commit(z, changes, $"block ({x},{y},{z}) -> '{blockId}'");
        }

        /// <summary>清掉指定格子上原有的床（占位格或本体+配对格）。</summary>
        private void ClearBedAt(int z, int x, int y, BlockEntry current, List<BlockChange> changes)
        {
            if (current == null) return;
            string currentId = current.Id ?? "EMPTY";

            if (currentId == "(bed)")
            {
                int baseX = FindBedBaseX(z, x, y);
                if (baseX >= 0)
                {
                    RemoveCell(z, baseX, y, changes);
                }
                return;
            }

            if (IsBedId(currentId))
            {
                int partnerX = BedPartnerX(x, current.State);
                if (partnerX >= 0 && partnerX < _world.SizeX &&
                    GetBlock(z, partnerX, y)?.Id == "(bed)")
                {
                    RemoveCell(z, partnerX, y, changes);
                }
            }
        }

        private int FindBedBaseX(int z, int placeholderX, int y)
        {
            foreach (int candidateX in new[] { placeholderX - 1, placeholderX + 1 })
            {
                if (candidateX < 0 || candidateX >= _world.SizeX) continue;
                BlockEntry entry = GetBlock(z, candidateX, y);
                if (entry == null || !IsBedId(entry.Id)) continue;
                if (BedPartnerX(candidateX, entry.State) == placeholderX)
                    return candidateX;
            }
            return -1;
        }

        /// <summary>
        /// 把某格清成空气，并让 <see cref="BlockChange"/> 带上被移除的方块——
        /// 破坏后的碎屑/音效要靠它知道碎的是什么（否则只能看到 "EMPTY"）。
        /// </summary>
        private BlockChange RemoveCell(int z, int x, int y, List<BlockChange> changes)
        {
            BlockEntry removed = GetBlock(z, x, y);
            SetCell(z, x, y, CreateEntry("EMPTY", null));

            var change = new BlockChange(x, y, "EMPTY")
            {
                PreviousId = removed?.Id,
                PreviousState = removed?.State,
            };
            changes.Add(change);
            return change;
        }

        /// <summary>方块被覆盖/移除时，清除它带来的门上半格或床配对格。</summary>
        private void ClearCompanionOfRemoved(int z, int x, int y, BlockEntry current,
            List<BlockChange> changes)
        {
            if (current == null) return;
            string currentId = current.Id ?? "EMPTY";

            if (currentId == "(door)")
            {
                if (y > 0 && IsDoorId(GetBlock(z, x, y - 1)?.Id))
                {
                    RemoveCell(z, x, y - 1, changes);
                }
                return;
            }

            if (IsDoorId(currentId) && y + 1 < _world.SizeY &&
                GetBlock(z, x, y + 1)?.Id == "(door)")
            {
                RemoveCell(z, x, y + 1, changes);
                return;
            }

            if (currentId == "(bed)")
            {
                int baseX = FindBedBaseX(z, x, y);
                if (baseX >= 0)
                {
                    RemoveCell(z, baseX, y, changes);
                }
                return;
            }

            if (IsBedId(currentId))
            {
                int partnerX = BedPartnerX(x, current.State);
                if (partnerX >= 0 && partnerX < _world.SizeX &&
                    GetBlock(z, partnerX, y)?.Id == "(bed)")
                {
                    RemoveCell(z, partnerX, y, changes);
                }
            }
        }

        /// <summary>在指定层放置方块（该层必须为空气）。</summary>
        public List<BlockChange> PlaceBlock(int x, int y, int z, string blockId,
            Dictionary<string, string> state = null)
        {
            if (!InBounds(x, y, z)) return null;
            if (!IsAirEntry(GetBlock(z, x, y))) return null;
            return SetBlock(x, y, z, blockId, state, false);
        }

        /// <summary>放置方块（z &lt; 0 时自底向上找第一个空气层）。</summary>
        public List<BlockChange> PlaceBlockAuto(int x, int y, string blockId,
            Dictionary<string, string> state = null)
        {
            if (_world?.Layers == null) return null;
            if (x < 0 || x >= _world.SizeX || y < 0 || y >= _world.SizeY) return null;

            for (int z = 0; z < _world.Layers.Length; z++)
            {
                if (IsAirEntry(GetBlock(z, x, y)))
                    return SetBlock(x, y, z, blockId, state, false);
            }
            return null;
        }

        /// <summary>在指定层破坏方块（含门/床配对清理）。</summary>
        public List<BlockChange> BreakBlock(int x, int y, int z)
        {
            if (!InBounds(x, y, z)) return null;
            BlockEntry current = GetBlock(z, x, y);
            if (IsAirEntry(current)) return null;

            var changes = new List<BlockChange>();
            ClearCompanionOfRemoved(z, x, y, current, changes);
            RemoveCell(z, x, y, changes);
            return Commit(z, changes, $"break ({x},{y},{z})");
        }

        /// <summary>破坏方块（z &lt; 0 时自顶向下找第一个非空气层）。</summary>
        public List<BlockChange> BreakBlockAuto(int x, int y)
        {
            if (_world?.Layers == null) return null;
            if (x < 0 || x >= _world.SizeX || y < 0 || y >= _world.SizeY) return null;

            for (int z = _world.Layers.Length - 1; z >= 0; z--)
            {
                if (!IsAirEntry(GetBlock(z, x, y)))
                    return BreakBlock(x, y, z);
            }
            return null;
        }

        /// <summary>
        /// 解析可编辑目标方块（调试棒用）：门/床占位格会解析到宿主格；
        /// lockedLayer &gt;= 0 时只看该层，否则自顶向下找第一个非空气方块。
        /// </summary>
        public bool TryResolveEntryAt(int x, int y, int lockedLayer,
            out int z, out int targetX, out int targetY, out BlockEntry entry)
        {
            z = -1;
            targetX = x;
            targetY = y;
            entry = null;
            if (_world?.Layers == null)
                return false;
            if (x < 0 || x >= _world.SizeX || y < 0 || y >= _world.SizeY)
                return false;

            if (lockedLayer >= 0)
                return TryResolveEntryInLayer(lockedLayer, x, y,
                    out z, out targetX, out targetY, out entry);

            for (int layer = _world.Layers.Length - 1; layer >= 0; layer--)
            {
                if (TryResolveEntryInLayer(layer, x, y,
                        out z, out targetX, out targetY, out entry))
                    return true;
            }
            return false;
        }

        private bool TryResolveEntryInLayer(int layer, int x, int y,
            out int z, out int targetX, out int targetY, out BlockEntry entry)
        {
            z = -1;
            targetX = x;
            targetY = y;
            entry = null;
            if (layer < 0 || _world?.Layers == null || layer >= _world.Layers.Length)
                return false;

            BlockEntry raw = GetBlock(layer, x, y);
            if (IsAirEntry(raw))
                return false;

            if (string.Equals(raw.Id, "(door)", StringComparison.OrdinalIgnoreCase) &&
                y > 0 && IsDoorId(GetBlock(layer, x, y - 1)?.Id))
            {
                BlockEntry host = GetBlock(layer, x, y - 1);
                if (host == null)
                    return false;
                z = layer;
                targetY = y - 1;
                entry = host;
                return true;
            }

            if (string.Equals(raw.Id, "(bed)", StringComparison.OrdinalIgnoreCase))
            {
                int baseX = FindBedBaseX(layer, x, y);
                if (baseX >= 0)
                {
                    BlockEntry baseEntry = GetBlock(layer, baseX, y);
                    if (baseEntry != null && IsBedId(baseEntry.Id))
                    {
                        z = layer;
                        targetX = baseX;
                        entry = baseEntry;
                        return true;
                    }
                }
            }

            z = layer;
            entry = raw;
            return true;
        }

        /// <summary>按 [x1,y1,z1,x2,y2,z2] 的范围批量填充，返回受影响的图层及其变更。</summary>
        public Dictionary<int, List<BlockChange>> FillBlocks(string blockId, int[] scope,
            Dictionary<string, string> state = null)
        {
            if (_world?.Layers == null || scope == null || scope.Length != 6)
                return null;
            if (string.IsNullOrWhiteSpace(blockId)) return null;

            int x1 = Math.Min(scope[0], scope[3]), x2 = Math.Max(scope[0], scope[3]);
            int y1 = Math.Min(scope[1], scope[4]), y2 = Math.Max(scope[1], scope[4]);
            int z1 = Math.Min(scope[2], scope[5]), z2 = Math.Max(scope[2], scope[5]);

            var result = new Dictionary<int, List<BlockChange>>();

            for (int z = Math.Max(0, z1); z <= Math.Min(_world.Layers.Length - 1, z2); z++)
            {
                var changes = new List<BlockChange>();
                for (int x = Math.Max(0, x1); x <= Math.Min(_world.SizeX - 1, x2); x++)
                {
                    for (int y = Math.Max(0, y1); y <= Math.Min(_world.SizeY - 1, y2); y++)
                    {
                        SetCell(z, x, y, CreateEntry(blockId, state));
                        changes.Add(new BlockChange(x, y, blockId, state));
                    }
                }

                if (changes.Count == 0) continue;
                _world.Layers[z].Version++;
                SaveLayer(z);
                result[z] = changes;
            }

            foreach (var pair in result)
                LayerChanged?.Invoke(pair.Key, pair.Value);

            return result;
        }

        private List<BlockChange> Commit(int z, List<BlockChange> changes, string description)
        {
            if (changes == null || changes.Count == 0) return changes;

            if (_world?.Layers != null && z >= 0 && z < _world.Layers.Length)
                _world.Layers[z].Version++;

            SaveLayer(z);
            LayerChanged?.Invoke(z, changes);
            Logger.Info("WorldEdit", $"Layer {z}: {description} ({changes.Count} cells).");
            return changes;
        }

        // ================= 清理 =================

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            _tempHotbarFileWatchTimer?.Stop();
            _tempHotbarFileWatchTimer?.Dispose();
            _tempHotbarFileWatchTimer = null;

            System.Threading.Thread worker = null;
            lock (_hotbarSaveLock)
            {
                if (_hotbarSaveWorkerStarted)
                {
                    DateTime deadline = DateTime.UtcNow.AddMilliseconds(1500);
                    while ((_pendingHotbarJson != null || _hotbarSaveInFlight) &&
                           DateTime.UtcNow < deadline)
                    {
                        Monitor.Wait(_hotbarSaveLock, 50);
                    }
                    _hotbarSaveWorkerStop = true;
                    _hotbarSaveSignal.Set();
                    worker = _hotbarSaveWorkerThread;
                }
            }

            if (worker != null && worker.IsAlive)
            {
                try { worker.Join(1000); } catch (Exception) { }
            }
            if (worker == null || !worker.IsAlive)
            {
                try { _hotbarSaveSignal.Dispose(); } catch (Exception) { }
            }
        }
    }
}
