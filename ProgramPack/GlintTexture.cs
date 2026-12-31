// Designed & Programmed By Theseus_Xiusi
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;

namespace MCDesktop
{
    /// <summary>
    /// 附魔光效（glint）通用组件：光效标记判断、贴图加载/兜底生成、GDI+ 图标降级叠加。
    /// GL 后端的滚动/旋转加法光效由 IRenderContext.DrawGlintOverlay 负责。
    /// </summary>
    public static class GlintTexture
    {
        private const string GlintItemTexturePath = "Texture/Misc/enchanted_glint_item.png";
        private const string GlintFallbackTexturePath = "Texture/Misc/enchanted_item_glint.png";

        public static bool HasGlint(Dictionary<string, string> state)
        {
            if (state == null || state.Count == 0)
                return false;
            foreach (KeyValuePair<string, string> pair in state)
            {
                if (!string.Equals(pair.Key, "glint", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (string.Equals(pair.Value, "true", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(pair.Value, "1", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(pair.Value, "yes", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        /// <summary>优先读取材质包里的原版附魔光效贴图；缺失时生成一张 64×64 紫色斜纹占位。</summary>
        public static Bitmap Load(TextureCache textures)
        {
            Bitmap bitmap = null;
            try
            {
                if (textures != null)
                {
                    bitmap = textures.LoadAssetBitmap("minecraft", GlintItemTexturePath);
                    if (bitmap == null)
                        bitmap = textures.LoadAssetBitmap("minecraft", GlintFallbackTexturePath);
                }
            }
            catch (Exception)
            {
                bitmap = null;
            }
            return bitmap ?? CreateFallbackBitmap();
        }

        private static Bitmap CreateFallbackBitmap()
        {
            const int size = 64;
            var bitmap = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    int stripe = ((x + y) % 24) / 6;
                    int v = stripe switch
                    {
                        0 => 34,
                        1 => 78,
                        2 => 128,
                        _ => 168,
                    };
                    int noise = ((x * 37 + y * 17) & 31) - 16;
                    int r = Math.Clamp(88 + v / 3 + noise, 0, 255);
                    int g = Math.Clamp(42 + v / 4 + noise / 2, 0, 255);
                    int b = Math.Clamp(135 + v + noise, 0, 255);
                    bitmap.SetPixel(x, y, Color.FromArgb(255, r, g, b));
                }
            }
            return bitmap;
        }

        /// <summary>
        /// GDI+ 降级：把光效纹理按图标已有 alpha 静态叠加到图标像素上（近似加法/滤色）。
        /// 只处理不透明的图标像素，避免给透明背景整格染上紫色。
        /// </summary>
        public static void ApplyToIcon(Bitmap icon, Bitmap glint, float strength = 0.55f)
        {
            if (icon == null || glint == null)
                return;
            try
            {
                int width = icon.Width;
                int height = icon.Height;
                int gw = Math.Max(1, glint.Width);
                int gh = Math.Max(1, glint.Height);
                for (int y = 0; y < height; y++)
                {
                    int gy = (int)((long)y * gh / Math.Max(1, height)) % gh;
                    for (int x = 0; x < width; x++)
                    {
                        Color baseColor = icon.GetPixel(x, y);
                        if (baseColor.A == 0)
                            continue;
                        int gx = (int)((long)x * gw / Math.Max(1, width)) % gw;
                        Color g = glint.GetPixel(gx, gy);
                        int addR = (int)(g.R * strength * 0.75f);
                        int addG = (int)(g.G * strength * 0.45f);
                        int addB = (int)(g.B * strength * 1.0f);
                        int r = Math.Min(255, baseColor.R + addR);
                        int gg = Math.Min(255, baseColor.G + addG);
                        int b = Math.Min(255, baseColor.B + addB);
                        icon.SetPixel(x, y, Color.FromArgb(baseColor.A, r, gg, b));
                    }
                }
            }
            catch (Exception)
            {
            }
        }
    }
}
