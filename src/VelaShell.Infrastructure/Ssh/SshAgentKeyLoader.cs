using Microsoft.Extensions.Logging;
using VelaShell.Core.Logging;
using VelaShell.Core.Models;
using VelaShell.Ssh.Auth;
using VelaShell.Ssh.HostKeys;
using VelaShell.Ssh.Keys;
using VelaConnectionInfo = VelaShell.Core.Models.ConnectionInfo;

namespace VelaShell.Infrastructure.Ssh;

/// <summary>
/// 「自动加载密钥到 Agent」(设置 → 密钥管理,<c>KeyOptions.AddKeysToAgent</c>):
/// 私钥文件认证成功后,把这把钥加进本机 ssh-agent —— 即 OpenSSH 的 <c>AddKeysToAgent yes</c>。
/// </summary>
/// <remarks>
/// <para>
/// 用处在 agent 那一头:加进去之后,开了「转发 ssh-agent」的会话在跳板机上 <c>ssh</c> 下一跳时
/// 就用得上这把钥,本机的 git / ssh 也用得上,加密私钥不必再输口令。
/// </para>
/// <para>
/// <b>尽力而为,绝不连累连接。</b>agent 没在跑、被锁定、不认这种密钥,一律只记一行诊断日志。
/// 调用方在连接建好之后丢到后台跑,agent 连不上时的那三秒等待也不会落在连接路径上。
/// </para>
/// </remarks>
internal static class SshAgentKeyLoader
{
    private static readonly ILogger Log = AppLog.For("ssh-agent");

    /// <summary>一次加钥的结果,供测试与日志区分。</summary>
    internal enum Outcome
    {
        /// <summary>加进去了。</summary>
        Added,

        /// <summary>agent 里已经有这把钥,什么都没做。</summary>
        AlreadyPresent,

        /// <summary>连不上 agent,或者 agent 拒绝了。</summary>
        Failed,
    }

    /// <summary>整件事的上限:连 agent 三秒(与「SSH Agent」认证同一口径),列身份与加钥再给几秒。</summary>
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(10);

    /// <summary>这次连接该不该往 agent 里加钥;该加时给出要加的签名器与注释。</summary>
    /// <remarks>
    /// 认「私钥」与「证书」两种认证:证书认证加的是「证书 + 私钥」(<c>ssh-add</c> 遇到同名 <c>-cert.pub</c> 时做的事),
    /// 之后经 agent 也能用证书登录。「SSH Agent」认证的钥本来就在 agent 里;密码认证没有钥。
    /// 钥是凭据列表的第一条,后面可能还跟着一条 keyboard-interactive(钥 + 动态码的第二步)。
    /// </remarks>
    internal static bool TryGetKeyToAdd(
        VelaConnectionInfo info, IReadOnlyList<SshCredential> credentials, out ISshSigner key, out string comment)
    {
        if (info.AuthMethod is AuthMethod.PrivateKey or AuthMethod.Certificate
            && credentials is [PublicKeyCredential { Signer: InMemorySshSigner or SshCertificateSigner } first, ..])
        {
            key = first.Signer;
            comment = info.PrivateKeyPath ?? "";
            return true;
        }

        key = null!;
        comment = "";
        return false;
    }

    /// <summary>
    /// 「只许用于登录加它的那台主机」(<see cref="KeyOptions.AddKeysToAgentRestrictDestination" />)的约束:
    /// 一跳,从本机出发、以这条连接的用户名登到这台主机,按这次连接核实过的主机钥认。
    /// </summary>
    /// <param name="info">刚连上的那一跳。</param>
    /// <param name="hostKey">这次连接核实过的主机钥;是主机证书时登记证书里的那把钥,并把签发它的 CA 一并登记。</param>
    /// <returns>约束;拼不出来(主机名或用户名不合约束的写法)时为 <see langword="null" />,调用方就不加这把钥。</returns>
    /// <remarks>
    /// 经跳板连的终点照样是「从本机出发」:跳板链上每一跳的认证都在本机做,钥没有转发到跳板上去用。
    /// </remarks>
    internal static SshAgentKeyConstraints? DestinationConstraint(VelaConnectionInfo info, SshPublicKey hostKey)
    {
        ArgumentNullException.ThrowIfNull(info);
        ArgumentNullException.ThrowIfNull(hostKey);
        try
        {
            SshAgentHopHost destination = hostKey.Certificate is { } certificate
                ? new SshAgentHopHost(info.Host, [certificate.Key], certificate.SignatureKey is { } ca ? [ca] : null)
                : new SshAgentHopHost(info.Host, [hostKey]);
            string? user = string.IsNullOrWhiteSpace(info.Username) ? null : info.Username;
            return new SshAgentKeyConstraints { AllowedHops = [new SshAgentHop(destination, user)] };
        }
        catch (ArgumentException ex)
        {
            Log.LogWarning("没能为 {Host} 拼出 agent 目的地约束,这次不加钥:{Error}", info.Host, ex.Message);
            return null;
        }
    }

    /// <summary>把 <paramref name="key"/> 加进 agent;agent 里已有同一把钥(证书就看同一张证书)时不重复加。</summary>
    /// <param name="key">要加的私钥,或者证书签名器(证书 + 私钥)。</param>
    /// <param name="comment">注释,<c>ssh-add -l</c> 显示的那一列;写私钥文件路径,与 <c>ssh-add</c> 一致。</param>
    /// <param name="connect">连本机 agent。</param>
    /// <param name="constraints">
    /// 加钥时附上的约束(目的地约束);<see langword="null" /> = 不加约束。agent 拒收带约束的钥时(Windows 自带 agent、Pageant)
    /// 只记一行日志,<b>不去掉约束重加</b> —— 那样就违背了用户要的限制。
    /// </param>
    internal static async Task<Outcome> AddAsync(
        ISshSigner key,
        string comment,
        Func<CancellationToken, ValueTask<SshAgentClient>> connect,
        SshAgentKeyConstraints? constraints = null)
    {
        using CancellationTokenSource budget = new(Budget);
        try
        {
            await using SshAgentClient agent = await connect(budget.Token).ConfigureAwait(false);

            // 先看一眼:OpenSSH agent 对重复加钥是「更新注释」,本身无害,
            // 但每连一次就往 agent 里写一次私钥没有必要。
            IReadOnlyList<SshAgentIdentity> present =
                await agent.ListIdentitiesAsync(budget.Token).ConfigureAwait(false);
            if (present.Any(id => id.PublicKey.Blob.Span.SequenceEqual(key.PublicKey.Blob.Span)))
            {
                return Outcome.AlreadyPresent;
            }

            switch (key)
            {
                case SshCertificateSigner certificate:
                    await agent.AddIdentityAsync(certificate, comment, constraints, budget.Token).ConfigureAwait(false);
                    break;
                case InMemorySshSigner plain:
                    await agent.AddIdentityAsync(plain, comment, constraints, budget.Token).ConfigureAwait(false);
                    break;
                default:
                    return Outcome.Failed;
            }
            if (Log.IsEnabled(LogLevel.Information))
            {
                Log.LogInformation("已把 {Comment} 加入 {Endpoint}", comment, agent.Endpoint);
            }
            return Outcome.Added;
        }
        catch (Exception ex)
        {
            // 后台尽力而为,任何失败都只记一笔:调用方是丢进 Task.Run 不等的,漏出去就是一个没人观察的任务异常。
            // 曾经只接 agent / 取消 / IO / 已释放这几种,别的(agent 应答畸形时库漏出的内部异常、连接器里的 BCL 异常)都漏了出去。
            // 带约束被拒多半是 agent 不认目的地约束(Windows 自带 agent、Pageant):日志里点明,用户才知道该关哪个开关。
            if (constraints is null)
            {
                Log.LogWarning("没能把 {Comment} 加入 agent:{Error}", comment, ex.Message);
            }
            else
            {
                Log.LogWarning("没能把 {Comment} 带目的地约束加入 agent(这个 agent 可能不支持目的地约束):{Error}", comment, ex.Message);
            }
            return Outcome.Failed;
        }
    }
}
