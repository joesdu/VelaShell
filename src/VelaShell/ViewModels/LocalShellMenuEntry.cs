using System.Windows.Input;

namespace VelaShell.ViewModels;

/// <summary>
/// 本地文件栏右键「在此处打开本地终端」子菜单的一项:共用的 <see cref="LocalShellMenuItem" /> 加上这个文件栏自己的命令。
/// 命令随项带着走,菜单项不必用 <c>$parent[ContextMenu].DataContext</c> 回头找文件栏 ——
/// 那种写法在文件栏被拆掉(会话断开、标签关闭)时菜单的 DataContext 变成 null,每个 shell 记一条绑定错误。
/// </summary>
/// <param name="Item">共用的 shell 菜单项(名字与「默认」标记随设置变化)。</param>
/// <param name="Command">这个文件栏的「在此处打开本地终端」,参数是 <see cref="LocalShellMenuItem.Shell" />。</param>
public sealed record LocalShellMenuEntry(LocalShellMenuItem Item, ICommand Command);
