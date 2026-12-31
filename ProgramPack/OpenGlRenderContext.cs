// Designed & Programmed By Theseus_Xiusi
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using OpenTK.Graphics.OpenGL4;

namespace MCDesktop
{
    /// <summary>
    /// OpenGL 版渲染上下文：把 <see cref="IRenderContext"/> 的绘制调用翻译成 FBO 上的四边形。
    ///
    /// 约定（与 GDI+ 版语义一致）：
    ///   * 坐标原点是左上角，Y 向下，单位是像素；顶点着色器负责翻转成 NDC。
    ///   * 混合使用 SrcAlpha / OneMinusSrcAlpha：在半透明背景上累积出的 RGB 天然就是
    ///     "预乘 alpha"，可以直接交给 UpdateLayeredWindow(AC_SRC_ALPHA)。
    ///   * 所有绘制发生在 FBO 里；Present 不再推送，由宿主用 PBO 回读后再提交到分层窗口。
    ///
    /// 本类不做跨线程保护：必须在持有 GL 上下文的线程（UI 线程）上调用。
    /// </summary>
    public sealed class OpenGlRenderContext : IRenderContext
    {
        private const string VertexShaderSource = """
            #version 330 core
            layout(location = 0) in vec2 aPos;
            layout(location = 1) in vec2 aUv;
            layout(location = 2) in vec4 aColor;
            layout(location = 3) in float aBrightness;
            uniform vec2 uHalfSize;
            out vec2 vUv;
            out vec4 vColor;
            out float vBrightness;
            void main()
            {
                // pixel space (origin top-left, y down) -> NDC
                vec2 ndc = vec2(aPos.x / uHalfSize.x - 1.0, 1.0 - aPos.y / uHalfSize.y);
                gl_Position = vec4(ndc, 0.0, 1.0);
                vUv = aUv;
                vColor = aColor;
                vBrightness = aBrightness;
            }
            """;

        private const string FragmentShaderSource = """
            #version 330 core
            in vec2 vUv;
            in vec4 vColor;
            in float vBrightness;
            uniform sampler2D uTexture;
            out vec4 FragColor;
            void main()
            {
                vec4 texel = texture(uTexture, vUv);
                FragColor = vec4(texel.rgb * vColor.rgb * vBrightness, texel.a * vColor.a);
            }
            """;

        private const string GlintVertexShaderSource = """
            #version 330 core
            layout(location = 0) in vec2 aPos;
            layout(location = 1) in vec2 aUv;
            uniform vec2 uHalfSize;
            out vec2 vUv;
            void main()
            {
                vec2 ndc = vec2(aPos.x / uHalfSize.x - 1.0, 1.0 - aPos.y / uHalfSize.y);
                gl_Position = vec4(ndc, 0.0, 1.0);
                vUv = aUv;
            }
            """;

        private const string GlintFragmentShaderSource = """
            #version 330 core
            in vec2 vUv;
            uniform sampler2D uTexture;
            uniform float uTime;
            out vec4 FragColor;
            void main()
            {
                float angle = radians(10.0) + radians(15.0) * sin(uTime * 2.0943951);
                vec2 p = vUv - 0.5;
                float c = cos(angle);
                float s = sin(angle);
                p = vec2(p.x * c - p.y * s, p.x * s + p.y * c);
                vec2 scroll = vec2(uTime * 0.11, uTime * 0.07);
                vec2 uv = fract((p + 0.5 + scroll) * 2.0);
                vec4 glint = texture(uTexture, uv);
                vec3 color = glint.rgb * glint.rgb;
                FragColor = vec4(color * glint.a, 0.0);
            }
            """;

        // x, y, u, v, r, g, b, a, brightness
        private const int FloatsPerVertex = 9;
        private static readonly int Stride = FloatsPerVertex * sizeof(float);
        private const int VerticesPerQuad = 6;       // 两个三角形，便于合批
        private const int MaxBatchQuads = 2048;

        private readonly int _vao;
        private readonly int _vbo;
        private readonly int _program;
        private readonly int _halfSize;
        private readonly int _sampler;
        private readonly int _glintProgram;
        private readonly int _glintVao;
        private readonly int _glintVbo;
        private readonly int _glintHalfSize;
        private readonly int _glintSampler;
        private readonly int _glintTime;
        private int _whiteTexture;

        // 合批缓冲：同一张贴图的四边形合并成一次 DrawArrays
        private readonly float[] _batch = new float[MaxBatchQuads * VerticesPerQuad * FloatsPerVertex];
        private int _batchFloats;
        private int _batchTexture;
        private bool _frameActive;

        private readonly Dictionary<TextureHandle, TextureEntry> _textures = new();
        private readonly HashSet<int> _ownedTextures = new();
        private readonly List<Rectangle> _clipStack = new();

        // 整帧坐标平移（世界坐标 → 帧坐标）：窗口带粒子 padding 时世界整体偏移
        private int _offsetX;
        private int _offsetY;

        private int _fbo;
        private int _frameTexture;
        private int _frameWidth;
        private int _frameHeight;

        private Bitmap _offscreenTarget;
        private int _offscreenWidth;
        private int _offscreenHeight;

        private bool _disposed;
        private bool _excludeWarned;


        public OpenGlRenderContext()
        {
            _program = CreateProgram(VertexShaderSource, FragmentShaderSource);
            _halfSize = GL.GetUniformLocation(_program, "uHalfSize");
            _sampler = GL.GetUniformLocation(_program, "uTexture");

            _glintProgram = CreateProgram(GlintVertexShaderSource, GlintFragmentShaderSource);
            _glintHalfSize = GL.GetUniformLocation(_glintProgram, "uHalfSize");
            _glintSampler = GL.GetUniformLocation(_glintProgram, "uTexture");
            _glintTime = GL.GetUniformLocation(_glintProgram, "uTime");
            _glintVao = GL.GenVertexArray();
            _glintVbo = GL.GenBuffer();
            GL.BindVertexArray(_glintVao);
            GL.BindBuffer(BufferTarget.ArrayBuffer, _glintVbo);
            GL.BufferData(BufferTarget.ArrayBuffer, 16 * 6, IntPtr.Zero, BufferUsageHint.StreamDraw);
            GL.VertexAttribPointer(0, 2, VertexAttribPointerType.Float, false, 16, 0);
            GL.EnableVertexAttribArray(0);
            GL.VertexAttribPointer(1, 2, VertexAttribPointerType.Float, false, 16, 2 * sizeof(float));
            GL.EnableVertexAttribArray(1);
            GL.BindVertexArray(0);
            GL.BindBuffer(BufferTarget.ArrayBuffer, 0);

            _vao = GL.GenVertexArray();
            _vbo = GL.GenBuffer();
            GL.BindVertexArray(_vao);
            GL.BindBuffer(BufferTarget.ArrayBuffer, _vbo);
            GL.BufferData(BufferTarget.ArrayBuffer, Stride * VerticesPerQuad, IntPtr.Zero,
                BufferUsageHint.StreamDraw);
            GL.VertexAttribPointer(0, 2, VertexAttribPointerType.Float, false, Stride, 0);
            GL.EnableVertexAttribArray(0);
            GL.VertexAttribPointer(1, 2, VertexAttribPointerType.Float, false, Stride, 2 * sizeof(float));
            GL.EnableVertexAttribArray(1);
            GL.VertexAttribPointer(2, 4, VertexAttribPointerType.Float, false, Stride, 4 * sizeof(float));
            GL.EnableVertexAttribArray(2);
            GL.VertexAttribPointer(3, 1, VertexAttribPointerType.Float, false, Stride, 8 * sizeof(float));
            GL.EnableVertexAttribArray(3);
            GL.BindVertexArray(0);
            GL.BindBuffer(BufferTarget.ArrayBuffer, 0);

            // 纯色几何也走同一套着色器：绑定 1x1 白纹理即可
            _whiteTexture = GL.GenTexture();
            GL.BindTexture(TextureTarget.Texture2D, _whiteTexture);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter,
                (int)TextureMinFilter.Nearest);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter,
                (int)TextureMagFilter.Nearest);
            GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rgba8, 1, 1, 0,
                OpenTK.Graphics.OpenGL4.PixelFormat.Rgba, PixelType.UnsignedByte,
                new byte[] { 255, 255, 255, 255 });
            GL.BindTexture(TextureTarget.Texture2D, 0);

            GL.Disable(EnableCap.DepthTest);
            GL.Disable(EnableCap.CullFace);
            GL.Enable(EnableCap.Blend);
            // RGB 用普通 alpha 混合；alpha 通道用 ONE 累加，
            // 这样"半透明黑蒙版叠在透明背景上"的结果与 GDI+ 一致（不会变成 a*a）
            GL.BlendFuncSeparate(BlendingFactorSrc.SrcAlpha, BlendingFactorDest.OneMinusSrcAlpha,
                BlendingFactorSrc.One, BlendingFactorDest.OneMinusSrcAlpha);

            var error = GL.GetError();
            if (error != OpenTK.Graphics.OpenGL4.ErrorCode.NoError)
                Logger.Warn("GL", "OpenGlRenderContext init reported: " + error);
        }

        /// <summary>宿主回读用：当前帧的 FBO / 纹理与尺寸。</summary>
        public int FrameFramebuffer => _fbo;
        public int FrameTexture => _frameTexture;
        public int FrameWidth => _frameWidth;
        public int FrameHeight => _frameHeight;

        // ---------------- 帧生命周期 ----------------

        public void BeginFrame(int width, int height, Bitmap targetBitmap = null)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(OpenGlRenderContext));
            if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
            if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height));

            EnsureFramebuffer(width, height);

            // 离屏目标：仍然渲染到 FBO，Present 时再回读进位图（用于按层烘焙缓存）
            _offscreenTarget = targetBitmap;
            _offscreenWidth = width;
            _offscreenHeight = height;

            GL.BindFramebuffer(FramebufferTarget.Framebuffer, _fbo);
            GL.Viewport(0, 0, width, height);
            GL.Enable(EnableCap.Blend);
            // RGB 用普通 alpha 混合；alpha 通道用 ONE 累加，
            // 这样"半透明黑蒙版叠在透明背景上"的结果与 GDI+ 一致（不会变成 a*a）
            GL.BlendFuncSeparate(BlendingFactorSrc.SrcAlpha, BlendingFactorDest.OneMinusSrcAlpha,
                BlendingFactorSrc.One, BlendingFactorDest.OneMinusSrcAlpha);

            _clipStack.Clear();
            GL.Disable(EnableCap.ScissorTest);
            GL.ActiveTexture(TextureUnit.Texture0);

            // 新的一帧默认没有平移（离屏烘焙不能带屏幕帧的 offset，否则内容会被平移两次）
            _offsetX = 0;
            _offsetY = 0;

            _batchFloats = 0;
            _batchTexture = 0;
            _frameActive = true;

            // 每帧开头统一清扫已释放的贴图（见方法注释）。无死条目时只有一次字典遍历。
            CollectDisposedTextures();
        }

        /// <summary>
        /// 回收已经 Dispose 的 <see cref="TextureHandle"/> 对应的 GL 纹理。
        ///
        /// <see cref="TextureHandle.Dispose"/> 只释放 Bitmap 并把它置 null（引用相等语义被
        /// 缓存字典依赖，不能改成事件/回调去跨线程删 GL），所以这里用 "Bitmap == null"
        /// 作为存活标记，在每帧开头统一清扫，避免运行期缓存重建（阴影缓存、贴图包切换等）
        /// 把旧纹理永久留在显存里。
        /// </summary>
        private void CollectDisposedTextures()
        {
            if (_textures.Count == 0)
                return;

            List<TextureHandle> deadHandles = null;
            foreach (KeyValuePair<TextureHandle, TextureEntry> pair in _textures)
            {
                if (pair.Key != null && pair.Key.Bitmap != null)
                    continue;
                if (deadHandles == null)
                    deadHandles = new List<TextureHandle>();
                deadHandles.Add(pair.Key);
            }

            if (deadHandles == null)
                return;

            foreach (TextureHandle handle in deadHandles)
            {
                if (!_textures.TryGetValue(handle, out TextureEntry entry))
                    continue;
                if (entry.Id != 0)
                {
                    GL.DeleteTexture(entry.Id);
                    _ownedTextures.Remove(entry.Id);
                }
                _textures.Remove(handle);
            }
        }

        public void Clear()
        {
            Flush();
            GL.ClearColor(0f, 0f, 0f, 0f);
            GL.Clear(ClearBufferMask.ColorBufferBit);
        }

        /// <summary>
        /// 推屏由宿主负责（回读 FBO 后 UpdateLayeredWindow）。
        /// 离屏帧（烘焙缓存）在这里把 FBO 回读进目标位图。
        /// </summary>
        public void Present(int x, int y, byte globalAlpha)
        {
            Flush();
            _frameActive = false;

            if (_offscreenTarget != null)
            {
                ReadFramebufferToBitmap(_offscreenTarget, _offscreenWidth, _offscreenHeight);
                _offscreenTarget = null;
                return;
            }

            // 让驱动尽早开始执行，回读在宿主侧进行
            GL.Flush();
        }

        /// <summary>把当前 FBO 读回位图（GL 行 0 在底部，位图行 0 在顶部，需要翻转）。</summary>
        private void ReadFramebufferToBitmap(Bitmap bitmap, int width, int height)
        {
            if (bitmap == null || bitmap.Width != width || bitmap.Height != height)
                return;

            var buffer = new byte[width * height * 4];
            GL.BindFramebuffer(FramebufferTarget.Framebuffer, _fbo);
            GL.ReadBuffer(ReadBufferMode.ColorAttachment0);
            GL.PixelStore(PixelStoreParameter.PackAlignment, 4);
            GL.ReadPixels(0, 0, width, height, OpenTK.Graphics.OpenGL4.PixelFormat.Bgra,
                PixelType.UnsignedByte, buffer);
            GL.BindFramebuffer(FramebufferTarget.Framebuffer, 0);

            var data = bitmap.LockBits(new Rectangle(0, 0, width, height),
                ImageLockMode.WriteOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            try
            {
                var row = new byte[width * 4];
                for (int y = 0; y < height; y++)
                {
                    int sourceRow = (height - 1 - y) * width * 4;
                    System.Buffer.BlockCopy(buffer, sourceRow, row, 0, row.Length);
                    Marshal.Copy(row, 0, IntPtr.Add(data.Scan0, y * data.Stride), row.Length);
                }
            }
            finally
            {
                bitmap.UnlockBits(data);
            }
        }

        // ---------------- 纹理 ----------------

        public void DrawTexture(TextureHandle texture, Rectangle dest, Rectangle? source = null,
            float opacity = 1f, float brightness = 1f, Color tintColor = default)
        {
            if (texture?.Bitmap == null || dest.Width <= 0 || dest.Height <= 0) return;

            Rectangle src = source ?? new Rectangle(0, 0, texture.Width, texture.Height);
            if (!TextureDrawMath.ClipSourceDest(new Size(texture.Width, texture.Height), src, dest, out src, out dest))
                return;

            DrawTextureCore(texture, dest.X, dest.Y, dest.Width, dest.Height, src,
                opacity, brightness, tintColor, smooth: false);
        }

        public void DrawTexture(TextureHandle texture, RectangleF dest, Rectangle? source = null,
            float opacity = 1f, float brightness = 1f, Color tintColor = default)
        {
            if (texture?.Bitmap == null || dest.Width <= 0f || dest.Height <= 0f) return;

            Rectangle src = source ?? new Rectangle(0, 0, texture.Width, texture.Height);
            if (!TextureDrawMath.ClipSourceDest(new Size(texture.Width, texture.Height), src, dest, out src, out dest))
                return;

            DrawTextureCore(texture, dest.X, dest.Y, dest.Width, dest.Height, src,
                opacity, brightness, tintColor, smooth: true);
        }

        /// <summary>四角亮度渐变绘制（光照）：角亮度乘到顶点色上，由 GPU 双线性插值。</summary>
        public void DrawTextureWithCorners(TextureHandle texture, Rectangle dest, Rectangle? source,
            float opacity, float brightness, Color tintColor,
            float tl, float tr, float bl, float br)
        {
            if (texture?.Bitmap == null || dest.Width <= 0 || dest.Height <= 0) return;

            Rectangle src = source ?? new Rectangle(0, 0, texture.Width, texture.Height);
            if (!TextureDrawMath.ClipSourceDest(new Size(texture.Width, texture.Height), src, dest, out src, out dest))
                return;

            int textureId = GetOrUploadTexture(texture, false);
            if (textureId == 0) return;

            src.Intersect(new Rectangle(0, 0, texture.Width, texture.Height));
            if (src.Width <= 0 || src.Height <= 0) return;

            opacity = Math.Clamp(opacity, 0f, 1f);
            brightness = Math.Max(0f, brightness);
            if (tintColor == default) tintColor = Color.White;
            opacity = Math.Clamp(opacity * tintColor.A / 255f, 0f, 1f);
            if (opacity <= 0f) return;

            float texW = texture.Width, texH = texture.Height;
            float u0 = src.Left / texW, u1 = src.Right / texW;
            float v0 = src.Top / texH, v1 = src.Bottom / texH;

            float r = brightness * tintColor.R / 255f;
            float g = brightness * tintColor.G / 255f;
            float b = brightness * tintColor.B / 255f;

            AppendQuadCorners(textureId, dest.X, dest.Y, dest.Right, dest.Bottom,
                u0, v0, u1, v1, r, g, b, opacity,
                Math.Max(0f, tl), Math.Max(0f, tr), Math.Max(0f, bl), Math.Max(0f, br));
        }

        private void DrawTextureCore(TextureHandle texture, float x, float y, float w, float h,
            Rectangle? source, float opacity, float brightness, Color tint, bool smooth)
        {
            if (texture?.Bitmap == null || w <= 0f || h <= 0f) return;

            int textureId = GetOrUploadTexture(texture, smooth);
            if (textureId == 0) return;

            Rectangle src = source ?? new Rectangle(0, 0, texture.Width, texture.Height);
            if (src.Width <= 0 || src.Height <= 0) return;
            // 越界裁剪已在两个 DrawTexture 重载里用 TextureDrawMath 完成（dest 同步收缩），
            // 这里的 Intersect 只作为兜底：此时 src 必然已经在界内，不会改变任何像素。
            src.Intersect(new Rectangle(0, 0, texture.Width, texture.Height));
            if (src.Width <= 0 || src.Height <= 0) return;

            opacity = Math.Clamp(opacity, 0f, 1f);
            brightness = Math.Max(0f, brightness);
            if (tint == default) tint = Color.White;
            opacity = Math.Clamp(opacity * tint.A / 255f, 0f, 1f);
            if (opacity <= 0f) return;

            float texW = texture.Width, texH = texture.Height;
            // 纹理第 0 行（v=0）就是 Bitmap 的第一行，而顶点坐标 y 也是从顶部向下增大，
            // 所以 u/v 直接线性映射即可，不能再做一次 1-v 翻转：
            // 翻转只在源矩形恰好是整图时才会互相抵消，一旦传了子矩形就会采样到错位的行。
            float u0 = src.Left / texW;
            float u1 = src.Right / texW;
            float v0 = src.Top / texH;
            float v1 = src.Bottom / texH;

            AppendQuad(textureId, x, y, x + w, y + h, u0, v0, u1, v1,
                brightness * tint.R / 255f, brightness * tint.G / 255f, brightness * tint.B / 255f,
                opacity);
        }

        private int GetOrUploadTexture(TextureHandle handle, bool smooth)
        {
            if (handle?.Bitmap == null) return 0;

            int wantedFilter = smooth ? 1 : 0;

            if (_textures.TryGetValue(handle, out TextureEntry existing) && existing.Id != 0)
            {
                // 位图被原地重绘（动画插值帧）时按版本号重新上传，否则画面会停在第一帧
                if (existing.Version != handle.ContentVersion)
                {
                    UploadBitmap(handle.Bitmap, existing.Id);
                    existing.Version = handle.ContentVersion;
                    existing.Filter = -1;   // 重新上传后过滤参数需要重新设置
                }

                // 过滤模式只在变化时设置，避免每帧数百次冗余的状态调用
                if (existing.Filter != wantedFilter)
                {
                    ApplyFilter(existing.Id, wantedFilter == 1);
                    existing.Filter = wantedFilter;
                }

                _textures[handle] = existing;
                return existing.Id;
            }

            int id = GL.GenTexture();
            GL.BindTexture(TextureTarget.Texture2D, id);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
            GL.BindTexture(TextureTarget.Texture2D, 0);

            UploadBitmap(handle.Bitmap, id);
            ApplyFilter(id, wantedFilter == 1);

            _textures[handle] = new TextureEntry
            {
                Id = id,
                Version = handle.ContentVersion,
                Filter = wantedFilter
            };
            _ownedTextures.Add(id);
            return id;
        }

        private void UploadBitmap(Bitmap bitmap, int id)
        {
            GL.BindTexture(TextureTarget.Texture2D, id);
            BitmapData data = bitmap.LockBits(new Rectangle(0, 0, bitmap.Width, bitmap.Height),
                ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            try
            {
                GL.PixelStore(PixelStoreParameter.UnpackAlignment, 4);
                GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rgba8,
                    bitmap.Width, bitmap.Height, 0, OpenTK.Graphics.OpenGL4.PixelFormat.Bgra, PixelType.UnsignedByte,
                    data.Scan0);
            }
            finally
            {
                bitmap.UnlockBits(data);
                GL.BindTexture(TextureTarget.Texture2D, 0);
            }
        }

        private static void ApplyFilter(int id, bool smooth)
        {
            GL.BindTexture(TextureTarget.Texture2D, id);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter,
                (int)(smooth ? TextureMinFilter.Linear : TextureMinFilter.Nearest));
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter,
                (int)(smooth ? TextureMagFilter.Linear : TextureMagFilter.Nearest));
            GL.BindTexture(TextureTarget.Texture2D, 0);
        }

        private struct TextureEntry
        {
            public int Id;
            public int Version;
            public int Filter;
        }

        // ---------------- 纯色几何 ----------------

        public void DrawRect(Rectangle rect, Color color)
        {
            if (rect.Width <= 0 || rect.Height <= 0 || color.A == 0) return;
            DrawSolidQuad(rect.Left, rect.Top, rect.Right, rect.Bottom, color);
        }

        public void DrawGlintOverlay(Rectangle dest, TextureHandle glintTexture, float timeSeconds)
        {
            if (glintTexture?.Bitmap == null || dest.Width <= 0 || dest.Height <= 0)
                return;

            Flush();
            int textureId = GetOrUploadTexture(glintTexture, smooth: true);
            if (textureId == 0)
                return;

            float x0 = dest.Left + _offsetX;
            float y0 = dest.Top + _offsetY;
            float x1 = dest.Right + _offsetX;
            float y1 = dest.Bottom + _offsetY;

            float[] vertices =
            {
                x0, y0, 0f, 0f,
                x1, y0, 1f, 0f,
                x0, y1, 0f, 1f,
                x1, y0, 1f, 0f,
                x1, y1, 1f, 1f,
                x0, y1, 0f, 1f,
            };

            GL.UseProgram(_glintProgram);
            GL.Uniform2(_glintHalfSize, _frameWidth * 0.5f, _frameHeight * 0.5f);
            GL.Uniform1(_glintSampler, 0);
            GL.Uniform1(_glintTime, timeSeconds);
            GL.ActiveTexture(TextureUnit.Texture0);
            GL.BindTexture(TextureTarget.Texture2D, textureId);

            GL.BindVertexArray(_glintVao);
            GL.BindBuffer(BufferTarget.ArrayBuffer, _glintVbo);
            GL.BufferData(BufferTarget.ArrayBuffer, vertices.Length * sizeof(float), IntPtr.Zero,
                BufferUsageHint.StreamDraw);
            GL.BufferSubData(BufferTarget.ArrayBuffer, IntPtr.Zero,
                vertices.Length * sizeof(float), vertices);
            GL.BlendFuncSeparate(BlendingFactorSrc.One, BlendingFactorDest.One,
                BlendingFactorSrc.Zero, BlendingFactorDest.One);
            GL.DrawArrays(PrimitiveType.Triangles, 0, 6);
            GL.BlendFuncSeparate(BlendingFactorSrc.SrcAlpha, BlendingFactorDest.OneMinusSrcAlpha,
                BlendingFactorSrc.One, BlendingFactorDest.OneMinusSrcAlpha);
            GL.BindVertexArray(0);
            GL.BindBuffer(BufferTarget.ArrayBuffer, 0);
        }

        public void DrawLine(Point start, Point end, Color color, float thickness, bool isDashed = false)
        {
            if (thickness <= 0f || color.A == 0) return;

            if (isDashed)
            {
                // 对齐 GDI+ 的 DashDot 节拍：[dash 3w][gap w][dot w][gap w]
                float length = (float)Math.Sqrt(
                    (end.X - start.X) * (end.X - start.X) + (end.Y - start.Y) * (end.Y - start.Y));
                if (length <= 0.01f) return;

                float unit = Math.Max(1f, thickness);
                float[] pattern = { unit * 3f, unit, unit, unit };
                float pos = 0f;
                int index = 0;
                while (pos < length)
                {
                    float span = Math.Min(pattern[index], length - pos);
                    bool draw = index % 2 == 0;
                    if (draw && span > 0.01f)
                    {
                        float t0 = pos / length;
                        float t1 = (pos + span) / length;
                        DrawThickLine(
                            start.X + (end.X - start.X) * t0, start.Y + (end.Y - start.Y) * t0,
                            start.X + (end.X - start.X) * t1, start.Y + (end.Y - start.Y) * t1,
                            color, thickness);
                    }
                    pos += span;
                    index = (index + 1) % pattern.Length;
                }
                return;
            }

            DrawThickLine(start.X, start.Y, end.X, end.Y, color, thickness);
        }

        private void DrawThickLine(float x0, float y0, float x1, float y1, Color color, float thickness)
        {
            float dx = x1 - x0, dy = y1 - y0;
            float len = (float)Math.Sqrt(dx * dx + dy * dy);
            if (len <= 0.0001f) return;

            // GDI+ 的 1px 线落在坐标的"前一格"（横线占 [y-1, y) 行，竖线占 [x-1, x) 列）。
            // GL 的 y 轴翻转会把线宽的 ±0.5 跨中偏移镜像到"后一格"，导致水平线与 GDI 差一行；
            // 竖线不受翻转影响，所以只对水平线做半像素补偿。
            if (Math.Abs(dy) < 0.0001f)
            {
                y0 -= 0.5f;
                y1 -= 0.5f;
            }

            float nx = -dy / len * thickness * 0.5f;
            float ny = dx / len * thickness * 0.5f;

            // 粗线用"白纹理 + 顶点色"的四边形表达，和其它几何一起合批
            if (_frameActive)
            {
                if (_batchFloats > 0 && _batchTexture != _whiteTexture) Flush();
                if (_batchFloats + VerticesPerQuad * FloatsPerVertex > _batch.Length) Flush();
                _batchTexture = _whiteTexture;

                float r = color.R / 255f, g = color.G / 255f, b = color.B / 255f, a = color.A / 255f;
                AppendVertex(x0 + nx, y0 + ny, 0f, 0f, r, g, b, a);
                AppendVertex(x1 + nx, y1 + ny, 0f, 0f, r, g, b, a);
                AppendVertex(x0 - nx, y0 - ny, 0f, 0f, r, g, b, a);
                AppendVertex(x1 + nx, y1 + ny, 0f, 0f, r, g, b, a);
                AppendVertex(x1 - nx, y1 - ny, 0f, 0f, r, g, b, a);
                AppendVertex(x0 - nx, y0 - ny, 0f, 0f, r, g, b, a);
            }
        }



        /// <summary>
        /// 合批：同一张贴图的四边形攒在一起，最后一次性 DrawArrays。
        /// 颜色走逐顶点属性（r,g,b 乘 RGB、a 乘 alpha），因此亮度/透明度不同的格子也能同批。
        /// </summary>
        private void AppendQuad(int textureId,
            float x0, float y0, float x1, float y1,
            float u0, float v0, float u1, float v1,
            float r, float g, float b, float a)
        {
            if (!_frameActive) return;

            if (_batchFloats > 0 && textureId != _batchTexture)
                Flush();
            if (_batchFloats + VerticesPerQuad * FloatsPerVertex > _batch.Length)
                Flush();

            _batchTexture = textureId;

            AppendVertex(x0, y0, u0, v0, r, g, b, a);
            AppendVertex(x1, y0, u1, v0, r, g, b, a);
            AppendVertex(x0, y1, u0, v1, r, g, b, a);
            AppendVertex(x1, y0, u1, v0, r, g, b, a);
            AppendVertex(x1, y1, u1, v1, r, g, b, a);
            AppendVertex(x0, y1, u0, v1, r, g, b, a);
        }

        private void AppendQuadCorners(int textureId,
            float x0, float y0, float x1, float y1,
            float u0, float v0, float u1, float v1,
            float r, float g, float b, float a,
            float tl, float tr, float bl, float br)
        {
            if (!_frameActive) return;

            const int vertices = 12;   // 4 个三角形绕中心，避免对角折痕
            if (_batchFloats > 0 && textureId != _batchTexture)
                Flush();
            if (_batchFloats + vertices * FloatsPerVertex > _batch.Length)
                Flush();

            _batchTexture = textureId;

            // 对角两个三角形插值出来的其实是"三角形线性"而不是双线性，
            // 四角色差明显时每格会出现一条斜折痕；补一个中心顶点（值取四角平均，
            // 正好等于双线性表面的中心值）拆成 4 个三角形，接缝随之消失。
            float cx = (x0 + x1) * 0.5f, cy = (y0 + y1) * 0.5f;
            float cu = (u0 + u1) * 0.5f, cv = (v0 + v1) * 0.5f;
            float cm = (tl + tr + bl + br) * 0.25f;

            AppendVertex(x0, y0, u0, v0, r, g, b, a, tl);
            AppendVertex(x1, y0, u1, v0, r, g, b, a, tr);
            AppendVertex(cx, cy, cu, cv, r, g, b, a, cm);

            AppendVertex(x1, y0, u1, v0, r, g, b, a, tr);
            AppendVertex(x1, y1, u1, v1, r, g, b, a, br);
            AppendVertex(cx, cy, cu, cv, r, g, b, a, cm);

            AppendVertex(x1, y1, u1, v1, r, g, b, a, br);
            AppendVertex(x0, y1, u0, v1, r, g, b, a, bl);
            AppendVertex(cx, cy, cu, cv, r, g, b, a, cm);

            AppendVertex(x0, y1, u0, v1, r, g, b, a, bl);
            AppendVertex(x0, y0, u0, v0, r, g, b, a, tl);
            AppendVertex(cx, cy, cu, cv, r, g, b, a, cm);
        }

        private void AppendVertex(float x, float y, float u, float v,
            float r, float g, float b, float a, float brightness = 1f)
        {
            int i = _batchFloats;
            _batch[i] = x + _offsetX;
            _batch[i + 1] = y + _offsetY;
            _batch[i + 2] = u;
            _batch[i + 3] = v;
            _batch[i + 4] = r;
            _batch[i + 5] = g;
            _batch[i + 6] = b;
            _batch[i + 7] = a;
            _batch[i + 8] = brightness;
            _batchFloats = i + FloatsPerVertex;
        }

        /// <summary>把攒下的顶点一次性提交。裁剪/贴图变化/回读前都必须先 Flush。</summary>
        private void Flush()
        {
            if (_batchFloats == 0) return;

            GL.UseProgram(_program);
            GL.Uniform2(_halfSize, _frameWidth * 0.5f, _frameHeight * 0.5f);
            GL.Uniform1(_sampler, 0);
            GL.ActiveTexture(TextureUnit.Texture0);
            GL.BindTexture(TextureTarget.Texture2D, _batchTexture);

            GL.BindVertexArray(_vao);
            GL.BindBuffer(BufferTarget.ArrayBuffer, _vbo);
            int bytes = _batchFloats * sizeof(float);
            // orphan：先丢弃旧内容再写入，避免与上一次绘制同步等待
            GL.BufferData(BufferTarget.ArrayBuffer, bytes, IntPtr.Zero, BufferUsageHint.StreamDraw);
            GL.BufferSubData(BufferTarget.ArrayBuffer, IntPtr.Zero, bytes, _batch);
            GL.DrawArrays(PrimitiveType.Triangles, 0, _batchFloats / FloatsPerVertex);
            GL.BindVertexArray(0);
            GL.BindBuffer(BufferTarget.ArrayBuffer, 0);

            _batchFloats = 0;
        }

        private void DrawSolidQuad(float x0, float y0, float x1, float y1, Color color)
        {
            if (color.A == 0) return;
            AppendQuad(_whiteTexture, x0, y0, x1, y1, 0f, 0f, 1f, 1f,
                color.R / 255f, color.G / 255f, color.B / 255f, color.A / 255f);
        }

        // ---------------- 裁剪 ----------------

        public void PushClip(Rectangle rect)
        {
            Flush();
            Rectangle next = rect;
            if (_clipStack.Count > 0)
            {
                Rectangle current = _clipStack[_clipStack.Count - 1];
                next = Rectangle.Intersect(current, rect);
            }
            _clipStack.Add(next);
            ApplyScissor(next);
        }

        /// <summary>
        /// GDI 的 ExcludeClip 在 GL 里需要 stencil 才能精确表达。
        /// 这里退化为"不裁剪"：接触阴影可能在相邻格多画一像素，
        /// 视觉上几乎不可见，换取实现简单与稳定。
        ///
        /// 需要真排他裁剪的调用方（粒子遮挡）请先查 <see cref="SupportsExcludeClip"/>，
        /// 为 false 时自行拆矩形后用 <see cref="PushClip"/>。
        /// </summary>
        public void PushExcludeClip(Rectangle rect)
        {
            Flush();
            _clipStack.Add(_clipStack.Count > 0 ? _clipStack[_clipStack.Count - 1] : new Rectangle(0, 0, _frameWidth, _frameHeight));
            if (!_excludeWarned)
            {
                _excludeWarned = true;
                Logger.Info("GL", "PushExcludeClip is approximated (no exclusion) in the OpenGL backend.");
            }
            ApplyScissor(_clipStack[_clipStack.Count - 1]);
        }

        /// <summary>GL 需要 stencil 才能做排他裁剪，所以本后端不支持。</summary>
        public bool SupportsExcludeClip => false;

        public void PopClip()
        {
            if (_clipStack.Count == 0) return;
            Flush();
            _clipStack.RemoveAt(_clipStack.Count - 1);
            if (_clipStack.Count == 0)
                GL.Disable(EnableCap.ScissorTest);
            else
                ApplyScissor(_clipStack[_clipStack.Count - 1]);
        }

        private void ApplyScissor(Rectangle rect)
        {
            // 裁剪矩形用世界坐标表达，先平移到帧坐标再交给 scissor
            int sx = rect.X + _offsetX;
            int sy = rect.Y + _offsetY;
            GL.Enable(EnableCap.ScissorTest);
            // GL 的 scissor 原点在左下角
            int y = _frameHeight - (sy + rect.Height);
            GL.Scissor(sx, y, Math.Max(0, rect.Width), Math.Max(0, rect.Height));
        }

        public void SetOffset(int x, int y)
        {
            if (_offsetX == x && _offsetY == y) return;
            _offsetX = x;
            _offsetY = y;

            // 平移变了，已入批的四边形还是旧坐标，先发出去；scissor 也要跟着挪
            Flush();
            if (_clipStack.Count > 0)
                ApplyScissor(_clipStack[_clipStack.Count - 1]);
        }

        // ---------------- FBO ----------------

        private void EnsureFramebuffer(int width, int height)
        {
            if (_fbo != 0 && _frameWidth == width && _frameHeight == height)
                return;

            ReleaseFramebuffer();

            _frameWidth = width;
            _frameHeight = height;

            _frameTexture = GL.GenTexture();
            GL.BindTexture(TextureTarget.Texture2D, _frameTexture);
            GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rgba8, width, height, 0,
                OpenTK.Graphics.OpenGL4.PixelFormat.Rgba, PixelType.UnsignedByte, IntPtr.Zero);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
            GL.BindTexture(TextureTarget.Texture2D, 0);

            _fbo = GL.GenFramebuffer();
            GL.BindFramebuffer(FramebufferTarget.Framebuffer, _fbo);
            GL.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0,
                TextureTarget.Texture2D, _frameTexture, 0);

            var status = GL.CheckFramebufferStatus(FramebufferTarget.Framebuffer);
            if (status != FramebufferErrorCode.FramebufferComplete)
                throw new InvalidOperationException("OpenGL FBO incomplete: " + status);

            GL.BindFramebuffer(FramebufferTarget.Framebuffer, 0);
        }

        private void ReleaseFramebuffer()
        {
            if (_fbo != 0)
            {
                GL.DeleteFramebuffer(_fbo);
                _fbo = 0;
            }
            if (_frameTexture != 0)
            {
                GL.DeleteTexture(_frameTexture);
                _frameTexture = 0;
            }
            _frameWidth = 0;
            _frameHeight = 0;
        }

        // ---------------- 着色器 ----------------

        private static int CreateProgram(string vertexSource, string fragmentSource)
        {
            int vs = CompileShader(ShaderType.VertexShader, vertexSource);
            int fs = CompileShader(ShaderType.FragmentShader, fragmentSource);

            int program = GL.CreateProgram();
            GL.AttachShader(program, vs);
            GL.AttachShader(program, fs);
            GL.LinkProgram(program);
            GL.GetProgram(program, GetProgramParameterName.LinkStatus, out int linked);
            if (linked == 0)
                throw new InvalidOperationException("Shader link failed: " + GL.GetProgramInfoLog(program));

            GL.DetachShader(program, vs);
            GL.DetachShader(program, fs);
            GL.DeleteShader(vs);
            GL.DeleteShader(fs);
            return program;
        }

        private static int CompileShader(ShaderType type, string source)
        {
            int shader = GL.CreateShader(type);
            // 显式传长度：OpenTK 的 ShaderSource(int,string) 按字符数换算，
            // 源码必须保持纯 ASCII，否则会被截断成 "pre-mature EOF"。
            GL.ShaderSource(shader, 1, new[] { source }, new[] { source.Length });
            GL.CompileShader(shader);
            GL.GetShader(shader, ShaderParameter.CompileStatus, out int ok);
            if (ok == 0)
                throw new InvalidOperationException($"{type} compile failed: {GL.GetShaderInfoLog(shader)}");
            return shader;
        }

        // ---------------- 清理 ----------------

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            ReleaseFramebuffer();

            foreach (int id in _ownedTextures)
                GL.DeleteTexture(id);
            _ownedTextures.Clear();
            _textures.Clear();

            if (_vbo != 0) GL.DeleteBuffer(_vbo);
            if (_vao != 0) GL.DeleteVertexArray(_vao);
            if (_program != 0) GL.DeleteProgram(_program);
            if (_glintVbo != 0) GL.DeleteBuffer(_glintVbo);
            if (_glintVao != 0) GL.DeleteVertexArray(_glintVao);
            if (_glintProgram != 0) GL.DeleteProgram(_glintProgram);
            if (_whiteTexture != 0) GL.DeleteTexture(_whiteTexture);

            GL.Disable(EnableCap.ScissorTest);
        }
    }
}
