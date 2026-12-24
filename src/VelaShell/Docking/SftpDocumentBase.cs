using VelaShell.Docking.Controls;
using VelaShell.Docking.Model;
using VelaShell.Services;
using VelaShell.ViewModels;
using WowUI.Core;
using WowUI.Style;

namespace VelaShell.Docking;

/// <summary>
/// 独立文件标签的共同基类：「本地 + 远程」的 <see cref="SftpDocument" /> 与「远程 + 远程」的
/// <see cref="DualSftpDocument" />。
/// </summary>
public abstract class SftpDocumentBase : DockDocument, IDockViewProvider
{
    /// <inheritdoc />
    public override bool CanRename => true;

    /// <summary>标签页与关闭流程共用的视图模型接口。</summary>
    public abstract ISftpDocumentContent Content { get; }

    /// <summary>标签页色条与图标的强调色。</summary>
    public abstract ColorRgba ConnectionAccentBrush { get; }

    /// <summary><see cref="ConnectionAccentBrush" /> 的强类型别名。</summary>
    public ColorRgba ConnectionAccentColor => ConnectionAccentBrush;

    /// <summary>标签页上的协议图标。</summary>
    public abstract TabIcon? TabIcon { get; }

    /// <summary>悬停标题时的连接详情。</summary>
    public abstract string ConnectionTooltip { get; }

    /// <inheritdoc />
    public abstract WowComponent CreateView();
}
