using VelaShell.Core.Models;
using VelaShell.Core.Resources;
using VelaShell.Localization;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Desktop;
using WowUI.Reactive;
using WowUI.Style;

namespace VelaShell.Views;

/// <summary>
/// 快捷命令的变量询问框：每个 <c>{{变量}}</c> 一行输入（预填默认值或上次记忆值），下方实时预览替换后的命令。
/// </summary>
public static class QuickCommandVariablesPrompt
{
    /// <summary>弹框询问变量值；确认时返回「变量名 → 值」，取消返回 null。</summary>
    public static async Task<IReadOnlyDictionary<string, string>?> ShowAsync(
        string? commandName,
        QuickCommandTemplate template,
        IReadOnlyDictionary<string, string>? initialValues = null,
        WowUIDesktopSession? owner = null)
    {
        var values = template.Variables.ToDictionary(
            v => v.Name,
            v => initialValues is not null && initialValues.TryGetValue(v.Name, out string? initial) ? initial : v.DefaultValue,
            StringComparer.Ordinal);
        var form = new QuickCommandVariablesForm(template, values);
        string title = LocalizedStrings.Instance.Format(
            "QuickCmd_VariablesTitle",
            string.IsNullOrWhiteSpace(commandName) ? template.Text : commandName);
        int height = Math.Clamp(230 + (template.Variables.Count * 56), 270, 560);
        bool confirmed = await MessageDialog.ShowCustomAsync(
            title,
            form,
            LocalizedStrings.Instance["QuickCmd_VariablesSend"],
            LocalizedStrings.Instance["Cancel"],
            showCancel: true,
            kind: MessageDialogKind.Question,
            configureConfirm: form.AttachConfirmController,
            width: 500,
            height: height,
            owner: owner);
        return confirmed ? values : null;
    }

    private sealed class QuickCommandVariablesForm(QuickCommandTemplate template, Dictionary<string, string> values) : ArcComponentBase
    {
        private readonly ArcScopedState<int> _rev = new(0);
        private NodeId _root = NodeId.None;
        private NodeId _previewLabel = NodeId.None;
        private NodeId _previewBox = NodeId.None;
        private NodeId _previewText = NodeId.None;
        private readonly List<NodeId> _varLabels = [];
        private MessageDialogConfirmController? _confirm;

        public void AttachConfirmController(MessageDialogConfirmController controller) => _confirm = controller;

        protected override NodeId Build(ref ComponentMountContext ctx, ref DisposableBag disposables)
        {
            AttachArena(ctx.Arena);
            _rev.Attach(ref disposables);
            NodeArena arena = ctx.Arena;

            _root = ctx.CreateElement(ElementTag.Div, "QuickCommandVariablesForm");

            for (int i = 0; i < template.Variables.Count; i++)
            {
                QuickCommandVariable variable = template.Variables[i];
                string varName = variable.Name;
                NodeId row = ctx.CreateElement(ElementTag.Div, $"VarRow{i}");
                arena.AppendChild(_root, row);
                StyleResolver.SetInlineStyle(arena, row, new StyleDeclaration { IsFlexRow = false, Gap = 4f });

                NodeId label = ctx.CreateText(row, varName, $"VarLabel{i}");
                _varLabels.Add(label);

                var input = new ArcInput
                {
                    Value = values[varName],
                    Size = ArcControlSize.Medium,
                    AriaLabel = varName,
                    OnChange = val =>
                    {
                        values[varName] = val;
                        _rev.Value = _rev.Peek() + 1;
                    },
                    OnSubmit = _ => _confirm?.Confirm()
                };
                ctx.MountChild(input, row, ref disposables);
            }

            _previewLabel = ctx.CreateText(_root, Strings.Get("QuickCmd_VariablesPreview"), "PreviewLabel");
            _previewBox = ctx.CreateElement(ElementTag.Div, "PreviewBox");
            arena.AppendChild(_root, _previewBox);
            _previewText = ctx.CreateText(_previewBox, template.Render(values), "PreviewText");

            disposables.Add(new ReactiveEffect(() =>
            {
                _ = _rev.Value;
                if (arena.IsAlive(_previewText))
                {
                    arena.SetText(_previewText, template.Render(values));
                }
            }, ReactiveScheduler.Current));

            BindConfigThemeIfPresent(arena, _root, ref disposables);
            return _root;
        }

        protected override void RegisterOwnStyleSheet(NodeArena arena, in ResolvedTheme theme, StyleSheetCache cache, ArcConfigProvider? config)
        {
            ArcGlobalToken token = ResolveArcToken(in theme, config, out _);
            if (!_root.IsNone && arena.IsAlive(_root))
            {
                StyleResolver.SetInlineStyle(arena, _root, new StyleDeclaration { IsFlexRow = false, Gap = token.Space3 });
            }
            foreach (NodeId n in _varLabels)
            {
                if (arena.IsAlive(n))
                {
                    StyleResolver.SetInlineStyle(arena, n, new StyleDeclaration
                    {
                        FontFamily = "Cascadia Mono",
                        FontSize = token.TypeXS,
                        Color = token.TextSecondary
                    });
                }
            }
            if (!_previewLabel.IsNone && arena.IsAlive(_previewLabel))
            {
                StyleResolver.SetInlineStyle(arena, _previewLabel, new StyleDeclaration
                {
                    FontSize = token.TypeXS,
                    Color = token.TextSecondary
                });
            }
            if (!_previewBox.IsNone && arena.IsAlive(_previewBox))
            {
                StyleResolver.SetInlineStyle(arena, _previewBox, new StyleDeclaration
                {
                    IsFlexRow = false,
                    Padding = EdgeInsets.Symmetric(token.Space2, token.Space3),
                    Background = token.SurfaceMuted,
                    Border = EdgeInsets.All(token.EdgeWidth),
                    BorderColor = token.Border,
                    BorderRadius = token.RadiusControl
                });
            }
            if (!_previewText.IsNone && arena.IsAlive(_previewText))
            {
                StyleResolver.SetInlineStyle(arena, _previewText, new StyleDeclaration
                {
                    FontFamily = "Cascadia Mono",
                    FontSize = token.TypeXS,
                    Color = token.AccentStrong
                });
            }
        }
    }
}
