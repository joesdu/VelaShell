using System.Collections.Specialized;
using System.ComponentModel;
using VelaShell.Core.Resources;
using VelaShell.Services;
using VelaShell.ViewModels;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Platform.Abstractions;
using WowUI.Style;
using FireAndForget = VelaShell.Services.FireAndForget;

namespace VelaShell.Views.Settings;

/// <summary>X Server 设置页：引擎切换（内置 / VcXsrv）、可执行文件探测、显示号、窗口模式、剪贴板、键盘布局、安全策略、扩展、高级参数预览与启动策略。</summary>
public partial class XServerSettingsPage
{
    private const string VcXsrvInstallCommand = "winget install marha.VcXsrv";

    /// <summary>初始化 X Server 设置页。</summary>
    public XServerSettingsPage()
    {
    }

    /// <summary>以指定视图模型初始化 X Server 设置页。</summary>
    public XServerSettingsPage(SettingsViewModel viewModel)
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
        npcTargets.Add(viewModel.XServer);
    }

    private static string PageTitle => L("SetXServer_Title");
    private static string PageSubtitle => L("SetXServer_Subtitle");
    private static string EngineSectionTitle => L("SetXServer_SectionEngine");
    private static string EngineLabel => L("SetXServer_Engine");
    private static string EngineDesc => L("SetXServer_EngineDesc");
    private static string ProgramSectionTitle => L("SetXServer_SectionProgram");
    private static string ExecutableLabel => L("SetXServer_Executable");
    private static string ExecutableAutoPlaceholder => L("SetXServer_ExecutableAuto");
    private static string BrowseLabel => L("SetTransfer_Browse");
    private static string InstallHint => L("SetXServer_InstallHint");
    private static string InstallHintManual => L("SetXServer_InstallHintManual");
    private static string CopyLabel => L("Copy");
    private static string DisplaySectionTitle => L("SetXServer_SectionDisplay");
    private static string DisplayNumberLabel => L("SetXServer_DisplayNumber");
    private static string WindowModeLabel => L("SetXServer_WindowMode");
    private static string WindowModeDesc => L("SetXServer_WindowModeDesc");
    private static string CompositingManagerLabel => L("SetXServer_CompositingManager");
    private static string CompositingManagerDesc => L("SetXServer_CompositingManagerDesc");
    private static string ShowSourceLabel => L("SetXServer_ShowSource");
    private static string ShowSourceDesc => L("SetXServer_ShowSourceDesc");
    private static string ClipboardSectionTitle => L("SetXServer_SectionClipboard");
    private static string ClipboardLabel => L("SetXServer_Clipboard");
    private static string ClipboardDesc => L("SetXServer_ClipboardDesc");
    private static string CopyOnSelectionLabel => L("SetXServer_CopyOnSelection");
    private static string CopyOnSelectionDesc => L("SetXServer_CopyOnSelectionDesc");
    private static string KeyboardSectionTitle => L("SetXServer_SectionKeyboard");
    private static string KeyboardLayoutLabel => L("SetXServer_KeyboardLayout");
    private static string KeyboardLayoutDesc => L("SetXServer_KeyboardLayoutDesc");
    private static string HostInputMethodLabel => L("SetXServer_HostInputMethod");
    private static string HostInputMethodDesc => L("SetXServer_HostInputMethodDesc");
    private static string SecuritySectionTitle => L("SetXServer_SectionSecurity");
    private static string RestrictForwardedLabel => L("SetXServer_RestrictForwarded");
    private static string RestrictForwardedDesc => L("SetXServer_RestrictForwardedDesc");
    private static string DisplayPerSessionLabel => L("SetXServer_DisplayPerSession");
    private static string DisplayPerSessionDesc => L("SetXServer_DisplayPerSessionDesc");
    private static string ListenTcpLabel => L("SetXServer_ListenTcp");
    private static string ListenTcpDesc => L("SetXServer_ListenTcpDesc");
    private static string KeyboardModelLabel => L("SetXServer_KeyboardModel");
    private static string KeyboardModelDesc => L("SetXServer_KeyboardModelDesc");
    private static string KeyHookLabel => L("SetXServer_KeyHook");
    private static string KeyHookDesc => L("SetXServer_KeyHookDesc");
    private static string ExtensionsSectionTitle => L("SetXServer_SectionExtensions");
    private static string NativeOpenGlLabel => L("SetXServer_NativeOpenGl");
    private static string NativeOpenGlDesc => L("SetXServer_NativeOpenGlDesc");
    private static string DisableAccessControlLabel => L("SetXServer_DisableAccessControl");
    private static string DisableAccessControlDesc => L("SetXServer_DisableAccessControlDesc");
    private static string AdvancedSectionTitle => L("SetXServer_SectionAdvanced");
    private static string ExtraArgumentsLabel => L("SetXServer_ExtraArguments");
    private static string ExtraArgumentsDesc => L("SetXServer_ExtraArgumentsDesc");
    private static string HelpLabel => L("SetXServer_Help");
    private static string CommandPreviewLabel => L("SetXServer_CommandPreview");
    private static string StartupSectionTitle => L("SetXServer_SectionStartup");
    private static string StartOnLaunchLabel => L("SetXServer_StartOnLaunch");
    private static string StartOnLaunchDesc => L("SetXServer_StartOnLaunchDesc");
    private static string AutoStartForX11Label => L("SetXServer_AutoStartForX11");
    private static string AutoStartForX11Desc => L("SetXServer_AutoStartForX11Desc");
    private static string ShowTrayIconLabel => L("SetXServer_ShowTrayIcon");
    private static string ShowTrayIconDesc => L("SetXServer_ShowTrayIconDesc");

    private bool EngineSelectable => ViewModel?.XServerEngineSelectable ?? OperatingSystem.IsWindows();
    private int EngineIndex { get { TrackRevision(); return ViewModel?.XServerEngineIndex ?? 0; } }
    private bool UsesVcXsrv { get { TrackRevision(); return ViewModel?.XServerUsesVcXsrv ?? false; } }
    private bool UsesBuiltIn { get { TrackRevision(); return ViewModel?.XServerUsesBuiltIn ?? true; } }
    private bool TcpSelectable => ViewModel?.XServerTcpSelectable ?? !OperatingSystem.IsWindows();
    private string BuiltInNote { get { TrackRevision(); return ViewModel?.XServerBuiltInNote ?? string.Empty; } }
    private string DetectionText { get { TrackRevision(); return ViewModel?.XServerDetectionText ?? string.Empty; } }
    private string ExecutablePath { get { TrackRevision(); return ViewModel?.XServer.ExecutablePath ?? string.Empty; } }
    private bool ExecutableFound { get { TrackRevision(); return ViewModel?.XServerExecutableFound ?? false; } }
    private string DisplayNumberDesc { get { TrackRevision(); return ViewModel?.XServerDisplayNumberDesc ?? string.Empty; } }
    private int DisplayNumberIndex { get { TrackRevision(); return ViewModel?.XServerDisplayNumberIndex ?? 0; } }
    private int WindowModeIndex { get { TrackRevision(); return ViewModel?.XServerWindowModeIndex ?? 0; } }
    private bool CompositingManager { get { TrackRevision(); return ViewModel?.XServer.CompositingManager ?? true; } }
    private bool ShowWindowSource { get { TrackRevision(); return ViewModel?.XServer.ShowWindowSource ?? true; } }
    private bool ClipboardEnabled { get { TrackRevision(); return ViewModel?.XServer.Clipboard ?? true; } }
    private bool CopyOnSelection { get { TrackRevision(); return ViewModel?.XServer.CopyOnSelection ?? true; } }
    private int KeyboardLayoutIndex { get { TrackRevision(); return ViewModel?.XServerKeyboardLayoutIndex ?? 0; } }
    private bool UseHostInputMethod { get { TrackRevision(); return ViewModel?.XServer.UseHostInputMethod ?? true; } }
    private bool RestrictForwardedClients { get { TrackRevision(); return ViewModel?.XServer.RestrictForwardedClients ?? false; } }
    private bool DisplayPerSession { get { TrackRevision(); return ViewModel?.XServer.DisplayPerSession ?? false; } }
    private bool ListenTcpOnUnix { get { TrackRevision(); return ViewModel?.XServer.ListenTcpOnUnix ?? false; } }
    private int KeyboardModelIndex { get { TrackRevision(); return ViewModel?.XServerKeyboardModelIndex ?? 0; } }
    private bool KeyHook { get { TrackRevision(); return ViewModel?.XServer.KeyHook ?? false; } }
    private bool NativeOpenGl { get { TrackRevision(); return ViewModel?.XServer.NativeOpenGl ?? true; } }
    private bool DisableAccessControl { get { TrackRevision(); return ViewModel?.XServer.DisableAccessControl ?? false; } }
    private string ExtraArguments { get { TrackRevision(); return ViewModel?.XServer.ExtraArguments ?? string.Empty; } }
    private string CommandPreview { get { TrackRevision(); return ViewModel?.XServerCommandPreview ?? string.Empty; } }
    private bool StartOnLaunch { get { TrackRevision(); return ViewModel?.XServer.StartOnLaunch ?? false; } }
    private bool AutoStartForX11Forwarding { get { TrackRevision(); return ViewModel?.XServer.AutoStartForX11Forwarding ?? true; } }
    private bool ShowTrayIcon { get { TrackRevision(); return ViewModel?.XServer.ShowTrayIcon ?? true; } }

    private static IReadOnlyList<ArcSelectOption<int>> EngineOptions =>
    [
        new(0, L("SetXServer_EngineBuiltIn")),
        new(1, L("SetXServer_EngineVcXsrv"))
    ];

    private IReadOnlyList<ArcSelectOption<int>> DisplayNumberOptions
    {
        get
        {
            TrackRevision();
            string[] items = ViewModel?.XServerDisplayNumbers ?? [];
            var options = new ArcSelectOption<int>[items.Length];
            for (int i = 0; i < items.Length; i++)
            {
                options[i] = new ArcSelectOption<int>(i, items[i]);
            }
            return options;
        }
    }

    private static IReadOnlyList<ArcSelectOption<int>> WindowModeOptions =>
    [
        new(0, L("SetXServer_ModeMultiWindow")),
        new(1, L("SetXServer_ModeWindowed")),
        new(2, L("SetXServer_ModeNoDecoration")),
        new(3, L("SetXServer_ModeFullscreen")),
        new(4, L("SetXServer_ModeRootless"))
    ];

    private IReadOnlyList<ArcSelectOption<int>> KeyboardLayoutOptions
    {
        get
        {
            TrackRevision();
            XServerChoice[] items = ViewModel?.XServerKeyboardLayouts ?? [];
            var options = new ArcSelectOption<int>[items.Length];
            for (int i = 0; i < items.Length; i++)
            {
                options[i] = new ArcSelectOption<int>(i, items[i].Label);
            }
            return options;
        }
    }

    private IReadOnlyList<ArcSelectOption<int>> KeyboardModelOptions
    {
        get
        {
            XServerChoice[] items = ViewModel?.XServerKeyboardModels ?? [];
            var options = new ArcSelectOption<int>[items.Length];
            for (int i = 0; i < items.Length; i++)
            {
                options[i] = new ArcSelectOption<int>(i, items[i].Label);
            }
            return options;
        }
    }

    private void OnEngineIndexChanged(int value) { if (ViewModel is { } vm) vm.XServerEngineIndex = value; }
    private void OnExecutablePathChanged(string value) { if (ViewModel is { } vm) vm.XServer.ExecutablePath = value; }
    private void OnDisplayNumberIndexChanged(int value) { if (ViewModel is { } vm) vm.XServerDisplayNumberIndex = value; }
    private void OnWindowModeIndexChanged(int value) { if (ViewModel is { } vm) vm.XServerWindowModeIndex = value; }
    private void OnCompositingManagerChanged(bool value) { if (ViewModel is { } vm) vm.XServer.CompositingManager = value; }
    private void OnShowWindowSourceChanged(bool value) { if (ViewModel is { } vm) vm.XServer.ShowWindowSource = value; }
    private void OnClipboardEnabledChanged(bool value) { if (ViewModel is { } vm) vm.XServer.Clipboard = value; }
    private void OnCopyOnSelectionChanged(bool value) { if (ViewModel is { } vm) vm.XServer.CopyOnSelection = value; }
    private void OnKeyboardLayoutIndexChanged(int value) { if (ViewModel is { } vm) vm.XServerKeyboardLayoutIndex = value; }
    private void OnUseHostInputMethodChanged(bool value) { if (ViewModel is { } vm) vm.XServer.UseHostInputMethod = value; }
    private void OnRestrictForwardedChanged(bool value) { if (ViewModel is { } vm) vm.XServer.RestrictForwardedClients = value; }
    private void OnDisplayPerSessionChanged(bool value) { if (ViewModel is { } vm) vm.XServer.DisplayPerSession = value; }
    private void OnListenTcpChanged(bool value) { if (ViewModel is { } vm) vm.XServer.ListenTcpOnUnix = value; }
    private void OnKeyboardModelIndexChanged(int value) { if (ViewModel is { } vm) vm.XServerKeyboardModelIndex = value; }
    private void OnKeyHookChanged(bool value) { if (ViewModel is { } vm) vm.XServer.KeyHook = value; }
    private void OnNativeOpenGlChanged(bool value) { if (ViewModel is { } vm) vm.XServer.NativeOpenGl = value; }
    private void OnDisableAccessControlChanged(bool value) { if (ViewModel is { } vm) vm.XServer.DisableAccessControl = value; }
    private void OnExtraArgumentsChanged(string value) { if (ViewModel is { } vm) vm.XServer.ExtraArguments = value; }
    private void OnStartOnLaunchChanged(bool value) { if (ViewModel is { } vm) vm.XServer.StartOnLaunch = value; }
    private void OnAutoStartForX11Changed(bool value) { if (ViewModel is { } vm) vm.XServer.AutoStartForX11Forwarding = value; }
    private void OnShowTrayIconChanged(bool value) { if (ViewModel is { } vm) vm.XServer.ShowTrayIcon = value; }

    private static void HandleCopyInstallCmd() => FireAndForget.Run(async () =>
    {
        _ = await VelaUiHost.Clipboard.SetTextAsync(VcXsrvInstallCommand);
    });

    private void HandleCopyCommandPreview() => FireAndForget.Run(async () =>
    {
        if (!string.IsNullOrEmpty(CommandPreview))
        {
            _ = await VelaUiHost.Clipboard.SetTextAsync(CommandPreview);
        }
    });

    private void HandleBrowseExecutable() => FireAndForget.Run(async () =>
    {
        if (ViewModel is not { } vm)
        {
            return;
        }
        string? startDir = StorageDefaults.ExistingDirectory(Path.GetDirectoryName(vm.XServer.ExecutablePath))
                           ?? StorageDefaults.ExistingDirectory(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
        IReadOnlyList<SelectedFileInfo> files = await VelaUiHost.FileDialogs.ShowOpenFileDialogAsync(new OpenFileDialogOptions
        {
            Title = Strings.Get("SetXServer_SelectExecutableTitle"),
            AllowMultiple = false,
            InitialDirectory = startDir,
            Filters = [new FileDialogFilter(Strings.Get("SetTransfer_ExecutableFilter"), ["exe"])],
            OwnerWindowHandle = OwnerSession?.Window.NativeWindowHandle ?? 0
        });
        if (files.Count > 0 && !string.IsNullOrEmpty(files[0].Path))
        {
            vm.XServer.ExecutablePath = files[0].Path;
        }
    });

    private void HandleHelpClick() => FireAndForget.Run(async () =>
    {
        await XServerHelpDialog.ShowAsync(OwnerSession);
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
