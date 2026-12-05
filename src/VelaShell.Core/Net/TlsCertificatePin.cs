using System.Globalization;
using System.Text;

namespace VelaShell.Core.Net;

/// <summary>
/// 钉住的 TLS 服务器证书指纹:证书 DER 编码的 SHA-256(32 字节)。连接配置的「TLS 证书指纹」读写都经这里。
/// </summary>
/// <remarks>
/// <para>
/// 认两种写法:十六进制(<c>openssl x509 -fingerprint -sha256</c> 打出来的 <c>AB:CD:…</c>,冒号、空格、大小写都行),
/// 以及 <c>SHA256:</c> 加 Base64(有没有末尾的 <c>=</c> 都行,与 OpenSSH 指纹同一种样子)。显示一律用带冒号的大写十六进制。
/// </para>
/// <para>
/// 指纹覆盖整张证书,不是公钥:证书续期换了一张,就要重填 —— 自签证书的 stunnel 一般十年一换,换了时连接会报出新证书的指纹。
/// </para>
/// </remarks>
public static class TlsCertificatePin
{
    /// <summary>SHA-256 的字节数。</summary>
    public const int Length = 32;

    /// <summary>把用户写的指纹解成 32 字节;写法不认识或长度不对时返回 <see langword="false" />。</summary>
    /// <param name="text">用户写的指纹。</param>
    /// <param name="hash">解出来的 32 字节。</param>
    /// <returns>认得出时为 <see langword="true" />。</returns>
    public static bool TryParse(string? text, out byte[] hash)
    {
        hash = [];
        string trimmed = text?.Trim() ?? "";
        if (trimmed.Length == 0)
        {
            return false;
        }
        if (trimmed.StartsWith("SHA256:", StringComparison.OrdinalIgnoreCase))
        {
            string base64 = trimmed[7..].Trim().TrimEnd('=');
            int padding = (4 - (base64.Length % 4)) % 4;
            if (padding == 3)
            {
                return false;
            }
            try
            {
                byte[] decoded = Convert.FromBase64String(base64 + new string('=', padding));
                if (decoded.Length != Length)
                {
                    return false;
                }
                hash = decoded;
                return true;
            }
            catch (FormatException)
            {
                return false;
            }
        }

        StringBuilder hex = new(Length * 2);
        foreach (char ch in trimmed)
        {
            if (ch is ':' or ' ' or '-')
            {
                continue;
            }
            if (!char.IsAsciiHexDigit(ch))
            {
                return false;
            }
            hex.Append(ch);
        }
        if (hex.Length != Length * 2)
        {
            return false;
        }
        hash = Convert.FromHexString(hex.ToString());
        return true;
    }

    /// <summary>用于显示的写法:带冒号的大写十六进制。</summary>
    /// <param name="hash">32 字节的指纹。</param>
    /// <returns><c>AB:CD:…</c>。</returns>
    public static string Format(ReadOnlySpan<byte> hash)
    {
        StringBuilder text = new(hash.Length * 3);
        for (int i = 0; i < hash.Length; i++)
        {
            if (i > 0)
            {
                text.Append(':');
            }
            text.Append(hash[i].ToString("X2", CultureInfo.InvariantCulture));
        }
        return text.ToString();
    }
}
