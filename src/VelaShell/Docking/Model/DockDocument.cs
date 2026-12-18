namespace VelaShell.Docking.Model;

/// <summary>
/// 一个可停靠文档(= 一个标签页)。对应原 Dock.Model 的 Document,只保留
/// 本应用实际用到的成员:浮动与原 Dock 的 Pin(钉到侧边自动隐藏)按产品决策永久禁用,故不建模。
/// </summary>
public abstract class DockDocument : DockElement
{
    private string _baseTitle = string.Empty;
    private int? _instanceNumber;
    private string? _customTitle;
    private bool _hasCustomTitle;

    /// <summary>文档的唯一标识,用于在工作区内定位与去重。</summary>
    public string Id { get; init; } = string.Empty;

    /// <summary>标签页显示的标题;变更时触发属性通知以刷新界面。</summary>
    public string Title
    {
        get;
        set
        {
            if (SetField(ref field, value))
            {
                OnTitleChanged();
            }
        }
    } = string.Empty;

    /// <summary>该标签页是否允许用户在本次连接期间就地重命名(仅会话标签支持,工具面板与占位卡不支持)。</summary>
    public virtual bool CanRename => false;

    /// <summary>来源默认标题(如连接名、主机名或本地 Shell 名),不含自动序号与自定义标题。</summary>
    internal string BaseTitle
    {
        get => _baseTitle.Length > 0 ? _baseTitle : Title;
        set => _baseTitle = value ?? string.Empty;
    }

    /// <summary>同一连接多开时自动分配的稳定序号(首个标签为 null,第二个起为 2、3…;关闭不重排)。</summary>
    internal int? InstanceNumber
    {
        get => _instanceNumber;
        set => _instanceNumber = value is > 1 ? value : null;
    }

    /// <summary>用户本次连接期间显式指定的自定义标题;null 表示使用默认标题与序号。</summary>
    internal string? CustomTitle => _customTitle;

    // 显式指定的标题即便恰好与原配置同名,也不跟随配置改名。
    /// <summary>是否拥有显式指定的自定义标题(手动重命名或外部 <c>-newtab</c> 传入)。</summary>
    public bool HasCustomTitle
    {
        get => _hasCustomTitle;
        internal set
        {
            if (SetField(ref _hasCustomTitle, value) && !value)
            {
                _customTitle = null;
            }
        }
    }

    /// <summary>一次性初始化三层标题状态并刷新显示 <see cref="Title" />。</summary>
    internal void SetTitleState(string baseTitle, int? instanceNumber, string? customTitle)
    {
        _baseTitle = baseTitle ?? string.Empty;
        _instanceNumber = instanceNumber is > 1 ? instanceNumber : null;
        if (customTitle is { Length: > 0 })
        {
            _customTitle = customTitle;
            SetField(ref _hasCustomTitle, true, nameof(HasCustomTitle));
            Title = customTitle;
        }
        else
        {
            _customTitle = null;
            SetField(ref _hasCustomTitle, false, nameof(HasCustomTitle));
            Title = FormatDefaultTitle();
        }
    }

    /// <summary>更新来源默认标题:已自定义标题时只记下新默认名(清空自定义后恢复到它),否则同步刷新显示标题。</summary>
    internal void UpdateBaseTitle(string baseTitle)
    {
        _baseTitle = baseTitle ?? string.Empty;
        if (!HasCustomTitle)
        {
            Title = FormatDefaultTitle();
        }
    }

    /// <summary>设置或清除本次连接有效的自定义标题(传入 null / 空串恢复默认标题与序号)。</summary>
    internal void SetCustomTitle(string? customTitle)
    {
        if (_baseTitle.Length == 0)
        {
            _baseTitle = Title;
        }
        if (customTitle is { Length: > 0 })
        {
            _customTitle = customTitle;
            SetField(ref _hasCustomTitle, true, nameof(HasCustomTitle));
            Title = customTitle;
        }
        else
        {
            _customTitle = null;
            SetField(ref _hasCustomTitle, false, nameof(HasCustomTitle));
            Title = FormatDefaultTitle();
        }
    }

    /// <summary>在占位文档交接给真实文档时完整搬运三层标题状态。</summary>
    internal void CopyTitleStateFrom(DockDocument source)
    {
        _baseTitle = source._baseTitle;
        _instanceNumber = source._instanceNumber;
        _customTitle = source._customTitle;
        SetField(ref _hasCustomTitle, source._hasCustomTitle, nameof(HasCustomTitle));
        Title = source.Title;
    }

    /// <summary><see cref="Title" /> 变更时的子类扩展钩子(例如刷新依赖标题的提示文本)。</summary>
    protected virtual void OnTitleChanged()
    {
    }

    private string FormatDefaultTitle() =>
        _instanceNumber is > 1 ? $"{_baseTitle} #{_instanceNumber}" : _baseTitle;

    /// <summary>是否允许用户关闭该文档标签,默认允许。</summary>
    public bool CanClose { get; init; } = true;

    /// <summary>
    /// 标签是否已固定(Visual Studio 的「固定选项卡」,#521)。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 与原 Dock 的 Pin 不是一回事:那个是把面板钉到侧边自动隐藏,这里只是标签条上的一种身份 ——
    /// 固定的标签排在组的最前面,「关闭其他 / 全部 / 左侧 / 右侧」都绕开它,中键也关不掉它。
    /// </para>
    /// <para>
    /// setter 不公开:「固定的都排在前面」是组内顺序的不变式,得由
    /// <see cref="DockWorkspace.SetPinned" /> 连同位置一起改,单改这个标志会把顺序改乱。
    /// </para>
    /// </remarks>
    public bool IsPinned
    {
        get;
        internal set => SetField(ref field, value);
    }

    /// <summary>
    /// 这个文档是不是一次**会话**(而不是一块工具面板)。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 会话文档代表"用户此刻在哪台机器上":终端、独立 SFTP、插件渲染的工作台
    /// (Redis / MySQL…)都是。切到会话文档意味着换了工作对象 —— 状态栏该跟着换,
    /// 底部那个属于上一条会话的文件浏览器该收起来。
    /// </para>
    /// <para>
    /// 工具面板不是:AI 聊天、以及任何插件用 <c>PanelDisplayMode.Document</c> 开出来的面板。
    /// 它们是<b>在当前会话上做事的工具</b>,切过去不改变"我在哪台机器上"。
    /// 把状态栏清空、把用户特意打开的文件浏览器收走,只是让界面在焦点之间闪来闪去。
    /// </para>
    /// <para>
    /// <b>做成文档自己声明的属性,而不是在宿主里按类型列一张白名单</b>:那张表在
    /// 新增文档类型时必然被忘掉,而忘掉的后果是一个默认值决定的、症状与原因毫不相干的
    /// 交互 bug(已经发生过一次:插件面板被卷进"不是终端就收起"那条规则里)。
    /// 默认 <c>false</c> —— 新类型多半是面板,而"面板被误判成会话"的后果比反过来更烦人。
    /// </para>
    /// </remarks>
    public bool IsSessionDocument { get; init; }
}
