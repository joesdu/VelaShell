using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using VelaShell.Core.Logging;

namespace VelaShell.Infrastructure.Persistence;

/// <summary>
/// 存着的机密解不开时的日志(类别 <c>Secrets</c>):保护器记「哪条密文、几把密钥都没解开」,
/// 仓储记「哪个连接 / 共享凭据的哪个字段」,两边用同一个编号对得上。
/// </summary>
/// <remarks>
/// 编号是密文的 SHA-256 前 4 字节(8 位十六进制),不写密文本身,更不写明文或密钥。
/// 同一件事每个进程只记一次:会话树每次刷新都会把全部配置解一遍,不去重就刷屏。
/// </remarks>
internal static class UnreadableSecretLog
{
    private static readonly ILogger Log = AppLog.For("Secrets");
    private static readonly ConcurrentDictionary<string, byte> Reported = new(StringComparer.Ordinal);

    /// <summary>密文的编号:SHA-256 前 4 字节的十六进制。</summary>
    public static string Fingerprint(string ciphertext) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(ciphertext)).AsSpan(0, 4));

    /// <summary>保护器:密钥都在手里(没锁着),却没有一把解得开这条密文。</summary>
    public static void NoKeyOpens(string ciphertext, int keyCount)
    {
        string id = Fingerprint(ciphertext);
        if (Reported.TryAdd("none|" + id, 0) && Log.IsEnabled(LogLevel.Warning))
        {
            Log.LogWarning("Stored secret {Fingerprint} could not be decrypted with any of the {KeyCount} key(s) on this device", id, keyCount);
        }
    }

    /// <summary>保护器:密文格式坏了(不是合法的 base64,或者短得装不下随机数与认证标签)。</summary>
    public static void Malformed(string ciphertext)
    {
        string id = Fingerprint(ciphertext);
        if (Reported.TryAdd("bad|" + id, 0) && Log.IsEnabled(LogLevel.Warning))
        {
            Log.LogWarning("Stored secret {Fingerprint} is malformed and cannot be decrypted", id);
        }
    }

    /// <summary>保护器:解开了,但用的不是第一把(加密用的那把)—— 先试的几把各抛过一次认证标签不符。</summary>
    public static void OpenedWithOlderKey(string ciphertext, int keyIndex, int keyCount)
    {
        string id = Fingerprint(ciphertext);
        if (Reported.TryAdd("older|" + id, 0) && Log.IsEnabled(LogLevel.Information))
        {
            Log.LogInformation("Stored secret {Fingerprint} was decrypted with key {KeyIndex} of {KeyCount}, not the current key",
                id, keyIndex + 1, keyCount);
        }
    }

    /// <summary>仓储:某条记录的某个机密字段解不开(锁着时不该调)。</summary>
    /// <param name="owner">记录种类,如 <c>connection</c>、<c>shared credential</c>。</param>
    /// <param name="recordId">记录编号。</param>
    /// <param name="field">字段名。</param>
    /// <param name="ciphertext">存着的密文。</param>
    public static void Field(string owner, Guid recordId, string field, string ciphertext)
    {
        string id = Fingerprint(ciphertext);
        if (Reported.TryAdd($"field|{owner}|{recordId:D}|{field}|{id}", 0) && Log.IsEnabled(LogLevel.Warning))
        {
            Log.LogWarning("The saved {Field} of {Owner} {RecordId} could not be decrypted (secret {Fingerprint}); it is kept as is",
                field, owner, recordId, id);
        }
    }
}
