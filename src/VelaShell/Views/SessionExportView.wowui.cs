using ReactiveUI.Primitives;
using VelaShell.Core.Import;
using VelaShell.Localization;
using VelaShell.Security;
using VelaShell.Services;
using VelaShell.ViewModels;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Desktop;
using WowUI.Platform.Abstractions;
using WowUI.Style;

namespace VelaShell.Views;

/// <summary>导出连接对话框（JSON / CSV / SSH Config），成功返回 <see cref="SessionExportResult" />，取消返回 null。</summary>
public partial class SessionExportView
{
    private readonly ArcScopedState<int> _vmRevision = new(0);

    /// <summary>以模态窗口展示导出连接对话框。</summary>
    public static Task<SessionExportResult?> ShowAsync(
        SessionExportViewModel viewModel,
        WowUIDesktopSession? owner = null)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        var dialog = new SessionExportView { ViewModel = viewModel };
        return VelaWindowHost.ShowModalAsync(
            dialog,
            viewModel.Title,
            width: 490,
            height: 460,
            minWidth: 420f,
            minHeight: 340f,
            owner: owner);
    }

    private string TitleText { get { _ = _vmRevision.Value; return ViewModel?.Title ?? Loc("SessExport_Title"); } }
    private string SummaryText { get { _ = _vmRevision.Value; return ViewModel?.Summary ?? string.Empty; } }
    private bool HasDependencyNote { get { _ = _vmRevision.Value; return ViewModel?.HasDependencyNote == true; } }
    private string DependencyNote { get { _ = _vmRevision.Value; return ViewModel?.DependencyNote ?? string.Empty; } }
    private bool IsJson { get { _ = _vmRevision.Value; return ViewModel?.IsJson == true; } }
    private string FormatHint { get { _ = _vmRevision.Value; return ViewModel?.FormatHint ?? string.Empty; } }
    private bool IncludeSecrets { get { _ = _vmRevision.Value; return ViewModel?.IncludeSecrets == true; } }
    private bool CanIncludeSecrets { get { _ = _vmRevision.Value; return ViewModel?.CanIncludeSecrets == true; } }
    private string SecretsHint { get { _ = _vmRevision.Value; return ViewModel?.SecretsHint ?? string.Empty; } }
    private bool ShowPassphraseFields { get { _ = _vmRevision.Value; return ViewModel?.ShowPassphraseFields == true; } }
    private string PassphraseText { get { _ = _vmRevision.Value; return SecureStringConvert.ToPlaintext(ViewModel?.Passphrase) ?? string.Empty; } }
    private string PassphraseConfirmText { get { _ = _vmRevision.Value; return SecureStringConvert.ToPlaintext(ViewModel?.PassphraseConfirm) ?? string.Empty; } }
    private bool ShowPassphrase { get { _ = _vmRevision.Value; return ViewModel?.ShowPassphrase == true; } }
    private string PassphraseError { get { _ = _vmRevision.Value; return ViewModel?.PassphraseError ?? string.Empty; } }
    private string ErrorMessage { get { _ = _vmRevision.Value; return ViewModel?.ErrorMessage ?? string.Empty; } }
    private bool CanExport { get { _ = _vmRevision.Value; return ViewModel?.CanExport == true; } }

    private int FormatIndex
    {
        get
        {
            _ = _vmRevision.Value;
            return ViewModel?.Format switch
            {
                SessionFileFormat.Csv => 1,
                SessionFileFormat.SshConfig => 2,
                _ => 0
            };
        }
    }

    private static IReadOnlyList<ArcSegmentedOption> FormatOptions =>
    [
        new("json", Loc("SessExport_FormatJson")),
        new("csv", Loc("SessExport_FormatCsv")),
        new("ssh_config", Loc("SessExport_FormatSshConfig"))
    ];

    private static string Loc(string key) => LocalizedStrings.Instance[key];

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        AttachArena(ctx.Arena);
        _vmRevision.Attach(ref disposables);
        if (ViewModel is { } vm)
        {
            disposables.Add(DialogReactiveHelper.Observe(vm, _vmRevision));
        }
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        BindConfigThemeIfPresent(ctx.Arena, rootNode, ref disposables);
        if (ViewModel is { } vm)
        {
            FireAndForget.Run(() => vm.InitializeAsync());
        }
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

    private void HandleFormatIndexChange(int index)
    {
        if (ViewModel is not { } vm)
        {
            return;
        }
        SessionFileFormat format = index switch
        {
            1 => SessionFileFormat.Csv,
            2 => SessionFileFormat.SshConfig,
            _ => SessionFileFormat.Json
        };
        vm.SelectFormatCommand.Execute(format).Subscribe();
    }

    private void HandleIncludeSecretsChange(bool value) { if (ViewModel is { } vm) vm.IncludeSecrets = value; }
    private void HandlePassphraseChange(string value) { if (ViewModel is { } vm) vm.Passphrase = SecureStringConvert.FromPlaintext(value); }
    private void HandlePassphraseConfirmChange(string value) { if (ViewModel is { } vm) vm.PassphraseConfirm = SecureStringConvert.FromPlaintext(value); }
    private void HandleShowPassphraseChange(bool value) { if (ViewModel is { } vm) vm.ShowPassphrase = value; }

    private void HandleExport() => FireAndForget.Run(async () =>
    {
        if (ViewModel is not { CanExport: true } vm)
        {
            return;
        }
        FileDialogFilter filter = vm.Format switch
        {
            SessionFileFormat.Json => new FileDialogFilter(Loc("SessFile_JsonType"), ["json"]),
            SessionFileFormat.SshConfig => new FileDialogFilter(Loc("SessFile_SshConfigType"), ["conf", "config"]),
            _ => new FileDialogFilter(Loc("SessFile_CsvType"), ["csv"])
        };
        string? initialDir = await DialogFilePicker.GetDownloadsDirectoryAsync();
        string? path = await DialogFilePicker.PickSaveFileAsync(
            Loc("SessExport_Title"),
            suggestedFileName: vm.SuggestedFileName,
            defaultExtension: vm.Extension,
            initialDirectory: initialDir,
            filters: [filter],
            owner: DialogSession);
        if (string.IsNullOrEmpty(path))
        {
            return;
        }
        SessionExportResult? result = await vm.ExportToAsync(path);
        if (result is not null)
        {
            Close(result);
        }
    });

    private void HandleCancel() => Close(null);

    private void HandleKeyDown(RoutedEvent evt)
    {
        if (evt.KeyCode == (ushort)VirtualKey.Escape && evt.Modifiers == KeyModifiers.None)
        {
            evt.StopPropagation();
            HandleCancel();
        }
    }
}
