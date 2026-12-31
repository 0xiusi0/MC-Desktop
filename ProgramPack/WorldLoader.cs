// Designed & Programmed By Theseus_Xiusi
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Text.Json;
using System.Threading;

namespace MCDesktop
{
    public class GlobalSettings
    {
        public bool IsAlwaysOnTop { get; set; }= true;
        public bool IsAllowTranslucent { get; set; } = false; 
        public bool IsAllowSmooth { get; set; } = false;
        public bool IsAllowAnimation { get; set; } = true;
        public bool IsAllowParticles { get; set; } = true;
        public int ParticleQuality { get; set; } = 2;
        public bool IsAllowTint { get; set; } = true;
        public string TintMode { get; set; } = "Biome";
        public string TintGradientStartColor { get; set; } = "#7FB238";
        public string TintGradientEndColor { get; set; } = "#315C29";
        public int TintGradientStartAlpha { get; set; } = 255;
        public int TintGradientEndAlpha { get; set; } = 255;
        public bool IsXRayMode { get; set; } = false;

        /// <summary>
        /// 是否使用 OpenGL 硬件加速渲染。修改后需要重启渲染端才会生效。
        /// </summary>
        public bool UseHardwareAcceleration { get; set; } = true;

        /// <summary>玻璃系（玻璃/染色玻璃/玻璃板）是否使用 _conn 的消边贴图。栅栏/墙不受此开关影响。</summary>
        public bool UseConnectedTextures { get; set; } = true;
        public bool UseLighting { get; set; } = true;
        public int LightZAttenuation { get; set; } = 2;
        public float LightMinBrightness { get; set; } = 0.05f;
        /// <summary>亮度衰减曲线指数：1 线性、越大越"聚光"。调小=整体更亮、光池更远。</summary>
        public float LightFalloff { get; set; } = 1.15f;
        /// <summary>天光强度 0..15：顶层之上那一层假想空气层的亮度（0 = 完全无天光）。</summary>
        public float SkyLightLevel { get; set; } = 15f;
        /// <summary>天光色温（乘算色，十六进制）。</summary>
        public string SkyLightColor { get; set; } = "#E1EBFF";
        /// <summary>方块光色温（乘算色，十六进制）。</summary>
        public string BlockLightColor { get; set; } = "#FFD2A0";

        /// <summary>
        /// 启动时是否自动把本进程的 Windows 显卡偏好设为“高性能”。
        /// 独显机器会因此把 OpenGL 上下文放到独显上；只有核显的机器由 Windows 自动落到核显。
        /// 设为 false 后渲染端不再改写注册表，完全由用户在 Windows 的“显示卡”设置里决定。
        /// </summary>
        public bool AutoSelectHighPerformanceGpu { get; set; } = true;

        /// <summary>
        /// UI 里选中的显卡名字（空 = 自动）。只在下次启动时用于校验/提示，
        /// Windows 的按应用显卡偏好本身只有"高性能/省电/由系统决定"三档。
        /// </summary>
        public string PreferredGpu { get; set; } = "";

        /// <summary>
        /// 世界投到哪块屏幕上（<see cref="System.Windows.Forms.Screen.DeviceName"/>，空 = 主屏）。
        /// 找不到该设备时自动回退主屏。
        /// </summary>
        public string DisplayDevice { get; set; } = "";

        /// <summary>
        /// 连续渲染的帧率上限。0 表示不限制（跑满渲染循环的上限）。
        /// 只影响需要逐帧推进的画面（粒子/动画/图层渐变），静止画面本来就只做低频重推。
        /// </summary>
        public int FrameRateLimit { get; set; } = 60;

        /// <summary>
        /// 允许粒子飘出世界：窗口会按粒子的最坏活动范围向外扩一圈（世界外只有粒子，背景透明）。
        /// 关闭时窗口 = 世界，粒子被限制在世界内。GDI+ 后端不支持，恒按 false 处理。
        /// 修改后需要重启渲染端才会生效。
        /// </summary>
        public bool ParticleOverflow { get; set; } = true;

        /// <summary>
        /// 破坏/放置方块时播放音效。可在运行期热切换（setBlockSounds 指令），不需要重启。
        /// </summary>
        public bool UseBlockSounds { get; set; } = true;

        /// <summary>
        /// 编辑模式快捷栏悬浮窗跟随鼠标的刷新间隔（毫秒），支持运行期热切换。
        /// </summary>
        public int HotbarOverlayIntervalMs { get; set; } = 8;

        /// <summary>
        /// 物品栏/快捷栏等 UI 的缩放倍率（0.5~2.0，默认 1.0），支持运行时调整。
        /// </summary>
        public float UiScale { get; set; } = 1.0f;

        /// <summary>编辑模式开关按钮的材质名（对应 Texture/Items/{name}.png）。</summary>
        public string EditButtonMaterial { get; set; } = "diamond_pickaxe";

        /// <summary>
        /// 编辑按钮相对图层锁定控件栏左上角的逻辑坐标；(-1,-1) 表示使用默认位置。
        /// 控件栏位于世界右上角外侧，编辑按钮可拖到世界范围与控件栏范围内。
        /// </summary>
        public float EditButtonX { get; set; } = -1f;
        public float EditButtonY { get; set; } = -1f;
    }
public class World
{
    public string Name;
    public string RootPath;
    public Dictionary<string, string> NamespaceTextures = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> NamespaceFallbacks = new(StringComparer.OrdinalIgnoreCase);
    public bool IsEditing;            
    public bool IsAllowTranslucent;   
    public float Zoom;
    public int SizeX, SizeY;
    public int[] Origin;
    public int OriginModeX;
    public int OriginModeY;
    public bool IsAlwaysOnTop;
    public int LayerCount;
    public LayerData[] Layers;
    public bool IsAllowSmooth;     
    public bool IsAllowAnimation = true;
    public float ShadowWidth = 1.0f / 3.0f;
    public float Softness = 1.5f;
    public float CornerWeight = 0.5f;
    public float Opacity = 1.0f;
    public string ShadowPreset = "mc";
    public int[] CustomAlphas = new[] { 10, 18, 25, 30 };
    public int ParticleQuality = 2;
    public bool IsAllowParticles = true;
    public bool IsAllowTint = true;
    public string TintMode = "Biome";
    public Color TintGradientStart = Color.FromArgb(0x7F, 0xB2, 0x38);
    public Color TintGradientEnd = Color.FromArgb(0x31, 0x5C, 0x29);
    public bool IsXRayMode = false;
    /// <summary>当前进程是否使用 OpenGL 硬件加速（由 GlobalConfig 决定，运行期只读）。</summary>
    public bool UseHardwareAcceleration = true;
    /// <summary>玻璃系是否使用 _conn 消边贴图（栅栏/墙不受影响）。</summary>
    public bool UseConnectedTextures = true;
    public bool UseLighting = true;
    public int LightZAttenuation = 2;
    public float LightMinBrightness = 0.05f;
    /// <summary>亮度衰减曲线指数（来自 GlobalConfig.Settings.LightFalloff）。</summary>
    public float LightFalloff = 1.15f;
    /// <summary>天光强度 0..15（来自 GlobalConfig.Settings.SkyLightLevel）。</summary>
    public float SkyLightLevel = 15f;
    /// <summary>天光色温（乘算色）。</summary>
    public Color SkyLightTint = Color.FromArgb(0xE1, 0xEB, 0xFF);
    /// <summary>方块光色温（乘算色）。</summary>
    public Color BlockLightTint = Color.FromArgb(0xFF, 0xD2, 0xA0);
    }

    public class SmoothSettingsData
    {
        public float ShadowWidth { get; set; } = 1.0f / 3.0f;
        public float Softness { get; set; } = 1.5f;
        public float CornerWeight { get; set; } = 0.5f;
        public float Opacity { get; set; } = 1.0f;
        public string ShadowPreset { get; set; } = "mc";
        public int[] CustomAlphas { get; set; } = new[] { 10, 18, 25, 30 };
    }

    public class SizeData
    {
        public int X { get; set; }
        public int Y { get; set; }
    }

    public class LayerData
{
    public int Version { get; set; }
    public string LayerName { get; set; }
    public SizeData LayerSize { get; set; }
    public BlockEntry[][] Blocks { get; set; }  
}

    public class WorldConfigData
{
    public int Version { get; set; }
    public string WorldName { get; set; }
    public SizeData WorldSize { get; set; }
    public int[] WorldOrigin { get; set; }
    public int WorldOriginModeX { get; set; }
    public int? WorldOriginModeY { get; set; }
    public float WorldZoom { get; set; }
    public int WorldLayers { get; set; }          
    public string WorldType { get; set; }
}

    public class GlobalConfigData
{
    public string Version { get; set; }
    public string WorldSelected { get; set; }
    public GlobalSettings Settings { get; set; }
    public bool IsEditing { get; set; }           
    public SmoothSettingsData SmoothSettings { get; set; }
}

public class PackConfigData
{
    public string TextureSelected { get; set; }
    public string FallbackTexture { get; set; }
}

    public static class WorldLoader
    {
        /// <summary>UiScale 合法范围 0.5~2.0；NaN/无穷回退 1.0。</summary>
        public static float NormalizeUiScale(float value)
        {
            if (float.IsNaN(value) || float.IsInfinity(value))
                return 1.0f;
            return Math.Clamp(value, 0.5f, 2.0f);
        }
        static readonly JsonSerializerOptions Opts = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        };

        private static PackConfigData ReadPackConfig(string path)
        {
            if (!File.Exists(path))
                return null;
            return JsonSerializer.Deserialize<PackConfigData>(ReadShared(path), Opts)
                ?? new PackConfigData();
        }

        private static string GetConfigValue(string value, string defaultValue)
            => string.IsNullOrWhiteSpace(value) ? defaultValue : value;

        private static readonly Color DefaultTintGradientStart = Color.FromArgb(0x7F, 0xB2, 0x38);
        private static readonly Color DefaultTintGradientEnd = Color.FromArgb(0x31, 0x5C, 0x29);

        private static Color ParseTintColor(string value, Color fallback)
            => BlockRegistry.TryParseHexColor(value, out Color color) ? color : fallback;

        private static Color WithTintAlpha(Color color, int alpha)
            => Color.FromArgb(Math.Clamp(alpha, 0, 255), color.R, color.G, color.B);

        public static string NormalizeTintMode(string mode)
        {
            if (string.Equals(mode, "SystemTheme", StringComparison.OrdinalIgnoreCase))
                return "SystemTheme";
            if (string.Equals(mode, "CustomGradient", StringComparison.OrdinalIgnoreCase))
                return "CustomGradient";
            if (string.Equals(mode, "None", StringComparison.OrdinalIgnoreCase))
                return "None";
            return "Biome";
        }

        private static (Dictionary<string, string> Textures, Dictionary<string, string> Fallbacks)
            LoadPackConfigs(string root)
        {
            string configPackDir = Path.Combine(root, "Package", "ConfigPack");
            PackConfigData global = ReadPackConfig(Path.Combine(configPackDir, "PackConfig.json"))
                ?? new PackConfigData();
            string defaultTexture = GetConfigValue(global.TextureSelected, "Default");
            string defaultFallback = GetConfigValue(global.FallbackTexture, "Default");

            var namespaceTextures = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["*"] = defaultTexture
            };
            var namespaceFallbacks = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["*"] = defaultFallback
            };

            if (Directory.Exists(configPackDir))
            {
                foreach (string namespaceDir in Directory.GetDirectories(configPackDir))
                {
                    string localPath = Path.Combine(namespaceDir, "PackConfig.json");
                    PackConfigData local = ReadPackConfig(localPath);
                    if (local == null)
                        continue;

                    string namespaceName = Path.GetFileName(namespaceDir);
                    namespaceTextures[namespaceName] =
                        GetConfigValue(local.TextureSelected, defaultTexture);
                    namespaceFallbacks[namespaceName] =
                        GetConfigValue(local.FallbackTexture, defaultFallback);
                }
            }

            return (namespaceTextures, namespaceFallbacks);
        }

        /// <summary>从 startDir 逐级向上找 GlobalConfig.json，返回它所在的目录（找不到返回 null）。</summary>
        public static string FindRoot(string startDir, int maxUp = 6)
        {
            if (string.IsNullOrWhiteSpace(startDir)) return null;

            var dir = new DirectoryInfo(startDir);
            for (int i = 0; i <= maxUp && dir != null; i++)
            {
                if (File.Exists(Path.Combine(dir.FullName, "GlobalConfig.json")))
                    return dir.FullName;
                dir = dir.Parent;
            }
            return null;
        }

        public static SmoothSettingsData NormalizeSmoothSettings(SmoothSettingsData settings)
        {
            settings ??= new SmoothSettingsData();
            string shadowPreset = settings.ShadowPreset;
            if (shadowPreset != "mc" && shadowPreset != "moderate" &&
                shadowPreset != "heavy" && shadowPreset != "custom")
                shadowPreset = "mc";

            return new SmoothSettingsData
            {
                ShadowWidth = ClampSmoothSetting(settings.ShadowWidth, 1.0f / 3.0f, 0.1f, 0.5f),
                Softness = ClampSmoothSetting(settings.Softness, 1.5f, 1.0f, 3.0f),
                CornerWeight = ClampSmoothSetting(settings.CornerWeight, 0.5f, 0.0f, 1.0f),
                Opacity = ClampSmoothSetting(settings.Opacity, 1.0f, 0.0f, 2.0f),
                ShadowPreset = shadowPreset,
                CustomAlphas = NormalizeCustomAlphas(settings.CustomAlphas),
            };
        }

        private static int[] NormalizeCustomAlphas(int[] values)
        {
            if (values == null || values.Length != 4 ||
                values[0] < 0 || values[0] > 255 ||
                values[1] <= values[0] || values[1] > 255 ||
                values[2] <= values[1] || values[2] > 255 ||
                values[3] <= values[2] || values[3] > 255)
                return new[] { 10, 18, 25, 30 };
            return (int[])values.Clone();
        }

        private static float ClampSmoothSetting(float value, float fallback, float minimum, float maximum)
        {
            if (!float.IsFinite(value)) value = fallback;
            return Math.Clamp(value, minimum, maximum);
        }

        /// <summary>天光强度统一钳制到 0..15（15 = 满强度）。</summary>
        public static float ClampSkyLightLevel(float value)
        {
            if (!float.IsFinite(value)) return LightingEngine.MaxLevel;
            return Math.Clamp(value, 0f, LightingEngine.MaxLevel);
        }
        
        public static World Load(string startDir)
        {
            string root = FindRoot(startDir);
            if (root == null)
                throw new FileNotFoundException(
                    $"从 {startDir} 向上 6 层都没找到 GlobalConfig.json");

            var gc = JsonSerializer.Deserialize<GlobalConfigData>(
                ReadShared(Path.Combine(root, "GlobalConfig.json")), Opts)
                ?? throw new Exception("GlobalConfig.json 解析为空");

            string selected = string.IsNullOrEmpty(gc.WorldSelected) ? "Default" : gc.WorldSelected;
            var packConfigs = LoadPackConfigs(root);
            string worldDir = Path.Combine(root, "WorldData", selected);
            bool isAlwaysOnTop = gc.Settings?.IsAlwaysOnTop ?? true;
            SmoothSettingsData smoothSettings = NormalizeSmoothSettings(gc.SmoothSettings);
            
            string cfgPath = Path.Combine(worldDir, "Config.json");
            if (!File.Exists(cfgPath))
                throw new FileNotFoundException($"世界 '{selected}' 的 Config.json 不存在", cfgPath);

            var wc = JsonSerializer.Deserialize<WorldConfigData>(ReadShared(cfgPath), Opts)
                     ?? throw new Exception("Config.json 解析为空");

            int layerCount = wc.WorldLayers > 0 ? wc.WorldLayers : 1;

            var world = new World
            {
                RootPath = root,
                Name = wc.WorldName,
                NamespaceTextures = packConfigs.Textures,
                NamespaceFallbacks = packConfigs.Fallbacks,
                IsEditing = gc.IsEditing,
                IsAllowTranslucent = gc.Settings?.IsAllowTranslucent ?? false,
                IsAllowSmooth = gc.Settings?.IsAllowSmooth ?? false,
                IsAllowAnimation = gc.Settings?.IsAllowAnimation ?? true,
                ShadowWidth = smoothSettings.ShadowWidth,
                Softness = smoothSettings.Softness,
                CornerWeight = smoothSettings.CornerWeight,
                Opacity = smoothSettings.Opacity,
                ShadowPreset = smoothSettings.ShadowPreset,
                CustomAlphas = smoothSettings.CustomAlphas,
                Zoom = (wc.WorldZoom <= 0f) ? 1.0f : Math.Clamp(wc.WorldZoom, 0.25f, 8.0f),
                SizeX = wc.WorldSize.X,
                SizeY = wc.WorldSize.Y,
                Origin = wc.WorldOrigin ?? new int[] { 0, 0 },
                OriginModeX = wc.WorldOriginModeX,
                OriginModeY = wc.WorldOriginModeY ?? 1,
                IsAlwaysOnTop = isAlwaysOnTop,
                Layers = new LayerData[layerCount],
                IsAllowParticles = gc.Settings?.IsAllowParticles ?? true,
                ParticleQuality = Math.Clamp(gc.Settings?.ParticleQuality ?? 2, 1, 3),
                IsAllowTint = gc.Settings?.IsAllowTint ?? true,
                TintMode = NormalizeTintMode(gc.Settings?.TintMode),
                TintGradientStart = WithTintAlpha(
                    ParseTintColor(gc.Settings?.TintGradientStartColor, DefaultTintGradientStart),
                    gc.Settings?.TintGradientStartAlpha ?? 255),
                TintGradientEnd = WithTintAlpha(
                    ParseTintColor(gc.Settings?.TintGradientEndColor, DefaultTintGradientEnd),
                    gc.Settings?.TintGradientEndAlpha ?? 255),
                IsXRayMode = gc.Settings?.IsXRayMode ?? false,
                UseHardwareAcceleration = gc.Settings?.UseHardwareAcceleration ?? true,
                UseConnectedTextures = gc.Settings?.UseConnectedTextures ?? true,
                UseLighting = gc.Settings?.UseLighting ?? true,
                LightZAttenuation = gc.Settings?.LightZAttenuation ?? 2,
                LightMinBrightness = gc.Settings?.LightMinBrightness ?? 0.05f,
                LightFalloff = gc.Settings?.LightFalloff ?? 1.15f,
                SkyLightLevel = ClampSkyLightLevel(gc.Settings?.SkyLightLevel ?? 15f),
                SkyLightTint = ParseTintColor(gc.Settings?.SkyLightColor,
                    Color.FromArgb(0xE1, 0xEB, 0xFF)),
                BlockLightTint = ParseTintColor(gc.Settings?.BlockLightColor,
                    Color.FromArgb(0xFF, 0xD2, 0xA0)),

            };

            for (int i = 0; i < layerCount; i++)
            {
                string p = Path.Combine(worldDir, $"Layer_{i}.json");
                if (!File.Exists(p))
                    throw new FileNotFoundException($"Layer_{i}.json 不存在", p);

                var layer = JsonSerializer.Deserialize<LayerData>(ReadShared(p), Opts)
                            ?? throw new Exception($"Layer_{i}.json 解析为空");

                Validate(layer, $"Layer_{i}", world.SizeX, world.SizeY);
                world.Layers[i] = layer;
            }

            return world;
        }

        public static float ReadWorldZoom(string root, string worldName)
        {
            string cfgPath = Path.Combine(root, "WorldData", worldName, "Config.json");
            if (!File.Exists(cfgPath)) return 1.0f;

            try
            {
                var wc = JsonSerializer.Deserialize<WorldConfigData>(ReadShared(cfgPath), Opts);
                float z = wc?.WorldZoom ?? 1.0f;
                return (z <= 0f) ? 1.0f : Math.Clamp(z, 0.25f, 8.0f);
            }
            catch
            {
                return 1.0f;
            }
        }

        /// <summary>
        /// 只读 GlobalConfig + Config.json，不读任何 Layer。用于世界改名——Layers 保持内存原样。
        /// 返回的 World.Layers 为 null，调用方不得访问。
        /// </summary>
        public static World LoadConfigOnly(string startDir)
        {
            string root = FindRoot(startDir);
            if (root == null)
                throw new FileNotFoundException($"从 {startDir} 向上找不到 GlobalConfig.json");

            var gc = JsonSerializer.Deserialize<GlobalConfigData>(
                ReadShared(Path.Combine(root, "GlobalConfig.json")), Opts)
                ?? throw new Exception("GlobalConfig.json 解析为空");

            string selected = string.IsNullOrEmpty(gc.WorldSelected) ? "Default" : gc.WorldSelected;
            var packConfigs = LoadPackConfigs(root);
            string cfgPath = Path.Combine(root, "WorldData", selected, "Config.json");
            if (!File.Exists(cfgPath))
                throw new FileNotFoundException($"世界 '{selected}' 的 Config.json 不存在", cfgPath);

            var wc = JsonSerializer.Deserialize<WorldConfigData>(ReadShared(cfgPath), Opts)
                    ?? throw new Exception("Config.json 解析为空");
            SmoothSettingsData smoothSettings = NormalizeSmoothSettings(gc.SmoothSettings);

            return new World
            {
                RootPath = root,
                Name = wc.WorldName,
                NamespaceTextures = packConfigs.Textures,
                NamespaceFallbacks = packConfigs.Fallbacks,
                IsEditing = gc.IsEditing,
                IsAllowTranslucent = gc.Settings?.IsAllowTranslucent ?? false,
                IsAllowSmooth = gc.Settings?.IsAllowSmooth ?? false,
                IsAllowAnimation = gc.Settings?.IsAllowAnimation ?? true,
                ShadowWidth = smoothSettings.ShadowWidth,
                Softness = smoothSettings.Softness,
                CornerWeight = smoothSettings.CornerWeight,
                Opacity = smoothSettings.Opacity,
                ShadowPreset = smoothSettings.ShadowPreset,
                CustomAlphas = smoothSettings.CustomAlphas,
                Zoom = (wc.WorldZoom <= 0f) ? 1.0f : Math.Clamp(wc.WorldZoom, 0.25f, 8.0f),
                SizeX = wc.WorldSize.X,
                SizeY = wc.WorldSize.Y,
                Origin = wc.WorldOrigin ?? new int[] { 0, 0 },
                OriginModeX = wc.WorldOriginModeX,
                OriginModeY = wc.WorldOriginModeY ?? 1,
                IsAlwaysOnTop = gc.Settings?.IsAlwaysOnTop ?? true,          
                IsAllowParticles = gc.Settings?.IsAllowParticles ?? true,
                ParticleQuality = Math.Clamp(gc.Settings?.ParticleQuality ?? 2, 1, 3),
                IsAllowTint = gc.Settings?.IsAllowTint ?? true,
                TintMode = NormalizeTintMode(gc.Settings?.TintMode),
                TintGradientStart = WithTintAlpha(
                    ParseTintColor(gc.Settings?.TintGradientStartColor, DefaultTintGradientStart),
                    gc.Settings?.TintGradientStartAlpha ?? 255),
                TintGradientEnd = WithTintAlpha(
                    ParseTintColor(gc.Settings?.TintGradientEndColor, DefaultTintGradientEnd),
                    gc.Settings?.TintGradientEndAlpha ?? 255),
                IsXRayMode = gc.Settings?.IsXRayMode ?? false,
                UseHardwareAcceleration = gc.Settings?.UseHardwareAcceleration ?? true,
                UseConnectedTextures = gc.Settings?.UseConnectedTextures ?? true,
                UseLighting = gc.Settings?.UseLighting ?? true,
                LightZAttenuation = gc.Settings?.LightZAttenuation ?? 2,
                LightMinBrightness = gc.Settings?.LightMinBrightness ?? 0.05f,
                LightFalloff = gc.Settings?.LightFalloff ?? 1.15f,
                SkyLightLevel = ClampSkyLightLevel(gc.Settings?.SkyLightLevel ?? 15f),
                SkyLightTint = ParseTintColor(gc.Settings?.SkyLightColor,
                    Color.FromArgb(0xE1, 0xEB, 0xFF)),
                BlockLightTint = ParseTintColor(gc.Settings?.BlockLightColor,
                    Color.FromArgb(0xFF, 0xD2, 0xA0)),
                LayerCount = wc.WorldLayers > 0 ? wc.WorldLayers : 1,       
                Layers = null,                                                
            };
        }


        public static bool ReadIsAlwaysOnTop(string root)
        {
            string path = Path.Combine(root, "GlobalConfig.json");
            if (!File.Exists(path)) return true;

            try
            {
                var gc = JsonSerializer.Deserialize<GlobalConfigData>(ReadShared(path), Opts);
                return gc?.Settings?.IsAlwaysOnTop ?? true;
            }
            catch
            {
                return true;   // 读失败时保持置顶，不崩
            }
        }
        static void Validate(LayerData layer, string name, int sx, int sy)
    {
        if (layer.Blocks == null)
            throw new Exception($"{name}.Blocks 为 null");
        if (layer.Blocks.Length != sx)
            throw new Exception($"{name}: Blocks 行数 {layer.Blocks.Length} != WorldSize.X {sx}");

        for (int x = 0; x < layer.Blocks.Length; x++)
        {
            var col = layer.Blocks[x];
            if (col == null || col.Length != sy)
                throw new Exception($"{name}: Blocks[{x}] 长度不是 {sy}");

            for (int y = 0; y < col.Length; y++)
            {
                if (col[y] == null)
                    throw new Exception($"{name}: Blocks[{x}][{y}] 为 null");
            }
        }
    }

        static string ReadShared(string path)
        {
            for (int i = 0; i < 5; i++)
            {
                try
                {
                    using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                                                  FileShare.ReadWrite | FileShare.Delete);
                    using var sr = new StreamReader(fs);
                    return sr.ReadToEnd();
                }
                catch (IOException) when (i < 4)
                {
                    Thread.Sleep(50);
                }
            }
            using var fs2 = new FileStream(path, FileMode.Open, FileAccess.Read,
                                           FileShare.ReadWrite | FileShare.Delete);
            using var sr2 = new StreamReader(fs2);
            return sr2.ReadToEnd();
        }
    }
}
