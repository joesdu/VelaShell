using System.Globalization;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Style;

namespace VelaShell.Plugin.Ai.Ui;

/// <summary>
/// 单次工具调用的紧凑卡片(独立卡或工具组内紧凑子行):
/// 类别图标 | 工具名 | 单行参数摘要 | +N −M | 命令耗时/退出码 | 状态图标 | 展开箭头;
/// 点开后展示内联差异(含「在标签页中打开」)与可读参数/结果正文。
/// </summary>
public sealed partial class ChatToolCardView
{
    private const int MaxInlineDiffLines = 240;

    internal sealed record InlineDiffRow(
        string Key,
        bool IsGap,
        bool IsAdded,
        bool IsRemoved,
        string LineNoText,
        string Prefix,
        string Text);

    private IDisposable? _themeSub;

    internal ArcIconName KindIconName
    {
        get
        {
            _ = Revision;
            return Tool is { } t ? ToolIcons.ArcIcon(t.Name) : ArcIconName.Wrench;
        }
    }

    internal string ToolName
    {
        get
        {
            _ = Revision;
            return Tool?.Name ?? "";
        }
    }

    internal string ArgsSummary
    {
        get
        {
            _ = Revision;
            return Tool is { } t ? ToolDisplay.Summary(t.Arguments, 160) : "";
        }
    }

    internal bool IsExpanded
    {
        get
        {
            _ = Revision;
            return Tool?.Expanded == true;
        }
    }

    internal ToolFileDiff? CurrentDiff
    {
        get
        {
            _ = Revision;
            return Tool?.ResolveDiff();
        }
    }

    internal bool HasDiff => CurrentDiff is not null;
    internal string DiffAddedText => CurrentDiff is { } d ? $"+{d.Added}" : "";
    internal string DiffRemovedText => CurrentDiff is { } d ? $"−{d.Removed}" : "";
    internal bool ShowDiffLineNumbers => CurrentDiff?.HasLineNumbers == true;
    internal float DetailsMaxHeightPx => HasDiff ? 420f : 220f;

    internal string DiffFileName
    {
        get
        {
            _ = Revision;
            if (Tool is not { } t) return "";
            string? path = t.FileChange?.Path ?? CurrentDiff?.Path ?? t.DiffPath;
            return string.IsNullOrEmpty(path) ? t.Name : Path.GetFileName(path.Replace('\\', '/'));
        }
    }

    internal string OpenInTabTip
    {
        get
        {
            _ = Revision;
            return Owner?.LocInstance["DiffOpenInTab"] ?? "Open in tab";
        }
    }

    internal string CommandMetaText
    {
        get
        {
            _ = Revision;
            return Tool?.CommandMeta ?? "";
        }
    }

    internal bool IsMetaAccent
    {
        get
        {
            _ = Revision;
            return Tool?.CommandMetaTone == ChatPanelView.CommandMetaTone.Accent;
        }
    }

    internal bool IsMetaWarn
    {
        get
        {
            _ = Revision;
            return Tool?.CommandMetaTone == ChatPanelView.CommandMetaTone.Warning;
        }
    }

    internal bool IsStatusRunning
    {
        get
        {
            _ = Revision;
            return Tool?.StatusIcon == ChatPanelView.ToolStatusKind.Running;
        }
    }

    internal bool IsStatusOk
    {
        get
        {
            _ = Revision;
            return Tool?.StatusIcon == ChatPanelView.ToolStatusKind.Ok;
        }
    }

    internal bool IsStatusWarn
    {
        get
        {
            _ = Revision;
            return Tool?.StatusIcon == ChatPanelView.ToolStatusKind.Warn;
        }
    }

    internal ArcIconName StatusIconName
    {
        get
        {
            _ = Revision;
            return (Tool?.StatusIcon ?? ChatPanelView.ToolStatusKind.Running) switch
            {
                ChatPanelView.ToolStatusKind.Running => ArcIconName.Ellipsis,
                ChatPanelView.ToolStatusKind.Ok => ArcIconName.CircleCheck,
                _ => ArcIconName.CircleAlert
            };
        }
    }

    internal bool IsTrackingBackground
    {
        get
        {
            _ = Revision;
            return Tool?.IsTrackingBackgroundCommand == true;
        }
    }

    internal bool IsStoppingBackground
    {
        get
        {
            _ = Revision;
            return Tool?.StoppingBackground == true;
        }
    }

    internal string BackgroundTailText
    {
        get
        {
            _ = Revision;
            return Tool is { BackgroundTailLines.Count: > 0 } t ? string.Join('\n', t.BackgroundTailLines) : "";
        }
    }

    internal bool ShowBackgroundPanel => IsTrackingBackground || !string.IsNullOrEmpty(BackgroundTailText);

    internal string StopButtonLabel
    {
        get
        {
            _ = Revision;
            if (Owner is null) return "Stop";
            return Owner.LocInstance[IsStoppingBackground ? "CommandStopping" : "CommandStop"];
        }
    }

    internal string ArgsDetailsText
    {
        get
        {
            _ = Revision;
            if (Tool is not { } t) return "";
            string source = HasDiff
                ? ToolDisplay.WithoutKeys(t.Arguments, ToolDiff.IsDiffPayloadKey)
                : t.Arguments;
            string readable = ToolDisplay.Readable(source);
            return readable == "{}" && HasDiff ? "" : readable;
        }
    }

    internal string ResultDetailsText
    {
        get
        {
            _ = Revision;
            if (Tool is not { Result.Length: > 0 } t) return "";
            return ChatPanelView.TruncateToolText(ToolDisplay.Readable(t.Result));
        }
    }

    internal IReadOnlyList<InlineDiffRow> InlineDiffRows
    {
        get
        {
            _ = Revision;
            if (!IsExpanded || CurrentDiff is not { } diff) return [];
            var rows = new List<InlineDiffRow>();
            int idx = 0;
            bool first = true;
            foreach (LineDiffResult section in diff.Sections)
            {
                IReadOnlyList<DiffLine> collapsed = section.Collapse(3);
                if (collapsed.Count == 0) continue;
                if (!first)
                {
                    rows.Add(new InlineDiffRow($"sep-{idx++}", true, false, false, "", " ", "⋯"));
                }
                first = false;
                foreach (DiffLine line in collapsed)
                {
                    if (rows.Count >= MaxInlineDiffLines) break;
                    if (line.Kind == DiffLineKind.Gap)
                    {
                        string label = Owner is not null
                            ? Owner.LocInstance.F("DiffHiddenLines", line.HiddenCount)
                            : $"… {line.HiddenCount} unchanged lines …";
                        rows.Add(new InlineDiffRow($"gap-{idx++}", true, false, false, "", " ", label));
                    }
                    else
                    {
                        int num = line.Kind == DiffLineKind.Removed
                            ? line.OldNumber
                            : (line.NewNumber > 0 ? line.NewNumber : line.OldNumber);
                        string noText = num > 0 ? num.ToString(CultureInfo.InvariantCulture) : "";
                        string pfx = line.Kind switch
                        {
                            DiffLineKind.Added => "+",
                            DiffLineKind.Removed => "−",
                            _ => " "
                        };
                        rows.Add(new InlineDiffRow(
                            $"ln-{idx++}",
                            false,
                            line.Kind == DiffLineKind.Added,
                            line.Kind == DiffLineKind.Removed,
                            noText,
                            pfx,
                            line.Text));
                    }
                }
            }
            return rows;
        }
    }

    internal void HandleToggle()
    {
        if (Owner is not null && Tool is not null)
        {
            Owner.ToggleToolExpanded(Tool);
        }
    }

    internal void HandleStopBackground()
    {
        if (Owner is not null && Tool is not null)
        {
            _ = Owner.StopBackgroundCommandAsync(Tool);
        }
    }

    internal void HandleOpenDiffTab()
    {
        if (Owner is not null && Tool is not null)
        {
            Owner.OpenToolDiffDocument(Tool);
        }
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
