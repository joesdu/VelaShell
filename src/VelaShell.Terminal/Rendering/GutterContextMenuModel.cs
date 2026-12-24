using WowUI.Core;

namespace VelaShell.Terminal.Rendering;

/// <summary>侧栏右键菜单项类别（框架无关，供宿主映射到 ArcContextMenu 或测试直接断言）。</summary>
public enum GutterMenuItemKind
{
    /// <summary>普通点击动作项（如“复制这条命令”“重跑这条命令”或插件命令块动作）。</summary>
    Action,

    /// <summary>可勾选的开关项（如行号、时间戳、分隔线、折叠标记、空白）。</summary>
    Toggle,

    /// <summary>分隔线。</summary>
    Separator,
}

/// <summary>
/// 侧栏右键菜单的单条菜单项。与具体 UI 弹层控件解耦：宿主据此构建 <c>ArcContextMenu</c>，
/// 点选时调用 <see cref="Invoke" /> 即可触发勾选翻转与相应回调。
/// </summary>
public sealed class GutterMenuItem
{
    private readonly Action<bool>? _onToggle;
    private readonly Action? _onAction;

    private GutterMenuItem(
        GutterMenuItemKind kind,
        string header,
        bool isEnabled,
        bool isChecked,
        bool staysOpenOnClick,
        Action? onAction,
        Action<bool>? onToggle)
    {
        Kind = kind;
        Header = header;
        IsEnabled = isEnabled;
        IsChecked = isChecked;
        StaysOpenOnClick = staysOpenOnClick;
        _onAction = onAction;
        _onToggle = onToggle;
    }

    /// <summary>菜单项类别。</summary>
    public GutterMenuItemKind Kind { get; }

    /// <summary>展示文本（开关项不含勾号或前导占位空格，勾号由菜单勾选列绘制）。</summary>
    public string Header { get; }

    /// <summary>是否可点击。</summary>
    public bool IsEnabled { get; }

    /// <summary>开关项的当前勾选状态；点击后翻转。</summary>
    public bool IsChecked { get; private set; }

    /// <summary>点击后是否保持菜单展开（用于连续切换多个侧栏部件）。</summary>
    public bool StaysOpenOnClick { get; }

    /// <summary>创建一个普通动作项。</summary>
    public static GutterMenuItem CreateAction(string header, bool isEnabled, Action onClick) =>
        new(GutterMenuItemKind.Action, header, isEnabled, false, false, onClick, null);

    /// <summary>创建一个复选开关项。</summary>
    public static GutterMenuItem CreateToggle(string header, bool isChecked, bool staysOpenOnClick, Action<bool> onToggle) =>
        new(GutterMenuItemKind.Toggle, header, true, isChecked, staysOpenOnClick, null, onToggle);

    /// <summary>创建一条分隔线。</summary>
    public static GutterMenuItem CreateSeparator() =>
        new(GutterMenuItemKind.Separator, string.Empty, false, false, false, null, null);

    /// <summary>执行该菜单项：禁用或分隔线无操作；开关项先翻转 <see cref="IsChecked" /> 再通知回调。</summary>
    public void Invoke()
    {
        if (!IsEnabled || Kind == GutterMenuItemKind.Separator)
        {
            return;
        }
        if (Kind == GutterMenuItemKind.Toggle)
        {
            IsChecked = !IsChecked;
            _onToggle?.Invoke(IsChecked);
            return;
        }
        _onAction?.Invoke();
    }
}

/// <summary>
/// 侧栏右键菜单的完整描述模型，随 <see cref="VelaTerminalControl.GutterContextMenuRequested" /> 交给宿主呈现。
/// </summary>
public sealed class GutterContextMenuModel
{
    /// <summary>构造侧栏菜单模型。</summary>
    public GutterContextMenuModel(
        IReadOnlyList<GutterMenuItem> items,
        int screenRow,
        int absoluteRow,
        LayoutRect anchorRect)
    {
        Items = items;
        ScreenRow = screenRow;
        AbsoluteRow = absoluteRow;
        AnchorRect = anchorRect;
    }

    /// <summary>按显示顺序排列的菜单项（含命令块动作、分隔线与五个侧栏开关）。</summary>
    public IReadOnlyList<GutterMenuItem> Items { get; }

    /// <summary>触发右键时的屏幕行号（无特定行时为 -1）。</summary>
    public int ScreenRow { get; }

    /// <summary>触发右键时的绝对缓冲行号（无特定行时为 -1）。</summary>
    public int AbsoluteRow { get; }

    /// <summary>触发点相对终端控件的锚点矩形。</summary>
    public LayoutRect AnchorRect { get; }
}
