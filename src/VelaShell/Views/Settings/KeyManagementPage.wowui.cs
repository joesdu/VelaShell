using System.Collections.Specialized;
using System.ComponentModel;
using VelaShell.Core.Resources;
using VelaShell.Core.Ssh;
using VelaShell.Services;
using VelaShell.ViewModels;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Platform.Abstractions;
using WowUI.Style;
using FireAndForget = VelaShell.Services.FireAndForget;

namespace VelaShell.Views.Settings;

/// <summary>密钥管理设置页：搜索、生成、导入、导出（公钥/私钥）、复制公钥、删除 ~/.ssh 密钥及 Agent 加载策略。</summary>
public partial class KeyManagementPage
{
    internal sealed record SshKeyRow(
        string Key,
        SshKeyInfo Info,
        string Name,
        string Type,
        string Fingerprint,
        IReadOnlyList<ArcMenuItem> ExportMenuItems);

    /// <summary>初始化密钥管理设置页。</summary>
    public KeyManagementPage()
    {
    }

    /// <summary>以指定视图模型初始化密钥管理设置页。</summary>
    public KeyManagementPage(SettingsViewModel viewModel)
    {
        ViewModel = viewModel;
    }

    private SshKeyManagerViewModel? SshKeys => ViewModel?.SshKeys;

    /// <inheritdoc />
    protected override void CollectWatches(
        SettingsViewModel viewModel,
        ICollection<INotifyPropertyChanged> npcTargets,
        ICollection<INotifyCollectionChanged> nccTargets)
    {
        npcTargets.Add(viewModel);
        npcTargets.Add(viewModel.Keys);
        npcTargets.Add(viewModel.SshKeys);
        nccTargets.Add(viewModel.SshKeys.FilteredKeys);
        nccTargets.Add(viewModel.SshKeys.KeyNames);
    }

    private static string PageTitle => L("SetKeys_Title");
    private static string PageSubtitle => L("SetKeys_Subtitle");
    private static string SearchPlaceholder => L("SetKeys_SearchPlaceholder");
    private static string AlgorithmLabel => L("SetKeys_Algorithm");
    private static string ImportLabel => L("SetKeys_Import");
    private static string GenerateShortLabel => L("SetKeys_GenerateShort");
    private static string GenerateTip => L("SetKeys_Generate");
    private static string NameHeader => L("Name");
    private static string KeyTypeHeader => L("KeyType");
    private static string FingerprintHeader => L("Fingerprint");
    private static string ActionsHeader => L("SetSync_Actions");
    private static string CopyPublicKeyTip => L("SetKeys_CopyPublicKey");
    private static string ExportKeyTip => L("SetKeys_ExportKey");
    private static string ExportPublicKeyTip => L("SetKeys_ExportPublicKey");
    private static string ExportPrivateKeyTip => L("SetKeys_ExportPrivateKey");
    private static string DeleteKeyTip => L("SetKeys_DeleteKey");
    private static string StorageHint => L("SetKeys_StorageHint");
    private static string DefaultSectionTitle => L("SetKeys_SectionDefault");
    private static string DefaultAuthKeyLabel => L("SetKeys_DefaultAuthKey");
    private static string DefaultAuthKeyDesc => L("SetKeys_DefaultAuthKeyDesc");
    private static string AgentSectionTitle => L("SetKeys_SectionAgent");
    private static string AddKeysToAgentLabel => L("SetKeys_AddKeysToAgent");
    private static string AddKeysToAgentDesc => L("SetKeys_AddKeysToAgentDesc");
    private static string AgentRestrictDestLabel => L("SetKeys_AgentRestrictDestination");
    private static string AgentRestrictDestDesc => L("SetKeys_AgentRestrictDestinationDesc");

    private string SearchQuery { get { TrackRevision(); return SshKeys?.SearchQuery ?? string.Empty; } }
    private int SelectedAlgorithmIndex { get { TrackRevision(); return SshKeys?.SelectedAlgorithmIndex ?? 0; } }
    private bool IsBusy { get { TrackRevision(); return SshKeys?.IsBusy ?? false; } }
    private string StatusMessage { get { TrackRevision(); return SshKeys?.StatusMessage ?? string.Empty; } }
    private string DefaultKeyName { get { TrackRevision(); return ViewModel?.Keys.DefaultKeyName ?? string.Empty; } }
    private bool AddKeysToAgent { get { TrackRevision(); return ViewModel?.Keys.AddKeysToAgent ?? false; } }
    private bool AddKeysToAgentRestrictDestination { get { TrackRevision(); return ViewModel?.Keys.AddKeysToAgentRestrictDestination ?? false; } }

    internal static IReadOnlyList<ArcSelectOption<int>> AlgorithmOptions
    {
        get
        {
            IReadOnlyList<SshKeyChoice> choices = SshKeyManagerViewModel.AlgorithmChoices;
            var options = new ArcSelectOption<int>[choices.Count];
            for (int i = 0; i < choices.Count; i++)
            {
                options[i] = new ArcSelectOption<int>(i, L(choices[i].LocalizationKey));
            }
            return options;
        }
    }

    private IReadOnlyList<ArcSelectOption<string>> KeyNameOptions
    {
        get
        {
            TrackRevision();
            if (SshKeys is not { } keys)
            {
                return [];
            }
            var options = new ArcSelectOption<string>[keys.KeyNames.Count];
            for (int i = 0; i < keys.KeyNames.Count; i++)
            {
                string name = keys.KeyNames[i];
                options[i] = new ArcSelectOption<string>(name, name);
            }
            return options;
        }
    }

    internal IReadOnlyList<SshKeyRow> KeyRows
    {
        get
        {
            TrackRevision();
            if (SshKeys is not { } keys)
            {
                return [];
            }
            var rows = new SshKeyRow[keys.FilteredKeys.Count];
            for (int i = 0; i < keys.FilteredKeys.Count; i++)
            {
                SshKeyInfo info = keys.FilteredKeys[i];
                ArcMenuItem[] exportMenu =
                [
                    new ArcMenuItem("export-pub", ExportPublicKeyTip, OnSelect: () => HandleExportPublicKey(info)),
                    new ArcMenuItem("export-priv", ExportPrivateKeyTip, OnSelect: () => HandleExportPrivateKey(info)),
                ];
                rows[i] = new SshKeyRow(info.PrivateKeyPath, info, info.Name, info.Type, info.Fingerprint, exportMenu);
            }
            return rows;
        }
    }

    private void OnSearchQueryChanged(string value) { if (SshKeys is { } k) k.SearchQuery = value; }
    private void OnSelectedAlgorithmChanged(int value) { if (SshKeys is { } k) k.SelectedAlgorithmIndex = value; }
    private void OnDefaultKeyNameChanged(string? value) { if (ViewModel is { } vm) vm.Keys.DefaultKeyName = value ?? string.Empty; }
    private void OnAddKeysToAgentChanged(bool value) { if (ViewModel is { } vm) vm.Keys.AddKeysToAgent = value; }
    private void OnAgentRestrictDestChanged(bool value) { if (ViewModel is { } vm) vm.Keys.AddKeysToAgentRestrictDestination = value; }
    private void HandleGenerateKey() => ExecuteCommand(SshKeys?.GenerateCommand);

    private void HandleImportKey() => FireAndForget.Run(async () =>
    {
        if (SshKeys is not { } keys)
        {
            return;
        }
        IReadOnlyList<SelectedFileInfo> files = await VelaUiHost.FileDialogs.ShowOpenFileDialogAsync(new OpenFileDialogOptions
        {
            Title = Strings.Get("SetKeys_ImportDialogTitle"),
            AllowMultiple = false,
            InitialDirectory = StorageDefaults.SshDirectory(),
            OwnerWindowHandle = OwnerSession?.Window.NativeWindowHandle ?? 0
        });
        if (files.Count > 0 && !string.IsNullOrEmpty(files[0].Path))
        {
            await keys.ImportAsync(files[0].Path);
        }
    });

    private static void HandleCopyPublicKey(SshKeyInfo key) => FireAndForget.Run(async () =>
    {
        _ = await VelaUiHost.Clipboard.SetTextAsync(key.PublicKeyLine ?? key.Fingerprint);
    });

    private void HandleExportPublicKey(SshKeyInfo key) => FireAndForget.Run(async () =>
    {
        if (SshKeys is not { } keys)
        {
            return;
        }
        string? path = await PickDestinationAsync(key.Name + ".pub");
        if (path is not null)
        {
            await keys.ExportPublicKeyAsync(key, path);
        }
    });

    private void HandleExportPrivateKey(SshKeyInfo key) => FireAndForget.Run(async () =>
    {
        if (SshKeys is not { } keys)
        {
            return;
        }
        bool confirmed = await MessageDialog.ConfirmAsync(
            Strings.Get("SetKeys_ExportPrivateKeyTitle"),
            Strings.Format("SetKeys_ExportPrivateKeyConfirm", key.Name),
            confirmText: Strings.Get("SetKeys_ExportPrivateKeyConfirmButton"),
            kind: MessageDialogKind.Warning,
            danger: true,
            owner: OwnerSession);
        if (!confirmed)
        {
            return;
        }
        string? path = await PickDestinationAsync(key.Name);
        if (path is not null)
        {
            await keys.ExportPrivateKeyAsync(key, path);
        }
    });

    private void HandleDeleteKey(SshKeyInfo key) => FireAndForget.Run(async () =>
    {
        if (SshKeys is not { } keys)
        {
            return;
        }
        bool confirmed = await MessageDialog.ConfirmAsync(
            Strings.Get("SetKeys_DeleteKey"),
            Strings.Format("SetKeys_DeleteKeyConfirm", key.Name, key.PrivateKeyPath),
            kind: MessageDialogKind.Warning,
            danger: true,
            owner: OwnerSession);
        if (confirmed)
        {
            await keys.DeleteAsync(key);
        }
    });

    private async Task<string?> PickDestinationAsync(string suggestedName)
    {
        string? initialDir = await StorageDefaults.DownloadsDirectoryAsync();
        SelectedFileInfo? file = await VelaUiHost.FileDialogs.ShowSaveFileDialogAsync(new SaveFileDialogOptions
        {
            Title = Strings.Get("SetKeys_ExportKey"),
            SuggestedFileName = suggestedName,
            InitialDirectory = initialDir,
            OwnerWindowHandle = OwnerSession?.Window.NativeWindowHandle ?? 0
        });
        return file is not null && !string.IsNullOrEmpty(file.Path) ? file.Path : null;
    }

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
