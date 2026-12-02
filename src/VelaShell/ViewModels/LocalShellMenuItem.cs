using ReactiveUI;
using VelaShell.Core.Resources;
using VelaShell.Services;

namespace VelaShell.ViewModels;

/// <summary>
/// 菜单里的一个本地 shell(标签栏「▾」、本地文件栏右键「在此处打开本地终端」共用)。
/// 主窗口持有一份,设置里的默认 shell 变了就改 <see cref="IsDefault" />,所有菜单的「默认」标记跟着走。
/// </summary>
public sealed class LocalShellMenuItem(LocalShellInfo shell) : ReactiveObject
{
    /// <summary>对应的 shell。</summary>
    public LocalShellInfo Shell { get; } = shell;

    /// <summary>显示名。</summary>
    public string Name => Shell.Name;

    /// <summary>是不是设置里的默认 shell(未配置或没装时是第一个探测到的)。</summary>
    public bool IsDefault
    {
        get;
        set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(DefaultTag));
        }
    }

    /// <summary>菜单行尾的「默认」标记;不是默认时为空。</summary>
    public string DefaultTag => IsDefault ? Strings.Get("LocalShell_DefaultTag") : string.Empty;
}
