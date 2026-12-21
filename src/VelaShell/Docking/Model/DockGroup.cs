using System.Collections.ObjectModel;

namespace VelaShell.Docking.Model;

/// <summary>
/// 标签组(布局树的叶子):一条标签条 + 一个内容区。对应原 Dock 的 DocumentDock。
/// </summary>
public sealed class DockGroup : DockNode
{
    private DockTabsPosition _defaultTabsPosition = DockTabsPosition.Top;
    private DockTabsPosition? _tabsPositionOverride;

    /// <summary>本组标签条中承载的全部文档,顺序即标签显示顺序。</summary>
    public ObservableCollection<DockDocument> Documents { get; } = [];

    /// <summary>本组已固定的标签数;它们总是占着 <see cref="Documents" /> 的前这么多位。</summary>
    public int PinnedCount => Documents.Count(document => document.IsPinned);

    /// <summary>本组当前显示的文档(标签选中态)。</summary>
    public DockDocument? ActiveDocument
    {
        get;
        set => SetField(ref field, value);
    }

    /// <summary>
    /// 标签条相对内容区的当前生效位置:有按窗格单独指定的覆写(<see cref="HasCustomTabsPosition" />)时用覆写,
    /// 否则跟随工作区默认(<see cref="DockWorkspace.DefaultTabsPosition" />)。
    /// 直接赋值即视为按窗格单独调整(与右键菜单「标签位置」同一口径);若写入的值恰好等于当前工作区默认,
    /// 则清除覆写、恢复跟随默认。
    /// </summary>
    public DockTabsPosition TabsPosition
    {
        get => _tabsPositionOverride ?? _defaultTabsPosition;
        set
        {
            DockTabsPosition previous = TabsPosition;
            _tabsPositionOverride = value == _defaultTabsPosition ? null : value;
            if (TabsPosition != previous)
            {
                OnPropertyChanged(nameof(TabsPosition));
            }
        }
    }

    /// <summary>本组是否按窗格单独指定了标签条位置(不随 <see cref="DockWorkspace.DefaultTabsPosition" /> 变化)。</summary>
    public bool HasCustomTabsPosition => _tabsPositionOverride.HasValue;

    /// <summary>本组单独指定的标签条位置;跟随工作区默认时为 <c>null</c>。</summary>
    internal DockTabsPosition? CustomTabsPosition => _tabsPositionOverride;

    /// <summary>显式设置或清除按窗格覆写(布局模板还原显式位置、或保存设置时清理已与默认一致的冗余覆写)。</summary>
    internal void SetCustomTabsPosition(DockTabsPosition? position)
    {
        DockTabsPosition previous = TabsPosition;
        _tabsPositionOverride = position;
        if (TabsPosition != previous)
        {
            OnPropertyChanged(nameof(TabsPosition));
        }
    }

    /// <summary>同步工作区默认标签栏位置;已单独指定位置的窗格保持不变。</summary>
    internal void ApplyDefaultTabsPosition(DockTabsPosition position)
    {
        DockTabsPosition previous = TabsPosition;
        _defaultTabsPosition = position;
        if (TabsPosition != previous)
        {
            OnPropertyChanged(nameof(TabsPosition));
        }
    }

    /// <summary>
    /// 主组:布局里那个兜底的组 —— 它是唯一一个即使清空也不会被折叠掉的组,
    /// 因而永远有地方接住新文档。整个工作区有且只有一个。
    /// </summary>
    /// <remarks>
    /// 这个身份**可以易主**:主组清空而布局里还有别的组时,
    /// <see cref="DockWorkspace" /> 会把它交给幸存的邻居,自己退场。钉死在最初那个组上的话,
    /// 分屏后把左边一路关完,右半屏会一直挤在右边 —— 因为左边那块空白正是"永不折叠"的主组本人。
    /// </remarks>
    public bool IsPrimary { get; internal set; }
}
