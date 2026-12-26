using System.Collections.Specialized;
using System.ComponentModel;
using VelaShell.Core.Credentials;
using VelaShell.Core.Resources;
using VelaShell.ViewModels;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Style;
using FireAndForget = VelaShell.Services.FireAndForget;

namespace VelaShell.Views.Settings;

/// <summary>设置 → 共享凭据页：搜索、新建、编辑、删除共享凭据以及对关联连接发起登录测试。</summary>
public partial class SharedCredentialsPage
{
    internal sealed record CredentialRowView(
        string Key,
        SharedCredentialRow Row,
        string Name,
        bool MissingSecret,
        string UsernameText,
        string AuthText,
        string UsageText,
        bool HasUsers);

    /// <summary>初始化共享凭据设置页。</summary>
    public SharedCredentialsPage()
    {
    }

    /// <summary>以指定视图模型初始化共享凭据设置页。</summary>
    public SharedCredentialsPage(SettingsViewModel viewModel)
    {
        ViewModel = viewModel;
    }

    private SharedCredentialsViewModel? Credentials => ViewModel?.SharedCredentials;

    /// <inheritdoc />
    protected override void CollectWatches(
        SettingsViewModel viewModel,
        ICollection<INotifyPropertyChanged> npcTargets,
        ICollection<INotifyCollectionChanged> nccTargets)
    {
        npcTargets.Add(viewModel);
        npcTargets.Add(viewModel.SharedCredentials);
        nccTargets.Add(viewModel.SharedCredentials.FilteredItems);
    }

    private static string PageTitle => L("SetCred_Title");
    private static string PageSubtitle => L("SetCred_Subtitle");
    private static string SearchPlaceholder => L("SetCred_SearchPlaceholder");
    private static string NewLabel => L("SetCred_New");
    private static string NameHeader => L("Name");
    private static string UsernameHeader => L("Username");
    private static string AuthHeader => L("AuthMethodLabel");
    private static string UsageHeader => L("SetCred_ColUsage");
    private static string ActionsHeader => L("SetSync_Actions");
    private static string MissingSecretTip => L("SetCred_MissingSecretTip");
    private static string TestLoginsTip => L("SetCred_TestLogins");
    private static string EditTip => L("SetCred_Edit");
    private static string DeleteTip => L("SetCred_Delete");
    private static string EmptyText => L("SetCred_Empty");
    private static string StorageHint => L("SetCred_StorageHint");
    private static ColorRgba AccentColor => Services.VelaUiHost.ThemeState.Tokens.Value.Accent;
    private static ColorRgba IconMutedColor => Services.VelaUiHost.ThemeState.Tokens.Value.TextTertiary;

    private string SearchQuery { get { TrackRevision(); return Credentials?.SearchQuery ?? string.Empty; } }
    private bool IsAvailable { get { TrackRevision(); return Credentials?.IsAvailable ?? false; } }
    private bool IsEmpty { get { TrackRevision(); return Credentials?.IsEmpty ?? true; } }
    private bool CanTestLogins { get { TrackRevision(); return Credentials?.CanTestLogins ?? false; } }
    private string StatusMessage { get { TrackRevision(); return Credentials?.StatusMessage ?? string.Empty; } }

    internal IReadOnlyList<CredentialRowView> CredentialRows
    {
        get
        {
            TrackRevision();
            if (Credentials is not { } creds)
            {
                return [];
            }
            var rows = new CredentialRowView[creds.FilteredItems.Count];
            for (int i = 0; i < creds.FilteredItems.Count; i++)
            {
                SharedCredentialRow row = creds.FilteredItems[i];
                rows[i] = new CredentialRowView(
                    row.Credential.Id.ToString("N"),
                    row,
                    row.Name,
                    row.MissingSecret,
                    row.UsernameText,
                    row.AuthText,
                    row.UsageText,
                    row.HasUsers);
            }
            return rows;
        }
    }

    private void OnSearchQueryChanged(string value) { if (Credentials is { } c) c.SearchQuery = value; }
    private void HandleNewCredential() => FireAndForget.Run(() => EditAsync(null));
    private void HandleEditCredential(SharedCredentialRow row) => FireAndForget.Run(() => EditAsync(row.Credential));

    private void HandleTestLogins(SharedCredentialRow row) => FireAndForget.Run(async () =>
    {
        if (Credentials is { } creds)
        {
            _ = await creds.RequestLoginTestAsync(row.Credential);
        }
    });

    private void HandleDeleteCredential(SharedCredentialRow row) => FireAndForget.Run(async () =>
    {
        if (Credentials is not { } creds)
        {
            return;
        }
        bool confirmed = await MessageDialog.ConfirmAsync(
            Strings.Get("SetCred_Delete"),
            SharedCredentialsViewModel.DeleteConfirmMessage(row),
            confirmText: Strings.Delete,
            cancelText: Strings.Cancel,
            kind: MessageDialogKind.Warning,
            danger: true,
            owner: OwnerSession);
        if (confirmed)
        {
            await creds.DeleteAsync(row.Credential);
        }
    });

    private async Task EditAsync(SharedCredential? existing)
    {
        if (Credentials is not { } creds)
        {
            return;
        }
        SharedCredentialEditorViewModel? editor = await creds.CreateEditorAsync(existing);
        if (editor is null)
        {
            return;
        }
        SharedCredentialEditResult? result = await SharedCredentialEditorView.ShowAsync(editor, OwnerSession);
        if (result is null)
        {
            return;
        }
        await creds.SaveAsync(result);
        if (creds.CanTestLogins
            && result.Users.Count > 0
            && SharedCredentialsViewModel.ChangesLogin(existing, result.Credential))
        {
            bool runTest = await MessageDialog.ConfirmAsync(
                Strings.Get("SetCred_TestLogins"),
                Strings.Format("SharedCred_TestLoginsConfirm", result.Credential.Name, result.Users.Count),
                confirmText: Strings.Get("SharedCred_TestLoginsNow"),
                cancelText: Strings.Cancel,
                kind: MessageDialogKind.Info,
                owner: OwnerSession);
            if (runTest)
            {
                _ = await creds.RequestLoginTestAsync(result.Credential);
            }
        }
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
