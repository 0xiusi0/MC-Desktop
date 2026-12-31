// Designed & Programmed By Theseus_Xiusi
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Text;
using System.Text.Json;

namespace MCDesktop
{
    /// <summary>单个字体 provider 的字形来源（按 default.json 的 providers 顺序回退）。</summary>
    public interface IFontProvider
    {
        bool TryGetGlyph(int codepoint, out FontGlyph glyph);
    }

    /// <summary>
    /// 一个字形在逻辑字体像素坐标系下的描述（DrawText 的 scale 把这些像素映射到屏幕像素）。
    /// Source 为共享图集位图，不随字形 Dispose。
    /// </summary>
    public struct FontGlyph
    {
        public Bitmap Source;
        public Rectangle SourceRect;
        public int Width;
        public int Height;
        public int Advance;
        public int Ascent;
        public int OffsetX;
        public bool IsEmpty;
    }

    /// <summary>
    /// Minecraft 字体：解析 UI/Font/*.json 的 providers（reference / space / bitmap / legacy_unicode），
    /// 支持英文（ascii.png 等 bitmap provider）与中文（legacy_unicode 的 unicode_page_*.png + glyph_sizes.bin）混排。
    /// 资源缺失时静默回退，不抛异常；缺字形用占位框并按码点去重记一次 Info。
    /// </summary>
    public sealed class FontManager : IDisposable
    {
        private const int LegacyGlyphTexelSize = 16;
        private const int LegacyFontHeight = 8;      // 16 纹素字形按原版 oversample=2 折半到 8 逻辑像素
        private const int LegacyFontAscent = 7;
        private const int BaseAscent = 7;            // 原版默认字体基线（ascii provider ascent=7）
        private const int PlaceholderAdvance = 8;

        private readonly List<IFontProvider> _providers = new List<IFontProvider>();
        private readonly List<Bitmap> _ownedBitmaps = new List<Bitmap>();
        private readonly Dictionary<long, Bitmap> _crispGlyphCache = new Dictionary<long, Bitmap>();
        private readonly HashSet<int> _missingLogged = new HashSet<int>();
        private readonly Func<string, byte[]> _bytesLoader;
        private readonly Func<string, Bitmap> _bitmapLoader;

        private bool _disposed;

        public bool IsAvailable { get; private set; }

        public FontManager(Func<string, byte[]> bytesLoader, Func<string, Bitmap> bitmapLoader)
        {
            _bytesLoader = bytesLoader;
            _bitmapLoader = bitmapLoader;
            try
            {
                Load();
            }
            catch (Exception ex)
            {
                Logger.Warn("Font", "加载 Minecraft 字体失败，回退系统字体: " + ex.Message);
                ReleaseResources();
                _providers.Clear();
            }
            IsAvailable = _providers.Count > 0;
        }

        public bool TryGetGlyph(int codepoint, out FontGlyph glyph)
        {
            if (!_disposed)
            {
                for (int i = 0; i < _providers.Count; i++)
                {
                    if (_providers[i].TryGetGlyph(codepoint, out glyph))
                        return true;
                }
            }
            glyph = default;
            return false;
        }

        /// <summary>测量文本在给定缩放下占用的 (宽度, 高度)。</summary>
        public SizeF MeasureText(string text, float scale, int lineHeight = 9)
        {
            if (string.IsNullOrEmpty(text) || _disposed)
                return new SizeF(0f, 0f);
            if (scale <= 0f)
                scale = 1f;
            if (lineHeight <= 0)
                lineHeight = 9;

            float startX = 0f;
            float curX = 0f;
            float maxWidth = 0f;
            int lines = 1;
            for (int i = 0; i < text.Length; i++)
            {
                int cp = text[i];
                if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length &&
                    char.IsLowSurrogate(text[i + 1]))
                {
                    cp = char.ConvertToUtf32(text[i], text[i + 1]);
                    i++;
                }
                if (cp == '\n')
                {
                    maxWidth = Math.Max(maxWidth, curX - startX);
                    curX = startX;
                    lines++;
                    continue;
                }
                if (cp == '\r')
                    continue;
                if (TryGetGlyph(cp, out FontGlyph glyph))
                    curX += glyph.Advance * scale;
                else
                    curX += PlaceholderAdvance * scale;
            }
            maxWidth = Math.Max(maxWidth, curX - startX);
            return new SizeF(maxWidth, lines * lineHeight * scale);
        }

        /// <summary>按 provider 顺序取字形并绘制文本；返回 (宽度, 高度)（屏幕像素）。</summary>
        public SizeF DrawText(Graphics g, string text, float x, float y, float scale,
            Color color, int lineHeight = 9)
        {
            if (g == null || string.IsNullOrEmpty(text) || _disposed)
                return new SizeF(0f, 0f);
            if (scale <= 0f)
                scale = 1f;
            if (lineHeight <= 0)
                lineHeight = 9;

            InterpolationMode oldInterp = g.InterpolationMode;
            PixelOffsetMode oldPixelOffset = g.PixelOffsetMode;
            SmoothingMode oldSmoothing = g.SmoothingMode;
            try
            {
                g.InterpolationMode = InterpolationMode.NearestNeighbor;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                g.SmoothingMode = SmoothingMode.None;

                using ImageAttributes attrs = CreateColorAttributes(color);
                float startX = x;
                float curX = x;
                float curY = y;
                float maxWidth = 0f;

                for (int i = 0; i < text.Length; i++)
                {
                    int cp = text[i];
                    if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length &&
                        char.IsLowSurrogate(text[i + 1]))
                    {
                        cp = char.ConvertToUtf32(text[i], text[i + 1]);
                        i++;
                    }
                    if (cp == '\n')
                    {
                        maxWidth = Math.Max(maxWidth, curX - startX);
                        curX = startX;
                        curY += lineHeight * scale;
                        continue;
                    }
                    if (cp == '\r')
                        continue;

                    if (TryGetGlyph(cp, out FontGlyph glyph))
                    {
                        if (!glyph.IsEmpty && glyph.Source != null && glyph.Width > 0 && glyph.Height > 0)
                        {
                            float destX = curX + glyph.OffsetX * scale;
                            float destY = curY + (BaseAscent - glyph.Ascent) * scale;
                            int destW = Math.Max(1, (int)Math.Round(glyph.Width * scale));
                            int destH = Math.Max(1, (int)Math.Round(glyph.Height * scale));
                            int px = (int)Math.Round(destX);
                            int py = (int)Math.Round(destY);
                            bool downscale = destW < glyph.SourceRect.Width ||
                                             destH < glyph.SourceRect.Height;
                            if (downscale)
                            {
                                // 缩小绘制（16 纹素 unifont → 8 像素、HD 图集 → 8 像素）先按 50% 覆盖率
                                // 阈值化成 1-bit 位图再 1:1 绘制，避免双线性模糊、也避免最近邻丢笔画。
                                Bitmap crisp = GetCrispGlyph(cp, glyph, destW, destH);
                                if (crisp != null)
                                {
                                    var dest = new Rectangle(px, py, destW, destH);
                                    if (attrs != null)
                                        g.DrawImage(crisp, dest, 0, 0, destW, destH,
                                            GraphicsUnit.Pixel, attrs);
                                    else
                                        g.DrawImage(crisp, dest, 0, 0, destW, destH,
                                            GraphicsUnit.Pixel);
                                }
                            }
                            else
                            {
                                var dest = new Rectangle(px, py, destW, destH);
                                if (attrs != null)
                                {
                                    g.DrawImage(glyph.Source, dest,
                                        glyph.SourceRect.X, glyph.SourceRect.Y,
                                        glyph.SourceRect.Width, glyph.SourceRect.Height,
                                        GraphicsUnit.Pixel, attrs);
                                }
                                else
                                {
                                    g.DrawImage(glyph.Source, dest,
                                        glyph.SourceRect.X, glyph.SourceRect.Y,
                                        glyph.SourceRect.Width, glyph.SourceRect.Height,
                                        GraphicsUnit.Pixel);
                                }
                            }
                        }
                        curX += glyph.Advance * scale;
                    }
                    else
                    {
                        LogMissingGlyph(cp);
                        DrawPlaceholder(g, curX, curY, scale, color);
                        curX += PlaceholderAdvance * scale;
                    }
                }

                maxWidth = Math.Max(maxWidth, curX - startX);
                return new SizeF(maxWidth, curY - y + lineHeight * scale);
            }
            finally
            {
                g.InterpolationMode = oldInterp;
                g.PixelOffsetMode = oldPixelOffset;
                g.SmoothingMode = oldSmoothing;
            }
        }

        private void Load()
        {
            byte[] defaultJson = _bytesLoader?.Invoke("UI/Font/default.json");
            if (defaultJson == null || defaultJson.Length == 0)
            {
                Logger.Info("Font", "未找到 UI/Font/default.json，回退系统字体");
                return;
            }

            bool hasLegacyUnicode = false;
            using (JsonDocument doc = JsonDocument.Parse(defaultJson))
            {
                if (doc.RootElement.TryGetProperty("providers", out JsonElement providers) &&
                    providers.ValueKind == JsonValueKind.Array)
                {
                    LoadProviders(providers, new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                        ref hasLegacyUnicode);
                }
            }

            // 现代原版 jar 的 include/unifont.json 是空 providers（换成了 asset index 的 unihex），
            // 提取脚本补出的 legacy_unicode 资源没有 JSON 引用时，按原版 provider 顺序追加到最后。
            if (!hasLegacyUnicode && TryAddLegacyUnicodeProvider("UI/Font/glyph_sizes.bin",
                    "Texture/Font/unicode_page_%s.png"))
            {
                Logger.Info("Font", "include/unifont.json 为空，已追加 legacy_unicode provider");
            }

            Logger.Info("Font", $"Minecraft 字体已加载：providers={_providers.Count}");
        }

        private void LoadProviders(JsonElement providers, HashSet<string> visited, ref bool hasLegacyUnicode)
        {
            foreach (JsonElement provider in providers.EnumerateArray())
            {
                if (provider.ValueKind != JsonValueKind.Object)
                    continue;
                string type = GetString(provider, "type");
                switch (type)
                {
                    case "reference":
                        string id = GetString(provider, "id");
                        if (string.IsNullOrEmpty(id))
                            break;
                        string path = MapResourcePath(id, isTexture: false, jsonFile: true);
                        if (path == null || !visited.Add(path))
                            break;
                        byte[] bytes = _bytesLoader?.Invoke(path);
                        if (bytes == null || bytes.Length == 0)
                        {
                            Logger.Info("Font", $"字体引用缺失：{id} ({path})");
                            break;
                        }
                        try
                        {
                            using JsonDocument refDoc = JsonDocument.Parse(bytes);
                            if (refDoc.RootElement.TryGetProperty("providers", out JsonElement refProviders) &&
                                refProviders.ValueKind == JsonValueKind.Array)
                            {
                                LoadProviders(refProviders, visited, ref hasLegacyUnicode);
                            }
                        }
                        catch (JsonException ex)
                        {
                            Logger.Warn("Font", $"解析字体引用 {path} 失败: {ex.Message}");
                        }
                        break;

                    case "space":
                        _providers.Add(new SpaceFontProvider(provider));
                        break;

                    case "bitmap":
                        var bitmapProvider = new BitmapFontProvider(provider, _bitmapLoader, _ownedBitmaps);
                        if (bitmapProvider.GlyphCount > 0)
                            _providers.Add(bitmapProvider);
                        break;

                    case "legacy_unicode":
                        string sizes = GetString(provider, "sizes");
                        string template = GetString(provider, "template");
                        string sizesPath = MapResourcePath(sizes, isTexture: false, jsonFile: false);
                        string templatePath = MapResourcePath(template, isTexture: true, jsonFile: false);
                        if (TryAddLegacyUnicodeProvider(sizesPath, templatePath))
                            hasLegacyUnicode = true;
                        break;

                    default:
                        // unihex 等其它 provider 不在这里实现（不引入额外字体资源）
                        break;
                }
            }
        }

        private bool TryAddLegacyUnicodeProvider(string sizesPath, string templatePath)
        {
            if (string.IsNullOrEmpty(sizesPath) || string.IsNullOrEmpty(templatePath))
                return false;
            byte[] sizes = _bytesLoader?.Invoke(sizesPath);
            if (sizes == null || sizes.Length < 65536)
            {
                if (sizes != null)
                    Logger.Warn("Font", $"glyph_sizes.bin 长度异常：{sizes.Length}（期望 65536）");
                return false;
            }
            _providers.Add(new LegacyUnicodeProvider(sizes, templatePath, _bitmapLoader, _ownedBitmaps));
            return true;
        }

        private static string GetString(JsonElement element, string name)
        {
            if (element.TryGetProperty(name, out JsonElement value) &&
                value.ValueKind == JsonValueKind.String)
                return value.GetString();
            return null;
        }

        /// <summary>
        /// 把 Minecraft 资源 id 映射到贴图包内相对路径：
        /// minecraft:font/xxx.png（贴图）→ Texture/Font/xxx.png；
        /// minecraft:font/glyph_sizes.bin、minecraft:include/xxx.json（数据）→ UI/Font/…。
        /// </summary>
        internal static string MapResourcePath(string id, bool isTexture, bool jsonFile)
        {
            if (string.IsNullOrWhiteSpace(id))
                return null;
            string path = id.Replace('\\', '/');
            int colon = path.IndexOf(':');
            if (colon >= 0)
                path = path.Substring(colon + 1);
            if (isTexture)
            {
                if (path.StartsWith("textures/", StringComparison.OrdinalIgnoreCase))
                    path = path.Substring("textures/".Length);
                if (path.StartsWith("font/", StringComparison.OrdinalIgnoreCase))
                    return "Texture/Font/" + path.Substring("font/".Length);
                return "Texture/" + path;
            }
            if (path.StartsWith("font/", StringComparison.OrdinalIgnoreCase))
                path = path.Substring("font/".Length);
            if (jsonFile && !path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                path += ".json";
            return "UI/Font/" + path;
        }

        private static ImageAttributes CreateColorAttributes(Color color)
        {
            if (color.A == 255 && color.R == 255 && color.G == 255 && color.B == 255)
                return null;
            float r = color.R / 255f;
            float g = color.G / 255f;
            float b = color.B / 255f;
            float a = color.A / 255f;
            var matrix = new ColorMatrix(new[]
            {
                new[] { r, 0f, 0f, 0f, 0f },
                new[] { 0f, g, 0f, 0f, 0f },
                new[] { 0f, 0f, b, 0f, 0f },
                new[] { 0f, 0f, 0f, a, 0f },
                new[] { 0f, 0f, 0f, 0f, 1f },
            });
            var attrs = new ImageAttributes();
            attrs.SetColorMatrix(matrix);
            return attrs;
        }

        /// <summary>把字形源矩形按 50% 覆盖率阈值缩小成 1-bit 位图（缓存），保持像素字体清晰。</summary>
        private Bitmap GetCrispGlyph(int codepoint, FontGlyph glyph, int destW, int destH)
        {
            if (_disposed || glyph.Source == null || destW <= 0 || destH <= 0)
                return null;
            long key = ((long)codepoint << 32) | ((long)(destW & 0xFFFF) << 16) | (uint)(destH & 0xFFFF);
            if (_crispGlyphCache.TryGetValue(key, out Bitmap cached))
                return cached;

            Bitmap result = null;
            try
            {
                result = new Bitmap(destW, destH, PixelFormat.Format32bppArgb);
                Rectangle src = glyph.SourceRect;
                Color white = Color.FromArgb(255, 255, 255, 255);
                for (int dy = 0; dy < destH; dy++)
                {
                    int sy0 = src.Y + (dy * src.Height) / destH;
                    int sy1 = src.Y + ((dy + 1) * src.Height) / destH;
                    if (sy1 <= sy0)
                        sy1 = sy0 + 1;
                    for (int dx = 0; dx < destW; dx++)
                    {
                        int sx0 = src.X + (dx * src.Width) / destW;
                        int sx1 = src.X + ((dx + 1) * src.Width) / destW;
                        if (sx1 <= sx0)
                            sx1 = sx0 + 1;
                        int total = 0;
                        int opaque = 0;
                        for (int sy = sy0; sy < sy1 && sy < src.Bottom; sy++)
                        {
                            for (int sx = sx0; sx < sx1 && sx < src.Right; sx++)
                            {
                                total++;
                                if (glyph.Source.GetPixel(sx, sy).A >= 128)
                                    opaque++;
                            }
                        }
                        if (total > 0 && opaque > 0 && opaque * 2 >= total)
                            result.SetPixel(dx, dy, white);
                    }
                }
                _crispGlyphCache[key] = result;
                return result;
            }
            catch (Exception)
            {
                try { result?.Dispose(); } catch (Exception) { }
                return null;
            }
        }

        private void LogMissingGlyph(int codepoint)
        {
            if (_missingLogged.Add(codepoint))
                Logger.Info("Font", $"缺少字形 U+{codepoint:X4}，使用占位框");
        }

        private static void DrawPlaceholder(Graphics g, float x, float y, float scale, Color color)
        {
            float boxWidth = 7f * scale;
            float boxHeight = LegacyFontHeight * scale;
            float top = y + (BaseAscent - LegacyFontAscent) * scale;
            using var pen = new Pen(color, Math.Max(1f, scale));
            g.DrawRectangle(pen, x, top, Math.Max(1f, boxWidth - pen.Width),
                Math.Max(1f, boxHeight - pen.Width));
        }

        private void ReleaseResources()
        {
            _providers.Clear();
            foreach (KeyValuePair<long, Bitmap> pair in _crispGlyphCache)
            {
                try { pair.Value?.Dispose(); } catch (Exception) { }
            }
            _crispGlyphCache.Clear();
            for (int i = 0; i < _ownedBitmaps.Count; i++)
            {
                try { _ownedBitmaps[i]?.Dispose(); } catch (Exception) { }
            }
            _ownedBitmaps.Clear();
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            ReleaseResources();
        }
    }

    /// <summary>space provider：只提供前进宽度（如空格 advance=4）。</summary>
    internal sealed class SpaceFontProvider : IFontProvider
    {
        private readonly Dictionary<int, int> _advances = new Dictionary<int, int>();

        public SpaceFontProvider(JsonElement definition)
        {
            if (!definition.TryGetProperty("advances", out JsonElement advances) ||
                advances.ValueKind != JsonValueKind.Object)
                return;
            foreach (JsonProperty property in advances.EnumerateObject())
            {
                if (string.IsNullOrEmpty(property.Name) || property.Value.ValueKind != JsonValueKind.Number)
                    continue;
                int codepoint = char.ConvertToUtf32(property.Name, 0);
                _advances[codepoint] = property.Value.GetInt32();
            }
        }

        public bool TryGetGlyph(int codepoint, out FontGlyph glyph)
        {
            if (_advances.TryGetValue(codepoint, out int advance))
            {
                glyph = new FontGlyph { Advance = advance, IsEmpty = true };
                return true;
            }
            glyph = default;
            return false;
        }
    }

    /// <summary>bitmap provider：解析 include/default.json 里的 chars 行列 → 图集格子。</summary>
    internal sealed class BitmapFontProvider : IFontProvider
    {
        private readonly Dictionary<int, FontGlyph> _glyphs = new Dictionary<int, FontGlyph>();

        public int GlyphCount => _glyphs.Count;

        public BitmapFontProvider(JsonElement definition, Func<string, Bitmap> bitmapLoader,
            List<Bitmap> ownedBitmaps)
        {
            string file = definition.TryGetProperty("file", out JsonElement fileEl) &&
                          fileEl.ValueKind == JsonValueKind.String
                ? fileEl.GetString()
                : null;
            if (string.IsNullOrEmpty(file))
                return;
            int ascent = definition.TryGetProperty("ascent", out JsonElement ascentEl) &&
                         ascentEl.ValueKind == JsonValueKind.Number
                ? ascentEl.GetInt32()
                : 0;
            int height = definition.TryGetProperty("height", out JsonElement heightEl) &&
                         heightEl.ValueKind == JsonValueKind.Number
                ? heightEl.GetInt32()
                : 8;
            if (height <= 0)
                height = 8;

            var rows = new List<string>();
            if (definition.TryGetProperty("chars", out JsonElement charsEl) &&
                charsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement rowEl in charsEl.EnumerateArray())
                {
                    if (rowEl.ValueKind == JsonValueKind.String)
                        rows.Add(rowEl.GetString() ?? string.Empty);
                }
            }
            if (rows.Count == 0)
                return;

            int columns = 0;
            for (int r = 0; r < rows.Count; r++)
                columns = Math.Max(columns, rows[r].Length);
            if (columns <= 0)
                return;

            string relativePath = FontManager.MapResourcePath(file, isTexture: true, jsonFile: false);
            Bitmap atlas = bitmapLoader?.Invoke(relativePath);
            if (atlas == null)
            {
                Logger.Warn("Font", $"字体图集缺失：{file} ({relativePath})");
                return;
            }
            ownedBitmaps.Add(atlas);

            int cellWidth = atlas.Width / columns;
            int cellHeight = atlas.Height / rows.Count;
            if (cellWidth <= 0 || cellHeight <= 0)
            {
                Logger.Warn("Font", $"字体图集尺寸与 chars 不匹配：{file} {atlas.Width}x{atlas.Height}");
                return;
            }
            float toFontPixels = (float)height / cellHeight;

            for (int row = 0; row < rows.Count; row++)
            {
                string chars = rows[row];
                for (int col = 0; col < chars.Length; col++)
                {
                    int codepoint = chars[col];
                    if (codepoint == 0)
                        continue;
                    int cellX = col * cellWidth;
                    int cellY = row * cellHeight;
                    int right = FindRightmostOpaqueColumn(atlas, cellX, cellY, cellWidth, cellHeight);
                    if (right < 0)
                        continue;
                    int trimmedWidth = right + 1;
                    int glyphWidth = Math.Max(1, (int)Math.Round(trimmedWidth * toFontPixels));
                    _glyphs[codepoint] = new FontGlyph
                    {
                        Source = atlas,
                        SourceRect = new Rectangle(cellX, cellY, trimmedWidth, cellHeight),
                        Width = glyphWidth,
                        Height = height,
                        Advance = glyphWidth + 1,
                        Ascent = ascent,
                        OffsetX = 0,
                        IsEmpty = false,
                    };
                }
            }
        }

        public bool TryGetGlyph(int codepoint, out FontGlyph glyph)
        {
            return _glyphs.TryGetValue(codepoint, out glyph);
        }

        private static int FindRightmostOpaqueColumn(Bitmap atlas, int x, int y, int width, int height)
        {
            for (int col = width - 1; col >= 0; col--)
            {
                for (int row = 0; row < height; row++)
                {
                    if (atlas.GetPixel(x + col, y + row).A != 0)
                        return col;
                }
            }
            return -1;
        }
    }

    /// <summary>
    /// legacy_unicode provider：glyph_sizes.bin（65536 字节，每字节高 4 位=字形左边界、低 4 位=右边界）
    /// + unicode_page_%s.png（256×256，16×16 格，每格 16×16 纹素），按 page 懒加载图集。
    /// </summary>
    internal sealed class LegacyUnicodeProvider : IFontProvider
    {
        private readonly byte[] _sizes;
        private readonly string _templatePath;
        private readonly Func<string, Bitmap> _bitmapLoader;
        private readonly List<Bitmap> _ownedBitmaps;
        private readonly Dictionary<int, Bitmap> _pages = new Dictionary<int, Bitmap>();
        private readonly HashSet<int> _missingPages = new HashSet<int>();
        private readonly Dictionary<int, FontGlyph> _cache = new Dictionary<int, FontGlyph>();

        public LegacyUnicodeProvider(byte[] sizes, string templatePath,
            Func<string, Bitmap> bitmapLoader, List<Bitmap> ownedBitmaps)
        {
            _sizes = sizes;
            _templatePath = templatePath;
            _bitmapLoader = bitmapLoader;
            _ownedBitmaps = ownedBitmaps;
        }

        public bool TryGetGlyph(int codepoint, out FontGlyph glyph)
        {
            if (_cache.TryGetValue(codepoint, out glyph))
                return true;
            glyph = default;
            if (codepoint < 0 || codepoint > 0xFFFF)
                return false;

            byte size = _sizes[codepoint];
            if (size == 0)
                return false;
            int left = size >> 4;
            int right = size & 0x0F;
            if (right < left)
                return false;

            int page = codepoint >> 8;
            Bitmap atlas = GetPage(page);
            if (atlas == null)
                return false;

            int index = codepoint & 0xFF;
            int col = index % 16;
            int row = index / 16;
            int texelWidth = right - left + 1;
            int glyphWidth = Math.Max(1, texelWidth / 2);
            glyph = new FontGlyph
            {
                Source = atlas,
                SourceRect = new Rectangle(col * 16 + left, row * 16, texelWidth, 16),
                Width = glyphWidth,
                Height = 8,
                Advance = ((right + 1) / 2) + 1,
                Ascent = 7,
                OffsetX = left / 2,
                IsEmpty = false,
            };
            _cache[codepoint] = glyph;
            return true;
        }

        private Bitmap GetPage(int page)
        {
            if (_pages.TryGetValue(page, out Bitmap bitmap))
                return bitmap;
            if (_missingPages.Contains(page))
                return null;

            string path = FormatPagePath(page);
            bitmap = _bitmapLoader?.Invoke(path);
            if (bitmap == null)
            {
                _missingPages.Add(page);
                Logger.Info("Font", $"legacy_unicode 图集缺失：{path}");
                return null;
            }
            _pages[page] = bitmap;
            _ownedBitmaps.Add(bitmap);
            Logger.Info("Font", $"legacy_unicode 懒加载 page 0x{page:X2}：{path}（已加载 {_pages.Count} 页）");
            return bitmap;
        }

        private string FormatPagePath(int page)
        {
            string hex = page.ToString("x2");
            if (_templatePath.IndexOf("%02x", StringComparison.OrdinalIgnoreCase) >= 0)
                return _templatePath.Replace("%02x", hex, StringComparison.OrdinalIgnoreCase);
            if (_templatePath.IndexOf("%s", StringComparison.Ordinal) >= 0)
                return _templatePath.Replace("%s", hex);
            return _templatePath;
        }
    }
}
