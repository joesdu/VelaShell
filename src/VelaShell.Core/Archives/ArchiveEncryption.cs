namespace VelaShell.Core.Archives;

/// <summary>zip 加密用哪种算法。</summary>
public enum ArchiveEncryptionMethod
{
    /// <summary>
    /// AES-256(WinZip AE-2 格式):7-Zip、WinRAR、bsdtar 都认;Linux 自带的 Info-ZIP <c>unzip</c> 打不开(要 <c>7z</c> 或 <c>bsdtar</c>)。
    /// </summary>
    Aes256,

    /// <summary>
    /// 传统 PKWARE 加密(ZipCrypto):各系统自带的解压工具都认,但算法很弱,已知明文下几分钟就能破,只防不懂行的人。
    /// </summary>
    ZipCrypto,
}

/// <summary>
/// 压缩时的加密设置。zip 只加密文件内容,文件名照样看得见(格式所限);RAR 交给 WinRAR,连文件名一起加密。
/// </summary>
/// <param name="Password">密码。远端只收可打印 ASCII(见 <see cref="IsRemotePassable" />)。</param>
/// <param name="Method">zip 用的算法;RAR 不看这一项(WinRAR 的 RAR5 一律 AES-256)。</param>
public sealed record ArchiveEncryption(string Password, ArchiveEncryptionMethod Method = ArchiveEncryptionMethod.Aes256)
{
    /// <summary>
    /// 密码能不能交给远端命令:只收可打印 ASCII(空格到 <c>~</c>)。非 ASCII 的密码各工具按各自的编码转字节
    /// (Info-ZIP 按 locale、7-Zip 按 UTF-8,会话不是 UTF-8 时脚本还切到 C locale),同一个密码换个工具就解不开。
    /// </summary>
    /// <param name="password">密码。</param>
    public static bool IsRemotePassable(string password) =>
        !string.IsNullOrEmpty(password) && password.All(static c => c is >= ' ' and <= '~');
}
