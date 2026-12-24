using System.Runtime.CompilerServices;
using WowUI.Rendering.Abstractions;
using WowUI.Style;

namespace VelaShell.Splash;

/// <summary>启动画面文字水平对齐方式。</summary>
internal enum SplashTextAlign
{
    Left,
    Center,
    Right
}

/// <summary>启动画面图像混合模式。</summary>
internal enum SplashBlendMode
{
    SrcOver,
    Multiply
}

/// <summary>逻辑坐标矩形。</summary>
internal readonly record struct SplashRect(float Left, float Top, float Width, float Height)
{
    public float Right => Left + Width;
    public float Bottom => Top + Height;

    public static SplashRect Create(float left, float top, float width, float height) => new(left, top, width, height);

    public static SplashRect Inflate(SplashRect rect, float dx, float dy) =>
        new(rect.Left - dx, rect.Top - dy, rect.Width + (2f * dx), rect.Height + (2f * dy));
}

/// <summary>
/// 零依赖纯托管 BGRA32 预乘像素画布：支持仿射变换栈（缩放/平移/旋转）、圆角裁剪、
/// 抗锯齿 SDF 圆角矩形/圆/椭圆/三角形/线段、软阴影、双线性图像贴图（SrcOver / Multiply）与字形覆盖蒙版合成。
/// 既可直接零拷贝写入 Win32 <c>CreateDIBSection</c> 内存，也可在托管缓冲区上渲染并导出为 <see cref="DecodedImage" />。
/// </summary>
internal sealed unsafe class SplashCanvas
{
    private readonly byte* _unmanagedPtr;
    private readonly byte[]? _managedBuffer;
    private readonly int _width;
    private readonly int _height;
    private readonly int _stride;
    private readonly Stack<CanvasState> _states = new(8);
    private CanvasState _state;

    /// <summary>包装原生 top-down 预乘 BGRA32 内存（零拷贝）。</summary>
    public SplashCanvas(byte* bgraBits, int width, int height, int stride)
    {
        if (bgraBits is null)
        {
            throw new ArgumentNullException(nameof(bgraBits));
        }
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        _unmanagedPtr = bgraBits;
        _managedBuffer = null;
        _width = width;
        _height = height;
        _stride = stride;
        _state = CanvasState.Identity(width, height);
    }

    /// <summary>创建托管预乘 BGRA32 离屏画布（供预览与测试使用）。</summary>
    public SplashCanvas(int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        _unmanagedPtr = null;
        _managedBuffer = new byte[width * height * 4];
        _width = width;
        _height = height;
        _stride = width * 4;
        _state = CanvasState.Identity(width, height);
    }

    public int Width => _width;
    public int Height => _height;

    /// <summary>当前变换的 X 轴缩放倍率。</summary>
    public float CurrentScale => MathF.Max(0.01f, MathF.Sqrt((_state.M11 * _state.M11) + (_state.M12 * _state.M12)));

    /// <summary>把托管 BGRA32 缓冲区导出为预乘 RGBA8888 <see cref="DecodedImage" />。</summary>
    public DecodedImage ToDecodedImage()
    {
        byte[] rgba = new byte[_width * _height * 4];
        if (_managedBuffer is not null)
        {
            ConvertBgraToRgba(_managedBuffer, rgba, _width, _height, _stride);
        }
        else
        {
            for (int y = 0; y < _height; y++)
            {
                ReadOnlySpan<byte> srcRow = new(_unmanagedPtr + (y * _stride), _width * 4);
                Span<byte> dstRow = rgba.AsSpan(y * _width * 4, _width * 4);
                for (int i = 0; i < _width * 4; i += 4)
                {
                    dstRow[i] = srcRow[i + 2];
                    dstRow[i + 1] = srcRow[i + 1];
                    dstRow[i + 2] = srcRow[i];
                    dstRow[i + 3] = srcRow[i + 3];
                }
            }
        }
        return new DecodedImage(_width, _height, rgba, isPremultiplied: true, sourceFormat: ImageFormatKind.RawRgba8888);
    }

    private static void ConvertBgraToRgba(byte[] bgra, byte[] rgba, int width, int height, int stride)
    {
        int rowBytes = width * 4;
        for (int y = 0; y < height; y++)
        {
            int sBase = y * stride;
            int dBase = y * rowBytes;
            for (int i = 0; i < rowBytes; i += 4)
            {
                rgba[dBase + i] = bgra[sBase + i + 2];
                rgba[dBase + i + 1] = bgra[sBase + i + 1];
                rgba[dBase + i + 2] = bgra[sBase + i];
                rgba[dBase + i + 3] = bgra[sBase + i + 3];
            }
        }
    }

    /// <summary>清空整个画布。</summary>
    public void Clear(ColorRgba color)
    {
        if (color.A == 0)
        {
            if (_managedBuffer is not null)
            {
                Array.Clear(_managedBuffer);
            }
            else
            {
                new Span<byte>(_unmanagedPtr, _stride * _height).Clear();
            }
            return;
        }
        PremulBgra(color, out byte b, out byte g, out byte r, out byte a);
        if (_managedBuffer is not null)
        {
            fixed (byte* basePtr = _managedBuffer)
            {
                FillRaw(basePtr, b, g, r, a);
            }
        }
        else
        {
            FillRaw(_unmanagedPtr, b, g, r, a);
        }
    }

    private void FillRaw(byte* basePtr, byte b, byte g, byte r, byte a)
    {
        uint packed = (uint)(b | (g << 8) | (r << 16) | (a << 24));
        for (int y = 0; y < _height; y++)
        {
            uint* row = (uint*)(basePtr + (y * _stride));
            for (int x = 0; x < _width; x++)
            {
                row[x] = packed;
            }
        }
    }

    public void Save() => _states.Push(_state);

    public void Restore()
    {
        if (_states.Count > 0)
        {
            _state = _states.Pop();
        }
    }

    public void Scale(float s) => Scale(s, s);

    public void Scale(float sx, float sy)
    {
        _state.M11 *= sx;
        _state.M12 *= sx;
        _state.M21 *= sy;
        _state.M22 *= sy;
    }

    public void Translate(float dx, float dy)
    {
        _state.Tx += (_state.M11 * dx) + (_state.M21 * dy);
        _state.Ty += (_state.M12 * dx) + (_state.M22 * dy);
    }

    public void RotateDegrees(float degrees)
    {
        if (MathF.Abs(degrees) < 1e-5f)
        {
            return;
        }
        float rad = degrees * (MathF.PI / 180f);
        float c = MathF.Cos(rad);
        float s = MathF.Sin(rad);
        float n11 = (_state.M11 * c) + (_state.M21 * s);
        float n12 = (_state.M12 * c) + (_state.M22 * s);
        float n21 = (-_state.M11 * s) + (_state.M21 * c);
        float n22 = (-_state.M12 * s) + (_state.M22 * c);
        _state.M11 = n11;
        _state.M12 = n12;
        _state.M21 = n21;
        _state.M22 = n22;
    }

    /// <summary>设置圆角矩形裁剪区（按当前缩放和平移映射到设备像素）。</summary>
    public void ClipRoundRect(SplashRect rect, float radius)
    {
        (float x0, float y0) = MapPoint(rect.Left, rect.Top);
        (float x1, float y1) = MapPoint(rect.Right, rect.Bottom);
        float left = MathF.Min(x0, x1);
        float top = MathF.Min(y0, y1);
        float right = MathF.Max(x0, x1);
        float bottom = MathF.Max(y0, y1);
        float devRadius = MathF.Max(0f, radius * CurrentScale);

        if (_state.HasClip)
        {
            left = MathF.Max(left, _state.ClipLeft);
            top = MathF.Max(top, _state.ClipTop);
            right = MathF.Min(right, _state.ClipRight);
            bottom = MathF.Min(bottom, _state.ClipBottom);
            devRadius = MathF.Max(devRadius, _state.ClipRadius);
        }
        _state.HasClip = true;
        _state.ClipLeft = left;
        _state.ClipTop = top;
        _state.ClipRight = right;
        _state.ClipBottom = bottom;
        _state.ClipRadius = devRadius;
    }

    /// <summary>填充矩形。</summary>
    public void FillRect(float left, float top, float width, float height, ColorRgba color)
    {
        if (color.A == 0 || width <= 0f || height <= 0f)
        {
            return;
        }
        FillRoundRect(new SplashRect(left, top, width, height), 0f, color);
    }

    /// <summary>填充抗锯齿圆角矩形。</summary>
    public void FillRoundRect(SplashRect rect, float radius, ColorRgba color)
    {
        if (color.A == 0 || rect.Width <= 0f || rect.Height <= 0f)
        {
            return;
        }
        (float x0, float y0) = MapPoint(rect.Left, rect.Top);
        (float x1, float y1) = MapPoint(rect.Right, rect.Bottom);
        float left = MathF.Min(x0, x1);
        float top = MathF.Min(y0, y1);
        float right = MathF.Max(x0, x1);
        float bottom = MathF.Max(y0, y1);
        float devR = MathF.Min(MathF.Max(0f, radius * CurrentScale), MathF.Min(right - left, bottom - top) * 0.5f);

        int minX = Math.Clamp((int)MathF.Floor(left) - 1, 0, _width);
        int maxX = Math.Clamp((int)MathF.Ceiling(right) + 1, 0, _width);
        int minY = Math.Clamp((int)MathF.Floor(top) - 1, 0, _height);
        int maxY = Math.Clamp((int)MathF.Ceiling(bottom) + 1, 0, _height);
        if (minX >= maxX || minY >= maxY)
        {
            return;
        }

        float cx = (left + right) * 0.5f;
        float cy = (top + bottom) * 0.5f;
        float halfW = (right - left) * 0.5f;
        float halfH = (bottom - top) * 0.5f;

        WithBuffer(basePtr =>
        {
            for (int y = minY; y < maxY; y++)
            {
                float py = y + 0.5f;
                byte* row = basePtr + (y * _stride);
                for (int x = minX; x < maxX; x++)
                {
                    float px = x + 0.5f;
                    float dist = SdfRoundRect(px - cx, py - cy, halfW, halfH, devR);
                    float cov = Math.Clamp(0.5f - dist, 0f, 1f);
                    if (cov <= 0f)
                    {
                        continue;
                    }
                    cov *= ClipCoverage(px, py);
                    if (cov > 0f)
                    {
                        BlendPixel(row + (x * 4), color, cov);
                    }
                }
            }
        });
    }

    /// <summary>描边抗锯齿圆角矩形。</summary>
    public void StrokeRoundRect(SplashRect rect, float radius, float strokeWidth, ColorRgba color)
    {
        if (color.A == 0 || rect.Width <= 0f || rect.Height <= 0f || strokeWidth <= 0f)
        {
            return;
        }
        (float x0, float y0) = MapPoint(rect.Left, rect.Top);
        (float x1, float y1) = MapPoint(rect.Right, rect.Bottom);
        float left = MathF.Min(x0, x1);
        float top = MathF.Min(y0, y1);
        float right = MathF.Max(x0, x1);
        float bottom = MathF.Max(y0, y1);
        float scale = CurrentScale;
        float halfStroke = MathF.Max(0.5f, strokeWidth * scale * 0.5f);
        float devR = MathF.Min(MathF.Max(0f, radius * scale), MathF.Min(right - left, bottom - top) * 0.5f);

        int pad = (int)MathF.Ceiling(halfStroke) + 2;
        int minX = Math.Clamp((int)MathF.Floor(left) - pad, 0, _width);
        int maxX = Math.Clamp((int)MathF.Ceiling(right) + pad, 0, _width);
        int minY = Math.Clamp((int)MathF.Floor(top) - pad, 0, _height);
        int maxY = Math.Clamp((int)MathF.Ceiling(bottom) + pad, 0, _height);
        if (minX >= maxX || minY >= maxY)
        {
            return;
        }

        float cx = (left + right) * 0.5f;
        float cy = (top + bottom) * 0.5f;
        float halfW = (right - left) * 0.5f;
        float halfH = (bottom - top) * 0.5f;

        WithBuffer(basePtr =>
        {
            for (int y = minY; y < maxY; y++)
            {
                float py = y + 0.5f;
                byte* row = basePtr + (y * _stride);
                for (int x = minX; x < maxX; x++)
                {
                    float px = x + 0.5f;
                    float dist = MathF.Abs(SdfRoundRect(px - cx, py - cy, halfW, halfH, devR)) - halfStroke;
                    float cov = Math.Clamp(0.5f - dist, 0f, 1f);
                    if (cov <= 0f)
                    {
                        continue;
                    }
                    cov *= ClipCoverage(px, py);
                    if (cov > 0f)
                    {
                        BlendPixel(row + (x * 4), color, cov);
                    }
                }
            }
        });
    }

    /// <summary>绘制圆角矩形软投影（解析高斯衰减，不依赖卷积滤镜）。</summary>
    public void DrawSoftShadow(SplashRect rect, float radius, float blurRadius, ColorRgba color)
    {
        if (color.A == 0 || rect.Width <= 0f || rect.Height <= 0f)
        {
            return;
        }
        (float x0, float y0) = MapPoint(rect.Left, rect.Top);
        (float x1, float y1) = MapPoint(rect.Right, rect.Bottom);
        float left = MathF.Min(x0, x1);
        float top = MathF.Min(y0, y1);
        float right = MathF.Max(x0, x1);
        float bottom = MathF.Max(y0, y1);
        float scale = CurrentScale;
        float devR = MathF.Min(MathF.Max(0f, radius * scale), MathF.Min(right - left, bottom - top) * 0.5f);
        float sigma = MathF.Max(1f, blurRadius * scale);
        float reach = sigma * 2.5f;

        int minX = Math.Clamp((int)MathF.Floor(left - reach), 0, _width);
        int maxX = Math.Clamp((int)MathF.Ceiling(right + reach), 0, _width);
        int minY = Math.Clamp((int)MathF.Floor(top - reach), 0, _height);
        int maxY = Math.Clamp((int)MathF.Ceiling(bottom + reach), 0, _height);
        if (minX >= maxX || minY >= maxY)
        {
            return;
        }

        float cx = (left + right) * 0.5f;
        float cy = (top + bottom) * 0.5f;
        float halfW = (right - left) * 0.5f;
        float halfH = (bottom - top) * 0.5f;
        float invTwoSigmaSq = 1f / (2f * sigma * sigma);

        WithBuffer(basePtr =>
        {
            for (int y = minY; y < maxY; y++)
            {
                float py = y + 0.5f;
                byte* row = basePtr + (y * _stride);
                for (int x = minX; x < maxX; x++)
                {
                    float px = x + 0.5f;
                    float dist = SdfRoundRect(px - cx, py - cy, halfW, halfH, devR);
                    if (dist >= reach)
                    {
                        continue;
                    }
                    float cov = dist <= 0f ? 1f : MathF.Exp(-(dist * dist) * invTwoSigmaSq);
                    if (cov > 0.002f)
                    {
                        BlendPixel(row + (x * 4), color, cov);
                    }
                }
            }
        });
    }

    /// <summary>填充抗锯齿圆。</summary>
    public void FillCircle(float cx, float cy, float radius, ColorRgba color)
    {
        if (color.A == 0 || radius <= 0f)
        {
            return;
        }
        (float dx, float dy) = MapPoint(cx, cy);
        float dr = radius * CurrentScale;
        int minX = Math.Clamp((int)MathF.Floor(dx - dr) - 1, 0, _width);
        int maxX = Math.Clamp((int)MathF.Ceiling(dx + dr) + 1, 0, _width);
        int minY = Math.Clamp((int)MathF.Floor(dy - dr) - 1, 0, _height);
        int maxY = Math.Clamp((int)MathF.Ceiling(dy + dr) + 1, 0, _height);
        if (minX >= maxX || minY >= maxY)
        {
            return;
        }

        WithBuffer(basePtr =>
        {
            for (int y = minY; y < maxY; y++)
            {
                float py = y + 0.5f;
                byte* row = basePtr + (y * _stride);
                for (int x = minX; x < maxX; x++)
                {
                    float px = x + 0.5f;
                    float dist = MathF.Sqrt(((px - dx) * (px - dx)) + ((py - dy) * (py - dy))) - dr;
                    float cov = Math.Clamp(0.5f - dist, 0f, 1f);
                    if (cov <= 0f)
                    {
                        continue;
                    }
                    cov *= ClipCoverage(px, py);
                    if (cov > 0f)
                    {
                        BlendPixel(row + (x * 4), color, cov);
                    }
                }
            }
        });
    }

    /// <summary>绘制柔和发光圆（星光光晕）。</summary>
    public void FillGlowCircle(float cx, float cy, float radius, float blurRadius, ColorRgba color)
    {
        if (color.A == 0 || radius <= 0f)
        {
            return;
        }
        (float dx, float dy) = MapPoint(cx, cy);
        float scale = CurrentScale;
        float dr = radius * scale;
        float sigma = MathF.Max(1f, blurRadius * scale);
        float reach = dr + (sigma * 2.5f);
        int minX = Math.Clamp((int)MathF.Floor(dx - reach), 0, _width);
        int maxX = Math.Clamp((int)MathF.Ceiling(dx + reach), 0, _width);
        int minY = Math.Clamp((int)MathF.Floor(dy - reach), 0, _height);
        int maxY = Math.Clamp((int)MathF.Ceiling(dy + reach), 0, _height);
        if (minX >= maxX || minY >= maxY)
        {
            return;
        }
        float invTwoSigmaSq = 1f / (2f * sigma * sigma);

        WithBuffer(basePtr =>
        {
            for (int y = minY; y < maxY; y++)
            {
                float py = y + 0.5f;
                byte* row = basePtr + (y * _stride);
                for (int x = minX; x < maxX; x++)
                {
                    float px = x + 0.5f;
                    float d = MathF.Sqrt(((px - dx) * (px - dx)) + ((py - dy) * (py - dy))) - dr;
                    if (d >= sigma * 2.5f)
                    {
                        continue;
                    }
                    float cov = d <= 0f ? 1f : MathF.Exp(-(d * d) * invTwoSigmaSq);
                    cov *= ClipCoverage(px, py);
                    if (cov > 0.002f)
                    {
                        BlendPixel(row + (x * 4), color, cov);
                    }
                }
            }
        });
    }

    /// <summary>在当前仿射变换下填充抗锯齿椭圆（支持旋转与缩放，用于猫爪印等）。</summary>
    public void FillEllipse(float cx, float cy, float rx, float ry, ColorRgba color)
    {
        if (color.A == 0 || rx <= 0f || ry <= 0f)
        {
            return;
        }
        float det = (_state.M11 * _state.M22) - (_state.M12 * _state.M21);
        if (MathF.Abs(det) < 1e-6f)
        {
            return;
        }
        float invDet = 1f / det;
        float i11 = _state.M22 * invDet;
        float i12 = -_state.M12 * invDet;
        float i21 = -_state.M21 * invDet;
        float i22 = _state.M11 * invDet;

        // 变换四个包围盒角点求设备包围盒
        (float ax, float ay) = MapPoint(cx - rx, cy - ry);
        (float bx, float by) = MapPoint(cx + rx, cy - ry);
        (float cpx, float cpy) = MapPoint(cx + rx, cy + ry);
        (float dpx, float dpy) = MapPoint(cx - rx, cy + ry);

        int minX = Math.Clamp((int)MathF.Floor(MathF.Min(MathF.Min(ax, bx), MathF.Min(cpx, dpx))) - 2, 0, _width);
        int maxX = Math.Clamp((int)MathF.Ceiling(MathF.Max(MathF.Max(ax, bx), MathF.Max(cpx, dpx))) + 2, 0, _width);
        int minY = Math.Clamp((int)MathF.Floor(MathF.Min(MathF.Min(ay, by), MathF.Min(cpy, dpy))) - 2, 0, _height);
        int maxY = Math.Clamp((int)MathF.Ceiling(MathF.Max(MathF.Max(ay, by), MathF.Max(cpy, dpy))) + 2, 0, _height);
        if (minX >= maxX || minY >= maxY)
        {
            return;
        }

        float scale = CurrentScale;
        float aaScale = MathF.Min(rx, ry) * scale;

        WithBuffer(basePtr =>
        {
            for (int y = minY; y < maxY; y++)
            {
                float py = y + 0.5f - _state.Ty;
                byte* row = basePtr + (y * _stride);
                for (int x = minX; x < maxX; x++)
                {
                    float px = x + 0.5f - _state.Tx;
                    float lx = (i11 * px) + (i21 * py) - cx;
                    float ly = (i12 * px) + (i22 * py) - cy;
                    float nx = lx / rx;
                    float ny = ly / ry;
                    float distNorm = MathF.Sqrt((nx * nx) + (ny * ny)) - 1f;
                    float distPx = distNorm * aaScale;
                    float cov = Math.Clamp(0.5f - distPx, 0f, 1f);
                    if (cov <= 0f)
                    {
                        continue;
                    }
                    cov *= ClipCoverage(x + 0.5f, y + 0.5f);
                    if (cov > 0f)
                    {
                        BlendPixel(row + (x * 4), color, cov);
                    }
                }
            }
        });
    }

    /// <summary>绘制圆端帽抗锯齿线段。</summary>
    public void DrawLine(float x1, float y1, float x2, float y2, float strokeWidth, ColorRgba color)
    {
        if (color.A == 0 || strokeWidth <= 0f)
        {
            return;
        }
        (float ax, float ay) = MapPoint(x1, y1);
        (float bx, float by) = MapPoint(x2, y2);
        float halfW = MathF.Max(0.5f, strokeWidth * CurrentScale * 0.5f);
        int pad = (int)MathF.Ceiling(halfW) + 2;
        int minX = Math.Clamp((int)MathF.Floor(MathF.Min(ax, bx)) - pad, 0, _width);
        int maxX = Math.Clamp((int)MathF.Ceiling(MathF.Max(ax, bx)) + pad, 0, _width);
        int minY = Math.Clamp((int)MathF.Floor(MathF.Min(ay, by)) - pad, 0, _height);
        int maxY = Math.Clamp((int)MathF.Ceiling(MathF.Max(ay, by)) + pad, 0, _height);
        if (minX >= maxX || minY >= maxY)
        {
            return;
        }

        float dx = bx - ax;
        float dy = by - ay;
        float lenSq = (dx * dx) + (dy * dy);

        WithBuffer(basePtr =>
        {
            for (int y = minY; y < maxY; y++)
            {
                float py = y + 0.5f;
                byte* row = basePtr + (y * _stride);
                for (int x = minX; x < maxX; x++)
                {
                    float px = x + 0.5f;
                    float t = lenSq > 1e-6f ? Math.Clamp((((px - ax) * dx) + ((py - ay) * dy)) / lenSq, 0f, 1f) : 0f;
                    float projX = ax + (t * dx);
                    float projY = ay + (t * dy);
                    float dist = MathF.Sqrt(((px - projX) * (px - projX)) + ((py - projY) * (py - projY))) - halfW;
                    float cov = Math.Clamp(0.5f - dist, 0f, 1f);
                    if (cov <= 0f)
                    {
                        continue;
                    }
                    cov *= ClipCoverage(px, py);
                    if (cov > 0f)
                    {
                        BlendPixel(row + (x * 4), color, cov);
                    }
                }
            }
        });
    }

    /// <summary>填充抗锯齿三角形。</summary>
    public void FillTriangle(float x1, float y1, float x2, float y2, float x3, float y3, ColorRgba color)
    {
        if (color.A == 0)
        {
            return;
        }
        (float ax, float ay) = MapPoint(x1, y1);
        (float bx, float by) = MapPoint(x2, y2);
        (float cx, float cy) = MapPoint(x3, y3);

        int minX = Math.Clamp((int)MathF.Floor(MathF.Min(ax, MathF.Min(bx, cx))) - 1, 0, _width);
        int maxX = Math.Clamp((int)MathF.Ceiling(MathF.Max(ax, MathF.Max(bx, cx))) + 1, 0, _width);
        int minY = Math.Clamp((int)MathF.Floor(MathF.Min(ay, MathF.Min(by, cy))) - 1, 0, _height);
        int maxY = Math.Clamp((int)MathF.Ceiling(MathF.Max(ay, MathF.Max(by, cy))) + 1, 0, _height);
        if (minX >= maxX || minY >= maxY)
        {
            return;
        }

        float area = EdgeSign(ax, ay, bx, by, cx, cy);
        if (MathF.Abs(area) < 1e-5f)
        {
            return;
        }
        float sign = area > 0f ? 1f : -1f;
        float invLenAb = 1f / MathF.Max(1e-5f, MathF.Sqrt(((bx - ax) * (bx - ax)) + ((by - ay) * (by - ay))));
        float invLenBc = 1f / MathF.Max(1e-5f, MathF.Sqrt(((cx - bx) * (cx - bx)) + ((cy - by) * (cy - by))));
        float invLenCa = 1f / MathF.Max(1e-5f, MathF.Sqrt(((ax - cx) * (ax - cx)) + ((ay - cy) * (ay - cy))));

        WithBuffer(basePtr =>
        {
            for (int y = minY; y < maxY; y++)
            {
                float py = y + 0.5f;
                byte* row = basePtr + (y * _stride);
                for (int x = minX; x < maxX; x++)
                {
                    float px = x + 0.5f;
                    float d1 = sign * EdgeSign(ax, ay, bx, by, px, py) * invLenAb;
                    float d2 = sign * EdgeSign(bx, by, cx, cy, px, py) * invLenBc;
                    float d3 = sign * EdgeSign(cx, cy, ax, ay, px, py) * invLenCa;
                    float minDist = MathF.Min(d1, MathF.Min(d2, d3));
                    float cov = Math.Clamp(minDist + 0.5f, 0f, 1f);
                    if (cov <= 0f)
                    {
                        continue;
                    }
                    cov *= ClipCoverage(px, py);
                    if (cov > 0f)
                    {
                        BlendPixel(row + (x * 4), color, cov);
                    }
                }
            }
        });
    }

    /// <summary>双线性采样绘制 <see cref="DecodedImage" />（支持 SrcOver 与 Multiply）。</summary>
    public void DrawImage(DecodedImage image, SplashRect dest, SplashBlendMode blend = SplashBlendMode.SrcOver)
    {
        if (dest.Width <= 0f || dest.Height <= 0f || image.Width <= 0 || image.Height <= 0)
        {
            return;
        }
        (float x0, float y0) = MapPoint(dest.Left, dest.Top);
        (float x1, float y1) = MapPoint(dest.Right, dest.Bottom);
        float left = MathF.Min(x0, x1);
        float top = MathF.Min(y0, y1);
        float right = MathF.Max(x0, x1);
        float bottom = MathF.Max(y0, y1);
        float dstW = right - left;
        float dstH = bottom - top;
        if (dstW <= 0f || dstH <= 0f)
        {
            return;
        }

        int minX = Math.Clamp((int)MathF.Floor(left), 0, _width);
        int maxX = Math.Clamp((int)MathF.Ceiling(right), 0, _width);
        int minY = Math.Clamp((int)MathF.Floor(top), 0, _height);
        int maxY = Math.Clamp((int)MathF.Ceiling(bottom), 0, _height);
        if (minX >= maxX || minY >= maxY)
        {
            return;
        }

        int srcW = image.Width;
        int srcH = image.Height;
        bool premul = image.IsPremultiplied;

        WithBuffer(basePtr =>
        {
            fixed (byte* srcPtr = image.Rgba8888Pixels)
            {
                for (int y = minY; y < maxY; y++)
                {
                    float py = y + 0.5f;
                    float sy = (((py - top) / dstH) * srcH) - 0.5f;
                    int sy0 = Math.Clamp((int)MathF.Floor(sy), 0, srcH - 1);
                    int sy1 = Math.Clamp(sy0 + 1, 0, srcH - 1);
                    float fy = Math.Clamp(sy - sy0, 0f, 1f);
                    float iy = 1f - fy;

                    byte* row = basePtr + (y * _stride);
                    for (int x = minX; x < maxX; x++)
                    {
                        float px = x + 0.5f;
                        float clip = ClipCoverage(px, py);
                        if (clip <= 0f)
                        {
                            continue;
                        }
                        float sx = (((px - left) / dstW) * srcW) - 0.5f;
                        int sx0 = Math.Clamp((int)MathF.Floor(sx), 0, srcW - 1);
                        int sx1 = Math.Clamp(sx0 + 1, 0, srcW - 1);
                        float fx = Math.Clamp(sx - sx0, 0f, 1f);
                        float ix = 1f - fx;

                        int i00 = ((sy0 * srcW) + sx0) * 4;
                        int i10 = ((sy0 * srcW) + sx1) * 4;
                        int i01 = ((sy1 * srcW) + sx0) * 4;
                        int i11 = ((sy1 * srcW) + sx1) * 4;

                        float w00 = ix * iy;
                        float w10 = fx * iy;
                        float w01 = ix * fy;
                        float w11 = fx * fy;

                        float r = (srcPtr[i00] * w00) + (srcPtr[i10] * w10) + (srcPtr[i01] * w01) + (srcPtr[i11] * w11);
                        float g = (srcPtr[i00 + 1] * w00) + (srcPtr[i10 + 1] * w10) + (srcPtr[i01 + 1] * w01) + (srcPtr[i11 + 1] * w11);
                        float b = (srcPtr[i00 + 2] * w00) + (srcPtr[i10 + 2] * w10) + (srcPtr[i01 + 2] * w01) + (srcPtr[i11 + 2] * w11);
                        float a = (srcPtr[i00 + 3] * w00) + (srcPtr[i10 + 3] * w10) + (srcPtr[i01 + 3] * w01) + (srcPtr[i11 + 3] * w11);

                        if (a <= 0.5f)
                        {
                            continue;
                        }

                        float aNorm = (a / 255f) * clip;
                        float sr = (premul ? r : r * (a / 255f)) * clip;
                        float sg = (premul ? g : g * (a / 255f)) * clip;
                        float sb = (premul ? b : b * (a / 255f)) * clip;

                        byte* dstPx = row + (x * 4);
                        if (blend == SplashBlendMode.Multiply)
                        {
                            float db = dstPx[0] / 255f;
                            float dg = dstPx[1] / 255f;
                            float dr = dstPx[2] / 255f;
                            float da = dstPx[3] / 255f;
                            float sStraightR = aNorm > 1e-4f ? Math.Clamp((sr / 255f) / aNorm, 0f, 1f) : 0f;
                            float sStraightG = aNorm > 1e-4f ? Math.Clamp((sg / 255f) / aNorm, 0f, 1f) : 0f;
                            float sStraightB = aNorm > 1e-4f ? Math.Clamp((sb / 255f) / aNorm, 0f, 1f) : 0f;

                            float outR = ((sStraightR * dr * aNorm) + (dr * (1f - aNorm))) * 255f;
                            float outG = ((sStraightG * dg * aNorm) + (dg * (1f - aNorm))) * 255f;
                            float outB = ((sStraightB * db * aNorm) + (db * (1f - aNorm))) * 255f;
                            float outA = (aNorm + (da * (1f - aNorm))) * 255f;

                            dstPx[0] = (byte)Math.Clamp((int)MathF.Round(outB), 0, 255);
                            dstPx[1] = (byte)Math.Clamp((int)MathF.Round(outG), 0, 255);
                            dstPx[2] = (byte)Math.Clamp((int)MathF.Round(outR), 0, 255);
                            dstPx[3] = (byte)Math.Clamp((int)MathF.Round(outA), 0, 255);
                        }
                        else
                        {
                            float invA = 1f - aNorm;
                            dstPx[0] = (byte)Math.Clamp((int)MathF.Round(sb + (dstPx[0] * invA)), 0, 255);
                            dstPx[1] = (byte)Math.Clamp((int)MathF.Round(sg + (dstPx[1] * invA)), 0, 255);
                            dstPx[2] = (byte)Math.Clamp((int)MathF.Round(sr + (dstPx[2] * invA)), 0, 255);
                            dstPx[3] = (byte)Math.Clamp((int)MathF.Round((aNorm * 255f) + (dstPx[3] * invA)), 0, 255);
                        }
                    }
                }
            }
        });
    }

    /// <summary>在逻辑坐标 <paramref name="logicalX" />,<paramref name="logicalY" /> 贴一张设备像素 8 位覆盖蒙版（供文字渲染）。</summary>
    public void BlitAlphaMask(byte[] alphaMask, int maskWidth, int maskHeight, float logicalX, float logicalY, ColorRgba color)
    {
        if (color.A == 0 || maskWidth <= 0 || maskHeight <= 0 || alphaMask.Length < maskWidth * maskHeight)
        {
            return;
        }
        (float fx, float fy) = MapPoint(logicalX, logicalY);
        int startX = (int)MathF.Round(fx);
        int startY = (int)MathF.Round(fy);

        int srcMinX = Math.Max(0, -startX);
        int srcMinY = Math.Max(0, -startY);
        int srcMaxX = Math.Min(maskWidth, _width - startX);
        int srcMaxY = Math.Min(maskHeight, _height - startY);
        if (srcMinX >= srcMaxX || srcMinY >= srcMaxY)
        {
            return;
        }

        WithBuffer(basePtr =>
        {
            for (int sy = srcMinY; sy < srcMaxY; sy++)
            {
                int dy = startY + sy;
                byte* row = basePtr + (dy * _stride);
                int maskRow = sy * maskWidth;
                for (int sx = srcMinX; sx < srcMaxX; sx++)
                {
                    byte m = alphaMask[maskRow + sx];
                    if (m == 0)
                    {
                        continue;
                    }
                    int dx = startX + sx;
                    float cov = (m / 255f) * ClipCoverage(dx + 0.5f, dy + 0.5f);
                    if (cov > 0f)
                    {
                        BlendPixel(row + (dx * 4), color, cov);
                    }
                }
            }
        });
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private (float X, float Y) MapPoint(float x, float y) =>
        ((_state.M11 * x) + (_state.M21 * y) + _state.Tx,
         (_state.M12 * x) + (_state.M22 * y) + _state.Ty);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private float ClipCoverage(float px, float py)
    {
        if (!_state.HasClip)
        {
            return 1f;
        }
        float cx = (_state.ClipLeft + _state.ClipRight) * 0.5f;
        float cy = (_state.ClipTop + _state.ClipBottom) * 0.5f;
        float halfW = (_state.ClipRight - _state.ClipLeft) * 0.5f;
        float halfH = (_state.ClipBottom - _state.ClipTop) * 0.5f;
        float dist = SdfRoundRect(px - cx, py - cy, halfW, halfH, _state.ClipRadius);
        return Math.Clamp(0.5f - dist, 0f, 1f);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float SdfRoundRect(float px, float py, float halfW, float halfH, float r)
    {
        float qx = MathF.Abs(px) - (halfW - r);
        float qy = MathF.Abs(py) - (halfH - r);
        float outDist = MathF.Sqrt((MathF.Max(qx, 0f) * MathF.Max(qx, 0f)) + (MathF.Max(qy, 0f) * MathF.Max(qy, 0f)));
        float inDist = MathF.Min(MathF.Max(qx, qy), 0f);
        return outDist + inDist - r;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float EdgeSign(float ax, float ay, float bx, float by, float px, float py) =>
        ((px - ax) * (by - ay)) - ((py - ay) * (bx - ax));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void PremulBgra(ColorRgba color, out byte b, out byte g, out byte r, out byte a)
    {
        a = color.A;
        if (a == 255)
        {
            b = color.B;
            g = color.G;
            r = color.R;
        }
        else if (a == 0)
        {
            b = g = r = 0;
        }
        else
        {
            b = (byte)((color.B * a + 127) / 255);
            g = (byte)((color.G * a + 127) / 255);
            r = (byte)((color.R * a + 127) / 255);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void BlendPixel(byte* dst, ColorRgba src, float coverage)
    {
        float sa = (src.A / 255f) * coverage;
        if (sa <= 0f)
        {
            return;
        }
        if (sa >= 0.999f)
        {
            dst[0] = src.B;
            dst[1] = src.G;
            dst[2] = src.R;
            dst[3] = 255;
            return;
        }
        float invSa = 1f - sa;
        float sb = src.B * sa;
        float sg = src.G * sa;
        float sr = src.R * sa;
        dst[0] = (byte)Math.Clamp((int)MathF.Round(sb + (dst[0] * invSa)), 0, 255);
        dst[1] = (byte)Math.Clamp((int)MathF.Round(sg + (dst[1] * invSa)), 0, 255);
        dst[2] = (byte)Math.Clamp((int)MathF.Round(sr + (dst[2] * invSa)), 0, 255);
        dst[3] = (byte)Math.Clamp((int)MathF.Round((sa * 255f) + (dst[3] * invSa)), 0, 255);
    }

    private delegate void BufferAction(byte* ptr);

    private void WithBuffer(BufferAction action)
    {
        if (_managedBuffer is not null)
        {
            fixed (byte* ptr = _managedBuffer)
            {
                action(ptr);
            }
        }
        else
        {
            action(_unmanagedPtr);
        }
    }

    private struct CanvasState
    {
        public float M11, M12, M21, M22, Tx, Ty;
        public bool HasClip;
        public float ClipLeft, ClipTop, ClipRight, ClipBottom, ClipRadius;

        public static CanvasState Identity(int width, int height) => new()
        {
            M11 = 1f,
            M22 = 1f,
            ClipRight = width,
            ClipBottom = height
        };
    }
}
