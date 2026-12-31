// Designed & Programmed By Theseus_Xiusi
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Text.Json;

namespace MCDesktop
{
    /// <summary>
    /// 启动时遍历 RenderRules.json 的 Connectors 段，补齐缺失的连接贴图缓存。
    /// 只认五个 Kind，其它值记 Warn 跳过；楼梯、展示架记 Info 跳过。
    /// </summary>
    public static class ConnectorBootstrap
    {
        public static void Run(string configPackDir, TextureCache textures, bool useConnectedTextures = true)
        {
            if (textures == null) return;

            string rulesPath = Path.Combine(configPackDir, "RenderRules.json");
            if (!File.Exists(rulesPath))
            {
                Logger.Info("ConnBootstrap", $"未找到 {rulesPath}，跳过连接贴图补齐");
                return;
            }

            var stopwatch = Stopwatch.StartNew();
            int processed = 0;
            int skipped = 0;
            bool loggedSwitch = false;
            var generatedKinds = new HashSet<ConnectorKind>();

            try
            {
                if (!loggedSwitch)
                {
                    Logger.Info("ConnBootstrap", $"UseConnectedTextures={useConnectedTextures}（关闭时跳过玻璃/染色玻璃/玻璃板，栅栏/墙照常）");
                    loggedSwitch = true;
                }
                ConnectorTextureCache.ClearTextureHandles();
                ConnectorTextureCache.Initialize(textures.CurrentBlocksRoot);

                using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(rulesPath));
                if (!doc.RootElement.TryGetProperty("Connectors", out JsonElement connectors)
                    || connectors.ValueKind != JsonValueKind.Object)
                {
                    Logger.Info("ConnBootstrap", "RenderRules.json 未配置 Connectors 段，跳过");
                    return;
                }

                foreach (JsonProperty entry in connectors.EnumerateObject())
                {
                    string blockId = entry.Name;

                    if (IsOutOfScope(blockId))
                    {
                        Logger.Info("ConnBootstrap", $"{blockId} 属于楼梯/展示架，不进入连接生成器，跳过");
                        skipped++;
                        continue;
                    }

                    if (entry.Value.ValueKind != JsonValueKind.Object
                        || !entry.Value.TryGetProperty("Kind", out JsonElement kindElement)
                        || kindElement.ValueKind != JsonValueKind.String)
                    {
                        Logger.Warn("ConnBootstrap", $"{blockId} 缺少 Kind 字段，跳过");
                        skipped++;
                        continue;
                    }

                    string kindText = kindElement.GetString();
                    if (!TryParseKind(kindText, out ConnectorKind kind))
                    {
                        Logger.Warn("ConnBootstrap", $"{blockId} 的 Kind='{kindText}' 不是 Glass/StainedGlass/GlassPane/Fence/Wall，跳过");
                        skipped++;
                        continue;
                    }

                    if (!useConnectedTextures
                        && (kind == ConnectorKind.Glass
                            || kind == ConnectorKind.StainedGlass
                            || kind == ConnectorKind.GlassPane))
                    {
                        Logger.Info("ConnBootstrap", $"{blockId}（{kind}）因 UseConnectedTextures=false 跳过生成");
                        skipped++;
                        continue;
                    }

                    string baseTextureId = blockId;
                    if (!textures.HasTexture(baseTextureId) && kind == ConnectorKind.GlassPane)
                    {
                        // 玻璃板没有正面贴图，俯视 2D 用 *_pane_top 剖面；缓存键仍用方块 id
                        int sep = blockId.IndexOf(':');
                        string ns = sep > 0 ? blockId.Substring(0, sep) : "minecraft";
                        string bare = sep > 0 ? blockId.Substring(sep + 1) : blockId;
                        string topId = ns + ":" + bare + "_top";
                        if (textures.HasTexture(topId)) baseTextureId = topId;
                    }

                    if (!textures.HasTexture(baseTextureId))
                    {
                        Logger.Info("ConnBootstrap", $"{blockId} 纹理缺失，跳过（渲染层回退原图）");
                        skipped++;
                        continue;
                    }

                    // 用未缩放的原始贴图生成：结果与当前缩放无关，
                    // 一份连接贴图缓存就能覆盖所有缩放级别（否则每次改缩放都要全量重生成）
                    Bitmap baseTex = textures.GetOriginalBitmap(baseTextureId);
                    if (baseTex == null)
                    {
                        Logger.Info("ConnBootstrap", $"{blockId} 纹理无法加载，跳过");
                        skipped++;
                        continue;
                    }

                    string configHash = ConnectorTextureCache.HashText(entry.Value.GetRawText());
                    ConnectorTextureCache.Ensure(blockId, kind, baseTex, configHash);
                    generatedKinds.Add(kind);
                    processed++;
                }
            }
            catch (Exception ex)
            {
                Logger.Warn("ConnBootstrap", $"连接贴图补齐失败：{ex.GetType().Name} {ex.Message}");
            }
            finally
            {
                stopwatch.Stop();
                string kindList = generatedKinds.Count == 0
                    ? "<无>"
                    : string.Join(",", generatedKinds);
                Logger.Info("ConnBootstrap",
                    $"连接贴图补齐结束：处理 {processed} 个、跳过 {skipped} 个，耗时 {stopwatch.ElapsedMilliseconds} ms" +
                    $"（generator v{ConnectorTextureGenerator.GeneratorVersion}，UseConnectedTextures={useConnectedTextures}，" +
                    $"生成种类 {kindList}）");
            }
        }

        private static bool TryParseKind(string text, out ConnectorKind kind)
        {
            kind = default;
            if (string.IsNullOrWhiteSpace(text)) return false;
            return Enum.TryParse(text.Trim(), true, out kind) && Enum.IsDefined(typeof(ConnectorKind), kind);
        }

        private static bool IsOutOfScope(string blockId) =>
            blockId.IndexOf("_stairs", StringComparison.OrdinalIgnoreCase) >= 0
            || blockId.IndexOf("stairs", StringComparison.OrdinalIgnoreCase) >= 0
            || blockId.IndexOf("shelf", StringComparison.OrdinalIgnoreCase) >= 0
            || blockId.IndexOf("showcase", StringComparison.OrdinalIgnoreCase) >= 0;
    }
}
