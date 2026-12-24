using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using VelaShell.Core.Sync;
using VelaShell.Services;
using VelaShell.ViewModels;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Style;

namespace VelaShell.Views.Settings;

/// <summary>云同步设置页：GitHub Gist 多端同步配置、端到端加密口令、同步范围、手动同步与版本历史恢复。</summary>
public partial class SyncPage
{
    private const string CreateTokenUrlValue = "https://github.com/settings/tokens/new?scopes=gist&description=VelaShell%20Cloud%20Sync";
    private const string WhatIsGistUrlValue = "https://docs.github.com/zh/get-started/writing-on-github/editing-and-sharing-content-with-gists/creating-gists";
    private const string TokenDocsUrlValue = "https://docs.github.com/zh/authentication/keeping-your-account-and-data-secure/managing-your-personal-access-tokens";

    internal sealed record RevisionRow(string Key, GistRevision Revision, string DeviceName, string ShortSha, string MetaText);

    /// <summary>初始化云同步设置页。</summary>
    public SyncPage()
    {
    }

    /// <summary>以指定视图模型初始化云同步设置页。</summary>
    public SyncPage(SettingsViewModel viewModel)
    {
        ViewModel = viewModel;
    }

    private SyncViewModel? Sync => ViewModel?.Sync;

    /// <inheritdoc />
    protected override void CollectWatches(
        SettingsViewModel viewModel,
        ICollection<INotifyPropertyChanged> npcTargets,
        ICollection<INotifyCollectionChanged> nccTargets)
    {
        npcTargets.Add(viewModel);
        if (viewModel.Sync is { } sync)
        {
            npcTargets.Add(sync);
            nccTargets.Add(sync.Revisions);
        }
    }

    private static string PageTitle => L("SetSync_Title");
    private static string PageSubtitle => L("SetSync_Subtitle");
    private static string IntroText => L("SetSync_Intro");
    private static string AccountSectionTitle => L("SetSync_SectionAccount");
    private static string TokenGuideTitle => L("SetSync_TokenGuideTitle");
    private static string TokenGuideStep1 => L("SetSync_TokenGuideStep1");
    private static string TokenGuideStep2 => L("SetSync_TokenGuideStep2");
    private static string TokenGuideStep3 => L("SetSync_TokenGuideStep3");
    private static string TokenLocalOnly => L("SetSync_TokenLocalOnly");
    private static string CreateTokenLinkLabel => L("SetSync_CreateTokenLink");
    private static string WhatIsGistLabel => L("SetSync_WhatIsGist");
    private static string TokenDocsLabel => L("SetSync_TokenDocs");
    private static string CreateTokenUrl => CreateTokenUrlValue;
    private static string WhatIsGistUrl => WhatIsGistUrlValue;
    private static string TokenDocsUrl => TokenDocsUrlValue;
    private static string EnableLabel => L("SetSync_Enable");
    private static string EnableDesc => L("SetSync_EnableDesc");
    private static string TokenLabel => L("SetSync_TokenLabel");
    private static string TokenDesc => L("SetSync_TokenDesc");
    private static string TokenPlaceholder => L("SetSync_TokenPlaceholder");
    private static string SavedLabel => L("SetSync_Saved");
    private static string GistIdDesc => L("SetSync_GistIdDesc");
    private static string GistIdPlaceholder => L("SetSync_GistIdPlaceholder");
    private static string DeviceNameLabel => L("SetSync_DeviceName");
    private static string DeviceNameDesc => L("SetSync_DeviceNameDesc");
    private static string E2eSectionTitle => L("SetSync_SectionE2E");
    private static string E2eDesc => L("SetSync_E2EDesc");
    private static string PassphrasePlaceholder => L("SetSync_PassphrasePlaceholder");
    private static string E2eEnabledNotice => L("SetSync_E2EEnabledNotice");
    private static string ScopeSectionTitle => L("SetSync_SectionScope");
    private static string ScopeAppSettingsLabel => L("SetSync_ScopeAppSettings");
    private static string ScopeProfilesLabel => L("ConnectionProfile");
    private static string ScopeProfilesDesc => L("SetSync_ScopeProfilesDesc");
    private static string ScopeSnippetsLabel => L("SetSync_ScopeSnippets");
    private static string ScopeLayoutTemplatesLabel => L("SetSync_ScopeLayoutTemplates");
    private static string ScopeLayoutTemplatesDesc => L("SetSync_ScopeLayoutTemplatesDesc");
    private static string AutoSyncLabel => L("SetSync_AutoSync");
    private static string AutoSyncDesc => L("SetSync_AutoSyncDesc");
    private static string ActionsSectionTitle => L("SetSync_Actions");
    private static string SaveConfigLabel => L("SetSync_SaveConfig");
    private static string SyncNowLabel => L("SetSync_SyncNow");
    private static string SyncNowTip => L("SetSync_SyncNowTip");
    private static string PushOnlyLabel => L("SetSync_PushOnly");
    private static string PushOnlyTip => L("SetSync_PushOnlyTip");
    private static string PullOnlyLabel => L("SetSync_PullOnly");
    private static string PullOnlyTip => L("SetSync_PullOnlyTip");
    private static string HistorySectionTitle => L("SetSync_SectionHistory");
    private static string HistoryDesc => L("SetSync_HistoryDesc");
    private static string RefreshHistoryLabel => L("SetSync_RefreshHistory");
    private static string RestoreRevisionLabel => L("SetSync_RestoreRevision");

    private bool HasSync { get { TrackRevision(); return Sync is not null; } }
    private bool Enabled { get { TrackRevision(); return Sync?.Enabled ?? false; } }
    private string TokenInput { get { TrackRevision(); return Sync?.TokenInput ?? string.Empty; } }
    private bool HasSavedToken { get { TrackRevision(); return Sync?.HasSavedToken ?? false; } }
    private string GistId { get { TrackRevision(); return Sync?.GistId ?? string.Empty; } }
    private string DeviceName { get { TrackRevision(); return Sync?.DeviceName ?? string.Empty; } }
    private string PassphraseInput { get { TrackRevision(); return Sync?.PassphraseInput ?? string.Empty; } }
    private bool HasSavedPassphrase { get { TrackRevision(); return Sync?.HasSavedPassphrase ?? false; } }
    private bool SyncAppSettings { get { TrackRevision(); return Sync?.SyncAppSettings ?? true; } }
    private bool SyncProfiles { get { TrackRevision(); return Sync?.SyncProfiles ?? true; } }
    private bool SyncSnippets { get { TrackRevision(); return Sync?.SyncSnippets ?? true; } }
    private bool SyncLayoutTemplates { get { TrackRevision(); return Sync?.SyncLayoutTemplates ?? true; } }
    private bool AutoSync { get { TrackRevision(); return Sync?.AutoSync ?? true; } }
    private bool IsBusy { get { TrackRevision(); return Sync?.IsBusy ?? false; } }
    private string LastSyncText { get { TrackRevision(); return Sync?.LastSyncText ?? string.Empty; } }
    private string StatusText { get { TrackRevision(); return Sync?.Status ?? string.Empty; } }
    private bool HasRevisions { get { TrackRevision(); return Sync?.HasRevisions ?? false; } }

    internal IReadOnlyList<RevisionRow> RevisionRows
    {
        get
        {
            TrackRevision();
            if (Sync is not { } sync)
            {
                return [];
            }
            var rows = new RevisionRow[sync.Revisions.Count];
            for (int i = 0; i < sync.Revisions.Count; i++)
            {
                GistRevision rev = sync.Revisions[i];
                string device = string.IsNullOrEmpty(rev.DeviceName) ? L("SetSync_UnknownDevice") : rev.DeviceName;
                string sha = rev.Version.Length > 10 ? rev.Version[..10] : rev.Version;
                string localTime = rev.CommittedAtUtc != DateTime.MinValue
                    ? DateTime.SpecifyKind(rev.CommittedAtUtc, DateTimeKind.Utc).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
                    : string.Empty;
                string meta = string.Create(CultureInfo.InvariantCulture, $"{localTime}  +{rev.Additions} -{rev.Deletions}");
                rows[i] = new RevisionRow(
                    string.Create(CultureInfo.InvariantCulture, $"{rev.Version}:{i}"),
                    rev,
                    device,
                    sha,
                    meta);
            }
            return rows;
        }
    }

    private void OnEnabledChanged(bool value) { if (Sync is { } s) s.Enabled = value; }
    private void OnTokenInputChanged(string value) { if (Sync is { } s) s.TokenInput = value; }
    private void OnGistIdChanged(string value) { if (Sync is { } s) s.GistId = value; }
    private void OnDeviceNameChanged(string value) { if (Sync is { } s) s.DeviceName = value; }
    private void OnPassphraseInputChanged(string value) { if (Sync is { } s) s.PassphraseInput = value; }
    private void OnSyncAppSettingsChanged(bool value) { if (Sync is { } s) s.SyncAppSettings = value; }
    private void OnSyncProfilesChanged(bool value) { if (Sync is { } s) s.SyncProfiles = value; }
    private void OnSyncSnippetsChanged(bool value) { if (Sync is { } s) s.SyncSnippets = value; }
    private void OnSyncLayoutTemplatesChanged(bool value) { if (Sync is { } s) s.SyncLayoutTemplates = value; }
    private void OnAutoSyncChanged(bool value) { if (Sync is { } s) s.AutoSync = value; }

    private static void HandleOpenCreateTokenLink() => _ = VelaUiHost.TryOpenExternalUrl(CreateTokenUrlValue);
    private static void HandleOpenWhatIsGistLink() => _ = VelaUiHost.TryOpenExternalUrl(WhatIsGistUrlValue);
    private static void HandleOpenTokenDocsLink() => _ = VelaUiHost.TryOpenExternalUrl(TokenDocsUrlValue);

    private void HandleSaveConfig() => ExecuteCommand(Sync?.SaveConfigCommand);
    private void HandleSyncNow() => ExecuteCommand(Sync?.SyncNowCommand);
    private void HandlePush() => ExecuteCommand(Sync?.PushCommand);
    private void HandlePull() => ExecuteCommand(Sync?.PullCommand);
    private void HandleLoadRevisions() => ExecuteCommand(Sync?.LoadRevisionsCommand);
    private void HandleRestoreRevision(GistRevision revision) => ExecuteCommand(Sync?.RestoreRevisionCommand, revision);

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
