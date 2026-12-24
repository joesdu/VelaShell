using VelaShell.Core.Resources;
using VelaShell.Core.XServer;
using VelaShell.Localization;
using VelaShell.Services;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Desktop;
using WowUI.Style;

namespace VelaShell.Views;

/// <summary>帮助表里的一行（已本地化）。</summary>
/// <param name="Syntax">参数写法（原样）。</param>
/// <param name="Description">说明（当前界面语言）。</param>
/// <param name="Example">示例（原样）；没有为空串。</param>
/// <param name="HasSeparator">是否绘制行底分隔线（组内最后一行不画）。</param>
public sealed record XServerHelpRow(string Syntax, string Description, string Example, bool HasSeparator)
{
    /// <summary>有没有示例。</summary>
    public bool HasExample => Example.Length > 0;
}

/// <summary>帮助表里的一组（已本地化、已过滤）。</summary>
/// <param name="Title">分组标题。</param>
/// <param name="Rows">组内的行。</param>
/// <param name="Extensions">可运行时开关的扩展名单；只有「扩展」一组非空。</param>
public sealed record XServerHelpSection(string Title, IReadOnlyList<XServerHelpRow> Rows, IReadOnlyList<string> Extensions)
{
    /// <summary>这一组要不要显示扩展名单。</summary>
    public bool HasExtensions => Extensions.Count > 0;
}

/// <summary>VcXsrv 命令行参数帮助对话框（无 ViewModel，支持按语法与说明实时过滤）。</summary>
public partial class XServerHelpDialog
{
    private readonly IReadOnlyList<(string Title, IReadOnlyList<(XServerHelpEntry Entry, string Description)> Entries, bool IsExtensions)> _all;
    private readonly ArcScopedState<string> _filterText = new(string.Empty);
    private readonly ArcScopedState<IReadOnlyList<XServerHelpSection>> _visibleSections = new([]);

    /// <summary>初始化对话框并填入全部参数。</summary>
    public XServerHelpDialog()
    {
        _all =
        [
            .. XServerHelpCatalog.Groups.Select(group => (
                Strings.Get(group.TitleKey),
                (IReadOnlyList<(XServerHelpEntry, string)>)[.. group.Entries.Select(e => (e, Strings.Get(e.DescriptionKey)))],
                group.TitleKey == "XHelpGroup_Extensions"))
        ];
        ApplyFilter(string.Empty);
    }

    /// <summary>以模态窗口展示 VcXsrv 参数帮助。</summary>
    public static Task ShowAsync(WowUIDesktopSession? owner = null) =>
        VelaWindowHost.ShowModalAsync(
            new XServerHelpDialog(),
            LocalizedStrings.Instance["XHelp_Title"],
            width: 836,
            height: 700,
            minWidth: 560f,
            minHeight: 400f,
            owner: owner);

    /// <summary>当前显示的分组（过滤后）。单测据此断言过滤结果。</summary>
    internal IReadOnlyList<XServerHelpSection> VisibleSections => _visibleSections.Peek();

    private IReadOnlyList<XServerHelpSection> Sections => _visibleSections.Value;

    private string FilterText => _filterText.Value;

    private static string Loc(string key) => LocalizedStrings.Instance[key];

    /// <summary>按关键字过滤；空串显示全部。</summary>
    internal void ApplyFilter(string? query)
    {
        string raw = query ?? string.Empty;
        _filterText.Value = raw;
        string q = raw.Trim();
        List<XServerHelpSection> sections = [];
        foreach ((string title, IReadOnlyList<(XServerHelpEntry Entry, string Description)> entries, bool isExtensions) in _all)
        {
            List<(XServerHelpEntry Entry, string Description)> matched =
            [
                .. entries.Where(e => q.Length == 0
                                      || e.Entry.Syntax.Contains(q, StringComparison.OrdinalIgnoreCase)
                                      || e.Description.Contains(q, StringComparison.CurrentCultureIgnoreCase))
            ];
            bool extensionHit = isExtensions && q.Length > 0
                                && XServerHelpCatalog.ToggleableExtensions.Any(x => x.Contains(q, StringComparison.OrdinalIgnoreCase));
            if (matched.Count == 0 && !extensionHit)
            {
                continue;
            }
            if (extensionHit && matched.Count == 0)
            {
                matched = [.. entries];
            }
            XServerHelpRow[] rows =
            [
                .. matched.Select((e, i) => new XServerHelpRow(
                    e.Entry.Syntax,
                    e.Description,
                    e.Entry.Example ?? string.Empty,
                    i < matched.Count - 1))
            ];
            sections.Add(new(title, rows, isExtensions ? XServerHelpCatalog.ToggleableExtensions : []));
        }
        _visibleSections.Value = sections;
    }

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        AttachArena(ctx.Arena);
        _filterText.Attach(ref disposables);
        _visibleSections.Attach(ref disposables);
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        BindConfigThemeIfPresent(ctx.Arena, rootNode, ref disposables);
    }

    protected override void RegisterOwnStyleSheet(
        NodeArena arena,
        in ResolvedTheme theme,
        StyleSheetCache cache,
        ArcConfigProvider? config)
    {
        ArcGlobalToken token = ResolveArcToken(in theme, config, out uint patchHash);
        ActiveStyleSheet = RegisterGeneratedStyleSheet(arena, in theme, in token, cache, patchHash);
    }

    private void HandleFilterChange(string next) => ApplyFilter(next);

    private void HandleFilterClear() => ApplyFilter(string.Empty);

    private void HandleClose() => Close(true);

    /// <summary>Esc：过滤框里有字时先清空，再按一次才关闭。</summary>
    private void HandleKeyDown(RoutedEvent evt)
    {
        if (evt.KeyCode == (ushort)VirtualKey.Escape && evt.Modifiers == KeyModifiers.None)
        {
            evt.StopPropagation();
            if (!string.IsNullOrEmpty(_filterText.Peek()))
            {
                ApplyFilter(string.Empty);
            }
            else
            {
                HandleClose();
            }
        }
    }
}
