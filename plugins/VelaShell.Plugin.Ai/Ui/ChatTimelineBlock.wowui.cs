using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Style;

namespace VelaShell.Plugin.Ai.Ui;

/// <summary>
/// 渲染一段按时间线排列的助手输出块(思考折叠区、过渡/结论正文、工具组/单张工具卡、插话卡、压缩分隔条),
/// 同时供实时消息体与收起后的「工作过程」折叠体复用。
/// </summary>
public sealed partial class ChatTimelineBlock
{
    private IDisposable? _themeSub;

    internal IReadOnlyList<ChatPanelView.TimelineEntry> SafeEntries
    {
        get
        {
            _ = Revision;
            return Entries ?? [];
        }
    }

    internal bool IsThinkingExpanded
    {
        get
        {
            _ = Revision;
            return Message?.ReasoningExpanded == true;
        }
    }

    internal string ThinkingTitle
    {
        get
        {
            _ = Revision;
            return Owner is not null && Message is not null ? Owner.ThinkingHeaderTitle(Message) : "";
        }
    }

    internal string ThinkingContent
    {
        get
        {
            _ = Revision;
            return Message?.Reasoning ?? "";
        }
    }

    internal string InterjectedLabel
    {
        get
        {
            _ = Revision;
            return Owner?.LocInstance["Interjected"] ?? "Interjected";
        }
    }

    internal string ProseContent(ChatPanelView.TimelineEntry entry)
    {
        _ = Revision;
        return entry.ProseText;
    }

    internal bool IsStreamingProse(ChatPanelView.TimelineEntry entry)
    {
        _ = Revision;
        if (Message is not { IsStreaming: true }) return false;
        IReadOnlyList<ChatPanelView.TimelineEntry> list = SafeEntries;
        return list.Count > 0 && ReferenceEquals(list[^1], entry);
    }

    internal bool IsGrouped(ChatPanelView.ToolGroupItem group)
    {
        _ = Revision;
        return group.IsGrouped;
    }

    internal ChatPanelView.ToolCallItem? SingleCardFor(ChatPanelView.ToolGroupItem group)
    {
        _ = Revision;
        return group.Cards.Count == 1 ? group.Cards[0] : null;
    }

    internal IReadOnlyList<ChatPanelView.ToolCallItem> VisibleCardsFor(ChatPanelView.ToolGroupItem group)
    {
        _ = Revision;
        return group.VisibleCards();
    }

    internal bool IsGroupExpanded(ChatPanelView.ToolGroupItem group)
    {
        _ = Revision;
        return group.Expanded;
    }

    internal string GroupTitle(ChatPanelView.ToolGroupItem group)
    {
        _ = Revision;
        return Owner is not null ? Owner.ToolGroupTitle(group) : "";
    }

    internal string GroupDetail(ChatPanelView.ToolGroupItem group)
    {
        _ = Revision;
        return Owner is not null ? Owner.ToolGroupDetail(group) : "";
    }

    internal bool IsGroupRunning(ChatPanelView.ToolGroupItem group)
    {
        _ = Revision;
        return group.StatusKind == ChatPanelView.ToolStatusKind.Running;
    }

    internal bool IsGroupOk(ChatPanelView.ToolGroupItem group)
    {
        _ = Revision;
        return group.StatusKind == ChatPanelView.ToolStatusKind.Ok;
    }

    internal bool IsGroupWarn(ChatPanelView.ToolGroupItem group)
    {
        _ = Revision;
        return group.StatusKind == ChatPanelView.ToolStatusKind.Warn;
    }

    internal ArcIconName GroupStatusIcon(ChatPanelView.ToolGroupItem group)
    {
        _ = Revision;
        return group.StatusKind switch
        {
            ChatPanelView.ToolStatusKind.Running => ArcIconName.Ellipsis,
            ChatPanelView.ToolStatusKind.Warn => ArcIconName.CircleAlert,
            _ => ArcIconName.CircleCheck
        };
    }

    internal bool IsCompactionExpanded(ChatPanelView.TimelineEntry entry)
    {
        _ = Revision;
        return entry.CompactionExpanded;
    }

    internal void HandleToggleThinking()
    {
        if (Owner is not null && Message is not null)
        {
            Owner.ToggleThinking(Message);
        }
    }

    internal void HandleToggleGroup(ChatPanelView.ToolGroupItem group)
    {
        Owner?.ToggleToolGroup(group);
    }

    internal void HandleToggleCompaction(ChatPanelView.TimelineEntry entry)
    {
        Owner?.ToggleCompaction(entry);
    }

    internal void HandleCopyCode(string text)
    {
        Owner?.CopyTextToClipboard(text);
    }

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        AttachArena(ctx.Arena);
        AiThemeBridge.UseWindowTheme(this, ctx.Arena, ref _themeSub);
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        BindConfigThemeIfPresent(ctx.Arena, rootNode, ref disposables);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _themeSub?.Dispose();
            _themeSub = null;
        }
        base.Dispose(disposing);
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
}
