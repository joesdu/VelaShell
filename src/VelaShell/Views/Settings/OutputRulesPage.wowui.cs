using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using VelaShell.Controls.Controls;
using VelaShell.Core.Models;
using VelaShell.Core.OutputRules;
using VelaShell.Core.Resources;
using VelaShell.ViewModels;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Style;

namespace VelaShell.Views.Settings;

/// <summary>输出规则设置页：用户的高亮与自动应答规则管理（列表、优先级调整、编辑器与实时匹配测试）。</summary>
public partial class OutputRulesPage
{
    internal sealed record RuleItemRow(
        string Key,
        OutputRuleRowViewModel Row,
        bool Enabled,
        string DisplayName,
        string ActionText,
        string ScopeText,
        string Pattern,
        string Error,
        bool HasError);

    internal sealed record TestSegmentView(
        string Key,
        string Text,
        ColorRgba Foreground,
        ColorRgba Background,
        bool Bold,
        bool IsMatch);

    internal sealed record TestLineView(
        string Key,
        string LineNumber,
        IReadOnlyList<TestSegmentView> Segments,
        string? RespondNote,
        bool HasRespondNote);

    /// <summary>初始化输出规则设置页。</summary>
    public OutputRulesPage()
    {
    }

    /// <summary>以指定视图模型初始化输出规则设置页。</summary>
    public OutputRulesPage(SettingsViewModel viewModel)
    {
        ViewModel = viewModel;
    }

    private OutputRulesViewModel? Rules => ViewModel?.OutputRules;

    /// <inheritdoc />
    protected override void CollectWatches(
        SettingsViewModel viewModel,
        ICollection<INotifyPropertyChanged> npcTargets,
        ICollection<INotifyCollectionChanged> nccTargets)
    {
        npcTargets.Add(viewModel);
        npcTargets.Add(viewModel.Appearance);
        npcTargets.Add(viewModel.OutputRules);
        nccTargets.Add(viewModel.OutputRules.Rules);
        nccTargets.Add(viewModel.OutputRules.TestResults);
        foreach (OutputRuleRowViewModel row in viewModel.OutputRules.Rules)
        {
            npcTargets.Add(row);
        }
    }

    private static string PageTitle => L("OutRule_Title");
    private static string PageSubtitle => L("OutRule_Subtitle");
    private static string IntroText => L("OutRule_Intro");
    private static string SafetyNote => L("OutRule_SafetyNote");
    private static string ListSectionTitle => L("OutRule_ListSection");
    private static string AddRuleLabel => L("OutRule_Add");
    private static string EmptyText => L("OutRule_Empty");
    private static string MoveUpTip => L("OutRule_MoveUp");
    private static string MoveDownTip => L("OutRule_MoveDown");
    private static string EditTip => L("Edit");
    private static string DeleteTip => L("Delete");
    private static string NameLabel => L("OutRule_Name");
    private static string NamePlaceholder => L("OutRule_NamePlaceholder");
    private static string PatternLabel => L("OutRule_Pattern");
    private static string PatternPlaceholder => L("OutRule_PatternPlaceholder");
    private static string CaseSensitiveLabel => L("OutRule_CaseSensitive");
    private static string PatternDesc => L("OutRule_PatternDesc");
    private static string ActionLabel => L("OutRule_Action");
    private static string ScopeLabel => L("OutRule_Scope");
    private static string ScopeTargetPlaceholder => L("OutRule_ScopeTargetPlaceholder");
    private static string ForegroundLabel => L("OutRule_Foreground");
    private static string BackgroundLabel => L("OutRule_Background");
    private static string BoldLabel => L("OutRule_Bold");
    private static string HighlightDesc => L("OutRule_HighlightDesc");
    private static string ResponseLabel => L("OutRule_Response");
    private static string ResponsePlaceholder => L("OutRule_ResponsePlaceholder");
    private static string SendEnterLabel => L("OutRule_SendEnter");
    private static string ResponseDesc => L("OutRule_ResponseDesc");
    private static string CooldownLabel => L("OutRule_Cooldown");
    private static string CooldownDesc => L("OutRule_CooldownDesc");
    private static string MaxPerMinuteLabel => L("OutRule_MaxPerMinute");
    private static string MaxPerMinuteDesc => L("OutRule_MaxPerMinuteDesc");
    private static string ForwardSyncLabel => L("OutRule_ForwardSync");
    private static string ForwardSyncDesc => L("OutRule_ForwardSyncDesc");
    private static string CancelLabel => L("Cancel");
    private static string DoneLabel => L("OutRule_Done");
    private static string TestSectionTitle => L("OutRule_TestSection");
    private static string TestDesc => L("OutRule_TestDesc");
    private static string TestPlaceholder => L("OutRule_TestPlaceholder");

    private bool CanAdd { get { TrackRevision(); return Rules?.CanAdd ?? true; } }
    private bool IsEmpty { get { TrackRevision(); return Rules?.IsEmpty ?? true; } }
    private string LimitText { get { TrackRevision(); return Rules?.LimitText ?? string.Empty; } }
    private bool IsEditing { get { TrackRevision(); return Rules?.IsEditing ?? false; } }
    private string EditorTitle { get { TrackRevision(); return Rules?.EditorTitle ?? string.Empty; } }
    private string DraftName { get { TrackRevision(); return Rules?.DraftName ?? string.Empty; } }
    private string DraftPattern { get { TrackRevision(); return Rules?.DraftPattern ?? string.Empty; } }
    private bool DraftCaseSensitive { get { TrackRevision(); return Rules?.DraftCaseSensitive ?? false; } }
    private int DraftActionIndex { get { TrackRevision(); return Rules?.DraftActionIndex ?? 0; } }
    private bool DraftIsHighlight { get { TrackRevision(); return Rules?.DraftIsHighlight ?? true; } }
    private bool DraftIsRespond { get { TrackRevision(); return Rules?.DraftIsRespond ?? false; } }
    private int DraftScopeIndex { get { TrackRevision(); return Rules?.DraftScopeIndex ?? 0; } }
    private bool DraftNeedsScopeTarget { get { TrackRevision(); return Rules?.DraftNeedsScopeTarget ?? false; } }
    private string DraftScopeTargetId { get { TrackRevision(); return Rules?.DraftScopeTarget?.Id.ToString("D") ?? string.Empty; } }
    private int DraftForegroundIndex { get { TrackRevision(); return Rules?.Draft?.Foreground ?? -1; } }
    private int DraftBackgroundIndex { get { TrackRevision(); return Rules?.Draft?.Background ?? -1; } }
    private bool HasDraftForegroundSwatch => DraftForegroundIndex >= 0;
    private bool HasDraftBackgroundSwatch => DraftBackgroundIndex >= 0;
    private ColorRgba DraftForegroundSwatch => ResolvePaletteColor(DraftForegroundIndex, CurrentArcToken.Foreground);
    private ColorRgba DraftBackgroundSwatch => ResolvePaletteColor(DraftBackgroundIndex, CurrentArcToken.SurfaceMuted);
    private bool DraftBold { get { TrackRevision(); return Rules?.DraftBold ?? false; } }
    private string DraftResponse { get { TrackRevision(); return Rules?.DraftResponse ?? string.Empty; } }
    private bool DraftSendEnter { get { TrackRevision(); return Rules?.DraftSendEnter ?? true; } }
    private decimal DraftCooldownSeconds { get { TrackRevision(); return Rules?.DraftCooldownSeconds ?? OutputRuleLimits.DefaultCooldownSeconds; } }
    private decimal DraftMaxPerMinute { get { TrackRevision(); return Rules?.DraftMaxPerMinute ?? OutputRuleLimits.DefaultMaxPerMinute; } }
    private bool DraftForwardToSyncChannel { get { TrackRevision(); return Rules?.DraftForwardToSyncChannel ?? false; } }
    private string DraftError { get { TrackRevision(); return Rules?.DraftError ?? string.Empty; } }
    private bool HasDraftError { get { TrackRevision(); return Rules?.HasDraftError ?? false; } }
    private string TestText { get { TrackRevision(); return Rules?.TestText ?? string.Empty; } }
    private string TestSummary { get { TrackRevision(); return Rules?.TestSummary ?? string.Empty; } }

    private static IReadOnlyList<ArcSelectOption<int>> ActionOptions =>
    [
        new(0, L("OutRule_ActionHighlight")),
        new(1, L("OutRule_ActionRespond"))
    ];

    private static IReadOnlyList<ArcSelectOption<int>> ScopeOptions =>
    [
        new(0, L("OutRule_ScopeGlobal")),
        new(1, L("OutRule_ScopeGroup")),
        new(2, L("OutRule_ScopeProfile"))
    ];

    private IReadOnlyList<ArcSelectOption<string>> ScopeTargetOptions
    {
        get
        {
            TrackRevision();
            IReadOnlyList<OutputRuleScopeTarget> targets = Rules?.ScopeTargets ?? [];
            var options = new ArcSelectOption<string>[targets.Count];
            for (int i = 0; i < targets.Count; i++)
            {
                options[i] = new ArcSelectOption<string>(targets[i].Id.ToString("D"), targets[i].Name);
            }
            return options;
        }
    }

    private IReadOnlyList<ArcSelectOption<int>> PaletteOptions
    {
        get
        {
            TrackRevision();
            IReadOnlyList<OutputRulePaletteChoice> choices = Rules?.PaletteChoices ?? [];
            var options = new ArcSelectOption<int>[choices.Count];
            for (int i = 0; i < choices.Count; i++)
            {
                options[i] = new ArcSelectOption<int>(choices[i].Index ?? -1, choices[i].Name);
            }
            return options;
        }
    }

    internal IReadOnlyList<RuleItemRow> RuleRows
    {
        get
        {
            TrackRevision();
            if (Rules is not { } rules)
            {
                return [];
            }
            var items = new RuleItemRow[rules.Rules.Count];
            for (int i = 0; i < rules.Rules.Count; i++)
            {
                OutputRuleRowViewModel row = rules.Rules[i];
                items[i] = new RuleItemRow(
                    string.Create(CultureInfo.InvariantCulture, $"{row.Rule.Id:N}:{i}"),
                    row,
                    row.Enabled,
                    row.DisplayName,
                    row.ActionText,
                    row.ScopeText,
                    row.Pattern,
                    row.Error,
                    row.HasError);
            }
            return items;
        }
    }

    internal IReadOnlyList<TestLineView> TestPreviewLines
    {
        get
        {
            TrackRevision();
            if (Rules is not { } rules || string.IsNullOrEmpty(rules.TestText))
            {
                return [];
            }
            List<OutputRule> activeRules = rules.Draft is { } draft
                ? [draft]
                : [.. rules.Rules.Select(r => r.Rule)];
            IReadOnlyList<OutputRuleTestLine> lines = OutputRuleTester.Run(activeRules, rules.TestText, out _);
            IReadOnlyList<string> hex = ViewModel?.TerminalSchemeSwatches ?? [];
            ColorRgba defaultFg = CurrentArcToken.Foreground;
            ColorRgba transparentBg = new(0, 0, 0, 0);

            var views = new TestLineView[lines.Count];
            for (int l = 0; l < lines.Count; l++)
            {
                OutputRuleTestLine line = lines[l];
                var segs = new TestSegmentView[line.Segments.Count];
                for (int s = 0; s < line.Segments.Count; s++)
                {
                    OutputRuleTestSegment seg = line.Segments[s];
                    OutputRule? rule = seg.Rule;
                    ColorRgba fg = TryPaletteColor(hex, rule?.Foreground, out ColorRgba parsedFg) ? parsedFg : defaultFg;
                    ColorRgba bg = TryPaletteColor(hex, rule?.Background, out ColorRgba parsedBg) ? parsedBg : transparentBg;
                    segs[s] = new TestSegmentView(
                        string.Create(CultureInfo.InvariantCulture, $"{line.LineNumber}:{s}"),
                        seg.Text,
                        fg,
                        bg,
                        rule?.Bold ?? false,
                        rule is not null);
                }
                string? note = line.Responders.Count > 0 ? DescribeResponse(line.Responders[0]) : null;
                views[l] = new TestLineView(
                    line.LineNumber.ToString(CultureInfo.InvariantCulture),
                    line.LineNumber.ToString(CultureInfo.InvariantCulture),
                    segs,
                    note,
                    note is not null);
            }
            return views;
        }
    }

    private ColorRgba ResolvePaletteColor(int paletteIndex, ColorRgba fallback)
    {
        IReadOnlyList<string> hex = ViewModel?.TerminalSchemeSwatches ?? [];
        return TryPaletteColor(hex, paletteIndex >= 0 ? paletteIndex : null, out ColorRgba color) ? color : fallback;
    }

    private static bool TryPaletteColor(IReadOnlyList<string> hex, int? index, out ColorRgba color)
    {
        if (index is { } i && i >= 0 && i < hex.Count && ColorHex.TryParseHex(hex[i], out color))
        {
            return true;
        }
        color = default;
        return false;
    }

    private static string DescribeResponse(OutputRule rule)
    {
        string name = string.IsNullOrWhiteSpace(rule.Name) ? rule.Pattern : rule.Name;
        string sent = rule.Response + (rule.SendEnter ? Strings.Get("OutRule_TestEnterKey") : string.Empty);
        return Strings.Format("OutRule_TestRespond", name, sent);
    }

    private void HandleAddRule() => ExecuteCommand(Rules?.AddCommand);
    private static void OnRowEnabledChanged(OutputRuleRowViewModel row, bool value) => row.Enabled = value;
    private void HandleMoveUp(OutputRuleRowViewModel row) => Rules?.Move(row, -1);
    private void HandleMoveDown(OutputRuleRowViewModel row) => Rules?.Move(row, 1);
    private void HandleEditRule(OutputRuleRowViewModel row) => Rules?.BeginEdit(row);
    private void HandleDeleteRule(OutputRuleRowViewModel row) => Rules?.Delete(row);
    private void OnDraftNameChanged(string value) { if (Rules is { } r) r.DraftName = value; }
    private void OnDraftPatternChanged(string value) { if (Rules is { } r) r.DraftPattern = value; }
    private void OnDraftCaseSensitiveChanged(bool value) { if (Rules is { } r) r.DraftCaseSensitive = value; }
    private void OnDraftActionChanged(int value) { if (Rules is { } r) r.DraftActionIndex = value; }
    private void OnDraftScopeChanged(int value) { if (Rules is { } r) r.DraftScopeIndex = value; }

    private void OnDraftScopeTargetChanged(string? id)
    {
        if (Rules is not { } r || !Guid.TryParse(id, out Guid targetId))
        {
            return;
        }
        OutputRuleScopeTarget? target = r.ScopeTargets.FirstOrDefault(t => t.Id == targetId);
        if (target is not null)
        {
            r.DraftScopeTarget = target;
        }
    }

    private void OnDraftForegroundChanged(int value)
    {
        if (Rules is not { } r)
        {
            return;
        }
        int? targetIndex = value < 0 ? null : value;
        r.DraftForeground = r.PaletteChoices.FirstOrDefault(c => c.Index == targetIndex);
    }

    private void OnDraftBackgroundChanged(int value)
    {
        if (Rules is not { } r)
        {
            return;
        }
        int? targetIndex = value < 0 ? null : value;
        r.DraftBackground = r.PaletteChoices.FirstOrDefault(c => c.Index == targetIndex);
    }

    private void OnDraftBoldChanged(bool value) { if (Rules is { } r) r.DraftBold = value; }
    private void OnDraftResponseChanged(string value) { if (Rules is { } r) r.DraftResponse = value; }
    private void OnDraftSendEnterChanged(bool value) { if (Rules is { } r) r.DraftSendEnter = value; }
    private void OnDraftCooldownChanged(decimal value) { if (Rules is { } r) r.DraftCooldownSeconds = value; }
    private void OnDraftMaxPerMinuteChanged(decimal value) { if (Rules is { } r) r.DraftMaxPerMinute = value; }
    private void OnDraftForwardSyncChanged(bool value) { if (Rules is { } r) r.DraftForwardToSyncChannel = value; }
    private void HandleCancelEdit() => ExecuteCommand(Rules?.CancelEditCommand);
    private void HandleCommitEdit() => ExecuteCommand(Rules?.CommitEditCommand);
    private void OnTestTextChanged(string value) { if (Rules is { } r) r.TestText = value; }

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
