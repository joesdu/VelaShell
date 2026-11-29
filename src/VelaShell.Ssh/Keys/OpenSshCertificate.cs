// SPDX-License-Identifier: MIT
// Copyright 2026 VelaShell Labs
//
// 规范依据(AGENTS.md §2 纪律 1):
//   OpenSSH PROTOCOL.certkeys —— *-cert-v01@openssh.com 的字段表、
//                                证书类型(1 用户 / 2 主机)、有效期与扩展
//   RFC 4251 §5               —— string / uint64 / name-list 的 wire 表示
//   行为规格: velashell-docs/zh/ssh/design/architecture.md §8 第 5 项
//             velashell-docs/zh/ssh/spec/03-key-exchange.md §5.5（主机证书的验证）

using System.Buffers;
using VelaShell.Ssh.Diagnostics;
using VelaShell.Ssh.HostKeys;
using VelaShell.Ssh.Protocol;

namespace VelaShell.Ssh.Keys;

/// <summary>
/// 一张 OpenSSH 证书(<c>*-cert-v01@openssh.com</c>)。
/// </summary>
/// <remarks>
/// <para>
/// 证书把「谁签发的」与「这把钥能干什么」绑在一起:一张由 CA 签过名的证书,
/// 让服务端不必逐个记住用户的公钥 —— <c>TrustedUserCAKeys</c> 里放一把 CA 公钥即可。
/// </para>
/// <para>
/// <b>用户证书只解析与出示,不在客户端验 CA 签名。</b>验证是**服务端**的事:
/// 客户端验了也不改变任何结果 —— 服务端照样要自己验一遍,
/// 而客户端这边根本没有「哪些 CA 可信」这份名单。
/// 我们把 <see cref="SignatureKey" /> 与 <see cref="ValidBefore" /> 这些事实交出去,
/// 让使用者能在界面上显示、能在证书过期时给出一句人话。
/// </para>
/// <para>
/// <b>主机证书反过来由客户端验</b>(<c>known_hosts</c> 的 <c>@cert-authority</c>):
/// 见 <see cref="CheckHostCertificate" />。
/// </para>
/// </remarks>
public sealed class OpenSshCertificate
{
    /// <summary>证书 blob 的解析上限。</summary>
    private const int MaxBlobBytes = 256 * 1024;

    private const int MaxFieldBytes = 32 * 1024;

    private readonly byte[] _blob;

    /// <summary><see cref="DateTimeOffset"/> 表示得了的最大 Unix 秒(9999 年末)。</summary>
    private static readonly ulong MaxRepresentableSeconds = (ulong)DateTimeOffset.MaxValue.ToUnixTimeSeconds();

    /// <summary>CA 签名覆盖的前缀长度:从类型串到签发 CA 公钥(含)。</summary>
    private readonly int _signedLength;

    /// <summary>CA 的签名 blob(<c>string 算法名 ‖ string 签名</c>)。</summary>
    private readonly byte[] _caSignature;

    private OpenSshCertificate(
        string algorithm, byte[] blob, SshPublicKey key, ulong serial, SshCertificateType certificateType,
        string keyId, IReadOnlyList<string> validPrincipals, ulong validAfter, ulong validBefore,
        IReadOnlyList<string> criticalOptions, IReadOnlyList<string> extensions, SshPublicKey? signatureKey,
        int signedLength, byte[] caSignature)
    {
        Algorithm = algorithm;
        _blob = blob;
        _signedLength = signedLength;
        _caSignature = caSignature;
        Key = key;
        Serial = serial;
        CertificateType = certificateType;
        KeyId = keyId;
        ValidPrincipals = validPrincipals;
        ValidAfter = validAfter;
        ValidBefore = validBefore;
        CriticalOptions = criticalOptions;
        Extensions = extensions;
        SignatureKey = signatureKey;
    }

    /// <summary>证书的算法名,例如 <c>ssh-ed25519-cert-v01@openssh.com</c>。</summary>
    public string Algorithm { get; }

    /// <summary>证书 blob 的原始字节 —— 认证时**原样**出示的就是它。</summary>
    public ReadOnlyMemory<byte> Blob => _blob;

    /// <summary>证书里那把普通公钥(被签发的那一把)。</summary>
    public SshPublicKey Key { get; }

    /// <summary>序列号,由 CA 指定;没指定时是 0。</summary>
    public ulong Serial { get; }

    /// <summary>用户证书还是主机证书。</summary>
    public SshCertificateType CertificateType { get; }

    /// <summary>CA 写的标识串(<c>ssh-keygen -I</c>),通常是人名或主机名,出现在服务端日志里。</summary>
    public string KeyId { get; }

    /// <summary>
    /// 这张证书能用于哪些主体(用户证书是登录名,主机证书是主机名)。
    /// <b>空表示「对所有主体有效」</b> —— 这是规范定的,不是解析失败。
    /// </summary>
    public IReadOnlyList<string> ValidPrincipals { get; }

    /// <summary>生效时间(Unix 秒)。0 表示不限。</summary>
    public ulong ValidAfter { get; }

    /// <summary>失效时间(Unix 秒)。<c>ulong.MaxValue</c> 表示不限。</summary>
    public ulong ValidBefore { get; }

    /// <summary>
    /// 关键选项的名字(如 <c>force-command</c>、<c>source-address</c>)。
    /// <b>服务端不认识其中任何一个就必须拒绝这张证书</b> —— 这是「关键」二字的含义。
    /// </summary>
    public IReadOnlyList<string> CriticalOptions { get; }

    /// <summary>扩展的名字(如 <c>permit-pty</c>、<c>permit-agent-forwarding</c>)。不认识的会被忽略。</summary>
    public IReadOnlyList<string> Extensions { get; }

    /// <summary>签发它的 CA 公钥;解析不出来时为 <see langword="null" />。</summary>
    public SshPublicKey? SignatureKey { get; }

    /// <summary>生效时间,已换算成本地可读的时刻;不限时为 <see langword="null" />。</summary>
    /// <remarks>
    /// 字段是任意的 uint64,而 <see cref="DateTimeOffset"/> 只到 9999 年末。〔velashell-docs/zh/ssh/spec/03 §5.5〕
    /// 晚于它的生效时间取 <see cref="DateTimeOffset.MaxValue"/>(「在可表示的时间里永远不生效」),
    /// 有效期判定本身照原始秒数比,不经过这里的换算。曾经直接换算,遇到这样的值抛
    /// <see cref="ArgumentOutOfRangeException"/>,从主机证书的验证一路漏出 <c>ConnectAsync</c>。
    /// </remarks>
    public DateTimeOffset? ValidAfterTime =>
        ValidAfter is 0 ? null
        : ValidAfter > MaxRepresentableSeconds ? DateTimeOffset.MaxValue
        : DateTimeOffset.FromUnixTimeSeconds((long)ValidAfter);

    /// <summary>失效时间,已换算成本地可读的时刻;不限时为 <see langword="null" />。</summary>
    /// <remarks>晚于 9999 年末的失效时间当作不限:没有哪个可表示的时刻到得了它(见 <see cref="ValidAfterTime"/>)。</remarks>
    public DateTimeOffset? ValidBeforeTime =>
        ValidBefore > MaxRepresentableSeconds ? null : DateTimeOffset.FromUnixTimeSeconds((long)ValidBefore);

    /// <summary>
    /// 在给定时刻是不是还在有效期内。
    /// </summary>
    /// <remarks>
    /// 这里**只看有效期**,不代表这张证书可用 —— CA 是否可信、主体对不对、
    /// 关键选项服务端认不认,都是服务端的判断。它的用途是在连接失败时
    /// 能说一句「你的证书 3 天前就过期了」,而不是让用户对着 <c>Permission denied</c> 猜。
    /// </remarks>
    /// <param name="moment">要判断的时刻。</param>
    public bool IsTimeValid(DateTimeOffset moment)
    {
        ulong seconds = (ulong)Math.Max(0, moment.ToUnixTimeSeconds());
        return seconds >= ValidAfter && seconds < ValidBefore;
    }

    /// <summary>
    /// 从证书文件读一张证书(<c>ssh-keygen -s</c> 产出的 <c>*-cert.pub</c>)。
    /// </summary>
    /// <param name="path">文件路径。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public static async ValueTask<OpenSshCertificate> LoadAsync(
        string path, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);

        string text;
        try
        {
            text = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            throw new SshCertificateException(SshFailureReason.KeyFileUnreadable, $"读不了证书文件 {path}:{ex.Message}", ex)
            {
                ProblemKind = SshKeyProblemKind.FileUnreadable,
                Origin = path,
            };
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new SshCertificateException(SshFailureReason.KeyFileUnreadable, $"没有权限读证书文件 {path}。", ex)
            {
                ProblemKind = SshKeyProblemKind.FileAccessDenied,
                Origin = path,
            };
        }

        return Parse(text, path);
    }

    /// <summary>
    /// 解析一行证书文本:<c>&lt;算法&gt; &lt;base64&gt; [注释]</c>。
    /// </summary>
    /// <param name="text">证书文本(允许有多行,取第一行非空的)。</param>
    /// <param name="origin">出错消息里用来标明来源。</param>
    public static OpenSshCertificate Parse(string text, string? origin = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        string where = origin is null ? "" : $"({origin})";

        foreach (string raw in text.Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            string[] parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2)
            {
                throw new SshCertificateException(SshFailureReason.KeyFormatInvalid,
                    $"证书文本的格式不对{where}:应当是「算法 base64 [注释]」。")
                {
                    ProblemKind = SshKeyProblemKind.Malformed,
                    Origin = origin,
                };
            }

            byte[] blob;
            try
            {
                blob = Convert.FromBase64String(parts[1]);
            }
            catch (FormatException ex)
            {
                throw new SshCertificateException(SshFailureReason.KeyFormatInvalid, $"证书的 base64 解不开{where}。", ex)
                {
                    ProblemKind = SshKeyProblemKind.Malformed,
                    Origin = origin,
                };
            }

            OpenSshCertificate certificate;
            try
            {
                certificate = Decode(blob);
            }
            catch (SshCertificateException ex) when (origin is not null)
            {
                // 解 blob 的那一层不知道来源：结构化的来源在这里补上（界面按它显示是哪个文件）。
                ex.Origin ??= origin;
                throw;
            }

            if (!string.Equals(certificate.Algorithm, parts[0], StringComparison.Ordinal))
            {
                // 行首写的算法与 blob 里的类型串不符 —— 文件被手工拼接过的典型症状。
                throw new SshCertificateException(SshFailureReason.KeyFormatInvalid,
                    $"证书文件里标的算法是 {parts[0]},而 blob 里是 {certificate.Algorithm}{where}。")
                {
                    ProblemKind = SshKeyProblemKind.Malformed,
                    Origin = origin,
                };
            }
            return certificate;
        }

        throw new SshCertificateException(SshFailureReason.KeyFormatInvalid, $"证书文件是空的{where}。")
        {
            ProblemKind = SshKeyProblemKind.Malformed,
            Origin = origin,
        };
    }

    /// <summary>解析一个证书 blob。</summary>
    /// <param name="blob">证书 blob。</param>
    /// <exception cref="SshCertificateException">格式非法或类型不支持。</exception>
    public static OpenSshCertificate Decode(ReadOnlyMemory<byte> blob)
    {
        if (blob.Length is 0 or > MaxBlobBytes)
        {
            throw new SshCertificateException(SshFailureReason.KeyFormatInvalid, $"证书 blob 长度非法:{blob.Length} 字节。")
            {
                ProblemKind = SshKeyProblemKind.Malformed,
            };
        }

        byte[] copy = blob.ToArray();
        SshDataReader reader = new(new ReadOnlySequence<byte>(copy));

        try
        {
            string algorithm = reader.ReadUtf8String(MaxFieldBytes, strict: true);
            if (!SshPublicKey.IsCertificateAlgorithm(algorithm))
            {
                throw new SshCertificateException(SshFailureReason.KeyFormatInvalid,
                    $"{algorithm} 不是证书类型 —— 传统证书名以 {SshAlgorithmNames.CertificateSuffix} 结尾，复合证书使用 {SshAlgorithmNames.MlDsa44Ed25519Cert}。")
                {
                    ProblemKind = SshKeyProblemKind.NotACertificate,
                    AlgorithmName = algorithm,
                };
            }

            string plainType = SshPublicKey.StripCertificateSuffix(algorithm);

            _ = reader.ReadString(MaxFieldBytes);                    // nonce:防碰撞用,解析时不关心
            SshPublicKey key = ReadEmbeddedKey(ref reader, plainType);

            ulong serial = reader.ReadUInt64();
            uint type = reader.ReadUInt32();
            if (type is not (1 or 2))
            {
                throw new SshCertificateException(SshFailureReason.KeyFormatInvalid, $"证书类型 {type} 不合法(只有 1=用户、2=主机)。")
                {
                    ProblemKind = SshKeyProblemKind.Malformed,
                };
            }

            string keyId = reader.ReadUtf8String(MaxFieldBytes);
            IReadOnlyList<string> principals = ReadStringSequence(ref reader);
            ulong validAfter = reader.ReadUInt64();
            ulong validBefore = reader.ReadUInt64();
            IReadOnlyList<string> criticalOptions = ReadNamedPairs(ref reader);
            IReadOnlyList<string> extensions = ReadNamedPairs(ref reader);
            _ = reader.ReadString(MaxFieldBytes);                    // reserved:规范要求为空,不做他用

            SshPublicKey? signatureKey = TryReadKey(ref reader);

            // 签名覆盖的是它前面的全部字段(PROTOCOL.certkeys):记下这个位置,验主机证书时要用。
            int signedLength = copy.Length - (int)reader.Remaining;
            byte[] caSignature = reader.ReadStringAsArray(MaxFieldBytes);
            reader.ExpectEnd("证书 blob");

            return new OpenSshCertificate(
                algorithm, copy, key, serial, (SshCertificateType)type, keyId, principals,
                validAfter, validBefore, criticalOptions, extensions, signatureKey, signedLength, caSignature);
        }
        catch (SshWireFormatException ex)
        {
            throw new SshCertificateException(SshFailureReason.KeyFormatInvalid, "证书 blob 的格式非法。", ex)
            {
                ProblemKind = SshKeyProblemKind.Malformed,
            };
        }
    }

    /// <summary>
    /// 把证书里的密钥字段重新拼成一个**普通公钥 blob**,再交给
    /// <see cref="SshPublicKey.Parse" /> 去解。
    /// </summary>
    /// <remarks>
    /// 重拼而不是另写一套解析:证书里的密钥字段与普通公钥 blob 里的**完全一样**,
    /// 差的只是前面那个类型串。另写一套等于把同一份格式理解维护两遍,
    /// 而两份迟早会分岔。
    /// </remarks>
    private static SshPublicKey ReadEmbeddedKey(scoped ref SshDataReader reader, string plainType)
    {
        ArrayBufferWriter<byte> buffer = new();
        SshDataWriter writer = new(buffer);
        writer.WriteUtf8String(plainType);

        switch (plainType)
        {
            case SshAlgorithmNames.MlDsa44Ed25519:
            case SshAlgorithmNames.SshEd25519:
                writer.WriteString(reader.ReadString(MaxFieldBytes).ToArray());
                break;

            case SshAlgorithmNames.SshRsa:
                // 顺序是 e 在前、n 在后 —— 与普通 ssh-rsa blob 一致。
                writer.WriteMpint(reader.ReadMpint(MaxFieldBytes).ToArray());
                writer.WriteMpint(reader.ReadMpint(MaxFieldBytes).ToArray());
                break;

            case SshAlgorithmNames.EcdsaSha2Nistp256:
            case SshAlgorithmNames.EcdsaSha2Nistp384:
            case SshAlgorithmNames.EcdsaSha2Nistp521:
                writer.WriteString(reader.ReadString(MaxFieldBytes).ToArray());   // 曲线名
                writer.WriteString(reader.ReadString(MaxFieldBytes).ToArray());   // 公开点
                break;

            default:
                throw new SshCertificateException(SshFailureReason.Unsupported, $"不支持的证书密钥类型:{plainType}。")
                {
                    ProblemKind = SshKeyProblemKind.UnsupportedKeyType,
                    AlgorithmName = plainType,
                };
        }

        try
        {
            return SshPublicKey.Decode(buffer.WrittenMemory);
        }
        catch (SshPublicKeyException ex)
        {
            throw new SshCertificateException(SshFailureReason.KeyFormatInvalid, $"证书里的 {plainType} 公钥不合法。", ex)
            {
                ProblemKind = SshKeyProblemKind.Malformed,
            };
        }
    }

    /// <summary>主机证书的 CA 签名允许的算法。</summary>
    /// <remarks>
    /// 〔决策〕不含 SHA-1 的 <c>ssh-rsa</c>:它签出的证书今天不该再被当成凭据
    /// (velashell-docs/zh/ssh/spec/03 §5.5)。
    /// </remarks>
    private static readonly string[] HostCaSignatureAlgorithms =
    [
        SshAlgorithmNames.MlDsa44Ed25519,
        SshAlgorithmNames.SshEd25519,
        SshAlgorithmNames.EcdsaSha2Nistp256,
        SshAlgorithmNames.EcdsaSha2Nistp384,
        SshAlgorithmNames.EcdsaSha2Nistp521,
        SshAlgorithmNames.RsaSha512,
        SshAlgorithmNames.RsaSha256,
    ];

    /// <summary>RSA 的 CA 至少要多少位。</summary>
    private const int MinimumRsaCaBits = 2048;

    /// <summary>
    /// 把这张证书当作某台主机的主机证书来验:类型、CA 签名、有效期、主体、关键选项。
    /// </summary>
    /// <param name="host">被连的主机名,必须出现在 <see cref="ValidPrincipals" /> 里。</param>
    /// <param name="now">当前时刻。</param>
    /// <returns>合格时为 <see langword="null" />;否则是一句说明哪里不合格的人话。</returns>
    /// <remarks>
    /// <para>
    /// <b>不判断 CA 是否可信</b> —— 那是调用方拿 <see cref="SignatureKey" /> 去比
    /// <c>@cert-authority</c> 的事;这里只回答「这张证书是不是那个 CA 为这台主机、在此刻签的有效主机证书」。
    /// </para>
    /// <para>
    /// 〔决策〕<see cref="ValidPrincipals" /> 为空的主机证书不认。规范把空列表定义为「对任何主体有效」;
    /// 对主机证书那意味着 CA 签出的一张证书能冒充 <c>@cert-authority</c> 那一行范围里的任何一台主机。
    /// </para>
    /// </remarks>
    internal string? CheckHostCertificate(string host, DateTimeOffset now) => FindHostCertificateProblem(host, now)?.ToString();

    /// <summary>同 <see cref="CheckHostCertificate" />,交回的是结构化的问题(种类加参数);合格时为 <see langword="null" />。</summary>
    internal HostCertificateProblem? FindHostCertificateProblem(string host, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(host);

        if (CertificateType != SshCertificateType.Host)
        {
            return new HostCertificateProblem(HostCertificateProblemKind.NotHostCertificate, KeyId);
        }

        if (CheckCaSignature() is { } signatureProblem)
        {
            return signatureProblem;
        }

        if (!IsTimeValid(now))
        {
            return ValidBeforeTime is { } before && now >= before
                ? new HostCertificateProblem(HostCertificateProblemKind.Expired, KeyId) { Time = before }
                : new HostCertificateProblem(HostCertificateProblemKind.NotYetValid, KeyId) { Time = ValidAfterTime };
        }

        if (ValidPrincipals.Count == 0)
        {
            return new HostCertificateProblem(HostCertificateProblemKind.NoPrincipals, KeyId);
        }

        if (!ValidPrincipals.Contains(host, StringComparer.OrdinalIgnoreCase))
        {
            return new HostCertificateProblem(HostCertificateProblemKind.HostNotListed, KeyId) { Principals = ValidPrincipals, Host = host };
        }

        if (CriticalOptions.Count > 0)
        {
            // 主机证书没有定义任何关键选项;不认识的关键选项按规范必须拒绝。
            return new HostCertificateProblem(HostCertificateProblemKind.UnknownCriticalOptions, KeyId) { CriticalOptions = CriticalOptions };
        }

        return null;
    }

    /// <summary>验 CA 对证书的签名;通过时为 <see langword="null" />。</summary>
    private HostCertificateProblem? CheckCaSignature()
    {
        if (SignatureKey is not { } ca)
        {
            return new HostCertificateProblem(HostCertificateProblemKind.AuthorityKeyUnreadable, KeyId);
        }

        if (ca.PlainKeyType == SshAlgorithmNames.SshRsa && ca.KeyBits < MinimumRsaCaBits)
        {
            return new HostCertificateProblem(HostCertificateProblemKind.AuthorityKeyTooShort, KeyId)
            {
                KeyBits = ca.KeyBits,
                MinimumKeyBits = MinimumRsaCaBits,
            };
        }

        string algorithm;
        try
        {
            SshDataReader reader = new(new ReadOnlySequence<byte>(_caSignature));
            algorithm = reader.ReadUtf8String(MaxFieldBytes, strict: true);
        }
        catch (SshWireFormatException)
        {
            return new HostCertificateProblem(HostCertificateProblemKind.SignatureMalformed, KeyId);
        }

        if (!HostCaSignatureAlgorithms.Contains(algorithm, StringComparer.Ordinal))
        {
            return new HostCertificateProblem(HostCertificateProblemKind.SignatureAlgorithmRejected, KeyId) { Algorithm = algorithm };
        }

        if (!ca.SupportsSignatureAlgorithm(algorithm)
            || !ca.VerifySignature(_caSignature, _blob.AsSpan(0, _signedLength), algorithm))
        {
            return new HostCertificateProblem(HostCertificateProblemKind.SignatureInvalid, KeyId);
        }

        return null;
    }

    /// <summary>CA 公钥解不出来不该让整张证书读不了 —— 它只用于显示与验签。</summary>
    private static SshPublicKey? TryReadKey(scoped ref SshDataReader reader)
    {
        byte[] raw = reader.ReadStringAsArray(MaxFieldBytes);
        try
        {
            // CA 公钥本身是证书的不认:那会让证书一层套一层地解析下去,而规范没有这种链。
            return raw.Length == 0 ? null : SshPublicKey.DecodePlain(raw);
        }
        catch (SshPublicKeyException)
        {
            // CA 用的可能是本库还不认识的类型(比如它自己也是一张证书)。
            return null;
        }
    }

    /// <summary>读一个「里面装着若干 string」的 string。</summary>
    private static List<string> ReadStringSequence(scoped ref SshDataReader reader)
    {
        byte[] section = reader.ReadStringAsArray(MaxFieldBytes);
        if (section.Length == 0)
        {
            return [];
        }

        List<string> values = [];
        SshDataReader inner = new(new ReadOnlySequence<byte>(section));
        while (!inner.IsEmpty)
        {
            values.Add(inner.ReadUtf8String(MaxFieldBytes));
        }
        return values;
    }

    /// <summary>读一段「name / data 成对」的区域,只取名字。</summary>
    /// <remarks>
    /// 只取名字是有意的:<c>force-command</c> 的数据是要在服务端执行的命令,
    /// <c>source-address</c> 的数据是网段 —— 客户端拿它们做不了任何判断,
    /// 而把它们摆进公开面只会让人误以为可以据此决定要不要连。
    /// 名字则足以在界面上说清「这张证书带了哪些限制」。
    /// </remarks>
    private static List<string> ReadNamedPairs(scoped ref SshDataReader reader)
    {
        byte[] section = reader.ReadStringAsArray(MaxFieldBytes);
        if (section.Length == 0)
        {
            return [];
        }

        List<string> names = [];
        SshDataReader inner = new(new ReadOnlySequence<byte>(section));
        while (!inner.IsEmpty)
        {
            names.Add(inner.ReadUtf8String(MaxFieldBytes));
            _ = inner.ReadString(MaxFieldBytes);          // 对应的数据
        }
        return names;
    }
}
