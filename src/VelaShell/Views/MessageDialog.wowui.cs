using System.Collections.Specialized;
using System.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using VelaShell.Core.Data;
using VelaShell.Core.Models;
using VelaShell.Localization;
using VelaShell.Services;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Desktop;
using WowUI.Platform.Abstractions;
using WowUI.Reactive;
using WowUI.Style;

namespace VelaShell.Views;

/// <summary>标题栏图标的语义分组:着色跟随主题令牌(info/成功/警告/错误/询问)。</summary>
public enum MessageDialogKind
{
    /// <summary>普通信息提示。</summary>
    Info,

    /// <summary>操作成功提示。</summary>
    Success,

    /// <summary>警告提示。</summary>
    Warning,

    /// <summary>错误提示。</summary>
    Error,

    /// <summary>需要用户确认的询问提示。</summary>
    Question
}

/// <summary>
/// <see cref="MessageDialog.ShowCustomAsync" /> 暴露给自定义表单内容的确认按钮控制器。
/// </summary>
public sealed class MessageDialogConfirmController
{
    private readonly MessageDialog _dialog;

    internal MessageDialogConfirmController(MessageDialog dialog) => _dialog = dialog;

    /// <summary>获取或设置确认按钮是否可点击（禁用时 Enter 也不会触发确认）。</summary>
    public bool IsEnabled
    {
        get => _dialog.ConfirmEnabled;
        set => _dialog.ConfirmEnabled = value;
    }

    /// <summary>以确认结果关闭对话框。</summary>
    public void Confirm() => _dialog.TriggerConfirm();

    /// <summary>以取消结果关闭对话框。</summary>
    public void Cancel() => _dialog.TriggerCancel();
}

/// <summary>
/// 通用主题化消息/确认/输入/多选/自定义内容弹窗（WowUI + ArcDesign）。
/// </summary>
public partial class MessageDialog
{
    private readonly ArcScopedState<string> _inputText = new(string.Empty);
    private readonly ArcScopedState<bool> _confirmEnabled = new(true);
    private NodeId _bodyHost = NodeId.None;
    private ArcInput? _inputControl;
    private ArcButton? _cancelButton;
    private ArcButton? _confirmButton;
    private IDisposable? _delayTimer;

    /// <summary>可选自定义内容组件（供 <see cref="ShowCustomAsync" /> / <see cref="ChooseAsync" /> 挂载）。</summary>
    public WowComponent? BodyContent { get; set; }

    /// <summary>高风险确认延迟启用时长。</summary>
    public TimeSpan ConfirmDelay { get; set; }

    /// <summary>当前输入框文本。</summary>
    public string InputText
    {
        get => _inputText.Value;
        set => _inputText.Value = value ?? string.Empty;
    }

    /// <summary>当前确认按钮是否启用。</summary>
    public bool ConfirmEnabled
    {
        get => _confirmEnabled.Value;
        set => _confirmEnabled.Value = value;
    }

    private bool HasBodyContent => BodyContent is not null;

    private bool IsChoiceMode => Choices is { Count: > 0 };

    private bool ShowCancelButton => !IsChoiceMode && !string.IsNullOrEmpty(CancelText);

    private string EffectiveConfirmText =>
        string.IsNullOrEmpty(ConfirmText) ? LocalizedStrings.Instance["OK"] : ConfirmText;

    private string EffectiveCancelText => CancelText ?? LocalizedStrings.Instance["Cancel"];

    private ArcButtonVariant ConfirmButtonVariant =>
        Danger ? ArcButtonVariant.Danger
        : CancelIsDefault ? ArcButtonVariant.Outline
        : ArcButtonVariant.Primary;

    private string KindIconKey => Kind switch
    {
        MessageDialogKind.Success => "Icon.circle-check",
        MessageDialogKind.Warning => "Icon.triangle-alert",
        MessageDialogKind.Error => "Icon.circle-alert",
        MessageDialogKind.Question => "Icon.circle-help",
        _ => "Icon.info"
    };

    private IReadOnlyList<ChoiceItem> ChoiceItems
    {
        get
        {
            IReadOnlyList<string>? list = Choices;
            if (list is null || list.Count == 0)
            {
                return [];
            }
            var items = new ChoiceItem[list.Count];
            for (int i = 0; i < list.Count; i++)
            {
                items[i] = new ChoiceItem(i, list[i], i == PrimaryChoiceIndex);
            }
            return items;
        }
    }

    /// <summary>纯消息:仅一个“确定”按钮。</summary>
    public static async Task ShowMessageAsync(
        string title,
        string message,
        MessageDialogKind kind = MessageDialogKind.Info,
        WowUIDesktopSession? owner = null)
    {
        var dialog = new MessageDialog
        {
            DialogTitle = title,
            Message = message,
            Kind = kind,
            ConfirmText = LocalizedStrings.Instance["OK"],
            CancelText = null
        };
        _ = await VelaWindowHost.ShowModalAsync(
            dialog,
            title,
            width: 460,
            height: EstimateHeight(message, hasInput: false, hasCustomBody: false),
            minWidth: 360f,
            minHeight: 180f,
            owner: owner);
    }

    /// <summary>确认框:返回 true 表示用户点击了确认。danger 时确认按钮渲染为红色。</summary>
    public static async Task<bool> ConfirmAsync(
        string title,
        string message,
        string? confirmText = null,
        string? cancelText = null,
        MessageDialogKind kind = MessageDialogKind.Question,
        bool danger = false,
        WowUIDesktopSession? owner = null)
    {
        var dialog = new MessageDialog
        {
            DialogTitle = title,
            Message = message,
            Kind = kind,
            ConfirmText = confirmText ?? LocalizedStrings.Instance["OK"],
            CancelText = cancelText ?? LocalizedStrings.Instance["Cancel"],
            Danger = danger
        };
        object? result = await VelaWindowHost.ShowModalAsync(
            dialog,
            title,
            width: 460,
            height: EstimateHeight(message, hasInput: false, hasCustomBody: false),
            minWidth: 360f,
            minHeight: 180f,
            owner: owner);
        return result is true;
    }

    /// <summary>单行文本输入(新建/重命名/移动等):返回输入内容,取消返回 null。</summary>
    public static async Task<string?> PromptAsync(
        string title,
        string initialValue,
        string? message = null,
        WowUIDesktopSession? owner = null)
    {
        var dialog = new MessageDialog
        {
            DialogTitle = title,
            Message = message,
            Kind = MessageDialogKind.Question,
            ConfirmText = LocalizedStrings.Instance["OK"],
            CancelText = LocalizedStrings.Instance["Cancel"],
            ShowInput = true,
            InitialInput = initialValue ?? string.Empty
        };
        dialog.InputText = initialValue ?? string.Empty;
        object? result = await VelaWindowHost.ShowModalAsync(
            dialog,
            title,
            width: 460,
            height: EstimateHeight(message, hasInput: true, hasCustomBody: false),
            minWidth: 360f,
            minHeight: 200f,
            owner: owner);
        return result is true ? dialog.InputText : null;
    }

    /// <summary>
    /// 多选按钮弹窗:按 <paramref name="choices" /> 顺序在按钮栏生成按钮,返回被点按钮的下标;
    /// 用户按 Esc 或直接关闭时返回 <paramref name="cancelResult" />。
    /// </summary>
    public static async Task<int> ChooseAsync(
        string title,
        string message,
        IReadOnlyList<string> choices,
        int primaryIndex = 0,
        int cancelResult = -1,
        MessageDialogKind kind = MessageDialogKind.Question,
        WowComponent? body = null,
        WowUIDesktopSession? owner = null)
    {
        var dialog = new MessageDialog
        {
            DialogTitle = title,
            Message = message,
            Kind = kind,
            Choices = choices,
            PrimaryChoiceIndex = primaryIndex,
            ChoiceCancelResult = cancelResult,
            BodyContent = body
        };
        int width = Math.Clamp(160 + (choices.Count * 108), 480, 720);
        int height = EstimateHeight(message, hasInput: false, hasCustomBody: body is not null);
        object? result = await VelaWindowHost.ShowModalAsync(
            dialog,
            title,
            width: width,
            height: height,
            minWidth: 420f,
            minHeight: 200f,
            owner: owner);
        return result is int index ? index : cancelResult;
    }

    /// <summary>自定义内容(属性表、表单、安全确认等):返回 true 表示用户点击了确认。</summary>
    public static async Task<bool> ShowCustomAsync(
        string title,
        WowComponent content,
        string? confirmText = null,
        string? cancelText = null,
        bool showCancel = true,
        MessageDialogKind kind = MessageDialogKind.Info,
        bool cancelIsDefault = false,
        TimeSpan confirmDelay = default,
        Action<MessageDialogConfirmController>? configureConfirm = null,
        CancellationToken cancellationToken = default,
        int width = 480,
        int height = 360,
        WowUIDesktopSession? owner = null)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        var dialog = new MessageDialog
        {
            DialogTitle = title,
            Kind = kind,
            ConfirmText = confirmText ?? LocalizedStrings.Instance["OK"],
            CancelText = showCancel ? (cancelText ?? LocalizedStrings.Instance["Cancel"]) : null,
            CancelIsDefault = cancelIsDefault && showCancel,
            ConfirmDelay = confirmDelay,
            BodyContent = content
        };
        if (confirmDelay > TimeSpan.Zero)
        {
            dialog.ConfirmEnabled = false;
        }
        configureConfirm?.Invoke(new MessageDialogConfirmController(dialog));

        using CancellationTokenRegistration registration = cancellationToken.Register(() =>
            VelaUiDispatcher.Post(() => dialog.Cancel()));

        object? result = await VelaWindowHost.ShowModalAsync(
            dialog,
            title,
            width: width,
            height: height,
            minWidth: 380f,
            minHeight: 220f,
            owner: owner);
        return result is true && !cancellationToken.IsCancellationRequested;
    }

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        AttachArena(ctx.Arena);
        _inputText.Attach(ref disposables);
        _confirmEnabled.Attach(ref disposables);
        if (ShowInput && string.IsNullOrEmpty(_inputText.Peek()) && !string.IsNullOrEmpty(InitialInput))
        {
            _inputText.Value = InitialInput;
        }
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        if (BodyContent is { } body && !_bodyHost.IsNone)
        {
            MountChild(body, ctx.Arena, _bodyHost);
        }

        if (ConfirmDelay > TimeSpan.Zero)
        {
            _confirmEnabled.Value = false;
            _delayTimer = VelaUiDispatcher.RunOnce(ConfirmDelay, () =>
            {
                if (!IsCompleted)
                {
                    _confirmEnabled.Value = true;
                }
            });
            disposables.Add(new ActionDisposable(() =>
            {
                _delayTimer?.Dispose();
                _delayTimer = null;
            }));
        }

        BindConfigThemeIfPresent(ctx.Arena, rootNode, ref disposables);

        VelaUiDispatcher.Post(() =>
        {
            if (IsCompleted)
            {
                return;
            }
            if (ShowInput && _inputControl is { } input)
            {
                input.SelectAll();
                if (!input.InputNode.IsNone)
                {
                    DialogSession?.Context.Focus.Focus(input.InputNode);
                }
            }
            else if (CancelIsDefault && _cancelButton is { } cancel && !cancel.RootNode.IsNone)
            {
                DialogSession?.Context.Focus.Focus(cancel.RootNode);
            }
        });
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

    internal void TriggerConfirm()
    {
        if (!ConfirmEnabled)
        {
            return;
        }
        Close(true);
    }

    internal void TriggerCancel()
    {
        Close(IsChoiceMode ? ChoiceCancelResult : false);
    }

    private void SelectChoice(int index) => Close(index);

    private void HandleInputChange(string next) => _inputText.Value = next;

    private void HandleInputSubmit(string _) => TriggerConfirm();

    private void HandleKeyDown(RoutedEvent evt)
    {
        var key = (VirtualKey)evt.KeyCode;
        if (key == VirtualKey.Escape && evt.Modifiers == KeyModifiers.None)
        {
            evt.StopPropagation();
            TriggerCancel();
            return;
        }
        if (key == VirtualKey.Enter && evt.Modifiers == KeyModifiers.None)
        {
            evt.StopPropagation();
            if (IsChoiceMode)
            {
                if (Choices is { Count: > 0 } && PrimaryChoiceIndex >= 0 && PrimaryChoiceIndex < Choices.Count)
                {
                    SelectChoice(PrimaryChoiceIndex);
                }
            }
            else if (CancelIsDefault && ShowCancelButton)
            {
                TriggerCancel();
            }
            else if (ConfirmEnabled)
            {
                TriggerConfirm();
            }
        }
    }

    private static int EstimateHeight(string? message, bool hasInput, bool hasCustomBody)
    {
        int lines = string.IsNullOrEmpty(message) ? 0 : Math.Max(1, (message.Length / 46) + message.Count(static c => c == '\n') + 1);
        int h = 136 + (lines * 22);
        if (hasInput) h += 52;
        if (hasCustomBody) h += 160;
        return Math.Clamp(h, 200, 620);
    }

    private readonly record struct ChoiceItem(int Index, string Label, bool IsPrimary);
}

/// <summary>
/// 非泛型字符串下拉框包装器，便于在 <c>.wowui</c> 模板中直接使用 <see cref="ArcSelect{TValue}" />。
/// </summary>
internal sealed class VelaStringSelect : ArcSelect<string>
{
}

/// <summary>
/// 对话框共用的 ViewModel 响应式桥接助手：将 <see cref="INotifyPropertyChanged" /> /
/// <see cref="INotifyCollectionChanged" /> 变更安全转发到 UI 线程的 <see cref="ArcScopedState{T}" /> 版本号。
/// </summary>
internal static class DialogReactiveHelper
{
    public static IDisposable Observe(INotifyPropertyChanged source, ArcScopedState<int> revision, Action<string?>? onProperty = null)
    {
        void Handler(object? sender, PropertyChangedEventArgs e)
        {
            VelaUiDispatcher.Post(() =>
            {
                revision.Value = revision.Peek() + 1;
                onProperty?.Invoke(e.PropertyName);
            });
        }
        source.PropertyChanged += Handler;
        return new ActionDisposable(() => source.PropertyChanged -= Handler);
    }

    public static IDisposable ObserveCollection(INotifyCollectionChanged source, ArcScopedState<int> revision)
    {
        void Handler(object? sender, NotifyCollectionChangedEventArgs e)
        {
            VelaUiDispatcher.Post(() => revision.Value = revision.Peek() + 1);
        }
        source.CollectionChanged += Handler;
        return new ActionDisposable(() => source.CollectionChanged -= Handler);
    }
}

/// <summary>
/// 对话框共用的原生文件/文件夹选择辅助（走 <see cref="VelaUiHost.FileDialogs" />，无 Avalonia 依赖）。
/// </summary>
internal static class DialogFilePicker
{
    public static string? ExistingDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }
        try
        {
            return Directory.Exists(path) ? path : null;
        }
        catch
        {
            return null;
        }
    }

    public static string? GetHomeDirectory() => ExistingDirectory(UserPathResolver.Home);

    public static string? GetSshDirectory() =>
        ExistingDirectory(Path.Combine(UserPathResolver.Home, ".ssh")) ?? GetHomeDirectory();

    public static async Task<string?> GetDownloadsDirectoryAsync()
    {
        string? configured = null;
        try
        {
            if (VelaUiHost.Services?.GetService<ISettingsService>() is { } settingsService)
            {
                AppSettings settings = await settingsService.GetSettingsAsync();
                configured = settings.Transfer.LocalDownloadDirectory;
            }
        }
        catch
        {
            // Fall back to default Downloads / Home directory.
        }
        string resolved = UserPathResolver.ResolveOrDownloads(configured);
        return ExistingDirectory(resolved) ?? GetHomeDirectory();
    }

    public static async Task<string?> PickOpenFileAsync(
        string title,
        string? initialDirectory = null,
        IReadOnlyList<FileDialogFilter>? filters = null,
        WowUIDesktopSession? owner = null)
    {
        var options = new OpenFileDialogOptions
        {
            Title = title,
            InitialDirectory = ExistingDirectory(initialDirectory),
            AllowMultiple = false,
            Filters = filters ?? Array.Empty<FileDialogFilter>(),
            OwnerWindowHandle = owner?.Window.NativeWindowHandle ?? 0
        };
        IFileDialogService service = owner?.FileDialogs ?? VelaUiHost.FileDialogs;
        IReadOnlyList<SelectedFileInfo> files = await service.ShowOpenFileDialogAsync(options);
        return files.Count > 0 && !string.IsNullOrWhiteSpace(files[0].Path) ? files[0].Path : null;
    }

    public static async Task<string?> PickSaveFileAsync(
        string title,
        string? suggestedFileName = null,
        string? defaultExtension = null,
        string? initialDirectory = null,
        IReadOnlyList<FileDialogFilter>? filters = null,
        WowUIDesktopSession? owner = null)
    {
        var options = new SaveFileDialogOptions
        {
            Title = title,
            SuggestedFileName = suggestedFileName,
            DefaultExtension = defaultExtension,
            InitialDirectory = ExistingDirectory(initialDirectory),
            Filters = filters ?? Array.Empty<FileDialogFilter>(),
            OwnerWindowHandle = owner?.Window.NativeWindowHandle ?? 0
        };
        IFileDialogService service = owner?.FileDialogs ?? VelaUiHost.FileDialogs;
        SelectedFileInfo? file = await service.ShowSaveFileDialogAsync(options);
        return file is { Path.Length: > 0 } ? file.Path : null;
    }

    public static async Task<string?> PickFolderAsync(
        string title,
        string? initialDirectory = null,
        WowUIDesktopSession? owner = null)
    {
        var options = new OpenFolderDialogOptions
        {
            Title = title,
            InitialDirectory = ExistingDirectory(initialDirectory),
            AllowMultiple = false,
            OwnerWindowHandle = owner?.Window.NativeWindowHandle ?? 0
        };
        IFileDialogService service = owner?.FileDialogs ?? VelaUiHost.FileDialogs;
        IReadOnlyList<string> folders = await service.ShowOpenFolderDialogAsync(options);
        return folders.Count > 0 && !string.IsNullOrWhiteSpace(folders[0]) ? folders[0] : null;
    }
}
