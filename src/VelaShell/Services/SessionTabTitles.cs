using System.Text;
using VelaShell.Core.Models;
using VelaShell.Docking;
using VelaShell.Docking.Model;

namespace VelaShell.Services;

/// <summary>
/// 会话标签页标题规则(#927):同一连接多开时的自动归组编号,以及手动重命名的文本规整。
/// </summary>
/// <remarks>
/// <para>
/// 自动编号口径:首个标签不加序号,同一连接已存在打开的标签时从 2 起取最小未用正整数
/// (<c>主机 #2</c>、<c>主机 #3</c>);关闭任一标签时不重排其余已开标签,避免用户记忆的编号跳变。
/// 全部关完后再次打开回到无序号。
/// </para>
/// <para>
/// 手动重命名仅在本次标签存活期间有效,不写回会话配置与布局还原;清空并确认即清除自定义名,
/// 恢复为当前来源名与既有序号。
/// </para>
/// </remarks>
public static class SessionTabTitles
{
    /// <summary>手动自定义标签名称的最大字符数(UTF-16 长度,截断时不劈开代理对)。</summary>
    public const int MaxCustomTitleLength = 64;

    /// <summary>
    /// 计算一个停靠文档所属的「同一连接」归组键;非会话文档返回 <see langword="null" />。
    /// 不同打开方式(例如同一主机的终端标签与独立 SFTP 标签)分开计数。
    /// </summary>
    public static string? GroupKey(DockDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return document switch
        {
            TerminalDocument { Terminal.LocalShell: { } shell } =>
                $"local:{shell.Id}:{(shell.Elevated ? "elevated" : "normal")}",
            TerminalDocument { Terminal.Profile: { } profile } =>
                ProfileKey("terminal", profile),
            SftpDocument sftp =>
                ProfileKey("files", sftp.ViewModel.Profile),
            DualSftpDocument dual =>
                DualProfileKey(dual.ViewModel.LeftProfile, dual.ViewModel.RightProfile),
            PluginWorkspaceDocument workspace =>
                ProfileKey("workspace", workspace.Profile),
            ConnectingDocument { SecondaryProfile: { } right } pending =>
                DualProfileKey(pending.Profile, right),
            ConnectingDocument pending =>
                ProfileKey(pending.ConnectionGroupKind, pending.Profile),
            _ => null,
        };
    }

    /// <summary>
    /// 为即将加入工作区的会话标签分配序号:若当前工作区中尚无同一连接的其他标签则返回
    /// <see langword="null" />(首个不加号);否则从 2 起取最小未被占用的序号。
    /// </summary>
    public static int? NextInstanceNumber(IEnumerable<DockDocument> openDocuments, DockDocument candidate)
    {
        ArgumentNullException.ThrowIfNull(openDocuments);
        ArgumentNullException.ThrowIfNull(candidate);
        if (GroupKey(candidate) is not { } key)
        {
            return null;
        }

        int existingCount = 0;
        HashSet<int> usedNumbers = [];
        foreach (DockDocument doc in openDocuments)
        {
            if (ReferenceEquals(doc, candidate) || !string.Equals(GroupKey(doc), key, StringComparison.Ordinal))
            {
                continue;
            }
            existingCount++;
            if (doc.InstanceNumber is > 1 and var number)
            {
                usedNumbers.Add(number);
            }
        }
        if (existingCount == 0)
        {
            return null;
        }
        int next = 2;
        while (usedNumbers.Contains(next))
        {
            next++;
        }
        return next;
    }

    /// <summary>
    /// 规整用户输入的自定义标签名称:去除控制字符并裁剪首尾空白,超长时按 <see cref="MaxCustomTitleLength" /> 截断;
    /// 空串或纯空白返回 <see langword="null" />,表示恢复默认名称。
    /// </summary>
    public static string? NormalizeCustomTitle(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }
        StringBuilder cleaned = new(raw.Length);
        foreach (char ch in raw)
        {
            if (ch is '\r' or '\n' or '\t')
            {
                cleaned.Append(' ');
            }
            else if (!char.IsControl(ch))
            {
                cleaned.Append(ch);
            }
        }
        string trimmed = cleaned.ToString().Trim();
        if (trimmed.Length == 0)
        {
            return null;
        }
        if (trimmed.Length <= MaxCustomTitleLength)
        {
            return trimmed;
        }
        int end = MaxCustomTitleLength;
        if (char.IsHighSurrogate(trimmed[end - 1]))
        {
            end--;
        }
        return trimmed[..end].TrimEnd();
    }

    private static string ProfileKey(string kind, SessionProfile profile) =>
        profile.Id != Guid.Empty
            ? $"{kind}:id:{profile.Id:N}"
            : $"{kind}:ep:{profile.ConnectionType}:{profile.PluginProtocolId ?? string.Empty}:{profile.Host.Trim().ToLowerInvariant()}:{profile.Port}:{profile.Username.Trim().ToLowerInvariant()}";

    private static string DualProfileKey(SessionProfile left, SessionProfile right) =>
        $"{ProfileKey("dual-l", left)}|{ProfileKey("dual-r", right)}";
}
