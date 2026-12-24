using System.Collections.Specialized;
using System.ComponentModel;
using VelaShell.Core.Models;
using VelaShell.Core.Resources;
using VelaShell.Services;
using VelaShell.ViewModels;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Platform.Abstractions;
using WowUI.Style;
using FireAndForget = VelaShell.Services.FireAndForget;

namespace VelaShell.Views.Settings;

/// <summary>终端设置页：字体/字号/行高、行号与折叠边栏、终端类型与编码、光标、响铃、会话集成、本地终端、滚动、选择复制与输入行为。</summary>
public partial class TerminalSettingsPage
{
    /// <summary>初始化终端设置页。</summary>
    public TerminalSettingsPage()
    {
    }

    /// <summary>以指定视图模型初始化终端设置页。</summary>
    public TerminalSettingsPage(SettingsViewModel viewModel)
    {
        ViewModel = viewModel;
    }

    /// <inheritdoc />
    protected override void CollectWatches(
        SettingsViewModel viewModel,
        ICollection<INotifyPropertyChanged> npcTargets,
        ICollection<INotifyCollectionChanged> nccTargets)
    {
        npcTargets.Add(viewModel);
        npcTargets.Add(viewModel.TerminalBehavior);
    }

    private static string PageTitle => L("SetTerm_Title");
    private static string PageSubtitle => L("SetTerm_Subtitle");
    private static string FontDisplaySectionTitle => L("SetTerm_FontDisplaySection");
    private static string FontLabel => L("SetTerm_Font");
    private static string FontDesc => L("SetTerm_FontDesc");
    private static string FontSizeLabel => L("FontSize");
    private static string LineHeightLabel => L("SetTerm_LineHeight");
    private static string LineHeightDesc => L("SetTerm_LineHeightDesc");
    private static string PaddingLabel => L("SetTerm_Padding");
    private static string PaddingDesc => L("SetTerm_PaddingDesc");
    private static string AutoOpenSftpLabel => L("SetTerm_AutoOpenSftp");
    private static string AutoOpenSftpDesc => L("SetTerm_AutoOpenSftpDesc");
    private static string ShowLineTimestampLabel => L("SetTerm_ShowLineTimestamp");
    private static string ShowLineTimestampDesc => L("SetTerm_ShowLineTimestampDesc");
    private static string ShowLineTimestampMillisLabel => L("SetTerm_ShowLineTimestampMillis");
    private static string ShowLineTimestampMillisDesc => L("SetTerm_ShowLineTimestampMillisDesc");
    private static string ShowLineNumberLabel => L("SetTerm_ShowLineNumber");
    private static string ShowLineNumberDesc => L("SetTerm_ShowLineNumberDesc");
    private static string ShowFoldGuideLineLabel => L("SetTerm_ShowFoldGuideLine");
    private static string ShowFoldGuideLineDesc => L("SetTerm_ShowFoldGuideLineDesc");
    private static string ShowFoldMarkerLabel => L("SetTerm_ShowFoldMarker");
    private static string ShowFoldMarkerDesc => L("SetTerm_ShowFoldMarkerDesc");
    private static string GutterBlankLabel => L("SetTerm_GutterBlank");
    private static string GutterBlankDesc => L("SetTerm_GutterBlankDesc");
    private static string TypeEncodingSectionTitle => L("SetTerm_TypeEncodingSection");
    private static string TermTypeLabel => L("SetTerm_TermType");
    private static string TermTypeDesc => L("SetTerm_TermTypeDesc");
    private static string OutputEncodingLabel => L("SetTerm_OutputEncoding");
    private static string OutputEncodingDesc => L("SetTerm_OutputEncodingDesc");
    private static string CursorSectionTitle => L("SetTerm_CursorSection");
    private static string CursorStyleLabel => L("SetTerm_CursorStyle");
    private static string CursorStyleDesc => L("SetTerm_CursorStyleDesc");
    private static string CursorBlinkLabel => L("SetTerm_CursorBlink");
    private static string BellSectionTitle => L("SetTerm_BellSection");
    private static string BellBehaviorLabel => L("SetTerm_BellBehavior");
    private static string BellBehaviorDesc => L("SetTerm_BellBehaviorDesc");
    private static string TabFlashAlertLabel => L("SetTerm_TabFlashAlert");
    private static string TabFlashAlertDesc => L("SetTerm_TabFlashAlertDesc");
    private static string RemoteClipboardLabel => L("SetTerm_RemoteClipboard");
    private static string RemoteClipboardDesc => L("SetTerm_RemoteClipboardDesc");
    private static string SessionsSectionTitle => L("Sessions");
    private static string StartupCommandLabel => L("SetTerm_StartupCommand");
    private static string StartupCommandDesc => L("SetTerm_StartupCommandDesc");
    private static string StartupCommandPlaceholder => L("SetTerm_StartupCommandPlaceholder");
    private static string ReportWorkingDirectoryLabel => L("SetTerm_ReportWorkingDirectory");
    private static string ReportWorkingDirectoryDesc => L("SetTerm_ReportWorkingDirectoryDesc");
    private static string ShellIntegrationLabel => L("SetTerm_ShellIntegration");
    private static string ShellIntegrationDesc => L("SetTerm_ShellIntegrationDesc");
    private static string CopyLabel => L("Copy");
    private static string LocalShellSectionTitle => L("SetTerm_LocalShellSection");
    private static string DefaultLocalShellLabel => L("SetTerm_DefaultLocalShell");
    private static string DefaultLocalShellDesc => L("SetTerm_DefaultLocalShellDesc");
    private static string TabPlusActionLabel => L("SetTerm_TabPlusAction");
    private static string TabPlusActionDesc => L("SetTerm_TabPlusActionDesc");
    private static string LocalShellStartupDirLabel => L("SetTerm_LocalShellStartupDir");
    private string LocalShellStartupDirDesc => L(IsWindowsHost ? "SetTerm_LocalShellStartupDirDesc" : "SetTerm_LocalShellStartupDirDescUnix");
    private static string BrowseLabel => L("SetTransfer_Browse");
    private static string WslStartupDirLabel => L("SetTerm_WslStartupDir");
    private static string WslStartupDirDesc => L("SetTerm_WslStartupDirDesc");
    private static string ShowElevatedShellsLabel => L("SetTerm_ShowElevatedShells");
    private static string ShowElevatedShellsDesc => L("SetTerm_ShowElevatedShellsDesc");
    private static string ScrollSectionTitle => L("SetTerm_ScrollSection");
    private static string ScrollOnOutputLabel => L("SetTerm_ScrollOnOutput");
    private static string ScrollOnOutputDesc => L("SetTerm_ScrollOnOutputDesc");
    private static string ScrollOnKeystrokeLabel => L("SetTerm_ScrollOnKeystroke");
    private static string AlternateScrollLabel => L("SetTerm_AlternateScroll");
    private static string AlternateScrollDesc => L("SetTerm_AlternateScrollDesc");
    private static string ScrollbackLinesLabel => L("ScrollbackLines");
    private static string ScrollbackDesc => L("SetTerm_ScrollbackDesc");
    private static string SelectionSectionTitle => L("SetTerm_SelectionSection");
    private static string CopyOnSelectLabel => L("SetTerm_CopyOnSelect");
    private static string CopyOnSelectDesc => L("SetTerm_CopyOnSelectDesc");
    private static string RightClickPasteLabel => L("SetTerm_RightClickPaste");
    private static string RightClickPasteDesc => L("SetTerm_RightClickPasteDesc");
    private static string TrimCopyWhitespaceLabel => L("SetTerm_TrimCopyWhitespace");
    private static string DoubleClickSelectWordLabel => L("SetTerm_DoubleClickSelectWord");
    private static string InputSectionTitle => L("SetTerm_InputSection");
    private static string ConfirmMultilinePasteLabel => L("SetTerm_ConfirmMultilinePaste");
    private static string ConfirmMultilinePasteDesc => L("SetTerm_ConfirmMultilinePasteDesc");
    private static string DirectoryCompletionLabel => L("SetTerm_DirectoryCompletion");
    private static string DirectoryCompletionDesc => L("SetTerm_DirectoryCompletionDesc");
    private static string ImeSupportLabel => L("SetTerm_ImeSupport");
    private static string ImeSupportDesc => L("SetTerm_ImeSupportDesc");
    private static string LocalEchoLabel => L("SetTerm_LocalEcho");
    private static string LocalEchoDesc => L("SetTerm_LocalEchoDesc");
    private static string CtrlCCopyLabel => L("SetTerm_CtrlCCopy");
    private static string CtrlCCopyDesc => L("SetTerm_CtrlCCopyDesc");
    private static string MacOptionKeyLabel => L("SetTerm_MacOptionKey");
    private static string MacOptionKeyDesc => L("SetTerm_MacOptionKeyDesc");

    private static string HomePathPlaceholder => UserPathResolver.Home;
    private static string ShellIntegrationBash => SettingsViewModel.ShellIntegrationBash;
    private static string ShellIntegrationZsh => SettingsViewModel.ShellIntegrationZsh;

    private string TerminalFont { get { TrackRevision(); return ViewModel?.TerminalFont ?? "Cascadia Mono"; } }
    private decimal TerminalFontSize { get { TrackRevision(); return ViewModel?.TerminalFontSize ?? 14; } }
    private decimal LineHeight { get { TrackRevision(); return (decimal)(ViewModel?.TerminalBehavior.LineHeight ?? 1.0); } }
    private decimal Padding { get { TrackRevision(); return (decimal)(ViewModel?.TerminalBehavior.Padding ?? 0); } }
    private bool AutoOpenFileBrowser { get { TrackRevision(); return ViewModel?.TerminalBehavior.AutoOpenFileBrowser ?? false; } }
    private bool ShowLineTimestamp { get { TrackRevision(); return ViewModel?.TerminalBehavior.ShowLineTimestamp ?? false; } }
    private bool ShowLineTimestampMillis { get { TrackRevision(); return ViewModel?.TerminalBehavior.ShowLineTimestampMillis ?? false; } }
    private bool ShowLineNumber { get { TrackRevision(); return ViewModel?.TerminalBehavior.ShowLineNumber ?? false; } }
    private bool ShowFoldGuideLine { get { TrackRevision(); return ViewModel?.TerminalBehavior.ShowFoldGuideLine ?? false; } }
    private bool ShowFoldMarker { get { TrackRevision(); return ViewModel?.TerminalBehavior.ShowFoldMarker ?? false; } }
    private bool GutterBlank { get { TrackRevision(); return ViewModel?.TerminalBehavior.GutterBlank ?? false; } }

    private string TerminalType { get { TrackRevision(); return ViewModel?.TerminalType ?? "xterm-256color"; } }
    private IReadOnlyList<ArcSelectOption<string>> TerminalTypeOptions
    {
        get
        {
            string[] items = ViewModel?.AvailableTerminalTypes ?? [];
            var options = new ArcSelectOption<string>[items.Length];
            for (int i = 0; i < items.Length; i++)
            {
                options[i] = new ArcSelectOption<string>(items[i], items[i]);
            }
            return options;
        }
    }

    private string TerminalEncoding { get { TrackRevision(); return ViewModel?.TerminalEncoding ?? "UTF-8"; } }
    private IReadOnlyList<ArcSelectOption<string>> EncodingOptions
    {
        get
        {
            string[] items = ViewModel?.AvailableEncodings ?? [];
            var options = new ArcSelectOption<string>[items.Length];
            for (int i = 0; i < items.Length; i++)
            {
                options[i] = new ArcSelectOption<string>(items[i], items[i]);
            }
            return options;
        }
    }

    private int CursorStyleIndex { get { TrackRevision(); return ViewModel?.CursorStyleIndex ?? 0; } }
    private static IReadOnlyList<ArcSelectOption<int>> CursorStyleOptions =>
    [
        new(0, L("SetTerm_CursorBar")),
        new(1, L("SetTerm_CursorBlock")),
        new(2, L("SetTerm_CursorUnderline"))
    ];

    private bool CursorBlink { get { TrackRevision(); return ViewModel?.TerminalBehavior.CursorBlink ?? true; } }

    private int BellModeIndex { get { TrackRevision(); return ViewModel?.BellModeIndex ?? 0; } }
    private static IReadOnlyList<ArcSelectOption<int>> BellModeOptions =>
    [
        new(0, L("SetTerm_BellSound")),
        new(1, L("SetTerm_BellNone")),
        new(2, L("SetTerm_BellVisual"))
    ];

    private bool TabFlashAlert { get { TrackRevision(); return ViewModel?.TerminalBehavior.TabFlashAlert ?? false; } }
    private bool AllowRemoteClipboardWrite { get { TrackRevision(); return ViewModel?.TerminalBehavior.AllowRemoteClipboardWrite ?? false; } }
    private string StartupCommand { get { TrackRevision(); return ViewModel?.TerminalBehavior.StartupCommand ?? string.Empty; } }
    private bool ReportWorkingDirectory { get { TrackRevision(); return ViewModel?.TerminalBehavior.ReportWorkingDirectory ?? false; } }

    private bool HasLocalShells { get { TrackRevision(); return ViewModel?.HasLocalShells ?? false; } }
    private bool IsWindowsHost => ViewModel?.IsWindowsHost ?? OperatingSystem.IsWindows();
    private bool HasWsl { get { TrackRevision(); return ViewModel?.HasWsl ?? false; } }
    private bool HasElevatedLocalShells => ViewModel?.HasElevatedLocalShells ?? false;
    private string SelectedLocalShellId { get { TrackRevision(); return ViewModel?.SelectedLocalShell?.Id ?? string.Empty; } }
    private IReadOnlyList<ArcSelectOption<string>> LocalShellOptions
    {
        get
        {
            TrackRevision();
            IReadOnlyList<LocalShellChoice> items = ViewModel?.AvailableLocalShells ?? [];
            var options = new ArcSelectOption<string>[items.Count];
            for (int i = 0; i < items.Count; i++)
            {
                options[i] = new ArcSelectOption<string>(items[i].Id, items[i].Name);
            }
            return options;
        }
    }

    private int TabPlusActionIndex { get { TrackRevision(); return ViewModel?.TabPlusActionIndex ?? 0; } }
    private static IReadOnlyList<ArcSelectOption<int>> TabPlusActionOptions =>
    [
        new(0, L("SetTerm_TabPlusConnection")),
        new(1, L("SetTerm_TabPlusLocalShell"))
    ];

    private string LocalShellStartupDirectory { get { TrackRevision(); return ViewModel?.TerminalBehavior.LocalShellStartupDirectory ?? string.Empty; } }
    private string WslStartupDirectory { get { TrackRevision(); return ViewModel?.TerminalBehavior.WslStartupDirectory ?? string.Empty; } }
    private bool ShowElevatedLocalShells { get { TrackRevision(); return ViewModel?.TerminalBehavior.ShowElevatedLocalShells ?? false; } }

    private bool ScrollOnOutput { get { TrackRevision(); return ViewModel?.TerminalBehavior.ScrollOnOutput ?? true; } }
    private bool ScrollOnKeystroke { get { TrackRevision(); return ViewModel?.TerminalBehavior.ScrollOnKeystroke ?? true; } }
    private bool AlternateScroll { get { TrackRevision(); return ViewModel?.TerminalBehavior.AlternateScroll ?? true; } }
    private decimal ScrollbackLines { get { TrackRevision(); return ViewModel?.ScrollbackLines ?? 10000; } }

    private bool CopyOnSelect { get { TrackRevision(); return ViewModel?.TerminalBehavior.CopyOnSelect ?? false; } }
    private bool RightClickPaste { get { TrackRevision(); return ViewModel?.TerminalBehavior.RightClickPaste ?? false; } }
    private bool TrimTrailingWhitespaceOnCopy { get { TrackRevision(); return ViewModel?.TerminalBehavior.TrimTrailingWhitespaceOnCopy ?? true; } }
    private bool DoubleClickSelectsWord { get { TrackRevision(); return ViewModel?.TerminalBehavior.DoubleClickSelectsWord ?? true; } }

    private bool ConfirmMultilinePaste { get { TrackRevision(); return ViewModel?.TerminalBehavior.ConfirmMultilinePaste ?? true; } }
    private bool DirectoryCompletion { get { TrackRevision(); return ViewModel?.TerminalBehavior.DirectoryCompletion ?? true; } }
    private bool ImeSupport { get { TrackRevision(); return ViewModel?.TerminalBehavior.ImeSupport ?? true; } }
    private bool LocalEcho { get { TrackRevision(); return ViewModel?.TerminalBehavior.LocalEcho ?? false; } }
    private bool CtrlCCopiesWhenSelected { get { TrackRevision(); return ViewModel?.TerminalBehavior.CtrlCCopiesWhenSelected ?? false; } }

    private bool IsMacOSHost => ViewModel?.IsMacOSHost ?? OperatingSystem.IsMacOS();
    private int MacOptionKeyIndex { get { TrackRevision(); return ViewModel?.MacOptionKeyIndex ?? 0; } }
    private static IReadOnlyList<ArcSelectOption<int>> MacOptionKeyOptions =>
    [
        new(0, L("SetTerm_MacOptionKeyOff")),
        new(1, L("SetTerm_MacOptionKeyLeft")),
        new(2, L("SetTerm_MacOptionKeyRight")),
        new(3, L("SetTerm_MacOptionKeyBoth"))
    ];

    private void OnTerminalFontChanged(string value) { if (ViewModel is { } vm) vm.TerminalFont = value; }
    private void OnTerminalFontSizeChanged(decimal value) { if (ViewModel is { } vm) vm.TerminalFontSize = (int)value; }
    private void OnLineHeightChanged(decimal value) { if (ViewModel is { } vm) vm.TerminalBehavior.LineHeight = (double)value; }
    private void OnPaddingChanged(decimal value) { if (ViewModel is { } vm) vm.TerminalBehavior.Padding = (int)value; }
    private void OnAutoOpenFileBrowserChanged(bool value) { if (ViewModel is { } vm) vm.TerminalBehavior.AutoOpenFileBrowser = value; }
    private void OnShowLineTimestampChanged(bool value) { if (ViewModel is { } vm) vm.TerminalBehavior.ShowLineTimestamp = value; }
    private void OnShowLineTimestampMillisChanged(bool value) { if (ViewModel is { } vm) vm.TerminalBehavior.ShowLineTimestampMillis = value; }
    private void OnShowLineNumberChanged(bool value) { if (ViewModel is { } vm) vm.TerminalBehavior.ShowLineNumber = value; }
    private void OnShowFoldGuideLineChanged(bool value) { if (ViewModel is { } vm) vm.TerminalBehavior.ShowFoldGuideLine = value; }
    private void OnShowFoldMarkerChanged(bool value) { if (ViewModel is { } vm) vm.TerminalBehavior.ShowFoldMarker = value; }
    private void OnGutterBlankChanged(bool value) { if (ViewModel is { } vm) vm.TerminalBehavior.GutterBlank = value; }
    private void OnTerminalTypeChanged(string? value) { if (ViewModel is { } vm && !string.IsNullOrEmpty(value)) vm.TerminalType = value; }
    private void OnTerminalEncodingChanged(string? value) { if (ViewModel is { } vm && !string.IsNullOrEmpty(value)) vm.TerminalEncoding = value; }
    private void OnCursorStyleChanged(int value) { if (ViewModel is { } vm) vm.CursorStyleIndex = value; }
    private void OnCursorBlinkChanged(bool value) { if (ViewModel is { } vm) vm.TerminalBehavior.CursorBlink = value; }
    private void OnBellModeChanged(int value) { if (ViewModel is { } vm) vm.BellModeIndex = value; }
    private void OnTabFlashAlertChanged(bool value) { if (ViewModel is { } vm) vm.TerminalBehavior.TabFlashAlert = value; }
    private void OnAllowRemoteClipboardWriteChanged(bool value) { if (ViewModel is { } vm) vm.TerminalBehavior.AllowRemoteClipboardWrite = value; }
    private void OnStartupCommandChanged(string value) { if (ViewModel is { } vm) vm.TerminalBehavior.StartupCommand = value; }
    private void OnReportWorkingDirectoryChanged(bool value) { if (ViewModel is { } vm) vm.TerminalBehavior.ReportWorkingDirectory = value; }
    private void OnTabPlusActionChanged(int value) { if (ViewModel is { } vm) vm.TabPlusActionIndex = value; }
    private void OnLocalShellStartupDirChanged(string value) { if (ViewModel is { } vm) vm.TerminalBehavior.LocalShellStartupDirectory = value; }
    private void OnWslStartupDirChanged(string value) { if (ViewModel is { } vm) vm.TerminalBehavior.WslStartupDirectory = value; }
    private void OnShowElevatedLocalShellsChanged(bool value) { if (ViewModel is { } vm) vm.TerminalBehavior.ShowElevatedLocalShells = value; }
    private void OnScrollOnOutputChanged(bool value) { if (ViewModel is { } vm) vm.TerminalBehavior.ScrollOnOutput = value; }
    private void OnScrollOnKeystrokeChanged(bool value) { if (ViewModel is { } vm) vm.TerminalBehavior.ScrollOnKeystroke = value; }
    private void OnAlternateScrollChanged(bool value) { if (ViewModel is { } vm) vm.TerminalBehavior.AlternateScroll = value; }
    private void OnScrollbackLinesChanged(decimal value) { if (ViewModel is { } vm) vm.ScrollbackLines = (int)value; }
    private void OnCopyOnSelectChanged(bool value) { if (ViewModel is { } vm) vm.TerminalBehavior.CopyOnSelect = value; }
    private void OnRightClickPasteChanged(bool value) { if (ViewModel is { } vm) vm.TerminalBehavior.RightClickPaste = value; }
    private void OnTrimTrailingWhitespaceChanged(bool value) { if (ViewModel is { } vm) vm.TerminalBehavior.TrimTrailingWhitespaceOnCopy = value; }
    private void OnDoubleClickSelectsWordChanged(bool value) { if (ViewModel is { } vm) vm.TerminalBehavior.DoubleClickSelectsWord = value; }
    private void OnConfirmMultilinePasteChanged(bool value) { if (ViewModel is { } vm) vm.TerminalBehavior.ConfirmMultilinePaste = value; }
    private void OnDirectoryCompletionChanged(bool value) { if (ViewModel is { } vm) vm.TerminalBehavior.DirectoryCompletion = value; }
    private void OnImeSupportChanged(bool value) { if (ViewModel is { } vm) vm.TerminalBehavior.ImeSupport = value; }
    private void OnLocalEchoChanged(bool value) { if (ViewModel is { } vm) vm.TerminalBehavior.LocalEcho = value; }
    private void OnCtrlCCopiesChanged(bool value) { if (ViewModel is { } vm) vm.TerminalBehavior.CtrlCCopiesWhenSelected = value; }
    private void OnMacOptionKeyChanged(int value) { if (ViewModel is { } vm) vm.MacOptionKeyIndex = value; }

    private void OnSelectedLocalShellChanged(string? id)
    {
        if (ViewModel is not { } vm)
        {
            return;
        }
        LocalShellChoice? match = vm.AvailableLocalShells.FirstOrDefault(
            c => string.Equals(c.Id, id ?? string.Empty, StringComparison.OrdinalIgnoreCase));
        if (match is not null)
        {
            vm.SelectedLocalShell = match;
        }
    }

    private static void HandleCopyBashIntegration() => FireAndForget.Run(async () =>
    {
        _ = await VelaUiHost.Clipboard.SetTextAsync(SettingsViewModel.ShellIntegrationBash);
    });

    private static void HandleCopyZshIntegration() => FireAndForget.Run(async () =>
    {
        _ = await VelaUiHost.Clipboard.SetTextAsync(SettingsViewModel.ShellIntegrationZsh);
    });

    private void HandleBrowseLocalShellStartupDir() => FireAndForget.Run(async () =>
    {
        if (ViewModel is not { } viewModel)
        {
            return;
        }
        string expanded = Environment.ExpandEnvironmentVariables(viewModel.TerminalBehavior.LocalShellStartupDirectory ?? string.Empty);
        string? startDir = StorageDefaults.ExistingDirectory(UserPathResolver.ResolveOrHome(expanded))
                           ?? StorageDefaults.HomeDirectory();
        IReadOnlyList<string> folders = await VelaUiHost.FileDialogs.ShowOpenFolderDialogAsync(new OpenFolderDialogOptions
        {
            Title = Strings.Get("SetTerm_SelectStartupFolder"),
            AllowMultiple = false,
            InitialDirectory = startDir,
            OwnerWindowHandle = OwnerSession?.Window.NativeWindowHandle ?? 0
        });
        if (folders.Count > 0 && !string.IsNullOrEmpty(folders[0]))
        {
            viewModel.TerminalBehavior.LocalShellStartupDirectory = folders[0];
            viewModel.RaisePropertyChangedForTerminalBehavior();
            BumpRevision();
        }
    });

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables) =>
        BeginPageBuild(ref ctx, ref disposables);

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables) =>
        CompletePageBuild(ref ctx, rootNode, ref disposables);

    /// <inheritdoc />
    protected override void RegisterOwnStyleSheet(
        NodeArena arena,
        in ResolvedTheme theme,
        StyleSheetCache cache,
        ArcConfigProvider? config)
    {
        ArcGlobalToken token = ResolveArcToken(in theme, config, out uint patchHash);
        ActiveStyleSheet = RegisterGeneratedStyleSheet(arena, in theme, in token, cache, patchHash);
    }
}
