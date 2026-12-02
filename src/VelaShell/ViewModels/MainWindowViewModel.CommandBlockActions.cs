using Microsoft.Extensions.Logging;
using VelaShell.Core.Logging;
using VelaShell.PluginSdk.Terminal;
using VelaShell.Services.Plugins;
using VelaShell.Terminal.Rendering;
using VelaShell.Terminal.Semantics;

namespace VelaShell.ViewModels;

/// <summary>终端侧栏右键里插件登记的命令块动作(SDK 2.2.2「命令块动作」契约)的宿主接线。</summary>
public partial class MainWindowViewModel
{
    private static readonly ILogger CommandBlockActionLog = AppLog.For("CommandBlockActions");

    /// <summary>插件登记的命令块动作(如 AI 助手的「交给 AI 分析」)。</summary>
    public CommandBlockActionRegistry CommandBlockActions { get; }

    /// <summary>
    /// 给终端标签接上插件的命令块动作:每次弹菜单时按注册表列出,点了之后由 <see cref="InvokeCommandBlockAction" /> 交出去。
    /// </summary>
    /// <remarks>
    /// 管理员身份的本地终端上不列(#854):插件读不到那种标签的输出(<see cref="ITerminalResolver" /> 跳过它),
    /// 这里也不该开一个侧门把它的输出交给插件。
    /// </remarks>
    private void WireCommandBlockActions(TerminalTabViewModel terminalTab)
    {
        if (terminalTab.TerminalEmulator is not VelaTerminalControl control)
        {
            return;
        }
        control.CommandBlockActions = () => terminalTab.IsElevatedLocalShell ? [] : CommandBlockActions.Snapshot();
        control.CommandBlockActionInvoked += (actionId, snapshot) => InvokeCommandBlockAction(terminalTab, actionId, snapshot);
    }

    /// <summary>把命令块连同会话 id、主机与工作目录交给登记了这项动作的插件。</summary>
    /// <remarks>
    /// AI 助手只把它挂成附件、在输入框里预填一句问题,不自动发送 —— 发出去的内容会到用户配置的模型服务商那里,
    /// 由用户看过再点发送(PRIVACY.md「AI 助手」)。别的插件拿到什么、怎么用,由用户装它时的信任决定。
    /// </remarks>
    private void InvokeCommandBlockAction(TerminalTabViewModel terminalTab, string actionId, CommandBlockSnapshot snapshot)
    {
        if (terminalTab.IsElevatedLocalShell)
        {
            return;
        }
        TerminalCommandBlock block = ToPluginBlock(terminalTab.SessionId, snapshot,
            DescribeHost(terminalTab), terminalTab.TerminalWorkingDirectory);
        if (!CommandBlockActions.Invoke(actionId, block))
        {
            CommandBlockActionLog.LogWarning("Command block action {ActionId} is no longer registered; block not handed over", actionId);
        }
    }

    /// <summary>侧栏快照 → SDK 的命令块:看不见的字已在 <see cref="CommandBlocks.OutputOf" /> 剔掉,这里只照搬。</summary>
    internal static TerminalCommandBlock ToPluginBlock(Guid sessionId, CommandBlockSnapshot snapshot, string? host, string? workingDirectory)
        => new(sessionId.ToString(), snapshot.Command, snapshot.Output.Text, snapshot.ExitCode)
        {
            OmittedLines = snapshot.Output.OmittedLines,
            HadHiddenText = snapshot.Output.HadHiddenText,
            WorkingDirectory = string.IsNullOrWhiteSpace(workingDirectory) ? null : workingDirectory,
            Host = host
        };

    private static string? DescribeHost(TerminalTabViewModel terminalTab)
        => terminalTab.LocalShell is { } shell
            ? DescribeHost(null, null, 0, shell.Name)
            : terminalTab.Profile is { } profile
                ? DescribeHost(profile.Username, profile.Host, profile.Port, null)
                : null;

    /// <summary>
    /// 给插件看的主机描述:本地终端是 <c>local: shell 名</c>,远程是 <c>用户@主机</c>(端口不是 22 时带上)。
    /// 带用户名是因为「是不是 root」常常就是失败的原因。只作展示,插件不该拿它去连接。
    /// </summary>
    internal static string? DescribeHost(string? username, string? host, int port, string? localShellName)
    {
        if (!string.IsNullOrWhiteSpace(localShellName))
        {
            return $"local: {localShellName}";
        }
        if (string.IsNullOrWhiteSpace(host))
        {
            return null;
        }
        string target = string.IsNullOrWhiteSpace(username) ? host : $"{username}@{host}";
        return port is > 0 and not 22 ? $"{target}:{port}" : target;
    }
}
