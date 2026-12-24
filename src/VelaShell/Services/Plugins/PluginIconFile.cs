using System.Buffers.Binary;
using WowUI.Rendering.Abstractions;

namespace VelaShell.Services.Plugins;

/// <summary>插件包根目录的 <c>icon.png</c>（兼容 PNG/JPEG/BMP/WebP）:验过再读、读完再解码成 <see cref="DecodedImage" />。</summary>
/// <remarks>
/// 图片由插件带来,一律当不可信输入:先看文件大小与是不是链接,再核对魔数和头部像素尺寸,都过了才交给解码器 ——
/// 一张几 KB 的图也可以声称自己是 30000×30000,等解出来再看已经晚了。
/// </remarks>
internal static class PluginIconFile
{
    /// <summary>图标的文件名(插件包根目录,大小写照写)。</summary>
    public const string FileName = "icon.png";

    /// <summary>文件大小上限。</summary>
    public const int MaxBytes = 256 * 1024;

    /// <summary>宽、高各自的上限(像素)。</summary>
    public const int MaxPixels = 1024;

    /// <summary>解码后长边的像素数:管理窗口里显示 36,按 300% 缩放留够。</summary>
    public const int DecodePixels = 108;

    /// <summary>PNG 签名 8 字节 + IHDR 整块(长度 4、类型 4、数据 13、CRC 4)。</summary>
    private const int PngHeaderBytes = 33;

    private static ReadOnlySpan<byte> PngSignature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>读出并核对图标文件;插件没带图标时返回 <see langword="null" />。</summary>
    /// <param name="pluginDirectory">插件目录。</param>
    /// <exception cref="InvalidDataException">文件在,但不符合要求;消息就是原因。</exception>
    public static byte[]? Read(string pluginDirectory)
    {
        FileInfo file = new(Path.Combine(pluginDirectory, FileName));
        if (!file.Exists)
        {
            return null;
        }
        if (file.LinkTarget is not null)
        {
            throw new InvalidDataException("it is a link");
        }
        if (file.Length < PngHeaderBytes)
        {
            throw new InvalidDataException("it is not a PNG");
        }
        if (file.Length > MaxBytes)
        {
            throw new InvalidDataException($"it is {file.Length} bytes (limit {MaxBytes})");
        }
        byte[] buffer = new byte[MaxBytes + 1];
        int length;
        using (FileStream stream = new(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            length = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        }
        if (length > MaxBytes)
        {
            throw new InvalidDataException($"it is larger than {MaxBytes} bytes");
        }
        byte[] bytes = buffer[..length];
        (int width, int height) = ReadSize(bytes);
        if (width is < 1 or > MaxPixels || height is < 1 or > MaxPixels)
        {
            throw new InvalidDataException($"it is {width}x{height} pixels (limit {MaxPixels}x{MaxPixels})");
        }
        return bytes;
    }

    /// <summary>解码成预乘 RGBA8888 <see cref="DecodedImage" />:长边超过 <see cref="DecodePixels" /> 的按比例缩放到它,小图按原样。</summary>
    /// <param name="bytes"><see cref="Read" /> 核对过的文件内容。</param>
    public static DecodedImage Decode(byte[] bytes)
    {
        (int headerW, int headerH) = ReadSize(bytes);
        if (headerW is < 1 or > MaxPixels || headerH is < 1 or > MaxPixels)
        {
            throw new InvalidDataException($"it is {headerW}x{headerH} pixels (limit {MaxPixels}x{MaxPixels})");
        }
        DecodedImage decoded = SimdCodecsImageDecoder.Default.Decode(bytes, premultiplyAlpha: true);
        int longest = Math.Max(decoded.Width, decoded.Height);
        if (longest <= DecodePixels)
        {
            return decoded;
        }
        int targetWidth;
        int targetHeight;
        if (decoded.Width >= decoded.Height)
        {
            targetWidth = DecodePixels;
            targetHeight = Math.Max(1, (int)Math.Round(decoded.Height * (double)DecodePixels / decoded.Width));
        }
        else
        {
            targetHeight = DecodePixels;
            targetWidth = Math.Max(1, (int)Math.Round(decoded.Width * (double)DecodePixels / decoded.Height));
        }
        return ResizeBilinear(decoded, targetWidth, targetHeight);
    }

    /// <summary>从图像头部读取像素尺寸（优先严格校验 PNG IHDR，兼顾 BMP/JPEG/WebP）；不合法则抛出。</summary>
    private static (int Width, int Height) ReadSize(byte[] bytes)
    {
        if (bytes.Length >= PngHeaderBytes
            && bytes.AsSpan().StartsWith(PngSignature)
            && bytes.AsSpan(12, 4).SequenceEqual("IHDR"u8))
        {
            return (BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16)), BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20)));
        }
        if (SimdCodecsImageDecoder.Default.TryGetImageInfo(bytes, out int width, out int height, out ImageFormatKind format)
            && format != ImageFormatKind.Unknown)
        {
            return (width, height);
        }
        throw new InvalidDataException("it is not a supported image");
    }

    private static DecodedImage ResizeBilinear(DecodedImage source, int dstWidth, int dstHeight)
    {
        ReadOnlySpan<byte> src = source.Rgba8888Pixels;
        int srcW = source.Width;
        int srcH = source.Height;
        byte[] dst = new byte[dstWidth * dstHeight * 4];
        float scaleX = (float)srcW / dstWidth;
        float scaleY = (float)srcH / dstHeight;

        for (int y = 0; y < dstHeight; y++)
        {
            float sy = ((y + 0.5f) * scaleY) - 0.5f;
            int y0 = Math.Clamp((int)MathF.Floor(sy), 0, srcH - 1);
            int y1 = Math.Clamp(y0 + 1, 0, srcH - 1);
            float fy = Math.Clamp(sy - y0, 0f, 1f);
            float iy = 1f - fy;

            for (int x = 0; x < dstWidth; x++)
            {
                float sx = ((x + 0.5f) * scaleX) - 0.5f;
                int x0 = Math.Clamp((int)MathF.Floor(sx), 0, srcW - 1);
                int x1 = Math.Clamp(x0 + 1, 0, srcW - 1);
                float fx = Math.Clamp(sx - x0, 0f, 1f);
                float ix = 1f - fx;

                int i00 = ((y0 * srcW) + x0) * 4;
                int i10 = ((y0 * srcW) + x1) * 4;
                int i01 = ((y1 * srcW) + x0) * 4;
                int i11 = ((y1 * srcW) + x1) * 4;

                float w00 = ix * iy;
                float w10 = fx * iy;
                float w01 = ix * fy;
                float w11 = fx * fy;

                int o = ((y * dstWidth) + x) * 4;
                dst[o] = (byte)Math.Clamp((int)MathF.Round((src[i00] * w00) + (src[i10] * w10) + (src[i01] * w01) + (src[i11] * w11)), 0, 255);
                dst[o + 1] = (byte)Math.Clamp((int)MathF.Round((src[i00 + 1] * w00) + (src[i10 + 1] * w10) + (src[i01 + 1] * w01) + (src[i11 + 1] * w11)), 0, 255);
                dst[o + 2] = (byte)Math.Clamp((int)MathF.Round((src[i00 + 2] * w00) + (src[i10 + 2] * w10) + (src[i01 + 2] * w01) + (src[i11 + 2] * w11)), 0, 255);
                dst[o + 3] = (byte)Math.Clamp((int)MathF.Round((src[i00 + 3] * w00) + (src[i10 + 3] * w10) + (src[i01 + 3] * w01) + (src[i11 + 3] * w11)), 0, 255);
            }
        }
        return new DecodedImage(dstWidth, dstHeight, dst, source.IsPremultiplied, source.SourceFormat);
    }
}
