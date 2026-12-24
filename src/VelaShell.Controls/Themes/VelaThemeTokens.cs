using System.Collections.Immutable;
using VelaShell.Controls.Controls;
using VelaShell.Core.Models;
using WowUI.Style;

namespace VelaShell.Controls.Themes;

/// <summary>
/// VelaShell 全量强类型设计令牌快照(对应原 <c>VelaTokens.axaml</c>、<c>VelaShellTokens.axaml</c>、
/// <c>DESIGN.md</c> 及 <c>ThemeTokenApplier</c> 派生的全部 <c>Vela*</c> 语义令牌)。
/// </summary>
public sealed record VelaThemeTokens
{
    /// <summary>默认暗色主题(VelaDark / Dracula)的派生令牌。</summary>
    public static VelaThemeTokens DefaultDark => s_defaultDark.Value;

    /// <summary>默认亮色主题(VelaLight / Alucard)的派生令牌。</summary>
    public static VelaThemeTokens DefaultLight => s_defaultLight.Value;

    private static readonly Lazy<VelaThemeTokens> s_defaultDark =
        new(() => VelaThemeBridge.BuildTokens(UiThemeCatalog.DefaultDark));

    private static readonly Lazy<VelaThemeTokens> s_defaultLight =
        new(() => VelaThemeBridge.BuildTokens(UiThemeCatalog.DefaultLight));

    /// <summary>全部支持按名称查找的 <c>Vela*</c> 颜色令牌键清单。</summary>
    public static IReadOnlyList<string> AllTokenKeys { get; } =
    [
        "VelaBgPage",
        "VelaBgSidebar",
        "VelaBgTerminal",
        "VelaBgSftpPanel",
        "VelaBgDockDocument",
        "VelaBgSurface",
        "VelaBgContentHeader",
        "VelaBgHover",
        "VelaBgActive",
        "VelaBgInput",
        "VelaTabActiveBg",
        "VelaTabInactiveBg",
        "VelaScrim",
        "VelaScrimStrong",
        "VelaTextPrimary",
        "VelaTextSecondary",
        "VelaTextTertiary",
        "VelaTextMuted",
        "VelaBorderPrimary",
        "VelaBorderSecondary",
        "VelaAccent",
        "VelaAccentDim",
        "VelaAccentForeground",
        "VelaAccentText",
        "VelaStatusConnected",
        "VelaStatusConnecting",
        "VelaStatusDisconnected",
        "VelaWarning",
        "VelaError",
        "VelaInfo",
        "VelaErrorForeground",
        "VelaWarningForeground",
        "VelaSuccessForeground",
        "VelaDangerHover",
        "VelaErrorSurface",
        "VelaDropTargetGroup",
        "VelaDropTargetRemove",
        "VelaFileFolderIcon",
        "VelaFileDirName",
        "VelaAccentPalette0",
        "VelaAccentPalette1",
        "VelaAccentPalette2",
        "VelaAccentPalette3",
        "VelaAccentPalette4",
        "VelaAccentPalette5",
        "VelaAccentPalette6",
        "VelaAccentPalette7",
        "VelaSyncChannelA",
        "VelaSyncChannelB",
        "VelaSyncChannelC",
        "VelaSyncChannelD",
        "VelaSyncChannelE",
        "VelaSyncChannelF",
        "VelaGaugeCpu",
        "VelaGaugeMemory",
        "VelaGaugeWarn",
        "VelaGaugeCritical",
        "VelaGaugeTrack",
        "VelaTraceLine",
        "VelaTraceLineDim",
        "VelaTraceLand",
        "VelaTraceBorder",
        "VelaTraceLabelBg",
        "VelaShellWhite",
        "VelaShellGreen",
        "VelaShellCyan",
        "VelaShellBlue",
        "VelaShellYellow",
        "VelaShellRed",
        "VelaShellMagenta",
        "VelaShellSubtle",
        "VelaShellGreenDim",
        "VelaShellCyanDim",
        "VelaShellBlueDim",
        "VelaShellYellowDim",
        "VelaShellRedDim",
        "VelaShellMagentaDim",
        "VelaShellSubtleDim",
        "VelaTeamColor0",
        "VelaTeamColor1",
        "VelaTeamColor2",
        "VelaTeamColor3",
        "VelaTeamColor4",
        "VelaTeamColor5",
        "VelaTeamColor6",
        "VelaTeamColor7",
        "VelaTeamColor8",
        "VelaTeamColor9",
        "VelaTeamColor10",
        "VelaTeamColor11",
        "VelaTeamColor0Dim",
        "VelaTeamColor1Dim",
        "VelaTeamColor2Dim",
        "VelaTeamColor3Dim",
        "VelaTeamColor4Dim",
        "VelaTeamColor5Dim",
        "VelaTeamColor6Dim",
        "VelaTeamColor7Dim",
        "VelaTeamColor8Dim",
        "VelaTeamColor9Dim",
        "VelaTeamColor10Dim",
        "VelaTeamColor11Dim",
        "VelaHeat1",
        "VelaHeat2",
        "VelaHeat3",
        "VelaHeat4",
        "VelaHeat5",
        "VelaChartLabelBg",
        "VelaScrollBarTrackFill",
        "VelaScrollBarThumbFill",
        "VelaScrollBarThumbFillPointerOver",
        "VelaScrollBarThumbFillPressed",
        "VelaScrollBarThumbFillDisabled",
        "VelaScrollBarArrowFill",
        "VelaScrollBarArrowFillPointerOver",
        "VelaScrollBarArrowFillDisabled",
        "VelaScrollBarButtonBackgroundPointerOver",
        "VelaScrollBarButtonBackgroundPressed",
    ];

    /// <summary>主题持久化标识(如 <c>dark</c>、<c>light</c>、<c>tokyo-night</c>)。</summary>
    public required string ThemeId { get; init; }

    /// <summary>主题显示名。</summary>
    public required string ThemeName { get; init; }

    /// <summary>是否为暗色基底。</summary>
    public required bool IsDark { get; init; }

    // ——— 表面与底色 ———

    /// <summary>窗口基底层(<c>VelaBgPage</c>)。</summary>
    public required ColorRgba BgPage { get; init; }

    /// <summary>侧边栏与状态栏底色(<c>VelaBgSidebar</c>)。</summary>
    public required ColorRgba BgSidebar { get; init; }

    /// <summary>终端平面底色(<c>VelaBgTerminal</c>)。</summary>
    public required ColorRgba BgTerminal { get; init; }

    /// <summary>SFTP 文件面板底色(<c>VelaBgSftpPanel</c>)。</summary>
    public required ColorRgba BgSftpPanel { get; init; }

    /// <summary>停靠文档容器底色(<c>VelaBgDockDocument</c>)。</summary>
    public required ColorRgba BgDockDocument { get; init; }

    /// <summary>浮层 / 对话框 / 弹出菜单底色(<c>VelaBgSurface</c>)。</summary>
    public required ColorRgba BgSurface { get; init; }

    /// <summary>内容区表头 / 工具栏底色(<c>VelaBgContentHeader</c>)。</summary>
    public required ColorRgba BgContentHeader { get; init; }

    /// <summary>悬停态底色(<c>VelaBgHover</c>)。</summary>
    public required ColorRgba BgHover { get; init; }

    /// <summary>选中 / 活动行高亮底色(<c>VelaBgActive</c>)。</summary>
    public required ColorRgba BgActive { get; init; }

    /// <summary>输入框 / 页脚底色(<c>VelaBgInput</c>)。</summary>
    public required ColorRgba BgInput { get; init; }

    /// <summary>活动标签页底色(<c>VelaTabActiveBg</c>)。</summary>
    public required ColorRgba TabActiveBg { get; init; }

    /// <summary>非活动标签页底色(<c>VelaTabInactiveBg</c>)。</summary>
    public required ColorRgba TabInactiveBg { get; init; }

    /// <summary>轻量遮罩(<c>VelaScrim</c>)。</summary>
    public required ColorRgba Scrim { get; init; }

    /// <summary>模态重遮罩(<c>VelaScrimStrong</c>)。</summary>
    public required ColorRgba ScrimStrong { get; init; }

    // ——— 文字与边框 ———

    /// <summary>主要正文颜色(<c>VelaTextPrimary</c>)。</summary>
    public required ColorRgba TextPrimary { get; init; }

    /// <summary>次要正文颜色(<c>VelaTextSecondary</c>)。</summary>
    public required ColorRgba TextSecondary { get; init; }

    /// <summary>装饰性弱文字与默认图标颜色(<c>VelaTextTertiary</c>)。</summary>
    public required ColorRgba TextTertiary { get; init; }

    /// <summary>最弱提示 / 占位符颜色(<c>VelaTextMuted</c>)。</summary>
    public required ColorRgba TextMuted { get; init; }

    /// <summary>标准分隔线 / 边框(<c>VelaBorderPrimary</c>)。</summary>
    public required ColorRgba BorderPrimary { get; init; }

    /// <summary>弹层与强分隔边框(<c>VelaBorderSecondary</c>)。</summary>
    public required ColorRgba BorderSecondary { get; init; }

    // ——— 强调色 ———

    /// <summary>品牌 / 主题强调色(<c>VelaAccent</c>)。</summary>
    public required ColorRgba Accent { get; init; }

    /// <summary>低不透明度强调浅底(<c>VelaAccentDim</c>)。</summary>
    public required ColorRgba AccentDim { get; init; }

    /// <summary>压在实心强调色上的文字 / 图标色(<c>VelaAccentForeground</c>)。</summary>
    public required ColorRgba AccentForeground { get; init; }

    /// <summary>强调色文字(<c>VelaAccentText</c>)。</summary>
    public required ColorRgba AccentText { get; init; }

    // ——— 状态与语义 ———

    /// <summary>已连接状态点(<c>VelaStatusConnected</c>)。</summary>
    public required ColorRgba StatusConnected { get; init; }

    /// <summary>连接中状态点(<c>VelaStatusConnecting</c>)。</summary>
    public required ColorRgba StatusConnecting { get; init; }

    /// <summary>已断开状态点(<c>VelaStatusDisconnected</c>)。</summary>
    public required ColorRgba StatusDisconnected { get; init; }

    /// <summary>警告色(<c>VelaWarning</c>)。</summary>
    public required ColorRgba Warning { get; init; }

    /// <summary>错误 / 危险色(<c>VelaError</c>)。</summary>
    public required ColorRgba Error { get; init; }

    /// <summary>信息色(<c>VelaInfo</c>)。</summary>
    public required ColorRgba Info { get; init; }

    /// <summary>压在实心错误色上的前景(<c>VelaErrorForeground</c>)。</summary>
    public required ColorRgba ErrorForeground { get; init; }

    /// <summary>压在实心警告色上的前景(<c>VelaWarningForeground</c>)。</summary>
    public required ColorRgba WarningForeground { get; init; }

    /// <summary>压在实心成功色上的前景(<c>VelaSuccessForeground</c>)。</summary>
    public required ColorRgba SuccessForeground { get; init; }

    /// <summary>关闭按钮悬停危险红(<c>VelaDangerHover</c>)。</summary>
    public required ColorRgba DangerHover { get; init; }

    /// <summary>错误浅底面板(<c>VelaErrorSurface</c>)。</summary>
    public required ColorRgba ErrorSurface { get; init; }

    /// <summary>会话树拖入分组高亮(<c>VelaDropTargetGroup</c>)。</summary>
    public required ColorRgba DropTargetGroup { get; init; }

    /// <summary>会话树拖出分组高亮(<c>VelaDropTargetRemove</c>)。</summary>
    public required ColorRgba DropTargetRemove { get; init; }

    // ——— 文件浏览器 ———

    /// <summary>文件夹图标填充色(<c>VelaFileFolderIcon</c>)。</summary>
    public required ColorRgba FileFolderIcon { get; init; }

    /// <summary>目录名文字颜色(<c>VelaFileDirName</c>)。</summary>
    public required ColorRgba FileDirName { get; init; }

    // ——— 调色板与通道 ———

    /// <summary>8 色会话强调色板(<c>VelaAccentPalette0..7</c>)。</summary>
    public required ImmutableArray<ColorRgba> AccentPalette { get; init; }

    /// <summary>6 个同步输入广播通道徽章色(<c>VelaSyncChannelA..F</c>)。</summary>
    public required ImmutableArray<ColorRgba> SyncChannels { get; init; }

    // ——— 资源监视仪表 ———

    /// <summary>CPU 占用色(<c>VelaGaugeCpu</c>)。</summary>
    public required ColorRgba GaugeCpu { get; init; }

    /// <summary>内存占用色(<c>VelaGaugeMemory</c>)。</summary>
    public required ColorRgba GaugeMemory { get; init; }

    /// <summary>占用条警戒色(<c>VelaGaugeWarn</c>)。</summary>
    public required ColorRgba GaugeWarn { get; init; }

    /// <summary>占用条危险色(<c>VelaGaugeCritical</c>)。</summary>
    public required ColorRgba GaugeCritical { get; init; }

    /// <summary>占用条轨道色(<c>VelaGaugeTrack</c>)。</summary>
    public required ColorRgba GaugeTrack { get; init; }

    // ——— 链路追踪地图 ———

    /// <summary>已到达航线色(<c>VelaTraceLine</c>)。</summary>
    public required ColorRgba TraceLine { get; init; }

    /// <summary>未到达暗淡航线色(<c>VelaTraceLineDim</c>)。</summary>
    public required ColorRgba TraceLineDim { get; init; }

    /// <summary>陆地填充色(<c>VelaTraceLand</c>)。</summary>
    public required ColorRgba TraceLand { get; init; }

    /// <summary>国境线色(<c>VelaTraceBorder</c>)。</summary>
    public required ColorRgba TraceBorder { get; init; }

    /// <summary>地图标注底片色(<c>VelaTraceLabelBg</c>)。</summary>
    public required ColorRgba TraceLabelBg { get; init; }

    // ——— 终端 UI 色相标记与半透明面积色 ———

    /// <summary>终端标记白(<c>VelaShellWhite</c>)。</summary>
    public required ColorRgba ShellWhite { get; init; }

    /// <summary>终端标记绿(<c>VelaShellGreen</c>)。</summary>
    public required ColorRgba ShellGreen { get; init; }

    /// <summary>终端标记青(<c>VelaShellCyan</c>)。</summary>
    public required ColorRgba ShellCyan { get; init; }

    /// <summary>终端标记蓝(<c>VelaShellBlue</c>)。</summary>
    public required ColorRgba ShellBlue { get; init; }

    /// <summary>终端标记黄(<c>VelaShellYellow</c>)。</summary>
    public required ColorRgba ShellYellow { get; init; }

    /// <summary>终端标记红(<c>VelaShellRed</c>)。</summary>
    public required ColorRgba ShellRed { get; init; }

    /// <summary>终端标记品红(<c>VelaShellMagenta</c>)。</summary>
    public required ColorRgba ShellMagenta { get; init; }

    /// <summary>终端弱标记(<c>VelaShellSubtle</c>)。</summary>
    public required ColorRgba ShellSubtle { get; init; }

    /// <summary>终端标记绿浅底(<c>VelaShellGreenDim</c>)。</summary>
    public required ColorRgba ShellGreenDim { get; init; }

    /// <summary>终端标记青浅底(<c>VelaShellCyanDim</c>)。</summary>
    public required ColorRgba ShellCyanDim { get; init; }

    /// <summary>终端标记蓝浅底(<c>VelaShellBlueDim</c>)。</summary>
    public required ColorRgba ShellBlueDim { get; init; }

    /// <summary>终端标记黄浅底(<c>VelaShellYellowDim</c>)。</summary>
    public required ColorRgba ShellYellowDim { get; init; }

    /// <summary>终端标记红浅底(<c>VelaShellRedDim</c>)。</summary>
    public required ColorRgba ShellRedDim { get; init; }

    /// <summary>终端标记品红浅底(<c>VelaShellMagentaDim</c>)。</summary>
    public required ColorRgba ShellMagentaDim { get; init; }

    /// <summary>终端弱标记浅底(<c>VelaShellSubtleDim</c>)。</summary>
    public required ColorRgba ShellSubtleDim { get; init; }

    // ——— AI 团队身份色(12) ———

    /// <summary>12 个团队成员主色(<c>VelaTeamColor0..11</c>)。</summary>
    public required ImmutableArray<ColorRgba> TeamColors { get; init; }

    /// <summary>12 个团队成员浅底色(<c>VelaTeamColor0Dim..11Dim</c>)。</summary>
    public required ImmutableArray<ColorRgba> TeamColorsDim { get; init; }

    // ——— 热力网格与图表标注 ———

    /// <summary>热力第 1 级(&lt;10%,<c>VelaHeat1</c>)。</summary>
    public required ColorRgba Heat1 { get; init; }

    /// <summary>热力第 2 级(10-30%,<c>VelaHeat2</c>)。</summary>
    public required ColorRgba Heat2 { get; init; }

    /// <summary>热力第 3 级(30-60%,<c>VelaHeat3</c>)。</summary>
    public required ColorRgba Heat3 { get; init; }

    /// <summary>热力第 4 级(60-85%,<c>VelaHeat4</c>)。</summary>
    public required ColorRgba Heat4 { get; init; }

    /// <summary>热力第 5 级(&gt;85%,<c>VelaHeat5</c>)。</summary>
    public required ColorRgba Heat5 { get; init; }

    /// <summary>图表文字压线底片(<c>VelaChartLabelBg</c>)。</summary>
    public required ColorRgba ChartLabelBg { get; init; }

    // ——— 滚动条中性灰 ———

    /// <summary>滚动条轨道填充(<c>VelaScrollBarTrackFill</c>)。</summary>
    public required ColorRgba ScrollBarTrackFill { get; init; }

    /// <summary>滚动条滑块默认填充(<c>VelaScrollBarThumbFill</c>)。</summary>
    public required ColorRgba ScrollBarThumbFill { get; init; }

    /// <summary>滚动条滑块悬停填充(<c>VelaScrollBarThumbFillPointerOver</c>)。</summary>
    public required ColorRgba ScrollBarThumbFillPointerOver { get; init; }

    /// <summary>滚动条滑块按下填充(<c>VelaScrollBarThumbFillPressed</c>)。</summary>
    public required ColorRgba ScrollBarThumbFillPressed { get; init; }

    /// <summary>滚动条滑块禁用填充(<c>VelaScrollBarThumbFillDisabled</c>)。</summary>
    public required ColorRgba ScrollBarThumbFillDisabled { get; init; }

    /// <summary>滚动条箭头默认填充(<c>VelaScrollBarArrowFill</c>)。</summary>
    public required ColorRgba ScrollBarArrowFill { get; init; }

    /// <summary>滚动条箭头悬停填充(<c>VelaScrollBarArrowFillPointerOver</c>)。</summary>
    public required ColorRgba ScrollBarArrowFillPointerOver { get; init; }

    /// <summary>滚动条箭头禁用填充(<c>VelaScrollBarArrowFillDisabled</c>)。</summary>
    public required ColorRgba ScrollBarArrowFillDisabled { get; init; }

    /// <summary>滚动条箭头按钮悬停底色(<c>VelaScrollBarButtonBackgroundPointerOver</c>)。</summary>
    public required ColorRgba ScrollBarButtonBackgroundPointerOver { get; init; }

    /// <summary>滚动条箭头按钮按下底色(<c>VelaScrollBarButtonBackgroundPressed</c>)。</summary>
    public required ColorRgba ScrollBarButtonBackgroundPressed { get; init; }

    // ——— 投影 ———

    /// <summary>自绘窗体与浮层的统一两层阴影(<c>VelaShadowWindow</c>,DESIGN.md §4.5)。</summary>
    public required BoxShadowToken ShadowWindow { get; init; }

    /// <summary>
    /// 按传统 <c>Vela*</c> 语义令牌键零反射查找对应的 <see cref="ColorRgba" />。
    /// </summary>
    /// <param name="tokenKey">令牌键名(区分大小写,例如 <c>"VelaBgPage"</c>、<c>"VelaAccent"</c>)。</param>
    /// <param name="color">找到的颜色;未命中时为 default。</param>
    /// <returns>是否命中。</returns>
    public bool TryGetColor(string tokenKey, out ColorRgba color)
    {
        switch (tokenKey)
        {
            case "VelaBgPage": color = BgPage; return true;
            case "VelaBgSidebar": color = BgSidebar; return true;
            case "VelaBgTerminal": color = BgTerminal; return true;
            case "VelaBgSftpPanel": color = BgSftpPanel; return true;
            case "VelaBgDockDocument": color = BgDockDocument; return true;
            case "VelaBgSurface": color = BgSurface; return true;
            case "VelaBgContentHeader": color = BgContentHeader; return true;
            case "VelaBgHover": color = BgHover; return true;
            case "VelaBgActive": color = BgActive; return true;
            case "VelaBgInput": color = BgInput; return true;
            case "VelaTabActiveBg": color = TabActiveBg; return true;
            case "VelaTabInactiveBg": color = TabInactiveBg; return true;
            case "VelaScrim": color = Scrim; return true;
            case "VelaScrimStrong": color = ScrimStrong; return true;
            case "VelaTextPrimary": color = TextPrimary; return true;
            case "VelaTextSecondary": color = TextSecondary; return true;
            case "VelaTextTertiary": color = TextTertiary; return true;
            case "VelaTextMuted": color = TextMuted; return true;
            case "VelaBorderPrimary": color = BorderPrimary; return true;
            case "VelaBorderSecondary": color = BorderSecondary; return true;
            case "VelaAccent": color = Accent; return true;
            case "VelaAccentDim": color = AccentDim; return true;
            case "VelaAccentForeground": color = AccentForeground; return true;
            case "VelaAccentText": color = AccentText; return true;
            case "VelaStatusConnected": color = StatusConnected; return true;
            case "VelaStatusConnecting": color = StatusConnecting; return true;
            case "VelaStatusDisconnected": color = StatusDisconnected; return true;
            case "VelaWarning": color = Warning; return true;
            case "VelaError": color = Error; return true;
            case "VelaInfo": color = Info; return true;
            case "VelaErrorForeground": color = ErrorForeground; return true;
            case "VelaWarningForeground": color = WarningForeground; return true;
            case "VelaSuccessForeground": color = SuccessForeground; return true;
            case "VelaDangerHover": color = DangerHover; return true;
            case "VelaErrorSurface": color = ErrorSurface; return true;
            case "VelaDropTargetGroup": color = DropTargetGroup; return true;
            case "VelaDropTargetRemove": color = DropTargetRemove; return true;
            case "VelaFileFolderIcon": color = FileFolderIcon; return true;
            case "VelaFileDirName": color = FileDirName; return true;
            case "VelaAccentPalette0": color = AccentPalette[0]; return true;
            case "VelaAccentPalette1": color = AccentPalette[1]; return true;
            case "VelaAccentPalette2": color = AccentPalette[2]; return true;
            case "VelaAccentPalette3": color = AccentPalette[3]; return true;
            case "VelaAccentPalette4": color = AccentPalette[4]; return true;
            case "VelaAccentPalette5": color = AccentPalette[5]; return true;
            case "VelaAccentPalette6": color = AccentPalette[6]; return true;
            case "VelaAccentPalette7": color = AccentPalette[7]; return true;
            case "VelaSyncChannelA": color = SyncChannels[0]; return true;
            case "VelaSyncChannelB": color = SyncChannels[1]; return true;
            case "VelaSyncChannelC": color = SyncChannels[2]; return true;
            case "VelaSyncChannelD": color = SyncChannels[3]; return true;
            case "VelaSyncChannelE": color = SyncChannels[4]; return true;
            case "VelaSyncChannelF": color = SyncChannels[5]; return true;
            case "VelaGaugeCpu": color = GaugeCpu; return true;
            case "VelaGaugeMemory": color = GaugeMemory; return true;
            case "VelaGaugeWarn": color = GaugeWarn; return true;
            case "VelaGaugeCritical": color = GaugeCritical; return true;
            case "VelaGaugeTrack": color = GaugeTrack; return true;
            case "VelaTraceLine": color = TraceLine; return true;
            case "VelaTraceLineDim": color = TraceLineDim; return true;
            case "VelaTraceLand": color = TraceLand; return true;
            case "VelaTraceBorder": color = TraceBorder; return true;
            case "VelaTraceLabelBg": color = TraceLabelBg; return true;
            case "VelaShellWhite": color = ShellWhite; return true;
            case "VelaShellGreen": color = ShellGreen; return true;
            case "VelaShellCyan": color = ShellCyan; return true;
            case "VelaShellBlue": color = ShellBlue; return true;
            case "VelaShellYellow": color = ShellYellow; return true;
            case "VelaShellRed": color = ShellRed; return true;
            case "VelaShellMagenta": color = ShellMagenta; return true;
            case "VelaShellSubtle": color = ShellSubtle; return true;
            case "VelaShellGreenDim": color = ShellGreenDim; return true;
            case "VelaShellCyanDim": color = ShellCyanDim; return true;
            case "VelaShellBlueDim": color = ShellBlueDim; return true;
            case "VelaShellYellowDim": color = ShellYellowDim; return true;
            case "VelaShellRedDim": color = ShellRedDim; return true;
            case "VelaShellMagentaDim": color = ShellMagentaDim; return true;
            case "VelaShellSubtleDim": color = ShellSubtleDim; return true;
            case "VelaTeamColor0": color = TeamColors[0]; return true;
            case "VelaTeamColor1": color = TeamColors[1]; return true;
            case "VelaTeamColor2": color = TeamColors[2]; return true;
            case "VelaTeamColor3": color = TeamColors[3]; return true;
            case "VelaTeamColor4": color = TeamColors[4]; return true;
            case "VelaTeamColor5": color = TeamColors[5]; return true;
            case "VelaTeamColor6": color = TeamColors[6]; return true;
            case "VelaTeamColor7": color = TeamColors[7]; return true;
            case "VelaTeamColor8": color = TeamColors[8]; return true;
            case "VelaTeamColor9": color = TeamColors[9]; return true;
            case "VelaTeamColor10": color = TeamColors[10]; return true;
            case "VelaTeamColor11": color = TeamColors[11]; return true;
            case "VelaTeamColor0Dim": color = TeamColorsDim[0]; return true;
            case "VelaTeamColor1Dim": color = TeamColorsDim[1]; return true;
            case "VelaTeamColor2Dim": color = TeamColorsDim[2]; return true;
            case "VelaTeamColor3Dim": color = TeamColorsDim[3]; return true;
            case "VelaTeamColor4Dim": color = TeamColorsDim[4]; return true;
            case "VelaTeamColor5Dim": color = TeamColorsDim[5]; return true;
            case "VelaTeamColor6Dim": color = TeamColorsDim[6]; return true;
            case "VelaTeamColor7Dim": color = TeamColorsDim[7]; return true;
            case "VelaTeamColor8Dim": color = TeamColorsDim[8]; return true;
            case "VelaTeamColor9Dim": color = TeamColorsDim[9]; return true;
            case "VelaTeamColor10Dim": color = TeamColorsDim[10]; return true;
            case "VelaTeamColor11Dim": color = TeamColorsDim[11]; return true;
            case "VelaHeat1": color = Heat1; return true;
            case "VelaHeat2": color = Heat2; return true;
            case "VelaHeat3": color = Heat3; return true;
            case "VelaHeat4": color = Heat4; return true;
            case "VelaHeat5": color = Heat5; return true;
            case "VelaChartLabelBg": color = ChartLabelBg; return true;
            case "VelaScrollBarTrackFill": color = ScrollBarTrackFill; return true;
            case "VelaScrollBarThumbFill": color = ScrollBarThumbFill; return true;
            case "VelaScrollBarThumbFillPointerOver": color = ScrollBarThumbFillPointerOver; return true;
            case "VelaScrollBarThumbFillPressed": color = ScrollBarThumbFillPressed; return true;
            case "VelaScrollBarThumbFillDisabled": color = ScrollBarThumbFillDisabled; return true;
            case "VelaScrollBarArrowFill": color = ScrollBarArrowFill; return true;
            case "VelaScrollBarArrowFillPointerOver": color = ScrollBarArrowFillPointerOver; return true;
            case "VelaScrollBarArrowFillDisabled": color = ScrollBarArrowFillDisabled; return true;
            case "VelaScrollBarButtonBackgroundPointerOver": color = ScrollBarButtonBackgroundPointerOver; return true;
            case "VelaScrollBarButtonBackgroundPressed": color = ScrollBarButtonBackgroundPressed; return true;
            default:
                color = default;
                return false;
        }
    }

    /// <summary>
    /// 导出全部 <c>Vela*</c> 令牌的十六进制字典(不透明为 <c>#RRGGBB</c>,半透明为 <c>#AARRGGBB</c>,
    /// 与宿主 / 插件 IPC 通道口径一致)。
    /// </summary>
    public IReadOnlyDictionary<string, string> ToHexDictionary()
    {
        var dict = new Dictionary<string, string>(AllTokenKeys.Count, StringComparer.Ordinal);
        for (int i = 0; i < AllTokenKeys.Count; i++)
        {
            string key = AllTokenKeys[i];
            if (TryGetColor(key, out ColorRgba color))
            {
                dict[key] = ColorHex.ToArgbHex(color);
            }
        }
        return dict;
    }

    /// <summary>
    /// 导出全部 <c>Vela*</c> 令牌的 CSS 十六进制字典(不透明为 <c>#RRGGBB</c>,半透明为 <c>#RRGGBBAA</c>)。
    /// </summary>
    public IReadOnlyDictionary<string, string> ToCssHexDictionary()
    {
        var dict = new Dictionary<string, string>(AllTokenKeys.Count, StringComparer.Ordinal);
        for (int i = 0; i < AllTokenKeys.Count; i++)
        {
            string key = AllTokenKeys[i];
            if (TryGetColor(key, out ColorRgba color))
            {
                dict[key] = ColorHex.ToCssHex(color);
            }
        }
        return dict;
    }
}
