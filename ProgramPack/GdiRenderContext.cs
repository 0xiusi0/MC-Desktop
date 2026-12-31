// Designed & Programmed By Theseus_Xiusi
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace MCDesktop
{
    public sealed class GdiRenderContext : IRenderContext
    {
        private const uint UlwAlpha = 0x02;
        private const byte AcSrcOver = 0x00;
        private const byte AcSrcAlpha = 0x01;

        private readonly IntPtr _hwnd;
        private Bitmap _buffer;         // 当前帧的绘制目标（离屏时可能是外部位图）
        private Bitmap _ownedBuffer;    // 内部复用的屏幕缓冲
        private Graphics _graphics;
        private bool _isOffscreen;

        // ---------- 直接像素模式 ----------
        // 离屏烘焙时把目标位图 LockBits 住，自己按像素写：
        // GDI+ 的 DrawImage 每调一次都有固定开销（实测 32×32 铺满一张 1536² 画布要 250ms+），
        // 而一次烘焙要画几千张，直写像素能快一个数量级。
        // 只有离屏烘焙走这条路；屏幕路径与需要 GDI+ 的图形（线段/旋转贴图）仍用 Graphics。
        private bool _useDirect;
        private BitmapData _directData;
        private IntPtr _directScan0;
        private int _directStride;
        private int _directWidth;
        private int _directHeight;
        private Rectangle _clip;
        private readonly Stack<(Rectangle Clip, int Excludes)> _clipStack = new();
        private readonly List<Rectangle> _excludes = new();

        // 整帧坐标平移：世界坐标 → 位图坐标。
        // 窗口比世界多一圈粒子 padding 时，世界内容整体平移 (_offsetX, _offsetY)。
        private int _offsetX;
        private int _offsetY;



        [StructLayout(LayoutKind.Sequential)]
        private struct PointNative
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SizeNative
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

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UpdateLayeredWindow(
            IntPtr hwnd,
            IntPtr hdcDst,
            ref PointNative pptDst,
            ref SizeNative psize,
            IntPtr hdcSrc,
            ref PointNative pptSrc,
            uint crKey,
            ref BlendFunction pblend,
            uint dwFlags);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr GetDC(IntPtr hwnd);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hObject);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern bool DeleteObject(IntPtr hObject);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern bool DeleteDC(IntPtr hdc);

        public GdiRenderContext(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero)
                throw new ArgumentException("A valid window handle is required.", nameof(hwnd));
            _hwnd = hwnd;
        }

        public void BeginFrame(int width, int height, Bitmap targetBitmap = null)
        {
            if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
            if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height));

            EndFrameDrawing();

            if (targetBitmap != null)
            {
                // 离屏模式：直接画到调用方的位图，上下文不持有所有权
                _buffer = targetBitmap;
                _isOffscreen = true;
                _useDirect = true;
            }
            else
            {
                if (_ownedBuffer == null ||
                    _ownedBuffer.Width != width || _ownedBuffer.Height != height)
                {
                    _ownedBuffer?.Dispose();
                    _ownedBuffer = new Bitmap(width, height, PixelFormat.Format32bppArgb);
                }
                _buffer = _ownedBuffer;
                _isOffscreen = false;
                _useDirect = false;
                _graphics = CreateGraphicsFor(_buffer);
            }

            _directWidth = width;
            _directHeight = height;
            _clip = new Rectangle(0, 0, width, height);
            _clipStack.Clear();
            _excludes.Clear();

            // 新的一帧默认没有平移：绘制离屏位图（图层/合成缓存）时绝不能带着屏幕帧的 offset，
            // 否则内容会在位图里被平移一次、贴到屏幕时再平移一次，方块就错位了。
            _offsetX = 0;
            _offsetY = 0;

            if (_useDirect)
                LockDirect();
        }

        // ---------- 直接像素模式的底层工具 ----------

        private void LockDirect()
        {
            if (_buffer == null || _directData != null) return;
            _directData = _buffer.LockBits(
                new Rectangle(0, 0, _buffer.Width, _buffer.Height),
                ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
            _directScan0 = _directData.Scan0;
            _directStride = _directData.Stride;
        }

        private void UnlockDirect()
        {
            if (_directData == null) return;
            if (_buffer != null) _buffer.UnlockBits(_directData);
            _directData = null;
            _directScan0 = IntPtr.Zero;
        }

        /// <summary>需要 GDI+ 图形时临时切过去（解锁 → 建 Graphics）；之后可再切回来。</summary>
        private Graphics EnsureGraphics()
        {
            if (_graphics != null) return _graphics;
            UnlockDirect();
            _graphics = CreateGraphicsFor(_buffer);
            ApplyOffsetToGraphics();
            ApplyClipToGraphics();
            return _graphics;
        }

        /// <summary>用完 GDI+ 后回到直接像素模式。</summary>
        private void ReleaseGraphics()
        {
            if (_graphics == null) return;
            _graphics.Flush();
            _graphics.Dispose();
            _graphics = null;
            if (_useDirect) LockDirect();
        }

        /// <summary>直写通道是否可用：像素内存已锁定且没有 GDI+ 持有位图。</summary>
        private bool DirectWriteReady => _useDirect && _directScan0 != IntPtr.Zero;

        /// <summary>需要直写时，把位图从 GDI+ 手里收回来并重新锁定像素内存。</summary>
        private void EnsureDirect()
        {
            if (_graphics != null) ReleaseGraphics();
            if (_useDirect) LockDirect();
        }

        private void EndFrameDrawing()
        {
            if (_graphics != null)
            {
                _graphics.Flush();
                _graphics.Dispose();
                _graphics = null;
            }
            UnlockDirect();
        }

        private static Graphics CreateGraphicsFor(Bitmap bitmap)
        {
            Graphics graphics = Graphics.FromImage(bitmap);
            graphics.SmoothingMode = SmoothingMode.None;
            graphics.InterpolationMode = InterpolationMode.NearestNeighbor;
            graphics.PixelOffsetMode = PixelOffsetMode.Half;
            return graphics;
        }

        /// <summary>把整帧平移应用到 GDI+：之后所有绘制都在世界坐标里进行。</summary>
        private void ApplyOffsetToGraphics()
        {
            if (_graphics == null) return;
            _graphics.ResetTransform();
            if (_offsetX != 0 || _offsetY != 0)
                _graphics.TranslateTransform(_offsetX, _offsetY);
        }

        public void SetOffset(int x, int y)
        {
            if (_offsetX == x && _offsetY == y) return;
            _offsetX = x;
            _offsetY = y;
            if (_graphics != null)
            {
                ApplyOffsetToGraphics();
                ApplyClipToGraphics();
            }
        }

        private void ApplyClipToGraphics()
        {
            if (_graphics == null) return;
            // 平移已生效，这里的矩形都用世界坐标表达；整帧范围就是窗口的反向平移
            _graphics.SetClip(new Rectangle(-_offsetX, -_offsetY, _directWidth, _directHeight),
                CombineMode.Replace);
            if (_clip.Width > 0 && _clip.Height > 0)
                _graphics.SetClip(_clip, CombineMode.Intersect);
            for (int i = 0; i < _excludes.Count; i++)
                _graphics.ExcludeClip(_excludes[i]);
        }

        public void Clear()
        {
            if (_useDirect)
            {
                EnsureDirect();
                if (!DirectWriteReady) return;
                unsafe
                {
                    new Span<byte>((void*)_directScan0, _directStride * _directHeight).Clear();
                }
                return;
            }

            if (_graphics == null)
                throw new InvalidOperationException("BeginFrame must be called before drawing.");
            _graphics.Clear(Color.Transparent);
        }

        public void DrawTexture(
            TextureHandle texture,
            Rectangle dest,
            Rectangle? source = null,
            float opacity = 1f,
            float brightness = 1f,
            Color tintColor = default)
        {
            if (texture?.Bitmap == null || dest.Width <= 0 || dest.Height <= 0)
                return;

            Rectangle sourceRect = source ?? new Rectangle(0, 0, texture.Width, texture.Height);
            if (sourceRect.Width <= 0 || sourceRect.Height <= 0)
                return;

            opacity = Math.Clamp(opacity, 0f, 1f);
            brightness = Math.Max(0f, brightness);
            if (tintColor == default)
                tintColor = Color.White;
            opacity = Math.Clamp(opacity * tintColor.A / 255f, 0f, 1f);
            if (opacity <= 0f)
                return;

            if (_useDirect && _excludes.Count == 0)
            {
                EnsureDirect();
                if (DirectWriteReady)
                {
                    BlitDirect(texture, dest, sourceRect, opacity, brightness, tintColor);
                    return;
                }
            }

            Graphics g = EnsureGraphics();

            if (Math.Abs(opacity - 1f) < 0.001f && Math.Abs(brightness - 1f) < 0.001f &&
                tintColor.R == 255 && tintColor.G == 255 && tintColor.B == 255)
            {
                g.DrawImage(texture.Bitmap, dest,
                    sourceRect.X, sourceRect.Y, sourceRect.Width, sourceRect.Height,
                    GraphicsUnit.Pixel);
                return;
            }

            var matrix = new ColorMatrix(new float[][]
            {
                new float[] { brightness * tintColor.R / 255f, 0, 0, 0, 0 },
                new float[] { 0, brightness * tintColor.G / 255f, 0, 0, 0 },
                new float[] { 0, 0, brightness * tintColor.B / 255f, 0, 0 },
                new float[] { 0, 0, 0, opacity, 0 },
                new float[] { 0, 0, 0, 0, 1 }
            });

            using var attributes = new ImageAttributes();
            attributes.SetColorMatrix(matrix);
            g.DrawImage(texture.Bitmap, dest,
                sourceRect.X, sourceRect.Y, sourceRect.Width, sourceRect.Height,
                GraphicsUnit.Pixel, attributes);
        }

        public void DrawTexture(
            TextureHandle texture,
            RectangleF dest,
            Rectangle? source = null,
            float opacity = 1f,
            float brightness = 1f,
            Color tintColor = default)
        {
            if (texture?.Bitmap == null || dest.Width <= 0f || dest.Height <= 0f)
                return;

            Rectangle sourceRect = source ?? new Rectangle(0, 0, texture.Width, texture.Height);
            if (sourceRect.Width <= 0 || sourceRect.Height <= 0)
                return;

            opacity = Math.Clamp(opacity, 0f, 1f);
            brightness = Math.Max(0f, brightness);
            if (tintColor == default)
                tintColor = Color.White;
            opacity = Math.Clamp(opacity * tintColor.A / 255f, 0f, 1f);
            if (opacity <= 0f)
                return;

            Graphics g = EnsureGraphics();

            RectangleF sourceBounds = new RectangleF(
                sourceRect.X, sourceRect.Y, sourceRect.Width, sourceRect.Height);
            PointF[] destinationPoints =
            {
                new PointF(dest.Left, dest.Top),
                new PointF(dest.Right, dest.Top),
                new PointF(dest.Left, dest.Bottom)
            };

            InterpolationMode previousInterpolationMode = g.InterpolationMode;
            g.InterpolationMode = InterpolationMode.Bilinear;
            try
            {
                if (Math.Abs(opacity - 1f) < 0.001f && Math.Abs(brightness - 1f) < 0.001f &&
                    tintColor.R == 255 && tintColor.G == 255 && tintColor.B == 255)
                {
                    g.DrawImage(texture.Bitmap, dest, sourceBounds, GraphicsUnit.Pixel);
                    return;
                }

                var matrix = new ColorMatrix(new float[][]
                {
                    new float[] { brightness * tintColor.R / 255f, 0, 0, 0, 0 },
                    new float[] { 0, brightness * tintColor.G / 255f, 0, 0, 0 },
                    new float[] { 0, 0, brightness * tintColor.B / 255f, 0, 0 },
                    new float[] { 0, 0, 0, opacity, 0 },
                    new float[] { 0, 0, 0, 0, 1 }
                });

                using var attributes = new ImageAttributes();
                attributes.SetColorMatrix(matrix);
                g.DrawImage(texture.Bitmap, destinationPoints, sourceRect,
                    GraphicsUnit.Pixel, attributes);
            }
            finally
            {
                g.InterpolationMode = previousInterpolationMode;
            }
        }

        /// <summary>光照仅 GL 支持：GDI 忽略四角亮度，等价于普通 DrawTexture。</summary>
        public void DrawTextureWithCorners(
            TextureHandle texture, Rectangle dest, Rectangle? source,
            float opacity, float brightness, Color tintColor,
            float tl, float tr, float bl, float br)
            => DrawTexture(texture, dest, source, opacity, brightness, tintColor);

        /// <summary>
        /// 逐像素把贴图按最近邻放大/缩小画进目标位图（非预乘 SourceOver）。
        /// 列/行映射先算成表：逐像素做两次整数除法在 Debug 构建下能占掉一半时间。
        /// </summary>
        /// <summary>x/255（x &lt; 65536）的无除法写法。</summary>
        private static int Div255(int x) => (x + 1 + (x >> 8)) >> 8;

        private static readonly float[] InvByte = CreateInvByteTable();

        private static float[] CreateInvByteTable()
        {
            var table = new float[256];
            for (int i = 0; i < table.Length; i++)
                table[i] = i == 0 ? 0f : 1f / i;
            return table;
        }

        private unsafe void BlitDirect(TextureHandle texture, Rectangle dest, Rectangle source,
            float opacity, float brightness, Color tint)
        {
            if (!texture.TryGetPixels(out byte[] spx, out int sw, out int sh, out int sStride))
                return;

            Rectangle target = Rectangle.Intersect(dest, _clip);
            if (target.Width <= 0 || target.Height <= 0) return;

            // 世界坐标 → 位图坐标，并再夹一次位图范围（窗口可能比世界小）
            Rectangle windowTarget = target;
            windowTarget.Offset(_offsetX, _offsetY);
            windowTarget = Rectangle.Intersect(windowTarget,
                new Rectangle(0, 0, _directWidth, _directHeight));
            if (windowTarget.Width <= 0 || windowTarget.Height <= 0) return;

            int alphaMul = (int)Math.Round(opacity * 255f);
            if (alphaMul <= 0) return;
            if (alphaMul > 255) alphaMul = 255;

            int brightMul = (int)Math.Round(Math.Clamp(brightness, 0f, 4f) * 256f);
            // 整张图共用一组乘数：亮度 × 色调先合成好，逐像素只剩一次乘法 + 右移
            int mulB = brightMul * tint.B / 255;
            int mulG = brightMul * tint.G / 255;
            int mulR = brightMul * tint.R / 255;
            bool plainColor = mulB == 256 && mulG == 256 && mulR == 256;
            bool opaqueOpacity = alphaMul == 255;

            int destW = dest.Width, destH = dest.Height;
            byte* scan0 = (byte*)_directScan0;
            int dStride = _directStride;

            // 列映射：目标列 → 源列（一次算好，行内复用）
            EnsureColumnMap(destW);
            int[] columnMap = _columnMap;
            // 取样约定必须与 GDI+ 的 NearestNeighbor 一致：
            // 目标像素中心 (i+0.5) 落到源坐标 (i+0.5)*S/D，取包含它的那个源像素 → floor((2i+1)*S/(2D))。
            // 用 i*S/D 会在非整数缩放（例如 16→35）下整体偏移半个源像素，采到别的贴图内容。
            long twiceSourceWidth = 2L * source.Width;
            long twiceDestWidth = 2L * destW;
            for (int i = 0; i < destW; i++)
            {
                int sx = source.X + (int)((2L * i + 1) * twiceSourceWidth / (2L * twiceDestWidth));
                if (sx >= sw) sx = sw - 1;
                else if (sx < 0) sx = 0;
                columnMap[i] = sx;
            }

            fixed (byte* srcBytes = spx)
            {
                long twiceSourceHeight = 2L * source.Height;
                long twiceDestHeight = 2L * destH;
                for (int y = windowTarget.Top; y < windowTarget.Bottom; y++)
                {
                    int srcY = source.Y + (int)((2L * (y - windowTarget.Top) + 1) * twiceSourceHeight
                        / (2L * twiceDestHeight));
                    if (srcY >= sh) srcY = sh - 1;
                    else if (srcY < 0) srcY = 0;

                    byte* srcRow = srcBytes + (long)srcY * sStride;
                    byte* drow = scan0 + (long)y * dStride;
                    int colBase = target.Left - dest.Left;

                    for (int x = windowTarget.Left; x < windowTarget.Right; x++)
                    {
                        byte* sp = srcRow + (long)columnMap[colBase + (x - windowTarget.Left)] * 4;
                        int sa = sp[3];
                        if (sa == 0) continue;

                        int a = opaqueOpacity ? sa : Div255(sa * alphaMul);
                        if (a == 0) continue;

                        int sb = sp[0];
                        int sg = sp[1];
                        int sr = sp[2];
                        if (!plainColor)
                        {
                            // 亮度可能 > 1（图层提亮/发光），乘法结果必须钳制：
                            // 直接转 byte 会回绕，而 GDI+ 的 ColorMatrix 是钳制的
                            sb = (sb * mulB) >> 8;
                            sg = (sg * mulG) >> 8;
                            sr = (sr * mulR) >> 8;
                            if (sb > 255) sb = 255;
                            if (sg > 255) sg = 255;
                            if (sr > 255) sr = 255;
                        }

                        byte* d = drow + (long)x * 4;
                        if (a >= 255)
                        {
                            d[0] = (byte)sb;
                            d[1] = (byte)sg;
                            d[2] = (byte)sr;
                            d[3] = 255;
                            continue;
                        }

                        int da = d[3];
                        if (da == 0)
                        {
                            d[0] = (byte)sb;
                            d[1] = (byte)sg;
                            d[2] = (byte)sr;
                            d[3] = (byte)a;
                            continue;
                        }

                        // 非预乘 SourceOver：outA = a + da*(1-a)，outC = (Cs*a + Cd*da*(1-a)) / outA
                        int inv = 255 - a;
                        int dstWeight = Div255(da * inv);
                        int outA = a + dstWeight;
                        if (outA <= 0)
                        {
                            d[3] = 0;
                            continue;
                        }

                        float invOutA = InvByte[outA < 255 ? outA : 255];
                        d[0] = (byte)((sb * a + d[0] * dstWeight) * invOutA);
                        d[1] = (byte)((sg * a + d[1] * dstWeight) * invOutA);
                        d[2] = (byte)((sr * a + d[2] * dstWeight) * invOutA);
                        d[3] = (byte)outA;
                    }
                }
            }

        }

        private int[] _columnMap = Array.Empty<int>();

        private void EnsureColumnMap(int width)
        {
            if (_columnMap.Length < width)
                _columnMap = new int[Math.Max(width, 256)];
        }

        /// <summary>纯色矩形填充（直接像素模式）。</summary>
        private unsafe void FillDirect(Rectangle rect, Color color)
        {
            Rectangle target = Rectangle.Intersect(rect, _clip);
            if (target.Width <= 0 || target.Height <= 0) return;

            target.Offset(_offsetX, _offsetY);
            target = Rectangle.Intersect(target, new Rectangle(0, 0, _directWidth, _directHeight));
            if (target.Width <= 0 || target.Height <= 0) return;

            int a = color.A;
            if (a <= 0) return;

            byte* scan0 = (byte*)_directScan0;
            int dStride = _directStride;

            for (int y = target.Top; y < target.Bottom; y++)
            {
                byte* drow = scan0 + (long)y * dStride;
                for (int x = target.Left; x < target.Right; x++)
                {
                    byte* d = drow + (long)x * 4;
                    if (a >= 255)
                    {
                        d[0] = color.B;
                        d[1] = color.G;
                        d[2] = color.R;
                        d[3] = 255;
                        continue;
                    }

                    int da = d[3];
                    if (da == 0)
                    {
                        d[0] = color.B;
                        d[1] = color.G;
                        d[2] = color.R;
                        d[3] = (byte)a;
                        continue;
                    }

                    int inv = 255 - a;
                    int dstWeight = da * inv / 255;
                    int outA = a + dstWeight;
                    if (outA <= 0)
                    {
                        d[3] = 0;
                        continue;
                    }
                    d[0] = (byte)((color.B * a + d[0] * dstWeight) / outA);
                    d[1] = (byte)((color.G * a + d[1] * dstWeight) / outA);
                    d[2] = (byte)((color.R * a + d[2] * dstWeight) / outA);
                    d[3] = (byte)outA;
                }
            }
        }

        public void DrawRect(Rectangle rect, Color color)
        {
            if (rect.Width <= 0 || rect.Height <= 0)
                return;

            if (_useDirect && _excludes.Count == 0)
            {
                EnsureDirect();
                if (DirectWriteReady)
                {
                    FillDirect(rect, color);
                    return;
                }
            }

            Graphics g = EnsureGraphics();
            using var brush = new SolidBrush(color);
            g.FillRectangle(brush, rect);
        }

        private bool _glintSimplifiedLogged;

        /// <summary>GDI+ 降级光效：静态半透明紫色叠加（不滚动/不旋转，不要求与 GL 逐像素一致）。</summary>
        public void DrawGlintOverlay(Rectangle dest, TextureHandle glintTexture, float timeSeconds)
        {
            if (glintTexture?.Bitmap == null || dest.Width <= 0 || dest.Height <= 0)
                return;

            if (!_glintSimplifiedLogged)
            {
                _glintSimplifiedLogged = true;
                Logger.Info("Render", "GDI+ glint is simplified (static translucent overlay).");
            }

            Graphics g = EnsureGraphics();
            int offsetX = (int)(timeSeconds * 12f) % Math.Max(1, glintTexture.Width);
            var source = new Rectangle(offsetX, 0,
                Math.Max(1, glintTexture.Width - offsetX), glintTexture.Height);
            var matrix = new ColorMatrix(new float[][]
            {
                new float[] { 0.35f, 0, 0, 0, 0 },
                new float[] { 0, 0.22f, 0, 0, 0 },
                new float[] { 0, 0, 0.55f, 0, 0 },
                new float[] { 0, 0, 0, 0.55f, 0 },
                new float[] { 0.10f, 0.03f, 0.22f, 0, 1 }
            });
            using var attributes = new ImageAttributes();
            attributes.SetColorMatrix(matrix);
            g.DrawImage(glintTexture.Bitmap, dest, source.X, source.Y,
                source.Width, source.Height, GraphicsUnit.Pixel, attributes);
        }

        public void DrawLine(Point start, Point end, Color color, float thickness, bool isDashed = false)
        {
            if (thickness <= 0f)
                return;

            Graphics g = EnsureGraphics();
            using var pen = new Pen(color, thickness);
            if (isDashed)
                pen.DashStyle = DashStyle.DashDot;
            g.DrawLine(pen, start, end);
        }

        public void PushClip(Rectangle rect)
        {
            _clipStack.Push((_clip, _excludes.Count));
            _clip = Rectangle.Intersect(_clip, rect);
            ApplyClipToGraphics();
        }

        public void PushExcludeClip(Rectangle rect)
        {
            _clipStack.Push((_clip, _excludes.Count));
            _excludes.Add(rect);
            ApplyClipToGraphics();
        }

        /// <summary>GDI+ 用 Graphics.ExcludeClip / 直接模式下用排除表做真排他裁剪。</summary>
        public bool SupportsExcludeClip => true;

        public void PopClip()
        {
            if (_clipStack.Count == 0)
                throw new InvalidOperationException("There is no active clip to restore.");

            (Rectangle clip, int excludes) = _clipStack.Pop();
            _clip = clip;
            while (_excludes.Count > excludes)
                _excludes.RemoveAt(_excludes.Count - 1);
            ApplyClipToGraphics();
        }

        public void Present(int x, int y, byte globalAlpha)
        {
            if (_isOffscreen)
            {
                // 离屏帧不推送到屏幕，只收尾绘制状态
                EndFrameDrawing();
                _clipStack.Clear();
                _excludes.Clear();
                return;
            }

            if (_buffer == null)
                throw new InvalidOperationException("BeginFrame must be called before presenting.");

            ReleaseGraphics();
            _clipStack.Clear();
            _excludes.Clear();

            IntPtr screenDc = IntPtr.Zero;
            IntPtr memoryDc = IntPtr.Zero;
            IntPtr hBitmap = IntPtr.Zero;
            IntPtr previousObject = IntPtr.Zero;
            try
            {
                screenDc = GetDC(IntPtr.Zero);
                if (screenDc == IntPtr.Zero)
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "GetDC failed.");

                memoryDc = CreateCompatibleDC(screenDc);
                if (memoryDc == IntPtr.Zero)
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateCompatibleDC failed.");

                hBitmap = _buffer.GetHbitmap(Color.FromArgb(0));
                previousObject = SelectObject(memoryDc, hBitmap);

                var destination = new PointNative { X = x, Y = y };
                var size = new SizeNative { Width = _buffer.Width, Height = _buffer.Height };
                var source = new PointNative { X = 0, Y = 0 };
                var blend = new BlendFunction
                {
                    BlendOp = AcSrcOver,
                    BlendFlags = 0,
                    SourceConstantAlpha = globalAlpha,
                    AlphaFormat = AcSrcAlpha
                };

                if (!UpdateLayeredWindow(_hwnd, screenDc, ref destination, ref size,
                        memoryDc, ref source, 0, ref blend, UlwAlpha))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "UpdateLayeredWindow failed.");
            }
            finally
            {
                if (memoryDc != IntPtr.Zero && previousObject != IntPtr.Zero &&
                    previousObject != new IntPtr(-1))
                    SelectObject(memoryDc, previousObject);
                if (hBitmap != IntPtr.Zero)
                    DeleteObject(hBitmap);
                if (memoryDc != IntPtr.Zero)
                    DeleteDC(memoryDc);
                if (screenDc != IntPtr.Zero)
                    ReleaseDC(IntPtr.Zero, screenDc);
            }
        }

        public void Dispose()
        {
            EndFrameDrawing();
            _ownedBuffer?.Dispose();
            _ownedBuffer = null;
            _buffer = null;
            _isOffscreen = false;
            _clipStack.Clear();
            _excludes.Clear();
        }
    }
}
