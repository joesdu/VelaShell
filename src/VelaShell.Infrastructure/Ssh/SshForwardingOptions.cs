using Microsoft.Extensions.Logging;
using VelaShell.Core.Logging;
using VelaShell.Core.Models;
using VelaShell.Core.Net;
using VelaShell.Core.Resources;
using VelaShell.Core.Ssh;
using VelaShell.Ssh.Forwarding;
using VelaShell.Ssh.HostKeys;

namespace VelaShell.Infrastructure.Ssh;

/// <summary>
/// 把一条配置里的 <see cref="SshSessionOptions" /> 翻成库的转发选项。
/// </summary>
/// <remarks>
/// 只管「交互式 shell 上请求什么」。压缩不在这里 —— 它在建链时协商,见
/// <see cref="SshConnectionAssembler.Algorithms" />。
/// </remarks>
internal static class SshForwardingOptions
{
    private static readonly ILogger Log = AppLog.For("VelaShell");

    /// <summary>
    /// X11 转发选项;没开 X11、或显示地址写得认不出来时返回 <see langword="null" />
    /// (后一种往 <paramref name="notices" /> 里记一条原因)。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 显示地址按「配置里填的 → VelaShell 管理的本机 X Server(<paramref name="localServerDisplay" />)→
    /// <c>DISPLAY</c> 环境变量 → <see cref="SshSessionOptions.DefaultX11Display" />」依次取。
    /// 本机 X Server 排在 <c>DISPLAY</c> 前面:它在运行就说明用户此刻要的就是它,而它的显示号可能不是 0
    /// (自动模式下 :0 被别的 X 服务端占着时会顺延)。Windows 上几乎没人设 <c>DISPLAY</c>,而 VcXsrv / Xming / X410
    /// 默认都监听 <c>localhost:0</c> —— 最后那一档照顾的就是这种「装好 X 服务器、什么都没配」的情形。
    /// </para>
    /// <para>
    /// <b>不设有效期</b>(<see cref="TimeSpan.Zero" />)。库默认 20 分钟后拒绝新的 X11 通道,
    /// 那是给脚本里一次性的 <c>ssh -X</c> 用的;交互式会话里「开了半小时之后 xclock 打不开了」
    /// 只会让人以为转发坏了。PuTTY / MobaXterm 也都是整条会话有效。
    /// </para>
    /// <para>
    /// <b>没开成就不开</b>(<see cref="ForwardFailureMode.Continue" />)。配置里的开关是连接级的,
    /// 本机没开 X 服务器、没装 xauth、服务端 <c>X11Forwarding no</c> 都很常见,为它们让会话开不起来是本末倒置。
    /// 设置失败时库不抛、shell 照常启动,原因在 <see cref="VelaShell.Ssh.Channels.SshShell.X11SetupFailure" /> 上,
    /// 由 <see cref="VelaSshClientWrapper" /> 转成终端里的提示 —— 不必为了 X11 重开一次 shell。
    /// </para>
    /// <para>
    /// 显示取自本机 X Server、而它是内置引擎(给了 <paramref name="localServerConnector" />)时,x11 通道经连接器直接接进服务端,
    /// 不去连本机端口。非受信模式同样走连接器:不跑 <c>xauth</c>,连接器带着「非受信」把这条通道交给服务端,服务端按 SECURITY 扩展的
    /// 非受信语义限制它(原先内置引擎没有 SECURITY 扩展,非受信模式不开转发)。外部 X 服务器的非受信模式要 <c>xauth</c> 连本机显示
    /// 签受限 cookie,仍按显示地址走套接字。
    /// </para>
    /// </remarks>
    public static X11ForwardOptions? X11(
        SshSessionOptions? features,
        List<ShellStreamNotice> notices,
        string? localServerDisplay = null,
        Func<CancellationToken, ValueTask<Stream>>? localServerConnector = null)
    {
        if (features is not { X11Forwarding: true })
        {
            return null;
        }

        bool fromLocalServer = string.IsNullOrWhiteSpace(features.X11Display) && !string.IsNullOrWhiteSpace(localServerDisplay);
        string text = !string.IsNullOrWhiteSpace(features.X11Display)
            ? features.X11Display.Trim()
            : !string.IsNullOrWhiteSpace(localServerDisplay)
                ? localServerDisplay
                : Environment.GetEnvironmentVariable("DISPLAY") is { Length: > 0 } fromEnvironment
                    ? fromEnvironment
                    : SshSessionOptions.DefaultX11Display;

        if (!X11Display.TryParse(text, out X11Display? display))
        {
            notices.Add(new(Strings.Format("Ssh_X11ForwardFailed", Strings.Format("Ssh_X11BadDisplay", text)), true));
            return null;
        }

        return new X11ForwardOptions
        {
            Display = display,
            IsTrusted = features.X11Trusted,
            Timeout = Timeout.InfiniteTimeSpan,
            FailureMode = ForwardFailureMode.Continue,
            LocalConnector = fromLocalServer ? localServerConnector : null,
        };
    }

    /// <summary>逐次确认时等用户多久;过了按拒绝处理。</summary>
    internal static readonly TimeSpan AgentConfirmTimeout = TimeSpan.FromSeconds(60);

    /// <summary>agent 转发策略;没开、或限定的密钥一把都解析不出来时返回 <see langword="null" />。</summary>
    /// <param name="features">这条配置的 SSH 选项。</param>
    /// <param name="notices">不转发的原因往这里记一条黄字。</param>
    /// <param name="prompt">逐次确认的弹窗;<see langword="null" /> 时开了确认就一律拒签(fail-closed)。</param>
    /// <param name="target">给用户看的「哪条会话在要」,<c>用户@主机:端口</c>。</param>
    /// <param name="confirmTimeout">确认等多久;<see langword="null" /> 为 <see cref="AgentConfirmTimeout" />。</param>
    /// <param name="hostKeys">已知主机;确认框拿它把目的主机的指纹认成主机名。<see langword="null" /> 时只摆指纹。</param>
    /// <remarks>
    /// <para>
    /// 默认(不限定、不确认)与 <c>ssh -A</c> 一致。
    /// </para>
    /// <para>
    /// <b>没开成就不开</b>(<see cref="ForwardFailureMode.Continue" />),与 X11 同一条理由:本机 agent 没在跑、
    /// 服务端 <c>AllowAgentForwarding no</c> 都很常见。原因在 <see cref="VelaShell.Ssh.Channels.SshShell.AgentSetupFailure" /> 上,
    /// 由 <see cref="VelaSshClientWrapper" /> 转成终端里的提示 —— 曾经是被拒之后去掉 agent 把整个 shell 重开一次。
    /// </para>
    /// <para>
    /// <b>限定了密钥却一把都解析不出来时不转发</b>,并提示用户 —— 库把空的 <see cref="AgentForwardOptions.AllowedKeys" />
    /// 解释为「一把都不给」,转发开了也没用;没限定时交 <see langword="null" />(整个 agent 可见)。
    /// </para>
    /// <para>
    /// <b>逐次确认</b>:同一条会话里用户选了「本次会话内允许」之后,这把钥<b>做同一件事</b>不再问 ——
    /// 同一个用户登录同一台目的主机,或同一个命名空间的数据签名。批准了自己 <c>git pull</c> 到 github,
    /// 不等于也批准了那台机器上的人拿这把钥登录别处。
    /// <paramref name="confirmTimeout" /> 内没人应答按拒绝 —— 远端的 ssh 会报「agent 拒绝签名」,
    /// 比无限期挂着好(用户可能根本不在电脑前,而后台会话里的脚本正在用这个身份)。
    /// </para>
    /// </remarks>
    public static AgentForwardOptions? Agent(
        SshSessionOptions? features,
        List<ShellStreamNotice> notices,
        IAgentSignPrompt? prompt = null,
        string target = "",
        TimeSpan? confirmTimeout = null,
        IHostKeyService? hostKeys = null)
    {
        if (features is not { AgentForwarding: true })
        {
            return null;
        }

        IReadOnlyList<SshPublicKey>? allowed = null;
        if (features.AgentForwardKeys is { } lines)
        {
            allowed = ParseKeys(lines);
            if (allowed.Count == 0)
            {
                notices.Add(new(Strings.Format("Ssh_AgentForwardFailed", Strings.Get("Ssh_AgentForwardNoKeys")), true));
                return null;
            }
        }

        return new AgentForwardOptions
        {
            FailureMode = ForwardFailureMode.Continue,
            // 按连接指定了 agent 端点就转发它(与认证用同一个,ssh_config 的 IdentityAgent 也是这样);没指定交 null,库按系统默认。
            AgentEndpoint = SshAgentEndpoints.Resolve(features.AgentEndpoint),
            AllowedKeys = allowed,
            ApproveSignature = features.AgentForwardConfirm
                ? Confirmer(prompt, target, confirmTimeout ?? AgentConfirmTimeout, hostKeys)
                : null,
        };
    }

    /// <summary>shell 开成之后那行灰字:开着的限定与确认一并写上,用户一眼看得出这条会话借出去的是什么。</summary>
    public static string DescribeAgent(SshSessionOptions? features, AgentForwardOptions policy)
    {
        string text = Strings.Get("Ssh_AgentForwardOn");
        if (policy.AllowedKeys is { Count: > 0 })
        {
            text += Strings.Format("Ssh_AgentForwardOnlyKeys", policy.AllowedKeys.Count);
        }
        if (features is { AgentForwardConfirm: true })
        {
            text += Strings.Get("Ssh_AgentForwardConfirmEach");
        }
        if (SshAgentEndpoints.Normalize(features?.AgentEndpoint) is { } endpoint)
        {
            // 转发的不是系统默认的那个 agent:写出来,用户才知道远端借到的是哪一个。
            text += Strings.Format("Ssh_AgentForwardEndpoint", endpoint);
        }
        return text;
    }

    /// <summary>把存下来的公钥行解析成公钥;认不出来的行跳过。</summary>
    internal static IReadOnlyList<SshPublicKey> ParseKeys(IEnumerable<string> lines)
    {
        List<SshPublicKey> keys = [];
        foreach (string line in lines)
        {
            // 坏行或库不认识的类型:跳过,别让一行拖垮整个限定。
            if (SshPublicKey.TryParse(line, out SshPublicKey? key))
            {
                keys.Add(key);
            }
        }
        return keys;
    }

    private static Func<AgentSignatureRequest, CancellationToken, ValueTask<bool>> Confirmer(
        IAgentSignPrompt? prompt, string target, TimeSpan timeout, IHostKeyService? hostKeys)
    {
        // 「本次会话内允许」记在这里:闭包跟着这一条 shell 的转发器走,会话关了就没了。
        HashSet<SignScope> allowedForSession = [];
        Lock gate = new();

        return async (request, cancellationToken) =>
        {
            string fingerprint = request.Key.Sha256Fingerprint;
            string? destination = request.DestinationHostKey?.Sha256Fingerprint;
            var scope = SignScope.Of(fingerprint, request, destination);
            lock (gate)
            {
                if (allowedForSession.Contains(scope))
                {
                    return true;
                }
            }

            if (prompt is null)
            {
                return false;
            }

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(timeout);

            AgentSignRequest shown = new(target, request.Key.KeyType, fingerprint, request.Comment, timeout)
            {
                LoginUser = request.UserName,
                DestinationFingerprint = destination,
                DestinationHosts = destination is null ? [] : await KnownAsAsync(hostKeys, destination, deadline.Token).ConfigureAwait(false),
                SignatureNamespace = request.SignatureNamespace,
            };

            AgentSignDecision decision;
            try
            {
                decision = await prompt.ConfirmAsync(shown, deadline.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                return false;   // 超时、通道关了、弹窗出错:一律拒签
            }

            // 实现方没理会取消、过了期限才交回「允许」:期限就是期限,照样拒。
            if (deadline.IsCancellationRequested)
            {
                return false;
            }

            if (decision == AgentSignDecision.AllowForSession)
            {
                lock (gate)
                {
                    allowedForSession.Add(scope);
                }
            }
            return decision != AgentSignDecision.Deny;
        };
    }

    /// <summary>已知主机里哪些条目是这把主机密钥;读不到就当没有,绝不因此挡住确认框。</summary>
    private static async Task<IReadOnlyList<string>> KnownAsAsync(
        IHostKeyService? hostKeys, string fingerprint, CancellationToken cancellationToken)
    {
        if (hostKeys is null)
        {
            return [];
        }

        try
        {
            List<KnownHost> known = await hostKeys.GetKnownHostsAsync(cancellationToken).ConfigureAwait(false);
            return
            [
                .. known
                    .Where(h => string.Equals(h.Fingerprint, fingerprint, StringComparison.Ordinal))
                    .Select(h => h.Port == 22 ? h.Host : HostAddress.FormatEndPoint(h.Host, h.Port))
                    .Distinct(StringComparer.Ordinal),
            ];
        }
        catch (OperationCanceledException)
        {
            return [];   // 期限到了:接着弹窗那一步照样按拒绝收场
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "known_hosts lookup failed");
            return [];
        }
    }

    /// <summary>「本次会话内允许」管到哪儿:这把钥 + 这件事。</summary>
    /// <param name="Key">钥的指纹。</param>
    /// <param name="Purpose">登录(连同用户名)、某个命名空间的数据签名,或认不出来的数据。</param>
    /// <param name="Destination">登录的目的主机指纹;核实不了或不是登录时为 <see langword="null" />。</param>
    private readonly record struct SignScope(string Key, string Purpose, string? Destination)
    {
        public static SignScope Of(string key, AgentSignatureRequest request, string? destination) => request switch
        {
            { UserName: { } user } => new(key, "login:" + user, destination),
            { SignatureNamespace: { } ns } => new(key, "sshsig:" + ns, null),
            _ => new(key, "", null),
        };
    }

    /// <summary>给人看的显示地址,形如 <c>localhost:0.0</c>。</summary>
    public static string Describe(X11Display display) => $"{display.XAuthName}.{display.Screen}";
}
