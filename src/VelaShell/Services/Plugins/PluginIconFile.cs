using System.Buffers.Binary;
using Avalonia.Media.Imaging;

namespace VelaShell.Services.Plugins;

/// <summary>插件包根目录的 <c>icon.png</c>:验过再读、读完再解码。没有清单字段,文件在就用。</summary>
/// <remarks>
/// 图片由插件带来,一律当不可信输入:先看文件大小与是不是链接,再核对 PNG 魔数和 IHDR 里写的像素尺寸,都过了才交给解码器 ——
/// 一张几 KB 的 PNG 也可以声称自己是 30000×30000,等解出来再看已经晚了。
/// 文件一次读进内存就关掉,解码不碰文件;正读着的那一下也带 <see cref="FileShare.Delete" />:插件升级、卸载要换名或删掉整个目录,不能被一张图标挡住。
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

    /// <summary>签名 8 字节 + IHDR 整块(长度 4、类型 4、数据 13、CRC 4)。</summary>
    private const int HeaderBytes = 33;

    private static ReadOnlySpan<byte> Signature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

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
        // 链接可以指到插件目录外的任何文件,不跟。不看 ReparsePoint 属性:网盘占位文件、去重卷上的普通文件也带着它。
        if (file.LinkTarget is not null)
        {
            throw new InvalidDataException("it is a link");
        }
        // 长度不够一个文件头的不打开:类 Unix 上管道、设备文件的长度是 0,打开管道会一直等着对面写。
        if (file.Length < HeaderBytes)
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
            // 以真正读到的为准:看完大小到打开之间,文件可能换了一份。
            length = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        }
        if (length > MaxBytes)
        {
            throw new InvalidDataException($"it is larger than {MaxBytes} bytes");
        }
        byte[] png = buffer[..length];
        (int width, int height) = ReadSize(png);
        if (width is < 1 or > MaxPixels || height is < 1 or > MaxPixels)
        {
            throw new InvalidDataException($"it is {width}x{height} pixels (limit {MaxPixels}x{MaxPixels})");
        }
        return png;
    }

    /// <summary>解码成显示用的位图:长边超过 <see cref="DecodePixels" /> 的按比例缩到它,小图按原样。</summary>
    /// <param name="png"><see cref="Read" /> 核对过的文件内容。</param>
    public static Bitmap Decode(byte[] png)
    {
        (int width, int height) = ReadSize(png);
        using MemoryStream stream = new(png, writable: false);
        return Math.Max(width, height) <= DecodePixels ? new Bitmap(stream)
            : width >= height ? Bitmap.DecodeToWidth(stream, DecodePixels)
            : Bitmap.DecodeToHeight(stream, DecodePixels);
    }

    /// <summary>从 IHDR 取像素尺寸;不是 PNG 就抛。宽高是无符号的,超出 <see cref="int" /> 的归为负数,由调用方按超限处理。</summary>
    private static (int Width, int Height) ReadSize(byte[] png)
    {
        if (png.Length < HeaderBytes
            || !png.AsSpan().StartsWith(Signature)
            || !png.AsSpan(12, 4).SequenceEqual("IHDR"u8))
        {
            throw new InvalidDataException("it is not a PNG");
        }
        return (BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16)), BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20)));
    }
}
