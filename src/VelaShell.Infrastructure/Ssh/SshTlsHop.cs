using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using VelaShell.Core.Models;
using VelaShell.Core.Net;
using VelaShell.Core.Resources;
using VelaShell.Ssh.Diagnostics;
using VelaShell.Ssh.Transport;
using VelaConnectionInfo = VelaShell.Core.Models.ConnectionInfo;

namespace VelaShell.Infrastructure.Ssh;

/// <summary>
/// 一条连接的「经 TLS 连接」(<see cref="SshSessionOptions.TlsTunnel" />):用库的 TLS 拨号器把这一跳包起来,
/// 自己做证书校验(系统规则,或钉住的指纹),握手失败时用界面语言说清是哪一种,并带上服务器那张证书的指纹。
/// </summary>
/// <remarks>
/// <para>
/// 每次建连现建一个:校验回调把「看到了哪张证书、系统怎么判」记在这个实例上,失败时拿来拼说明。
/// </para>
/// <para>
/// <b>钉住了指纹就只认那一张证书,不看证书链与名字。</b>这是给自签证书的 stunnel / sslh 用的:
/// 一律放行的 TLS 挡不住中间人,钉住指纹才挡得住(SSH 自己的主机密钥校验照样在 TLS 里面再做一遍)。
/// 没钉就按系统的规则严格校验 —— 证书链可信、名字对得上、在有效期内。
/// </para>
/// </remarks>
internal sealed class SshTlsHop
{
    private readonly byte[]? _pin;
    private readonly string _serverName;
    private readonly string _endPoint;
    private byte[]? _presented;
    private SslPolicyErrors _errors;

    private SshTlsHop(byte[]? pin, string serverName, string endPoint)
    {
        _pin = pin;
        _serverName = serverName;
        _endPoint = endPoint;
    }

    /// <summary>这条连接开了「经 TLS 连接」时给出一个;没开时为 <see langword="null" />。</summary>
    /// <param name="info">这一跳的连接参数。</param>
    /// <returns>TLS 这一层,或 <see langword="null" />。</returns>
    /// <exception cref="SshConnectException">钉住的指纹写法不对(导入的配置可能绕过了编辑页的校验)。</exception>
    public static SshTlsHop? For(VelaConnectionInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        if (info.Ssh is not { TlsTunnel: true } ssh)
        {
            return null;
        }
        byte[]? pin = null;
        if (!string.IsNullOrWhiteSpace(ssh.TlsCertificateFingerprint))
        {
            if (!TlsCertificatePin.TryParse(ssh.TlsCertificateFingerprint, out byte[] parsed))
            {
                throw new SshConnectException(SshFailureReason.InvalidConfiguration, SshPhase.Dialing, Strings.Get("SshErr_TlsPinInvalid"));
            }
            pin = parsed;
        }
        string serverName = string.IsNullOrWhiteSpace(ssh.TlsServerName) ? info.Host : ssh.TlsServerName.Trim();
        return new SshTlsHop(pin, serverName, HostAddress.FormatEndPoint(info.Host, info.Port));
    }

    /// <summary>把到这一跳的拨号器包上 TLS。</summary>
    /// <param name="inner">怎么到这一跳(代理、跳板或直连)。</param>
    /// <returns>先握 TLS 再交给 SSH 的拨号器。</returns>
    public ISshTransportDialer Wrap(ISshTransportDialer inner) =>
        DialerChain.Tls(new SshTlsOptions { ServerName = _serverName, RemoteCertificateValidation = Validate }, inner);

    /// <summary>这个异常是不是这一层 TLS 自己握手失败(不是 HTTPS 代理那一段,也不是别的)。</summary>
    /// <param name="error">建连抛出的异常。</param>
    /// <returns>是这一层的握手失败时为 <see langword="true" />。</returns>
    /// <remarks>
    /// 库的 TLS 拨号器失败时内层是 <see cref="AuthenticationException" /> 或 <see cref="IOException" />;
    /// HTTPS 代理那一段的失败经宿主的代理拨号器再包一层,内层是另一个 <see cref="SshConnectException" />,不会被认成这一层。
    /// </remarks>
    public static bool IsHandshakeFailure(SshConnectException error) =>
        error.Reason == SshFailureReason.TlsFailed && error.InnerException is AuthenticationException or IOException;

    /// <summary>用界面语言重说一遍握手失败,带上服务器那张证书的指纹。</summary>
    /// <param name="error">库报的握手失败。</param>
    /// <returns>原因码与跳信息不变、消息换成界面语言的异常。</returns>
    public SshConnectException Describe(SshConnectException error)
    {
        ArgumentNullException.ThrowIfNull(error);
        string message;
        if (_presented is not { } presented)
        {
            // 没看到证书:对方没在说 TLS、中途断开,或者不接受这个 SNI 名字。具体原因按系统语言附在后面。
            message = Strings.Format("SshErr_TlsHandshakeFailed", _endPoint, error.InnerException?.Message ?? error.Message);
        }
        else if (_pin is not null)
        {
            message = Strings.Format("SshErr_TlsPinMismatch", _endPoint, TlsCertificatePin.Format(presented));
        }
        else if (_errors != SslPolicyErrors.None)
        {
            message = Strings.Format("SshErr_TlsUntrusted", _endPoint, DescribeErrors(_errors, _serverName), TlsCertificatePin.Format(presented));
        }
        else
        {
            // 证书过了校验、握手却还是失败(协议版本或套件谈不拢之类)。
            message = Strings.Format("SshErr_TlsHandshakeFailed", _endPoint, error.InnerException?.Message ?? error.Message);
        }
        return new SshConnectException(SshFailureReason.TlsFailed, SshPhase.Dialing, message, error) { Hops = error.Hops };
    }

    private bool Validate(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        _errors = errors;
        if (certificate is null)
        {
            return false;
        }
        byte[] hash = SHA256.HashData(certificate.GetRawCertData());
        _presented = hash;
        return _pin is not null
            ? CryptographicOperations.FixedTimeEquals(hash, _pin)
            : errors == SslPolicyErrors.None;
    }

    private static string DescribeErrors(SslPolicyErrors errors, string serverName)
    {
        List<string> parts = [];
        if (errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch))
        {
            parts.Add(Strings.Format("SshErr_TlsNameMismatch", serverName));
        }
        if (errors.HasFlag(SslPolicyErrors.RemoteCertificateChainErrors))
        {
            parts.Add(Strings.Get("SshErr_TlsChainUntrusted"));
        }
        if (errors.HasFlag(SslPolicyErrors.RemoteCertificateNotAvailable))
        {
            parts.Add(Strings.Get("SshErr_TlsNoCertificate"));
        }
        return string.Join(Strings.Get("SshErr_TlsReasonSeparator"), parts);
    }
}
