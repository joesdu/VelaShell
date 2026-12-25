using VelaShell.Plugin.Ai.Agent;
using VelaShell.Plugin.Ai.Configuration;
using WowUI.ArcDesign;
using WowUI.Platform.Abstractions;

namespace VelaShell.Plugin.Ai.Ui;

public partial class ChatPanelView
{
    private static readonly string[] ReasoningKeys =
    [
        "ReasoningAuto", "ReasoningOff", "ReasoningLow", "ReasoningMedium", "ReasoningHigh",
        "ReasoningExtraHigh", "ReasoningMax"
    ];

    internal IFileDialogService? FileDialogs => FileDialogAmbient.TryGet(MountedArena);

    private SessionNavItem CurrentSession => SessionNavItems.FirstOrDefault(item => item.IsSelected)
        ?? new SessionNavItem(ActiveConversation.SessionKey, false);

    private List<ArcMenuItem> SessionMenu => [.. SessionNavItems.Select(item => new ArcMenuItem(
        item.Key, item.Text, item.IsSelected ? ArcIconName.Check : item.Connected ? ArcIconName.Server : ArcIconName.MessageSquare,
        OnSelect: () => SwitchConversation(item.SessionId ?? "")))];

    private bool ShowApproval
    {
        get { _ = _revision.Value; return _settings.Mode != ChatMode.Chat; }
    }

    internal List<ArcMenuItem> ModeMenu
    {
        get
        {
            _ = _revision.Value;
            return [.. ModeItems.Select((item, index) => new ArcMenuItem(((ChatMode)index).ToString(), item.Text,
                (ChatMode)index == _settings.Mode ? ArcIconName.Check : item.Icon,
                OnSelect: () => SetMode((ChatMode)index)))];
        }
    }

    internal List<ArcMenuItem> ApprovalMenu
    {
        get
        {
            _ = _revision.Value;
            return [.. ApprovalItems.Select((item, index) => new ArcMenuItem(((ApprovalMode)index).ToString(), item.Text,
                (ApprovalMode)index == _settings.Approval ? ArcIconName.Check : item.Icon,
                Danger: (ApprovalMode)index == ApprovalMode.Bypass, OnSelect: () => SetApprovalMode((ApprovalMode)index)))];
        }
    }

    internal ResolvedModel? ActiveProviderForRequest => ProviderForRequest(ActiveConversation);

    private ResolvedModel? ProviderForRequest(Conversation conversation)
    {
        ResolvedModel? model = ActiveProvider;
        return model is { ReasoningAdjustable: true } && conversation.OverrideModelId == model.Id
            ? model.WithReasoning(conversation.ReasoningOverride) : model;
    }

    private bool IsBypass { get { _ = _revision.Value; return _settings.Approval == ApprovalMode.Bypass; } }
    private bool IsReadOnlyAuto { get { _ = _revision.Value; return _settings.Approval == ApprovalMode.ReadOnlyAuto; } }
    private bool CanAdjustReasoning => ActiveProvider?.ReasoningAdjustable == true;
    private string ReasoningTip => T(!CanAdjustReasoning ? "ReasoningUnsupportedTip" : HasReasoningOverride ? "ReasoningOverrideTip" : "ReasoningTip");
    private string AttachTip => T("AttachLocal");
    internal float MeterWidth
    {
        get
        {
            int percent = ContextPercent;
            return percent <= 0 ? 0f : MathF.Max(2f, MathF.Round(48f * Math.Min(100, percent) / 100f));
        }
    }

    internal bool IsMeterWarning => ContextPercent >= 80 && ContextPercent < 95;
    internal bool IsMeterDanger => ContextPercent >= 95;
    private string ReasoningLabel => ActiveProviderForRequest is { } model ? ReasoningText(model.Reasoning) : "";
    private string ReasoningText(ReasoningLevel level) => _loc[ReasoningKeys[Math.Clamp((int)level, 0, ReasoningKeys.Length - 1)]];
    private bool HasReasoningOverride => ActiveProviderForRequest?.ReasoningOverride is not null;

    internal List<ArcMenuItem> ModelMenu
    {
        get
        {
            ResolvedModel? active = ActiveProvider;
            var items = new List<ArcMenuItem>(_providers.Count + 1);
            foreach (ResolvedModel model in _providers)
            {
                items.Add(new(model.Id, $"{model.Provider.Name} · {model.Name}",
                    model.Id == active?.Id ? ArcIconName.Check : ArcIconName.None, OnSelect: () => SelectModel(model.Id)));
            }
            items.Add(new("settings", _loc["ModelSettings"], ArcIconName.Settings, OnSelect: OpenSettingsDialog));
            return items;
        }
    }

    private void SelectModel(string id)
    {
        if (id == _settings.ActiveModelId || !_providers.Any(model => model.Id == id)) return;
        _settings.ActiveModelId = id;
        foreach (Conversation conversation in _conversations.Values)
        {
            conversation.OverrideModelId = null;
            conversation.ReasoningOverride = null;
        }
        NotifyUiChanged();
        _ = PersistSettingsAsync();
    }

    internal List<ArcMenuItem> ReasoningMenu
    {
        get
        {
            if (ActiveProviderForRequest is not { ReasoningAdjustable: true } model) return [];
            return [.. Enum.GetValues<ReasoningLevel>().Select(level => new ArcMenuItem(
                level.ToString(), ReasoningText(level), level == model.Reasoning ? ArcIconName.Check : ArcIconName.None,
                OnSelect: () =>
                {
                    if (ActiveProvider is not { ReasoningAdjustable: true } current || current.Id != model.Id) return;
                    ActiveConversation.OverrideModelId = current.Id;
                    ActiveConversation.ReasoningOverride = level == current.Config.Reasoning ? null : level;
                    NotifyUiChanged();
                }))];
        }
    }

    private string WorkspaceLabel
    {
        get
        {
            _ = _revision.Value;
            LocalWorkspace? current = _settings.LocalWorkspaces.FirstOrDefault(w => w.Id == _settings.LocalDefaultWorkspaceId);
            return current is null ? _loc["WorkspaceNone"] : WorkspaceName(current);
        }
    }

    private static string WorkspaceName(LocalWorkspace workspace) =>
        string.IsNullOrWhiteSpace(workspace.Name) ? workspace.RootPath : workspace.Name;

    internal List<ArcMenuItem> WorkspaceMenu
    {
        get
        {
            _ = _revision.Value;
            string? selected = _settings.LocalDefaultWorkspaceId;
            var items = new List<ArcMenuItem>
            {
                new("none", _loc["WorkspaceNone"], selected is null ? ArcIconName.Check : ArcIconName.None,
                    OnSelect: () => SelectWorkspace(null))
            };
            foreach (LocalWorkspace workspace in _settings.LocalWorkspaces)
            {
                items.Add(new(workspace.Id, WorkspaceName(workspace), selected == workspace.Id ? ArcIconName.Check : ArcIconName.Folder,
                    OnSelect: () => SelectWorkspace(workspace.Id)));
            }
            items.Add(new("choose", _loc["WorkspaceChoose"], ArcIconName.Plus, Disabled: FileDialogs is null,
                OnSelect: () => _ = ChooseWorkspaceAsync()));
            if (selected is not null)
                items.Add(new("remove", _loc["WorkspaceRemove"], ArcIconName.X, OnSelect: () =>
                {
                    if (_settings.LocalDefaultWorkspaceId != selected) return;
                    _settings.LocalWorkspaces.RemoveAll(w => w.Id == selected);
                    SelectWorkspace(null);
                }));
            return items;
        }
    }

    private void SelectWorkspace(string? id)
    {
        if (id is not null && !_settings.LocalWorkspaces.Any(w => w.Id == id && LocalPathScope.IsConfigured(w))) return;
        _settings.LocalDefaultWorkspaceId = id;
        NotifyUiChanged();
        _ = PersistSettingsAsync();
    }

    private async Task ChooseWorkspaceAsync()
    {
        if (FileDialogs is not { } picker) return;
        try
        {
            IReadOnlyList<string> paths = await picker.ShowOpenFolderDialogAsync(new OpenFolderDialogOptions
            {
                Title = _loc["WorkspaceChoose"]
            });
            if (_detached || paths.Count == 0 || !Directory.Exists(paths[0])) return;
            string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(paths[0]));
            StringComparison comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            LocalWorkspace? existing = _settings.LocalWorkspaces.FirstOrDefault(w => LocalPathScope.IsConfigured(w)
                && string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(w.RootPath)), path, comparison));
            if (existing is null)
            {
                existing = new LocalWorkspace { Name = Path.GetFileName(path), RootPath = path, AllowRead = true, AllowWrite = true };
                _settings.LocalWorkspaces.Add(existing);
            }
            SelectWorkspace(existing.Id);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            SetStatusSafe($"{_loc["Error"]}: {ex.Message}");
        }
    }

    internal bool ShowUsageButton
    {
        get
        {
            _ = _revision.Value;
            Conversation c = ActiveConversation;
            return c.TotalInputTokens > 0 || c.TotalOutputTokens > 0 || c.LastInputTokens > 0
                || (c.Busy && c.Breakdown is { Total: > 0 });
        }
    }

    internal bool ShowUsageMeter
    {
        get
        {
            _ = _revision.Value;
            UsageFigures f = CurrentUsageFigures();
            return f.Window > 0 && (f.Streaming || f.ContextTokens > 0);
        }
    }

    internal string TokenFlow
    {
        get
        {
            _ = _revision.Value;
            Conversation c = ActiveConversation;
            string estimate = c.Busy ? "~" : "";
            return $"↑{estimate}{ChatFormatting.Compact(c.TotalInputTokens)} ↓{estimate}{ChatFormatting.Compact(c.TotalOutputTokens)}";
        }
    }

    internal int ContextPercent => new ContextUsage(CurrentUsageFigures()).Percent;

    internal string ContextLabel
    {
        get
        {
            _ = _revision.Value;
            UsageFigures f = CurrentUsageFigures();
            var label = new System.Text.StringBuilder();
            string estimate = f.Streaming ? "~" : "";
            if (f.Window > 0 && (f.Streaming || f.ContextTokens > 0))
            {
                int percent = new ContextUsage(f).Percent;
                label.Append($"{_loc["CtxShort"]} {estimate}{percent}%");
            }
            if (!f.Streaming && f.LastCacheRead > 0 && f.LastInput > 0)
            {
                int hit = (int)Math.Min(100, Math.Round(f.LastCacheRead * 100.0 / f.LastInput));
                if (label.Length > 0) label.Append(" · ");
                label.Append($"{_loc["CacheShort"]} {hit}%");
            }
            return label.Length > 0 ? label.ToString() : UsageShortText;
        }
    }

    internal string UsageDetailsTip
    {
        get
        {
            _ = _revision.Value;
            return BuildUsagePlainText(CurrentUsageFigures());
        }
    }
}
