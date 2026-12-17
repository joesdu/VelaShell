using System.Globalization;
using System.Text;

namespace VelaShell.Core.ZModem.Protocol;

/// <summary>
/// ZMODEM <c>ZFILE</c> 数据子包的文件信息编解码:
/// <c>文件名 NUL 大小 修改时间(八进制) 模式(八进制) 串行 剩余文件数 剩余字节数 NUL</c>。
/// 支持按会话字符集编解码非 UTF-8 文件名(如老旧内网机或堡垒机的 GBK 环境)。
/// </summary>
public static class ZModemFileInfoCodec
{
    private const int DefaultUnixMode = 0b110_100_100; // 0644

    private static readonly Encoding StrictUtf8 = new UTF8Encoding(
        encoderShouldEmitUTF8Identifier: false,
        throwOnInvalidBytes: true);

    /// <summary>编码 ZFILE 信息子包负载(不含子包尾与 CRC)。</summary>
    public static byte[] Encode(
        string fileName,
        long size,
        DateTimeOffset? modifiedUtc,
        int filesRemaining,
        long bytesRemaining,
        Encoding? fileNameEncoding = null)
    {
        ArgumentNullException.ThrowIfNull(fileName);

        Encoding nameEnc = fileNameEncoding ?? Encoding.UTF8;
        var info = new List<byte>(128);
        info.AddRange(nameEnc.GetBytes(fileName));
        info.Add(0);

        long mtime = modifiedUtc?.ToUnixTimeSeconds() ?? 0;
        string meta = string.Format(
            CultureInfo.InvariantCulture,
            "{0} {1} {2} 0 {3} {4}",
            size,
            Convert.ToString(mtime, 8),
            Convert.ToString(DefaultUnixMode, 8),
            filesRemaining,
            bytesRemaining);
        info.AddRange(Encoding.ASCII.GetBytes(meta));
        info.Add(0);
        return [.. info];
    }

    /// <summary>解析 ZFILE 信息子包负载。</summary>
    public static ZModemFileMetadata Parse(ReadOnlySpan<byte> data, Encoding? fileNameEncoding = null)
    {
        int nul = data.IndexOf((byte)0);
        string fileName;
        string rest;
        if (nul < 0)
        {
            fileName = DecodeFileName(data, fileNameEncoding);
            rest = string.Empty;
        }
        else
        {
            fileName = DecodeFileName(data[..nul], fileNameEncoding);
            ReadOnlySpan<byte> tail = data[(nul + 1)..];
            int restEnd = tail.IndexOf((byte)0);
            if (restEnd < 0)
            {
                restEnd = tail.Length;
            }
            rest = Encoding.ASCII.GetString(tail[..restEnd]).Trim();
        }

        long? size = null;
        DateTimeOffset? modified = null;
        int? mode = null;
        int? filesRemaining = null;

        if (rest.Length > 0)
        {
            string[] parts = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length > 0 && long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out long sz) && sz >= 0)
            {
                size = sz;
            }
            if (parts.Length > 1 && TryParseOctal(parts[1], out long mtime) && mtime > 0)
            {
                try
                {
                    modified = DateTimeOffset.FromUnixTimeSeconds(mtime);
                }
                catch (ArgumentOutOfRangeException)
                {
                    // 超出 DateTimeOffset 合法范围的脏时间戳忽略。
                }
            }
            if (parts.Length > 2 && TryParseOctal(parts[2], out long m))
            {
                mode = (int)(m & 0xFFFF);
            }
            if (parts.Length > 4 && int.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out int fr) && fr >= 0)
            {
                filesRemaining = fr;
            }
        }

        return new ZModemFileMetadata
        {
            FileName = fileName,
            Size = size,
            ModifiedUtc = modified,
            UnixMode = mode,
            FilesRemaining = filesRemaining,
            RawMetadata = rest.Length > 0 ? rest : null
        };
    }

    private static bool TryParseOctal(string value, out long result)
    {
        result = 0;
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }
        foreach (char c in value)
        {
            if (c is < '0' or > '7')
            {
                return false;
            }
            if (result > (long.MaxValue - 7) >> 3)
            {
                return false;
            }
            result = (result << 3) + (c - '0');
        }
        return true;
    }

    private static string DecodeFileName(ReadOnlySpan<byte> bytes, Encoding? sessionEncoding)
    {
        try
        {
            return StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            // 非合法 UTF-8:若当前会话配了非 UTF-8 字符集(如 GBK/Shift-JIS),优先按会话字符集解,
            // 否则退回 Latin1 保留字节信息。
            if (sessionEncoding is not null && sessionEncoding.CodePage != Encoding.UTF8.CodePage)
            {
                return sessionEncoding.GetString(bytes);
            }
            return Encoding.Latin1.GetString(bytes);
        }
    }
}
