// Designed & Programmed By Theseus_Xiusi
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MCDesktop
{
    /// <summary>
    /// 连接贴图缓存：落盘到 {当前贴图包}/assets/minecraft/Texture/Blocks/_conn/{blockId}/{stateName}.png，
    /// 每 blockId 一份 meta.json（sourceHash / generatorVersion / configHash），
    /// 三者任一不符即清目录重生成。不碰 GL / GDI。
    /// </summary>
    public static class ConnectorTextureCache
    {
        private static string _blocksRoot;

        /// <summary>由 ConnectorBootstrap 注入当前贴图包的 Blocks 目录（TextureCache.CurrentBlocksRoot）。</summary>
        public static void Initialize(string blocksRoot)
        {
            _blocksRoot = blocksRoot;
        }

        private static string CacheRoot
        {
            get
            {
                if (string.IsNullOrEmpty(_blocksRoot))
                    throw new InvalidOperationException("ConnectorTextureCache 未初始化");
                return Path.Combine(_blocksRoot, "_conn");
            }
        }

        private static string DirFor(string blockId) => Path.Combine(CacheRoot, Sanitize(blockId));
        private static string MetaPath(string blockId) => Path.Combine(DirFor(blockId), "meta.json");
        private static string PngPath(string blockId, string stateName) =>
            Path.Combine(DirFor(blockId), stateName + ".png");

        /// <summary>命中缓存直接跳过；否则全量生成并落盘。</summary>
        public static void Ensure(string blockId, ConnectorKind kind, Bitmap baseTex, string configHash = null)
        {
            if (string.IsNullOrEmpty(blockId) || baseTex == null) return;

            string dir = DirFor(blockId);
            string sourceHash = HashBitmap(baseTex);
            string cfgHash = configHash ?? string.Empty;

            var existing = ReadMeta(blockId);
            if (existing != null
                && existing.sourceHash == sourceHash
                && existing.generatorVersion == ConnectorTextureGenerator.GeneratorVersion
                && (existing.configHash ?? string.Empty) == cfgHash
                && AllStatesPresent(dir, kind))
            {
                Logger.Info("ConnCache", $"缓存命中 {blockId}（{kind}）");
                return;
            }

            if (Directory.Exists(dir))
            {
                try { Directory.Delete(dir, true); }
                catch (Exception ex) { Logger.Warn("ConnCache", $"清理缓存目录失败 {blockId}：{ex.Message}"); }
                ClearTextureHandles();
            }
            Directory.CreateDirectory(dir);

            var states = ConnectorStateSet.StateNames(kind);
            int written = 0;
            var genWatch = new System.Diagnostics.Stopwatch();
            var writeWatch = new System.Diagnostics.Stopwatch();
            foreach (string stateName in states)
            {
                genWatch.Start();
                Bitmap generated = ConnectorTextureGenerator.Generate(baseTex, kind, stateName);
                genWatch.Stop();
                if (generated == null) continue;

                try
                {
                    writeWatch.Start();
                    WritePngAtomic(PngPath(blockId, stateName), generated);
                    writeWatch.Stop();
                    written++;
                }
                catch (Exception ex)
                {
                    Logger.Warn("ConnCache", $"写盘失败 {blockId}/{stateName}：{ex.Message}");
                }
                finally
                {
                    generated.Dispose();
                }
            }

            // meta 最后写入：只有完整落盘后才视为有效
            WriteMeta(blockId, new Meta
            {
                sourceHash = sourceHash,
                generatorVersion = ConnectorTextureGenerator.GeneratorVersion,
                configHash = cfgHash,
            });

            Logger.Info("ConnCache", $"生成完成 {blockId}（{kind}）{written}/{states.Count} 张，" +
                $"生成 {genWatch.ElapsedMilliseconds} ms / 写盘 {writeWatch.ElapsedMilliseconds} ms");
        }

        /// <summary>读缓存；缺失返回 null。</summary>
        public static Bitmap Get(string blockId, string stateName)
        {
            try
            {
                string path = PngPath(blockId, stateName);
                if (!File.Exists(path)) return null;

                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                using var loaded = Image.FromStream(stream);
                return new Bitmap(loaded);
            }
            catch (Exception ex)
            {
                Logger.Warn("ConnCache", $"读取失败 {blockId}/{stateName}：{ex.Message}");
                return null;
            }
        }

        public static bool IsCached(string blockId, string stateName) => File.Exists(PngPath(blockId, stateName));

        private static readonly Dictionary<string, TextureHandle> _handles = new(StringComparer.Ordinal);

        /// <summary>取可直接绘制的贴图句柄（带句柄缓存，避免每帧重新读盘/上传）。</summary>
        public static TextureHandle GetTexture(string blockId, string stateName)
        {
            if (string.IsNullOrEmpty(blockId) || string.IsNullOrEmpty(stateName)) return null;

            string key = blockId + "|" + stateName;
            if (_handles.TryGetValue(key, out TextureHandle cached) && cached.Bitmap != null) return cached;

            Bitmap bitmap = Get(blockId, stateName);
            if (bitmap == null) return null;

            var handle = new TextureHandle(bitmap);
            _handles[key] = handle;
            return handle;
        }

        /// <summary>释放所有句柄（换贴图包 / 世界重载时调用）。</summary>
        public static void ClearTextureHandles()
        {
            foreach (TextureHandle handle in _handles.Values) handle.Dispose();
            _handles.Clear();
        }

        private static bool AllStatesPresent(string dir, ConnectorKind kind)
        {
            if (!Directory.Exists(dir)) return false;
            foreach (string stateName in ConnectorStateSet.StateNames(kind))
            {
                if (!File.Exists(Path.Combine(dir, stateName + ".png"))) return false;
            }
            return true;
        }

        private sealed class Meta
        {
            public string sourceHash { get; set; }
            public int generatorVersion { get; set; }
            public string configHash { get; set; }
        }

        private static Meta ReadMeta(string blockId)
        {
            try
            {
                string path = MetaPath(blockId);
                if (!File.Exists(path)) return null;
                return JsonSerializer.Deserialize<Meta>(File.ReadAllText(path, Encoding.UTF8));
            }
            catch
            {
                return null;
            }
        }

        private static void WriteMeta(string blockId, Meta meta)
        {
            try
            {
                string json = JsonSerializer.Serialize(meta);
                WriteTextAtomic(MetaPath(blockId), json);
            }
            catch (Exception ex)
            {
                Logger.Warn("ConnCache", $"meta 写入失败 {blockId}：{ex.Message}");
            }
        }

        // ---------------- 原子写 ----------------

        private static void WritePngAtomic(string path, Bitmap bitmap)
        {
            string tmp = path + ".tmp";
            bitmap.Save(tmp, ImageFormat.Png);
            Replace(tmp, path);
        }

        private static void WriteTextAtomic(string path, string text)
        {
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, text, new UTF8Encoding(false));
            Replace(tmp, path);
        }

        private static void Replace(string tmp, string path)
        {
            if (File.Exists(path)) File.Replace(tmp, path, null);
            else File.Move(tmp, path);
        }

        // ---------------- 杂项 ----------------

        private static string HashBitmap(Bitmap bitmap)
        {
            using var ms = new MemoryStream();
            bitmap.Save(ms, ImageFormat.Png);
            return Convert.ToHexString(SHA256.HashData(ms.ToArray()));
        }

        public static string HashText(string text) =>
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text ?? string.Empty)));

        private static string Sanitize(string blockId)
        {
            var sb = new StringBuilder(blockId.Length);
            foreach (char c in blockId)
                sb.Append(char.IsLetterOrDigit(c) || c == '_' || c == '-' || c == '.' ? c : '_');
            return sb.ToString();
        }
    }
}
