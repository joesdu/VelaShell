using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Windows.Input;
using VelaShell.Controls.Themes;
using VelaShell.Core.Import;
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

/// <summary>
/// 审计日志窗口(设置 → 安全审计 → 查看审计日志), 非模态;
/// 数据、筛选与导出全由 <see cref="AuditLogViewModel" /> 驱动。
/// </summary>
public partial class AuditLogView
{
    internal sealed record AuditRowItem(string Key, AuditLogRow Row);

    private readonly ArcScopedState<int> _vmRevision = new(0);
    private readonly ArcScopedState<string> _customFromInput = new(string.Empty);
    private readonly ArcScopedState<string> _customToInput = new(string.Empty);
    private AuditLogViewModel? _viewModel;
    private NodeId _categorySelectHost = NodeId.None;
    private NodeId _rangeSelectHost = NodeId.None;
    private ArcSelect<int>? _categorySelect;
    private ArcSelect<int>? _rangeSelect;

    /// <summary>构造无参审计日志窗口。</summary>
    public AuditLogView()
    {
        Closed += HandleClosed;
    }

    /// <summary>使用指定视图模型构造审计日志窗口。</summary>
    public AuditLogView(AuditLogViewModel viewModel)
        : this()
    {
        ViewModel = viewModel;
    }

    /// <summary>绑定的审计日志视图模型。</summary>
    public AuditLogViewModel? ViewModel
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
            SyncDateInputsFromViewModel();
            SyncSelects();
            BumpRevision();
        }
    }

    /// <summary>通用数据上下文兼容属性。</summary>
    public object? DataContext
    {
        get => ViewModel;
        set => ViewModel = value as AuditLogViewModel;
    }

    /// <summary>窗口是否仍处于打开状态。</summary>
    public bool IsOpen => WindowSession is { IsClosed: false };

    /// <summary>以独立工具窗口打开审计日志窗口。</summary>
    public WowUIDesktopSession? Open(WowUIDesktopSession? owner = null)
    {
        if (WindowSession is { IsClosed: false } existing)
        {
            Activate();
            return existing;
        }
        return VelaWindowHost.OpenToolWindow(
            this,
            Strings.Get("AuditLog_Title"),
            width: 1120,
            height: 640,
            minWidth: 960f,
            minHeight: 420f,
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

    private static VelaThemeTokens ThemeTokens => VelaUiHost.ThemeState.Tokens.Value;
    private static ColorRgba MutedColor => ThemeTokens.TextMuted;
    private static ColorRgba TertiaryColor => ThemeTokens.TextTertiary;

    private static string TitleText => LocalizedStrings.Instance["AuditLog_Title"];
    private static string ExportCsvTooltip => $"{LocalizedStrings.Instance["AuditLog_ExportCsv"]} — {LocalizedStrings.Instance["AuditLog_ExportCsvTip"]}";
    private static string RefreshLabel => LocalizedStrings.Instance["Refresh"];
    private static string RangeFromPlaceholder => LocalizedStrings.Instance["AuditLog_RangeFrom"];
    private static string RangeToPlaceholder => LocalizedStrings.Instance["AuditLog_RangeTo"];
    private static string OnlyProblemsLabel => LocalizedStrings.Instance["AuditLog_OnlyProblems"];
    private static string SearchPlaceholder => LocalizedStrings.Instance["AuditLog_SearchPlaceholder"];
    private static string ColTimeText => LocalizedStrings.Instance["AuditLog_ColTime"];
    private static string ColCategoryText => LocalizedStrings.Instance["AuditLog_ColCategory"];
    private static string ColActionText => LocalizedStrings.Instance["AuditLog_ColAction"];
    private static string ColSourceText => LocalizedStrings.Instance["AuditLog_ColSource"];
    private static string ColSessionText => LocalizedStrings.Instance["AuditLog_ColSession"];
    private static string ColDetailText => LocalizedStrings.Instance["AuditLog_ColDetail"];
    private static string EmptyText => LocalizedStrings.Instance["AuditLog_Empty"];

    private bool IsEmpty
    {
        get
        {
            _ = _vmRevision.Value;
            return _viewModel?.IsEmpty ?? true;
        }
    }

    private bool IsCustomRange
    {
        get
        {
            _ = _vmRevision.Value;
            return _viewModel?.IsCustomRange == true;
        }
    }

    private bool OnlyProblems
    {
        get
        {
            _ = _vmRevision.Value;
            return _viewModel?.OnlyProblems == true;
        }
    }

    private string SearchText
    {
        get
        {
            _ = _vmRevision.Value;
            return _viewModel?.SearchText ?? string.Empty;
        }
    }

    private string StatusText
    {
        get
        {
            _ = _vmRevision.Value;
            return _viewModel?.Status ?? string.Empty;
        }
    }

    private string CustomFromText => _customFromInput.Value;
    private string CustomToText => _customToInput.Value;

    private IReadOnlyList<AuditRowItem> RowItems
    {
        get
        {
            _ = _vmRevision.Value;
            if (_viewModel is not { Rows: { Count: > 0 } rows })
            {
                return [];
            }
            var result = new AuditRowItem[rows.Count];
            for (int i = 0; i < rows.Count; i++)
            {
                AuditLogRow row = rows[i];
                result[i] = new AuditRowItem($"{row.Timestamp.UtcTicks}:{i}", row);
            }
            return result;
        }
    }

    private void HandleRefresh() => ExecuteCommand(_viewModel?.RefreshCommand);

    private void HandleOnlyProblemsChanged(bool value)
    {
        if (_viewModel is not null)
        {
            _viewModel.OnlyProblems = value;
        }
    }

    private void HandleSearchChanged(string value)
    {
        if (_viewModel is not null)
        {
            _viewModel.SearchText = value ?? string.Empty;
        }
    }

    private void HandleCustomFromChanged(string value)
    {
        _customFromInput.Value = value ?? string.Empty;
        if (_viewModel is null)
        {
            return;
        }
        if (string.IsNullOrWhiteSpace(value))
        {
            _viewModel.CustomFrom = null;
        }
        else if (DateTime.TryParse(value.Trim(), CultureInfo.CurrentCulture, DateTimeStyles.None, out DateTime parsed)
                 || DateTime.TryParse(value.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed))
        {
            _viewModel.CustomFrom = parsed.Date;
        }
    }

    private void HandleCustomToChanged(string value)
    {
        _customToInput.Value = value ?? string.Empty;
        if (_viewModel is null)
        {
            return;
        }
        if (string.IsNullOrWhiteSpace(value))
        {
            _viewModel.CustomTo = null;
        }
        else if (DateTime.TryParse(value.Trim(), CultureInfo.CurrentCulture, DateTimeStyles.None, out DateTime parsed)
                 || DateTime.TryParse(value.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed))
        {
            _viewModel.CustomTo = parsed.Date;
        }
    }

    private void HandleExportCsv() => FireAndForget.Run(async () =>
    {
        if (_viewModel is not { IsEmpty: false } viewModel)
        {
            return;
        }
        string? initialDir = await StorageDefaults.DownloadsDirectoryAsync();
        SelectedFileInfo? file = await VelaUiHost.FileDialogs.ShowSaveFileDialogAsync(new SaveFileDialogOptions
        {
            Title = Strings.Get("AuditLog_ExportCsv"),
            SuggestedFileName = $"velashell-audit-{DateTime.Now:yyyyMMdd-HHmm}.csv",
            InitialDirectory = initialDir,
            DefaultExtension = "csv",
            Filters = [new FileDialogFilter(Strings.Get("SessFile_CsvType"), ["csv"])],
            OwnerWindowHandle = WindowSession?.Window.NativeWindowHandle ?? 0
        });
        if (file is null || string.IsNullOrWhiteSpace(file.Path))
        {
            return;
        }
        try
        {
            byte[] encoded = SessionFileText.EncodeCsv(viewModel.BuildCsv());
            await File.WriteAllBytesAsync(file.Path, encoded);
            viewModel.ReportExport(Strings.Format("AuditLog_ExportDone", viewModel.Rows.Count, file.Path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            viewModel.ReportExport(Strings.Format("AuditLog_ExportFailed", ex.Message));
        }
    });

    private void HandleOpenProfile(AuditLogRow row) => FireAndForget.Run(async () =>
    {
        if (_viewModel is not null && row.ProfileExists)
        {
            await _viewModel.OpenProfileAsync(row);
        }
    });

    private void HandleKeyDown(RoutedEvent evt)
    {
        if (evt.KeyCode == (ushort)VirtualKey.Escape && evt.Modifiers == KeyModifiers.None)
        {
            evt.StopPropagation();
            if (_viewModel is { SearchText.Length: > 0 } vm)
            {
                vm.SearchText = string.Empty;
            }
            else
            {
                RequestClose();
            }
        }
    }

    private void HandleClosed()
    {
        DetachViewModel();
    }

    private void AttachViewModel()
    {
        if (_viewModel is null)
        {
            return;
        }
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        _viewModel.Rows.CollectionChanged += OnRowsCollectionChanged;
    }

    private void DetachViewModel()
    {
        if (_viewModel is null)
        {
            return;
        }
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel.Rows.CollectionChanged -= OnRowsCollectionChanged;
    }

    private void SyncDateInputsFromViewModel()
    {
        _customFromInput.Value = _viewModel?.CustomFrom?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? string.Empty;
        _customToInput.Value = _viewModel?.CustomTo?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? string.Empty;
    }

    private void SyncSelects()
    {
        if (_categorySelect is not null)
        {
            _categorySelect.Options = BuildIndexOptions(_viewModel?.CategoryOptions);
            _categorySelect.Value = _viewModel?.CategoryIndex ?? 0;
        }
        if (_rangeSelect is not null)
        {
            _rangeSelect.Options = BuildIndexOptions(_viewModel?.RangeOptions);
            _rangeSelect.Value = _viewModel?.RangeIndex ?? 0;
        }
    }

    private static ArcSelectOption<int>[] BuildIndexOptions(IReadOnlyList<string>? labels)
    {
        if (labels is null || labels.Count == 0)
        {
            return [];
        }
        var options = new ArcSelectOption<int>[labels.Count];
        for (int i = 0; i < labels.Count; i++)
        {
            options[i] = new ArcSelectOption<int>(i, labels[i]);
        }
        return options;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e) =>
        VelaUiDispatcher.Post(() =>
        {
            if (e.PropertyName is nameof(AuditLogViewModel.CustomFrom) or nameof(AuditLogViewModel.CustomTo))
            {
                SyncDateInputsFromViewModel();
            }
            SyncSelects();
            BumpRevision();
        });

    private void OnRowsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
        VelaUiDispatcher.Post(BumpRevision);

    private void BumpRevision() => _vmRevision.Value = _vmRevision.Peek() + 1;

    private static void ExecuteCommand(ICommand? command, object? parameter = null)
    {
        if (command is not null && command.CanExecute(parameter))
        {
            command.Execute(parameter);
        }
    }

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        AttachArena(ctx.Arena);
        _vmRevision.Attach(ref disposables);
        _customFromInput.Attach(ref disposables);
        _customToInput.Attach(ref disposables);
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        if (!_categorySelectHost.IsNone)
        {
            _categorySelect = new ArcSelect<int>
            {
                Size = ArcControlSize.Small,
                Placeholder = ColCategoryText,
                Options = BuildIndexOptions(_viewModel?.CategoryOptions),
                Value = _viewModel?.CategoryIndex ?? 0,
                OnChange = idx =>
                {
                    if (_viewModel is not null)
                    {
                        _viewModel.CategoryIndex = idx;
                    }
                }
            };
            MountChild(_categorySelect, ctx.Arena, _categorySelectHost);
        }

        if (!_rangeSelectHost.IsNone)
        {
            _rangeSelect = new ArcSelect<int>
            {
                Size = ArcControlSize.Small,
                Placeholder = LocalizedStrings.Instance["AuditLog_Range"],
                Options = BuildIndexOptions(_viewModel?.RangeOptions),
                Value = _viewModel?.RangeIndex ?? 0,
                OnChange = idx =>
                {
                    if (_viewModel is not null)
                    {
                        _viewModel.RangeIndex = idx;
                    }
                }
            };
            MountChild(_rangeSelect, ctx.Arena, _rangeSelectHost);
        }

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
}
