// Designed & Programmed By Theseus_Xiusi
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using OpenTK.Graphics.OpenGL4;
using OpenTK.Mathematics;
using OpenTK.Windowing.Common;
using OpenTK.Windowing.Desktop;

namespace MCDesktop
{
    /// <summary>
    /// OpenGL 渲染宿主。
    ///
    /// 设计取舍：窗口本身仍然是 <see cref="RenderHostBase"/>（Form），因此置顶、焦点检测、
    /// 编辑模式、逐格 WM_NCHITTEST 鼠标穿透、键盘快捷键、UI 指令分发全部与 GDI 版**逐行共享**。
    /// OpenGL 只负责"怎么画"：单独创建一个隐藏的 NativeWindow 承载 GL 上下文，
    /// 渲染到 FBO 后用 PBO 双缓冲异步回读，再以分层窗口提交到本窗体的 HWND。
    ///
    /// 这样硬件加速失败时只需把配置改回 false（或让初始化抛异常自动回退），
    /// 窗口行为不会发生任何变化。
    /// </summary>
    public sealed class GlRenderHost : RenderHostBase
    {
        private const byte AcSrcOver = 0x00;
        private const byte AcSrcAlpha = 0x01;
        private const uint UlwAlpha = 0x02;

        private NativeWindow _glWindow;
        private OpenGlRenderContext _gl;
        private bool _usingGl;

        private readonly int[] _pbo = new int[2];
        private int _pboWrite;
        private int _pboRead = 1;
        private bool _pboReady;
        private bool _timerPeriodRaised;

        [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
        private static extern uint timeBeginPeriod(uint period);

        [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
        private static extern uint timeEndPeriod(uint period);

        private IntPtr _screenDc;
        private IntPtr _memDc;
        private IntPtr _dib;
        private IntPtr _dibOld;
        private IntPtr _dibBits;
        private int _surfaceWidth;
        private int _surfaceHeight;

        // 布局给出的权威窗口位置。分层窗口的 UpdateLayeredWindow 会按 pptDst 重新摆放窗口，
        // 若用 Left/Top 会在缩放热切换时沿用旧位置，导致窗口从左上角向外扩、跑到屏幕外。
        private int _frameDstX = int.MinValue;
        private int _frameDstY = int.MinValue;
        private byte[] _pixels = Array.Empty<byte>();

        public GlRenderHost(string root) : base(root)
        {
            Logger.Info("Host", "Renderer backend: OpenGL (hardware accelerated).");
        }

        // 静态背景缓存：世界烘焙成"每层一张中性位图 + 静止合成位图"，
        // 每帧只做 1 次 blit（渐变时逐层合成）+ 动态层 + 粒子。
        // 烘焙走 GDI bake 上下文（GetOffscreenBakeContext），输出 straight alpha 可直接上传。
        protected override bool SupportsBackdropCache => true;

        protected override bool IsHardwareAccelerated => _usingGl;

        /// <summary>
        /// 是否放弃"整屏合成缓存"，每帧直接合成各层。
        /// 开了静态缓存后只有图层渐变期间才需要逐层合成，所以这里恒为 false。
        /// </summary>
        protected override bool DirectLayerComposite => false;

        /// <summary>GL 每帧主动提交像素：分层窗口内容需要持续重推，静止时也必须重绘。</summary>
        protected override bool ContinuousRender => _usingGl;

        /// <summary>只有真正跑在 GL 上才支持"窗口大于世界、粒子飘出世界"。</summary>
        protected override bool SupportsParticleOverflow => _usingGl;

        protected override IRenderContext CreateRenderContext()
        {
            try
            {
                CreateGlContext();
                _usingGl = true;
                return _gl!;
            }
            catch (Exception ex)
            {
                Logger.Error("Host", "OpenGL init failed, falling back to GDI+: " + ex);
                TearDownGl();
                _usingGl = false;
                return new GdiRenderContext(Handle);
            }
        }

        private void CreateGlContext()
        {
            var settings = new NativeWindowSettings
            {
                ClientSize = new Vector2i(16, 16),
                Title = "MCDesktop GL context",
                WindowBorder = WindowBorder.Hidden,
                StartVisible = false,
                StartFocused = false,
                IsEventDriven = false,
                APIVersion = new Version(3, 3),
                Profile = ContextProfile.Core,
                Vsync = VSyncMode.Off,
                NumberOfSamples = 0,
            };

            _glWindow = new NativeWindow(settings);
            _glWindow.MakeCurrent();

            Logger.Info("GL", $"vendor={GL.GetString(StringName.Vendor)} " +
                              $"renderer={GL.GetString(StringName.Renderer)} " +
                              $"version={GL.GetString(StringName.Version)}");

            GpuBootstrap.ActiveGlRenderer =
                $"{(GL.GetString(StringName.Vendor) ?? "?")} / {(GL.GetString(StringName.Renderer) ?? "?")}";

            VerifyGpuSelection();

            _gl = new OpenGlRenderContext();

            for (int i = 0; i < 2; i++)
            {
                _pbo[i] = GL.GenBuffer();
                GL.BindBuffer(BufferTarget.PixelPackBuffer, _pbo[i]);
                GL.BufferData(BufferTarget.PixelPackBuffer, 16 * 16 * 4, IntPtr.Zero,
                    BufferUsageHint.StreamRead);
            }
            GL.BindBuffer(BufferTarget.PixelPackBuffer, 0);
        }

        /// <summary>
        /// 校验 OpenGL 实际跑在哪块显卡上。真正要防的是“掉到软件渲染”，
        /// 其次是“没落到首选的独显”；两种都只记日志，不改行为。
        /// </summary>
        private static void VerifyGpuSelection()
        {
            string vendor = GL.GetString(StringName.Vendor) ?? string.Empty;
            string renderer = GL.GetString(StringName.Renderer) ?? string.Empty;
            string combined = vendor + " " + renderer;

            if (IsSoftwareRenderer(combined))
            {
                Logger.Warn("GL", $"Running on a software rasterizer ({renderer}); " +
                                  "hardware acceleration is not active.");
                return;
            }

            System.Collections.Generic.IReadOnlyList<string> known = GpuBootstrap.AvailableGlVendors;
            if (known == null || known.Count == 0)
                return;   // 没有枚举信息（例如 --no-gpu-bootstrap），不做判断

            bool knownAdapter = false;
            for (int i = 0; i < known.Count; i++)
            {
                if (VendorMatches(combined, known[i])) { knownAdapter = true; break; }
            }

            if (!knownAdapter)
            {
                Logger.Info("GL", $"Running on '{renderer}' (vendor '{vendor}'), " +
                                  "which is not among the DXGI adapters; leaving it as is.");
                return;
            }

            string expected = GpuBootstrap.ExpectedGlVendor;
            if (string.IsNullOrEmpty(expected))
                Logger.Info("GL", $"Running on {vendor} ({renderer}) - usable adapter.");
            else if (VendorMatches(combined, expected))
                Logger.Info("GL", $"GPU preference honoured: running on {vendor} ({expected}).");
            else
                Logger.Info("GL", $"Running on {vendor}; a usable adapter but not the preferred " +
                                  $"'{expected}' (MUX / driver choice).");
        }

        private static bool VendorMatches(string combined, string keyword) =>
            keyword == "AMD"
                ? combined.IndexOf("AMD", StringComparison.OrdinalIgnoreCase) >= 0 ||
                  combined.IndexOf("ATI", StringComparison.OrdinalIgnoreCase) >= 0
                : combined.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0;

        private static bool IsSoftwareRenderer(string combined) =>
            combined.IndexOf("Basic Render", StringComparison.OrdinalIgnoreCase) >= 0 ||
            combined.IndexOf("llvmpipe", StringComparison.OrdinalIgnoreCase) >= 0 ||
            combined.IndexOf("GDI Generic", StringComparison.OrdinalIgnoreCase) >= 0 ||
            combined.IndexOf("Software Rasterizer", StringComparison.OrdinalIgnoreCase) >= 0;

        private void TearDownGl()        {
            // 删除 GL 资源前必须先让 context current（上一次 MakeCurrent 可能已是上一帧的事）
            if (_glWindow != null)
            {
                try { _glWindow.MakeCurrent(); }
                catch (Exception) { }
            }

            try { _gl?.Dispose(); } catch (Exception) { }
            _gl = null;

            if (_glWindow != null)
            {
                try
                {
                    foreach (int id in _pbo)
                        if (id != 0) GL.DeleteBuffer(id);
                    _glWindow.Dispose();
                }
                catch (Exception) { }
                _glWindow = null;
            }

            for (int i = 0; i < _pbo.Length; i++) _pbo[i] = 0;
            _pboReady = false;
        }

        protected override void OnRenderFrame(int width, int height, int dstX, int dstY)
        {
            _frameDstX = dstX;
            _frameDstY = dstY;
            _glWindow?.MakeCurrent();

            // 画进 FBO（OpenGlRenderContext.Present 是 no-op）
            RendererInstance?.Render(width, height, dstX, dstY, GlobalAlpha);

            if (!_usingGl || _gl == null)
                return;

            PresentFromFbo(width, height, GlobalAlpha);
        }

        /// <summary>
        /// 缩放的即时预览：Renderer 把上一帧拉伸画进 FBO，这里负责回读并提交到分层窗口
        /// （OpenGlRenderContext.Present 是 no-op，不提交就看不到）。
        /// </summary>
        protected override bool PushScaledPreviewFrame(int width, int height, int dstX, int dstY)
        {
            _frameDstX = dstX;
            _frameDstY = dstY;
            _glWindow?.MakeCurrent();

            if (RendererInstance?.PushScaledPreview(width, height, dstX, dstY) != true)
                return false;

            if (_usingGl && _gl != null)
                PresentFromFbo(width, height, GlobalAlpha);

            return true;
        }

        /// <summary>
        /// 高精度定时器只在"持续出帧"期间持有：渲染循环空转时立刻交还，
        /// 否则整个系统都被锁在 1ms 的时钟精度上，空闲功耗下不来。
        /// </summary>
        protected override void OnRenderActivityChanged(bool active)
        {
            if (!_usingGl) return;

            if (active)
            {
                if (_timerPeriodRaised) return;
                _timerPeriodRaised = timeBeginPeriod(1) == 0;
                if (_timerPeriodRaised) Logger.Info("GL", "High-resolution timer acquired (1ms).");
            }
            else
            {
                if (!_timerPeriodRaised) return;
                timeEndPeriod(1);
                _timerPeriodRaised = false;
                Logger.Info("GL", "High-resolution timer released (render loop idle).");
            }
        }

        /// <summary>
        /// 静止画面：把上一帧的 DIB 重新提交一次即可，不需要重渲染，也不需要回读。
        /// 只有尺寸/后端不匹配时（例如刚 resize）才退回完整渲染。
        /// </summary>
        protected override void RepushFrame(int width, int height, int dstX, int dstY)
        {
            _frameDstX = dstX;
            _frameDstY = dstY;

            if (_usingGl && _dib != IntPtr.Zero && _dibBits != IntPtr.Zero &&
                _surfaceWidth == width && _surfaceHeight == height)
            {
                SubmitLayered(width, height, GlobalAlpha);
                return;
            }

            base.RepushFrame(width, height, dstX, dstY);
        }

        /// <summary>FBO → PBO（异步）→ 上一帧的 PBO → DIB → UpdateLayeredWindow。</summary>
        private void PresentFromFbo(int width, int height, byte alpha)
        {
            EnsureSurface(width, height);

            GL.BindFramebuffer(FramebufferTarget.Framebuffer, _gl!.FrameFramebuffer);
            GL.ReadBuffer(ReadBufferMode.ColorAttachment0);

            GL.BindBuffer(BufferTarget.PixelPackBuffer, _pbo[_pboWrite]);
            GL.BufferData(BufferTarget.PixelPackBuffer, _pixels.Length, IntPtr.Zero,
                BufferUsageHint.StreamRead);   // orphan，避免等待上一帧
            GL.ReadPixels(0, 0, width, height, PixelFormat.Bgra, PixelType.UnsignedByte, IntPtr.Zero);
            GL.BindBuffer(BufferTarget.PixelPackBuffer, 0);
            GL.BindFramebuffer(FramebufferTarget.Framebuffer, 0);

            // 双 PBO 交替是为了在连续出帧时用"上一帧的回读结果"掩盖回读延迟，
            // 但孤立的一帧（静止画面里改了一次方块/悬停）若也这么干，
            // 提交上去的就是上一次的画面，屏幕会停在旧内容上——这时必须同步取刚写完的那个。
            if (_pboReady && !ImmediatePresent)
            {
                GL.BindBuffer(BufferTarget.PixelPackBuffer, _pbo[_pboRead]);
            }
            else
            {
                GL.BindBuffer(BufferTarget.PixelPackBuffer, _pbo[_pboWrite]);
            }

            IntPtr mapped = GL.MapBufferRange(BufferTarget.PixelPackBuffer, IntPtr.Zero,
                _pixels.Length, MapBufferAccessMask.MapReadBit);
            if (mapped != IntPtr.Zero)
            {
                try
                {
                    Marshal.Copy(mapped, _pixels, 0, _pixels.Length);
                }
                finally
                {
                    GL.UnmapBuffer(BufferTarget.PixelPackBuffer);
                    GL.BindBuffer(BufferTarget.PixelPackBuffer, 0);
                }

                Marshal.Copy(_pixels, 0, _dibBits, _pixels.Length);
                SubmitLayered(width, height, alpha);

            }
            else
            {
                GL.BindBuffer(BufferTarget.PixelPackBuffer, 0);
                Logger.Warn("GL", "MapBufferRange returned NULL; frame skipped.");
            }

            (_pboWrite, _pboRead) = (_pboRead, _pboWrite);
            _pboReady = true;
        }

        private void EnsureSurface(int width, int height)
        {
            if (_dib != IntPtr.Zero && _surfaceWidth == width && _surfaceHeight == height)
                return;

            ReleaseSurface();

            _surfaceWidth = width;
            _surfaceHeight = height;
            _pixels = new byte[width * height * 4];

            _screenDc = GetDC(IntPtr.Zero);
            _memDc = CreateCompatibleDC(_screenDc);

            var bmi = new BitmapInfo
            {
                Header = new BitmapInfoHeader
                {
                    Size = Marshal.SizeOf<BitmapInfoHeader>(),
                    Width = width,
                    // 正数高度 = 自下而上，与 glReadPixels 一致，免翻转
                    Height = height,
                    Planes = 1,
                    BitCount = 32,
                    Compression = 0,
                    SizeImage = (uint)(width * height * 4),
                },
            };

            _dib = CreateDIBSection(_memDc, ref bmi, 0, out _dibBits, IntPtr.Zero, 0);
            if (_dib == IntPtr.Zero || _dibBits == IntPtr.Zero)
                throw new InvalidOperationException("CreateDIBSection failed: " + Marshal.GetLastWin32Error());

            _dibOld = SelectObject(_memDc, _dib);

            // PBO 按新尺寸重新分配
            if (_glWindow != null)
            {
                _glWindow.MakeCurrent();
                for (int i = 0; i < 2; i++)
                {
                    if (_pbo[i] == 0) _pbo[i] = GL.GenBuffer();
                    GL.BindBuffer(BufferTarget.PixelPackBuffer, _pbo[i]);
                    GL.BufferData(BufferTarget.PixelPackBuffer, _pixels.Length, IntPtr.Zero,
                        BufferUsageHint.StreamRead);
                }
                GL.BindBuffer(BufferTarget.PixelPackBuffer, 0);
            }
            _pboReady = false;

            Logger.Info("GL", $"surface {width}x{height} ready");
        }

        private void ReleaseSurface()
        {
            if (_dibOld != IntPtr.Zero && _memDc != IntPtr.Zero)
                SelectObject(_memDc, _dibOld);
            if (_dib != IntPtr.Zero) DeleteObject(_dib);
            if (_memDc != IntPtr.Zero) DeleteDC(_memDc);
            if (_screenDc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, _screenDc);

            _dib = IntPtr.Zero;
            _dibOld = IntPtr.Zero;
            _memDc = IntPtr.Zero;
            _screenDc = IntPtr.Zero;
            _dibBits = IntPtr.Zero;
        }

        private void SubmitLayered(int width, int height, byte alpha)
        {
            var dst = new NativePoint
            {
                X = _frameDstX == int.MinValue ? Left : _frameDstX,
                Y = _frameDstY == int.MinValue ? Top : _frameDstY,
            };
            var size = new NativeSize { Width = width, Height = height };
            var src = new NativePoint { X = 0, Y = 0 };
            var blend = new BlendFunction
            {
                BlendOp = AcSrcOver,
                BlendFlags = 0,
                SourceConstantAlpha = alpha,
                AlphaFormat = AcSrcAlpha,
            };

            if (!UpdateLayeredWindow(Handle, _screenDc, ref dst, ref size, _memDc, ref src,
                    0, ref blend, UlwAlpha))
            {
                Logger.Warn("GL", "UpdateLayeredWindow failed: " + Marshal.GetLastWin32Error());
            }
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            if (_timerPeriodRaised)
            {
                timeEndPeriod(1);
                _timerPeriodRaised = false;
            }

            ReleaseSurface();
            TearDownGl();
            base.OnHandleDestroyed(e);
        }

        // ---------------- Win32 ----------------

        [StructLayout(LayoutKind.Sequential)]
        private struct NativePoint
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeSize
        {
            public int Width;
            public int Height;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        private struct BlendFunction
        {
            public byte BlendOp;
            public byte BlendFlags;
            public byte SourceConstantAlpha;
            public byte AlphaFormat;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BitmapInfoHeader
        {
            public int Size;
            public int Width;
            public int Height;
            public short Planes;
            public short BitCount;
            public uint Compression;
            public uint SizeImage;
            public int XPelsPerMeter;
            public int YPelsPerMeter;
            public uint ClrUsed;
            public uint ClrImportant;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BitmapInfo
        {
            public BitmapInfoHeader Header;
            public uint Colors;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst,
            ref NativePoint pptDst, ref NativeSize psize, IntPtr hdcSrc, ref NativePoint pptSrc,
            int crKey, ref BlendFunction pblend, uint dwFlags);

        [DllImport("user32.dll")]
        private static extern IntPtr GetDC(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern bool DeleteDC(IntPtr hdc);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BitmapInfo pbmi, uint usage,
            out IntPtr ppvBits, IntPtr hSection, uint offset);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hObject);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern bool DeleteObject(IntPtr hObject);
    }
}
