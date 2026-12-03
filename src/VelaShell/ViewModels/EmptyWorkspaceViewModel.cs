using ReactiveUI;
using ReactiveUI.Primitives;
using VelaShell.Core.Resources;
using VelaShell.Services;

namespace VelaShell.ViewModels;

/// <summary>
/// 整个工作区一个标签都没有时显示的快捷入口(方案 B):「新建远程连接…」「打开本地终端(默认 shell)」,
/// 以及其余本地 shell 的小按钮。本机没有本地 shell(非 Windows)时只剩「新建远程连接…」。
/// </summary>
public sealed class EmptyWorkspaceViewModel : ReactiveObject
{
    private readonly IReadOnlyList<LocalShellInfo> _shells;
    private readonly Action<LocalShellInfo> _openShell;

    /// <summary>以本机探测到的 shell 与两条打开动作构造。</summary>
    public EmptyWorkspaceViewModel(IReadOnlyList<LocalShellInfo> shells, Action newConnection, Action<LocalShellInfo> openShell)
    {
        ArgumentNullException.ThrowIfNull(shells);
        ArgumentNullException.ThrowIfNull(newConnection);
        _shells = shells;
        _openShell = openShell ?? throw new ArgumentNullException(nameof(openShell));
        NewConnectionCommand = ReactiveCommand.Create(newConnection);
        OpenDefaultShellCommand = ReactiveCommand.Create(() =>
        {
            if (DefaultShell is { } shell)
            {
                _openShell(shell);
            }
        });
        ApplyDefaultShell(null);
    }

    /// <summary>「新建远程连接…」。</summary>
    public ReactiveCommand<RxVoid, RxVoid> NewConnectionCommand { get; }

    /// <summary>「打开本地终端(默认 shell)」。</summary>
    public ReactiveCommand<RxVoid, RxVoid> OpenDefaultShellCommand { get; }

    /// <summary>本机有没有本地 shell;没有时本地那一半整块不出现。</summary>
    public bool HasLocalShells => _shells.Count > 0;

    /// <summary>按设置解析出的默认 shell;本机没有本地 shell 时为 null。</summary>
    public LocalShellInfo? DefaultShell
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    /// <summary>主按钮文案,带上默认 shell 的名字,点之前就知道会开哪一个。</summary>
    public string OpenDefaultShellLabel
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = string.Empty;

    /// <summary>提示行:有本地 shell 时多提一句「或直接启动本机终端」。</summary>
    public string Hint => HasLocalShells ? Strings.Get("Dock_NoSessionOpenHintLocal") : Strings.Get("Dock_NoSessionOpenHint");

    /// <summary>默认 shell 以外的其余本地 shell,各一枚小按钮。</summary>
    public IReadOnlyList<LocalShellButton> OtherShells
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = [];

    /// <summary>设置里的默认 shell 变了(启动、保存设置后)重算主按钮与其余按钮。</summary>
    public void ApplyDefaultShell(string? configuredId)
    {
        DefaultShell = LocalShellCatalog.ResolveDefaultShell(_shells, configuredId);
        OpenDefaultShellLabel = DefaultShell is { } shell ? Strings.Format("Empty_OpenLocalTerminal", shell.Name) : string.Empty;
        OtherShells = [.. _shells.Where(s => !ReferenceEquals(s, DefaultShell)).Select(s => new LocalShellButton(s, () => _openShell(s)))];
    }
}

/// <summary>空工作区里的一枚本地 shell 小按钮。</summary>
public sealed class LocalShellButton(LocalShellInfo shell, Action open)
{
    /// <summary>显示名。</summary>
    public string Name => shell.Name;

    /// <summary>打开它。</summary>
    public ReactiveCommand<RxVoid, RxVoid> OpenCommand { get; } = ReactiveCommand.Create(open);
}
