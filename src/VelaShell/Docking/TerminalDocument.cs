using VelaShell.Docking.Controls;
using VelaShell.Docking.Model;
using VelaShell.ViewModels;
using VelaShell.Views;
using WowUI.Core;

namespace VelaShell.Docking;

/// <summary>
/// 承载单个 SSH/本地终端标签的可停靠文档。每个文档仅由 <see cref="DockWorkspaceControl" />
/// 调用一次 <see cref="CreateView" /> 并全程缓存复用。
/// </summary>
public sealed class TerminalDocument : DockDocument, IDockViewProvider
{
    /// <summary>用给定终端标签视图模型创建可停靠文档，并同步其 Id 与标题。</summary>
    public TerminalDocument(TerminalTabViewModel terminal)
    {
        Terminal = terminal ?? throw new ArgumentNullException(nameof(terminal));
        Id = terminal.Id.ToString("N");
        Title = terminal.Title;
        IsSessionDocument = true;
    }

    /// <summary>本文档所承载的终端标签视图模型。</summary>
    public TerminalTabViewModel Terminal { get; }

    /// <inheritdoc />
    public override bool CanRename => true;

    /// <summary>每个文档只被 DockWorkspaceControl 调用一次，视图随后全程复用。</summary>
    public WowComponent CreateView() => new TerminalTabView { DataContext = Terminal };
}
