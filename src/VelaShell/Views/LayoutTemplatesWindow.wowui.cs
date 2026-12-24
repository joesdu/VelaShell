using System.Collections.Specialized;
using System.ComponentModel;
using VelaShell.Core.Resources;
using VelaShell.Localization;
using VelaShell.Services;
using VelaShell.ViewModels;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Desktop;
using WowUI.Platform.Abstractions;
using WowUI.Style;
using FireAndForget = VelaShell.Services.FireAndForget;

namespace VelaShell.Views;

/// <summary>「管理布局模板」窗口: 打开、用当前布局覆盖、重命名、删除、保存当前布局、导出与导入模板。</summary>
public partial class LayoutTemplatesWindow
{
    internal sealed record TemplateRowItem(string Key, LayoutTemplateItemViewModel Item, bool IsSelected);

    private readonly ArcScopedState<int> _vmRevision = new(0);
    private readonly ArcScopedState<LayoutTemplateItemViewModel?> _selectedTemplate = new(null);
    private readonly ILayoutTemplateDialogs _dialogs;
    private LayoutTemplatesViewModel? _viewModel;

    /// <summary>构造无参布局模板管理窗口。</summary>
    public LayoutTemplatesWindow()
    {
        _dialogs = new WindowLayoutTemplateDialogs(() => WindowSession);
        Closed += HandleClosed;
    }

    /// <summary>使用指定视图模型构造布局模板管理窗口。</summary>
    public LayoutTemplatesWindow(LayoutTemplatesViewModel viewModel)
        : this()
    {
        ViewModel = viewModel;
    }

    /// <summary>绑定的布局模板视图模型。</summary>
    public LayoutTemplatesViewModel? ViewModel
    {
        get => _viewModel;
        set
        {
            if (ReferenceEquals(_viewModel, value))
            {
                return;
            }
            DetachViewModel();
            _viewModel = value;
            AttachViewModel();
            BumpRevision();
        }
    }

    /// <summary>通用数据上下文兼容属性。</summary>
    public object? DataContext
    {
        get => ViewModel;
        set => ViewModel = value as LayoutTemplatesViewModel;
    }

    /// <summary>窗口是否仍处于打开状态。</summary>
    public bool IsOpen => WindowSession is { IsClosed: false };

    /// <summary>以独立工具窗口打开布局模板管理窗口。</summary>
    public WowUIDesktopSession? Open(WowUIDesktopSession? owner = null)
    {
        if (WindowSession is { IsClosed: false } existing)
        {
            Activate();
            return existing;
        }
        return VelaWindowHost.OpenToolWindow(
            this,
            Strings.Get("LayoutTemplate_Title"),
            width: 640,
            height: 460,
            minWidth: 480f,
            minHeight: 320f,
            owner: owner);
    }

    /// <summary><see cref="Open" /> 的兼容别名。</summary>
    public WowUIDesktopSession? Show(WowUIDesktopSession? owner = null) => Open(owner);

    /// <summary>激活并还原窗口。</summary>
    public void Activate()
    {
        if (WindowSession is not { IsClosed: false } session)
        {
            return;
        }
        if (session.Window.WindowState == WindowVisualState.Minimized)
        {
            session.Window.Restore();
        }
        session.Window.PostWakeUp();
        session.Pipeline.RequestFrame();
    }

    /// <summary>请求关闭窗口。</summary>
    public void Close() => RequestClose();

    private static string TitleText => LocalizedStrings.Instance["LayoutTemplate_Title"];
    private static string ManageHintText => LocalizedStrings.Instance["LayoutTemplate_ManageHint"];
    private static string NoneText => LocalizedStrings.Instance["LayoutTemplate_None"];
    private static string OpenTipText => LocalizedStrings.Instance["LayoutTemplate_Open"];
    private static string OverwriteTipText => LocalizedStrings.Instance["LayoutTemplate_Overwrite"];
    private static string RenameTipText => LocalizedStrings.Instance["Rename"];
    private static string DeleteTipText => LocalizedStrings.Instance["Delete"];
    private static string ExportLabel => LocalizedStrings.Instance["LayoutTemplate_Export"];
    private static string ImportLabel => LocalizedStrings.Instance["LayoutTemplate_Import"];
    private static string SaveCurrentLabel => LocalizedStrings.Instance["LayoutTemplate_SaveCurrent"];

    private static ColorRgba AccentColor => VelaUiHost.ThemeState.Tokens.Value.Accent;
    private static ColorRgba TertiaryColor => VelaUiHost.ThemeState.Tokens.Value.TextTertiary;
    private static ColorRgba SecondaryTextColor => VelaUiHost.ThemeState.Tokens.Value.TextSecondary;
    private static ColorRgba DangerColor => VelaUiHost.ThemeState.Tokens.Value.Error;
    private static ColorRgba AccentForegroundColor => VelaUiHost.ThemeState.Tokens.Value.AccentForeground;

    private bool HasTemplates
    {
        get
        {
            _ = _vmRevision.Value;
            return _viewModel?.HasTemplates == true;
        }
    }

    private IReadOnlyList<TemplateRowItem> TemplateItems
    {
        get
        {
            _ = _vmRevision.Value;
            if (_viewModel is not { Templates: { Count: > 0 } templates })
            {
                return [];
            }
            LayoutTemplateItemViewModel? selected = _selectedTemplate.Value;
            var result = new TemplateRowItem[templates.Count];
            for (int i = 0; i < templates.Count; i++)
            {
                LayoutTemplateItemViewModel item = templates[i];
                result[i] = new TemplateRowItem($"{item.Template.Id}:{i}", item, ReferenceEquals(item, selected));
            }
            return result;
        }
    }

    private void SelectTemplate(LayoutTemplateItemViewModel item) => _selectedTemplate.Value = item;

    private void HandleSaveCurrent() => FireAndForget.Run(async () =>
    {
        if (_viewModel is { } vm)
        {
            await vm.SaveCurrentAsync(_dialogs);
        }
    });

    private void HandleExport() => FireAndForget.Run(async () =>
    {
        if (_viewModel is { } vm)
        {
            await vm.ExportAsync(_dialogs);
        }
    });

    private void HandleImport() => FireAndForget.Run(async () =>
    {
        if (_viewModel is { } vm)
        {
            await vm.ImportAsync(_dialogs);
        }
    });

    private void HandleOpen(LayoutTemplateItemViewModel item) => FireAndForget.Run(async () =>
    {
        if (_viewModel is { } vm)
        {
            await vm.OpenAsync(item, _dialogs);
        }
    });

    private void HandleOverwrite(LayoutTemplateItemViewModel item) => FireAndForget.Run(async () =>
    {
        if (_viewModel is { } vm)
        {
            await vm.OverwriteAsync(item, _dialogs);
        }
    });

    private void HandleRename(LayoutTemplateItemViewModel item) => FireAndForget.Run(async () =>
    {
        if (_viewModel is { } vm)
        {
            await vm.RenameAsync(item, _dialogs);
        }
    });

    private void HandleDelete(LayoutTemplateItemViewModel item) => FireAndForget.Run(async () =>
    {
        if (_viewModel is { } vm)
        {
            await vm.DeleteAsync(item, _dialogs);
        }
    });

    private void HandleKeyDown(RoutedEvent evt)
    {
        if (evt.KeyCode == (ushort)VirtualKey.Escape && evt.Modifiers == KeyModifiers.None)
        {
            evt.StopPropagation();
            RequestClose();
        }
    }

    private void HandleClosed() => DetachViewModel();

    private void AttachViewModel()
    {
        if (_viewModel is null)
        {
            return;
        }
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        _viewModel.Templates.CollectionChanged += OnTemplatesCollectionChanged;
    }

    private void DetachViewModel()
    {
        if (_viewModel is null)
        {
            return;
        }
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel.Templates.CollectionChanged -= OnTemplatesCollectionChanged;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e) =>
        VelaUiDispatcher.Post(BumpRevision);

    private void OnTemplatesCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
        VelaUiDispatcher.Post(BumpRevision);

    private void BumpRevision() => _vmRevision.Value = _vmRevision.Peek() + 1;

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        AttachArena(ctx.Arena);
        _vmRevision.Attach(ref disposables);
        _selectedTemplate.Attach(ref disposables);
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        BindConfigThemeIfPresent(ctx.Arena, rootNode, ref disposables);
    }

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

    private sealed class WindowLayoutTemplateDialogs(Func<WowUIDesktopSession?> ownerProvider) : ILayoutTemplateDialogs
    {
        public Task<string?> PromptNameAsync(string title, string initialValue, string? message) =>
            MessageDialog.PromptAsync(title, initialValue, message, owner: ownerProvider());

        public Task<bool> ConfirmAsync(string title, string message, string confirmText, bool danger) =>
            MessageDialog.ConfirmAsync(
                title,
                message,
                confirmText: confirmText,
                cancelText: Strings.Cancel,
                kind: danger ? MessageDialogKind.Warning : MessageDialogKind.Question,
                danger: danger,
                owner: ownerProvider());

        public Task<int> ChooseAsync(string title, string message, IReadOnlyList<string> choices, int cancelResult) =>
            MessageDialog.ChooseAsync(
                title,
                message,
                choices,
                primaryIndex: 0,
                cancelResult: cancelResult,
                owner: ownerProvider());

        public async Task<string?> PickExportPathAsync(string suggestedFileName)
        {
            string? initialDir = await StorageDefaults.DownloadsDirectoryAsync();
            SelectedFileInfo? file = await VelaUiHost.FileDialogs.ShowSaveFileDialogAsync(new SaveFileDialogOptions
            {
                Title = Strings.Get("LayoutTemplate_ExportDialogTitle"),
                SuggestedFileName = suggestedFileName,
                InitialDirectory = initialDir,
                DefaultExtension = "json",
                Filters = [new FileDialogFilter(Strings.Get("LayoutTemplate_FileType"), ["json"])],
                OwnerWindowHandle = ownerProvider()?.Window.NativeWindowHandle ?? 0
            });
            return file?.Path;
        }

        public async Task<string?> PickImportPathAsync()
        {
            string? initialDir = await StorageDefaults.DownloadsDirectoryAsync();
            IReadOnlyList<SelectedFileInfo> files = await VelaUiHost.FileDialogs.ShowOpenFileDialogAsync(new OpenFileDialogOptions
            {
                Title = Strings.Get("LayoutTemplate_ImportDialogTitle"),
                InitialDirectory = initialDir,
                AllowMultiple = false,
                Filters = [new FileDialogFilter(Strings.Get("LayoutTemplate_FileType"), ["json"])],
                OwnerWindowHandle = ownerProvider()?.Window.NativeWindowHandle ?? 0
            });
            return files.Count > 0 ? files[0].Path : null;
        }
    }
}
