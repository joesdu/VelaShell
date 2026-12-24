using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using VelaShell.Core.Resources;
using VelaShell.XServer;
using WowUI.Platform.Abstractions;
using WowUI.Rendering.Abstractions;

namespace VelaShell.Services.XServer;

/// <summary>
/// X 窗口截图(xs_plan F20):把一个顶层窗口此刻的像素做成 <see cref="DecodedImage" />,
/// 复制到剪贴板或经 <see cref="VelaUiHost.FileDialogs" /> 存成 PNG。
/// </summary>
internal static partial class WindowScreenshot
{
    /// <summary>截图为直通 RGBA8888 <see cref="DecodedImage" />;窗口已经没有像素时返回 null。</summary>
    public static DecodedImage? Capture(XTopLevelWindow handle)
    {
        XTopLevelSnapshot s = handle.Snapshot;
        uint[] pixels = new uint[Math.Max(1, s.Width) * Math.Max(1, s.Height)];
        (int width, int height) = handle.CopyPixels(pixels);
        if (width == 0 || height == 0)
        {
            return null;
        }
        if (width * height > pixels.Length)
        {
            pixels = new uint[width * height];
            (width, height) = handle.CopyPixels(pixels);
            if (width == 0 || height == 0 || width * height > pixels.Length)
            {
                return null;
            }
        }

        byte[] rgba = new byte[width * height * 4];
        bool hasAlpha = s.HasAlpha;
        IReadOnlyList<XRect>? shape = s.Shape;

        for (int y = 0; y < height; y++)
        {
            Span<uint> row = pixels.AsSpan(y * width, width);
            if (!hasAlpha)
            {
                for (int x = 0; x < width; x++)
                {
                    row[x] |= 0xFF000000u;
                }
            }
            if (shape is not null)
            {
                ClipRow(row, y, shape);
            }
            int dstRow = y * width * 4;
            for (int x = 0; x < width; x++)
            {
                uint p = row[x]; // X11 ARGB32 (little-endian BGRA)
                int o = dstRow + (x * 4);
                rgba[o] = (byte)((p >> 16) & 0xFF);     // R
                rgba[o + 1] = (byte)((p >> 8) & 0xFF);  // G
                rgba[o + 2] = (byte)(p & 0xFF);         // B
                rgba[o + 3] = (byte)((p >> 24) & 0xFF); // A
            }
        }
        return new DecodedImage(width, height, rgba, isPremultiplied: hasAlpha, sourceFormat: ImageFormatKind.RawRgba8888);
    }

    private static void ClipRow(Span<uint> row, int y, IReadOnlyList<XRect> shape)
    {
        int covered = 0;
        Span<bool> inside = row.Length <= 4096 ? stackalloc bool[row.Length] : new bool[row.Length];
        foreach (XRect r in shape)
        {
            if (y < r.Y || y >= r.Y + r.Height)
            {
                continue;
            }
            for (int x = Math.Max(0, r.X); x < Math.Min(row.Length, r.X + r.Width); x++)
            {
                covered += inside[x] ? 0 : 1;
                inside[x] = true;
            }
        }
        if (covered == row.Length)
        {
            return;
        }
        for (int x = 0; x < row.Length; x++)
        {
            if (!inside[x])
            {
                row[x] = 0;
            }
        }
    }

    /// <summary>截图复制到系统剪贴板（Windows 写入 CF_DIB；其它平台写入 PNG 数据路径提示/回退）。</summary>
    public static Task<bool> CopyAsync(XTopLevelWindow handle)
    {
        if (Capture(handle) is not { } image)
        {
            return Task.FromResult(false);
        }
        if (OperatingSystem.IsWindows())
        {
            return Task.FromResult(CopyImageToWin32Clipboard(image));
        }
        return Task.FromResult(false);
    }

    /// <summary>截图存成 PNG:通过 <see cref="VelaUiHost.FileDialogs" /> 让用户选位置。用户取消时返回 false。</summary>
    public static async Task<bool> SaveAsync(XTopLevelWindow handle, nint ownerWindowHandle = 0)
    {
        if (Capture(handle) is not { } image)
        {
            return false;
        }
        XTopLevelSnapshot s = handle.Snapshot;
        SelectedFileInfo? file = await VelaUiHost.FileDialogs.ShowSaveFileDialogAsync(new SaveFileDialogOptions
        {
            Title = Strings.Get("XServer_SaveScreenshotTitle"),
            SuggestedFileName = FileNameFor(s.Title.Length > 0 ? s.Title : s.ClassName),
            DefaultExtension = "png",
            Filters = [new FileDialogFilter("PNG Image", ["png"])],
            OwnerWindowHandle = ownerWindowHandle
        });
        if (file is null || string.IsNullOrWhiteSpace(file.Path))
        {
            return false;
        }
        await using FileStream stream = File.Create(file.Path);
        EncodePng(image, stream);
        await stream.FlushAsync();
        return true;
    }

    /// <summary>默认文件名:标题里不能进文件名的字符换成下划线,截到 80 个字符。</summary>
    internal static string FileNameFor(string title)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        string name = new([.. title.Take(80).Select(c => invalid.Contains(c) || char.IsControl(c) ? '_' : c)]);
        return (name.Trim().Length > 0 ? name.Trim() : Strings.Get("XServer_ScreenshotDefaultName")) + ".png";
    }

    /// <summary>纯托管、零外部依赖的 RFC 2083 RGBA8888 PNG 编码器。</summary>
    internal static void EncodePng(DecodedImage image, Stream output)
    {
        ReadOnlySpan<byte> signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        output.Write(signature);

        byte[] ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0, 4), image.Width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4, 4), image.Height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 6; // color type RGBA
        ihdr[10] = 0;
        ihdr[11] = 0;
        ihdr[12] = 0;
        WriteChunk(output, "IHDR"u8, ihdr);

        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
        {
            ReadOnlySpan<byte> pixels = image.Rgba8888Pixels;
            int rowBytes = image.Width * 4;
            byte[] scanline = new byte[rowBytes + 1];
            scanline[0] = 0; // filter None
            for (int y = 0; y < image.Height; y++)
            {
                ReadOnlySpan<byte> srcRow = pixels.Slice(y * rowBytes, rowBytes);
                if (image.IsPremultiplied)
                {
                    UnpremultiplyRow(srcRow, scanline.AsSpan(1, rowBytes));
                }
                else
                {
                    srcRow.CopyTo(scanline.AsSpan(1, rowBytes));
                }
                zlib.Write(scanline, 0, scanline.Length);
            }
        }
        WriteChunk(output, "IDAT"u8, compressed.ToArray());
        WriteChunk(output, "IEND"u8, []);
    }

    private static void UnpremultiplyRow(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        for (int i = 0; i < src.Length; i += 4)
        {
            byte a = src[i + 3];
            if (a is 0 or 255)
            {
                dst[i] = src[i];
                dst[i + 1] = src[i + 1];
                dst[i + 2] = src[i + 2];
                dst[i + 3] = a;
            }
            else
            {
                dst[i] = (byte)Math.Min(255, (src[i] * 255 + (a / 2)) / a);
                dst[i + 1] = (byte)Math.Min(255, (src[i + 1] * 255 + (a / 2)) / a);
                dst[i + 2] = (byte)Math.Min(255, (src[i + 2] * 255 + (a / 2)) / a);
                dst[i + 3] = a;
            }
        }
    }

    private static void WriteChunk(Stream output, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> header = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(header, data.Length);
        output.Write(header);
        output.Write(type);
        if (!data.IsEmpty)
        {
            output.Write(data);
        }
        uint crc = ComputeCrc32(type, data);
        BinaryPrimitives.WriteUInt32BigEndian(header, crc);
        output.Write(header);
    }

    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        uint[] table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            }
            table[n] = c;
        }
        return table;
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        uint c = 0xFFFFFFFFu;
        foreach (byte b in type)
        {
            c = CrcTable[(c ^ b) & 0xFF] ^ (c >> 8);
        }
        foreach (byte b in data)
        {
            c = CrcTable[(c ^ b) & 0xFF] ^ (c >> 8);
        }
        return c ^ 0xFFFFFFFFu;
    }

    [SupportedOSPlatform("windows")]
    private static unsafe bool CopyImageToWin32Clipboard(DecodedImage image)
    {
        const uint cfDib = 8;
        const uint gmemMoveable = 0x0002;
        int w = image.Width;
        int h = image.Height;
        int headerSize = 40;
        int pixelBytes = w * h * 4;
        nuint totalSize = (nuint)(headerSize + pixelBytes);

        if (!OpenClipboard(0))
        {
            return false;
        }
        try
        {
            _ = EmptyClipboard();
            nint hMem = GlobalAlloc(gmemMoveable, totalSize);
            if (hMem == 0)
            {
                return false;
            }
            byte* ptr = (byte*)GlobalLock(hMem);
            if (ptr is null)
            {
                _ = GlobalFree(hMem);
                return false;
            }
            try
            {
                var header = new Span<byte>(ptr, headerSize);
                header.Clear();
                BinaryPrimitives.WriteInt32LittleEndian(header[0..4], headerSize);
                BinaryPrimitives.WriteInt32LittleEndian(header[4..8], w);
                BinaryPrimitives.WriteInt32LittleEndian(header[8..12], -h); // top-down DIB
                BinaryPrimitives.WriteInt16LittleEndian(header[12..14], 1);
                BinaryPrimitives.WriteInt16LittleEndian(header[14..16], 32);
                BinaryPrimitives.WriteInt32LittleEndian(header[20..24], pixelBytes);

                ReadOnlySpan<byte> src = image.Rgba8888Pixels;
                var dst = new Span<byte>(ptr + headerSize, pixelBytes);
                for (int i = 0; i < pixelBytes; i += 4)
                {
                    dst[i] = src[i + 2];     // B
                    dst[i + 1] = src[i + 1]; // G
                    dst[i + 2] = src[i];     // R
                    dst[i + 3] = src[i + 3]; // A
                }
            }
            finally
            {
                _ = GlobalUnlock(hMem);
            }
            if (SetClipboardData(cfDib, hMem) == 0)
            {
                _ = GlobalFree(hMem);
                return false;
            }
            return true;
        }
        finally
        {
            _ = CloseClipboard();
        }
    }

    [SupportedOSPlatform("windows")]
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenClipboard(nint hWndNewOwner);

    [SupportedOSPlatform("windows")]
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EmptyClipboard();

    [SupportedOSPlatform("windows")]
    [LibraryImport("user32.dll")]
    private static partial nint SetClipboardData(uint uFormat, nint hMem);

    [SupportedOSPlatform("windows")]
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseClipboard();

    [SupportedOSPlatform("windows")]
    [LibraryImport("kernel32.dll")]
    private static partial nint GlobalAlloc(uint uFlags, nuint dwBytes);

    [SupportedOSPlatform("windows")]
    [LibraryImport("kernel32.dll")]
    private static partial nint GlobalLock(nint hMem);

    [SupportedOSPlatform("windows")]
    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GlobalUnlock(nint hMem);

    [SupportedOSPlatform("windows")]
    [LibraryImport("kernel32.dll")]
    private static partial nint GlobalFree(nint hMem);
}
