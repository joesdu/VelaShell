using System.ComponentModel;
using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using ReactiveUI.Primitives;
using VelaShell.Core.Logging;
using VelaShell.Localization;
using VelaShell.PluginSdk.Versioning;
using VelaShell.Services;
using VelaShell.Services.Update;
using VelaShell.ViewModels;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Desktop;
using WowUI.Reactive;
using WowUI.Style;

namespace VelaShell.Views;

/// <summary>展示当前版本或可用正式版的更新说明（使用 <see cref="ArcMarkdown" />），更新操作固定到展示的清单。</summary>
public partial class ReleaseNotesDialog
{
    private static readonly ILogger Log = AppLog.For("ReleaseNotes");

    private readonly IReleaseNotesSource? _source;
    private readonly SettingsViewModel? _updates;
    private readonly string? _currentVersion;
    private readonly bool _selectVersion;
    private readonly ArcScopedState<int> _revision = new(0);

    private ReleaseNotes? _notes;
    private bool _hasUpdate;
    private bool _downloadStarted;
    private bool _downloading;
    private bool _isLoading;
    private string _statusText = string.Empty;
    private string _checkStatusText = string.Empty;
    private string _markdownBody = string.Empty;
    private bool _showRetry;
    private bool _showUpdateButton;
    private bool _canClickUpdate;
    private string _updateButtonText = string.Empty;
    private string _updateStatusText = string.Empty;
    private CancellationTokenSource? _request;
    private bool _closed;

    /// <summary>无参构造（不联网）。</summary>
    public ReleaseNotesDialog() { }

    /// <summary>通过指定发布源加载更新说明。</summary>
    public ReleaseNotesDialog(IReleaseNotesSource source) => _source = source;

    /// <summary>按运行版本选择日志，并复用关于页的下载、进度与重启状态。</summary>
    public ReleaseNotesDialog(IReleaseNotesSource source, SettingsViewModel updates)
        : this(source, updates.CurrentUpdateVersion)
    {
        _updates = updates;
        RefreshUpdateAction();
    }

    internal ReleaseNotesDialog(IReleaseNotesSource source, string? currentVersion)
        : this(source)
    {
        _currentVersion = currentVersion;
        _selectVersion = true;
    }

    /// <summary>以模态窗口展示最新更新说明。</summary>
    public static Task ShowAsync(IReleaseNotesSource source, WowUIDesktopSession? owner = null)
    {
        var dialog = new ReleaseNotesDialog(source);
        return ShowModalCoreAsync(dialog, owner);
    }

    /// <summary>按运行版本展示更新说明并联动自更新状态。</summary>
    public static Task ShowAsync(IReleaseNotesSource source, SettingsViewModel updates, WowUIDesktopSession? owner = null)
    {
        var dialog = new ReleaseNotesDialog(source, updates);
        return ShowModalCoreAsync(dialog, owner);
    }

    private static Task<bool> ShowModalCoreAsync(ReleaseNotesDialog dialog, WowUIDesktopSession? owner) =>
        VelaWindowHost.ShowModalAsync(
            dialog,
            LocalizedStrings.Instance["SetAbout_Changelog"],
            width: 780,
            height: 660,
            minWidth: 420f,
            minHeight: 300f,
            owner: owner);

    /// <summary>「在 GitHub 上查看」要打开的发布页;没有可用地址时为 null。</summary>
    internal Uri? ReleaseUri { get; private set; }

    internal static bool IsAllowedLink(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) && uri.Scheme == Uri.UriSchemeHttps;

    /// <summary>外部 Markdown 净化：不加载图片，移除非 https 链接。</summary>
    internal static string SanitizeMarkdown(string body)
    {
        if (string.IsNullOrEmpty(body))
        {
            return string.Empty;
        }
        // Strip markdown images ![alt](url) -> alt
        string withoutImages = Regex.Replace(body, @"!\[([^\]]*)\]\([^\)]*\)", "$1");
        // Strip non-https markdown links [text](url) -> text
        return Regex.Replace(withoutImages, @"\[([^\]]+)\]\(([^)]+)\)", match =>
        {
            string url = match.Groups[2].Value.Trim();
            return IsAllowedLink(url) ? match.Value : match.Groups[1].Value;
        });
    }

    private bool HasReleaseHeader { get { _ = _revision.Value; return _notes is not null; } }
    private string VersionText { get { _ = _revision.Value; return _notes?.Tag ?? string.Empty; } }
    private string VersionBadgeText
    {
        get
        {
            _ = _revision.Value;
            return Loc(_hasUpdate || !_selectVersion ? "ReleaseNotes_Latest" : "ReleaseNotes_CurrentVersion");
        }
    }
    private string PublishedText
    {
        get
        {
            _ = _revision.Value;
            return _notes?.PublishedAt is { } publishedAt
                ? LocalizedStrings.Instance.Format("ReleaseNotes_PublishedAt", publishedAt.ToLocalTime().ToString("d", CultureInfo.CurrentCulture))
                : string.Empty;
        }
    }
    private bool IsLoading { get { _ = _revision.Value; return _isLoading; } }
    private bool HasMarkdownBody { get { _ = _revision.Value; return !_isLoading && !string.IsNullOrEmpty(_markdownBody); } }
    private string MarkdownBody { get { _ = _revision.Value; return _markdownBody; } }
    private string StatusText { get { _ = _revision.Value; return _statusText; } }
    private string CheckStatusText { get { _ = _revision.Value; return _checkStatusText; } }
    private bool CanOpenGitHub { get { _ = _revision.Value; return ReleaseUri is not null; } }
    private bool ShowRetryButton { get { _ = _revision.Value; return _showRetry; } }
    private bool ShowUpdateButton { get { _ = _revision.Value; return _showUpdateButton; } }
    private bool CanClickUpdate { get { _ = _revision.Value; return _canClickUpdate; } }
    private string UpdateButtonText { get { _ = _revision.Value; return _updateButtonText; } }
    private string UpdateStatusText { get { _ = _revision.Value; return _updateStatusText; } }
    private bool ShowDownloadNotice { get { _ = _revision.Value; return _downloading; } }

    private static string Loc(string key) => LocalizedStrings.Instance[key];

    private void Bump()
    {
        if (!_closed)
        {
            VelaUiDispatcher.Post(() =>
            {
                if (!_closed)
                {
                    _revision.Value = _revision.Peek() + 1;
                }
            });
        }
    }

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        AttachArena(ctx.Arena);
        _revision.Attach(ref disposables);
        if (_updates is { } updates)
        {
            updates.PropertyChanged += OnUpdateStateChanged;
            disposables.Add(new ActionDisposable(() => updates.PropertyChanged -= OnUpdateStateChanged));
        }
        disposables.Add(new ActionDisposable(() =>
        {
            _closed = true;
            _request?.Cancel();
        }));
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        BindConfigThemeIfPresent(ctx.Arena, rootNode, ref disposables);
        FireAndForget.Run(LoadAsync);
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

    private async Task LoadAsync()
    {
        if (_source is null || _request is not null || _closed)
        {
            return;
        }
        using CancellationTokenSource request = new();
        _request = request;
        _isLoading = true;
        _statusText = string.Empty;
        _checkStatusText = string.Empty;
        _markdownBody = string.Empty;
        _showRetry = false;
        ReleaseUri = null;
        _notes = null;
        _hasUpdate = false;
        RefreshUpdateAction();
        Bump();

        try
        {
            ReleaseNotes? notes;
            if (!_selectVersion)
            {
                notes = await _source.GetLatestReleaseNotesAsync(request.Token);
            }
            else if (!SemanticVersion.TryParse(_currentVersion, out SemanticVersion current))
            {
                _statusText = Loc("ReleaseNotes_UnknownVersion");
                return;
            }
            else
            {
                Exception? checkError = null;
                ReleaseNotes? latest = null;
                try
                {
                    latest = await _source.GetLatestReleaseNotesAsync(request.Token);
                }
                catch (OperationCanceledException) when (request.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    checkError = ex;
                }
                if (latest is not null && (!SemanticVersion.TryParse(latest.Tag, out SemanticVersion latestVersion)
                    || latestVersion.IsPreRelease))
                {
                    checkError = new FormatException("Invalid release version.");
                    latest = null;
                }
                _hasUpdate = latest is not null && SemanticVersion.TryParse(latest.Tag, out SemanticVersion newest) && newest > current;
                bool sameVersion = latest is not null && SemanticVersion.TryParse(latest.Tag, out SemanticVersion published) && published == current;
                notes = _hasUpdate || sameVersion
                    ? latest
                    : await _source.GetReleaseNotesForVersionAsync(_currentVersion!, request.Token);
                if (checkError is not null && !_closed)
                {
                    Log.LogWarning("Update discovery failed: {CheckError}", checkError);
                    _checkStatusText = Loc("ReleaseNotes_CheckFailed");
                    _showRetry = true;
                }
            }
            if (_closed)
            {
                return;
            }
            _notes = notes;
            ReleaseUri = notes is null ? null : ReleasePage.Resolve(notes.HtmlUrl);
            if (notes is null || string.IsNullOrWhiteSpace(notes.Body))
            {
                _statusText = Loc(notes is null
                    ? (_selectVersion ? "ReleaseNotes_NoCurrentRelease" : "ReleaseNotes_NoRelease")
                    : "ReleaseNotes_EmptyBody");
            }
            else
            {
                _markdownBody = SanitizeMarkdown(notes.Body);
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            // 关闭窗口引起的取消不显示失败。
        }
        catch (Exception ex)
        {
            Log.LogError(ex, "Unhandled exception");
            if (!_closed)
            {
                bool rateLimited = ex is HttpRequestException { StatusCode: HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests };
                _statusText = Loc(rateLimited ? "ReleaseNotes_RateLimited" : "ReleaseNotes_LoadFailed");
                _showRetry = true;
            }
        }
        finally
        {
            _request = null;
            if (!_closed)
            {
                _isLoading = false;
                RefreshUpdateAction();
                Bump();
            }
        }
    }

    private void OnUpdateStateChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!_closed && e.PropertyName is nameof(SettingsViewModel.IsUpdating)
            or nameof(SettingsViewModel.ReadyUpdate) or nameof(SettingsViewModel.UpdateReady))
        {
            RefreshUpdateAction();
            Bump();
        }
        else if (!_closed && e.PropertyName is nameof(SettingsViewModel.UpdateStatus))
        {
            RefreshUpdateStatus();
            Bump();
        }
    }

    private bool IsDisplayedUpdateReady() => _notes?.Manifest is { } target && _updates?.ReadyUpdate is { } ready
        && string.Equals(target.Tag, ready.Tag, StringComparison.Ordinal)
        && string.Equals(target.Version, ready.Version, StringComparison.Ordinal)
        && Equals(target.AssetForCurrentPlatform(), ready.AssetForCurrentPlatform());

    private void RefreshUpdateAction()
    {
        _showUpdateButton = false;
        RefreshUpdateStatus();
        if (_updates is null || _updates.UpdatesManagedByStore || !_hasUpdate || _notes?.Manifest is null)
        {
            return;
        }
        bool manual = !_updates.CanSelfUpdate || OperatingSystem.IsLinux();
        _showUpdateButton = !manual || ReleaseUri is not null;
        _canClickUpdate = !_updates.IsUpdating;
        _updateButtonText = Loc(manual ? "ReleaseNotes_OpenReleasePage"
            : IsDisplayedUpdateReady() ? "SetAbout_RestartToUpdate" : "ReleaseNotes_UpdateNow");
    }

    private void RefreshUpdateStatus()
    {
        _updateStatusText = string.Empty;
        if (_updates is null)
        {
            return;
        }
        if (_updates.UpdatesManagedByStore)
        {
            _updateStatusText = Loc("SetAbout_StoreManagedUpdates");
            return;
        }
        if (_downloadStarted || _updates.IsUpdating || _updates.UpdateReady)
        {
            _updateStatusText = _updates.UpdateStatus ?? string.Empty;
        }
    }

    private void HandleUpdateClick() => FireAndForget.Run(async () =>
    {
        if (_updates is null || !_hasUpdate || _notes?.Manifest is not { } manifest
            || _updates.IsUpdating || _updates.UpdatesManagedByStore)
        {
            return;
        }
        if (!_updates.CanSelfUpdate || OperatingSystem.IsLinux())
        {
            if (ReleaseUri is { } uri)
            {
                VelaUiHost.TryOpenExternalUrl(uri.AbsoluteUri);
            }
            return;
        }
        if (IsDisplayedUpdateReady())
        {
            await _updates.RestartToUpdateCommand.Execute().FirstAsync();
            return;
        }
        _downloadStarted = true;
        _downloading = true;
        RefreshUpdateAction();
        Bump();
        await _updates.UpdateFromReleaseAsync(manifest);
        _downloading = false;
        if (!_closed)
        {
            RefreshUpdateAction();
            Bump();
        }
    });

    private void HandleGitHubClick()
    {
        if (ReleaseUri is { } uri)
        {
            VelaUiHost.TryOpenExternalUrl(uri.AbsoluteUri);
        }
    }

    private void HandleRetryClick() => FireAndForget.Run(LoadAsync);

    private void HandleClose() => Close(true);

    private void HandleKeyDown(RoutedEvent evt)
    {
        if (evt.KeyCode == (ushort)VirtualKey.Escape && evt.Modifiers == KeyModifiers.None)
        {
            evt.StopPropagation();
            HandleClose();
        }
    }
}
