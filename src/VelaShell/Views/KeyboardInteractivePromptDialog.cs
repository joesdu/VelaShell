using VelaShell.Core.Resources;
using VelaShell.Core.Ssh;
using VelaShell.Localization;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Desktop;
using WowUI.Style;

namespace VelaShell.Views;

/// <summary>
/// keyboard-interactive（2FA / OTP）询问框：连接目标、服务端说明、每条提示对应一个明文或遮罩输入框。
/// </summary>
public static class KeyboardInteractivePromptDialog
{
    /// <summary>弹框问这一轮的答案；确认时按提示顺序返回，取消或令牌触发时返回 null。</summary>
    public static async Task<IReadOnlyList<string>?> ShowAsync(
        KeyboardInteractiveRequest request,
        CancellationToken cancellationToken,
        WowUIDesktopSession? owner = null)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        var form = new KeyboardInteractiveForm(request);
        string title = request.Name.Length > 0 ? request.Name : LocalizedStrings.Instance["KbdAuth_Title"];
        int height = Math.Clamp(200 + (request.Fields.Count * 68) + (request.Instruction.Length > 0 ? 48 : 0), 260, 560);
        bool confirmed = await MessageDialog.ShowCustomAsync(
            title,
            form,
            LocalizedStrings.Instance["KbdAuth_Submit"],
            LocalizedStrings.Instance["Cancel"],
            showCancel: true,
            kind: MessageDialogKind.Question,
            configureConfirm: form.AttachConfirmController,
            cancellationToken: cancellationToken,
            width: 470,
            height: height,
            owner: owner);
        return confirmed && !cancellationToken.IsCancellationRequested
            ? form.SnapshotAnswers()
            : null;
    }

    private sealed class KeyboardInteractiveForm(KeyboardInteractiveRequest request) : ArcComponentBase
    {
        private readonly string[] _answers = new string[request.Fields.Count];
        private NodeId _root = NodeId.None;
        private NodeId _targetNode = NodeId.None;
        private NodeId _instructionNode = NodeId.None;
        private readonly List<NodeId> _labelNodes = [];
        private MessageDialogConfirmController? _confirm;

        public void AttachConfirmController(MessageDialogConfirmController controller) => _confirm = controller;

        public IReadOnlyList<string> SnapshotAnswers() => [.. _answers.Select(static s => s ?? string.Empty)];

        protected override NodeId Build(ref ComponentMountContext ctx, ref DisposableBag disposables)
        {
            AttachArena(ctx.Arena);
            _root = ctx.CreateElement(ElementTag.Div, "KeyboardInteractiveForm");
            _targetNode = ctx.CreateText(_root, request.Target, "KbdTarget");
            if (request.Instruction.Length > 0)
            {
                _instructionNode = ctx.CreateText(_root, request.Instruction, "KbdInstruction");
            }

            for (int i = 0; i < request.Fields.Count; i++)
            {
                int idx = i;
                KeyboardInteractiveField field = request.Fields[i];
                string label = field.Prompt.Length > 0 ? field.Prompt : Strings.Get("KbdAuth_Response");
                NodeId labelNode = ctx.CreateText(_root, label, $"KbdLabel{i}");
                _labelNodes.Add(labelNode);

                if (field.Echo)
                {
                    var input = new ArcInput
                    {
                        Value = string.Empty,
                        Size = ArcControlSize.Medium,
                        AriaLabel = label,
                        OnChange = val => _answers[idx] = val,
                        OnSubmit = _ => _confirm?.Confirm()
                    };
                    ctx.MountChild(input, _root, ref disposables);
                }
                else
                {
                    var password = new ArcPasswordField
                    {
                        Value = string.Empty,
                        Size = ArcControlSize.Medium,
                        AriaLabel = label,
                        ToggleTooltip = Strings.Get("Profile_ShowHidePassword"),
                        OnChange = val => _answers[idx] = val,
                        OnSubmit = _ => _confirm?.Confirm()
                    };
                    ctx.MountChild(password, _root, ref disposables);
                }
            }

            BindConfigThemeIfPresent(ctx.Arena, _root, ref disposables);
            return _root;
        }

        protected override void RegisterOwnStyleSheet(NodeArena arena, in ResolvedTheme theme, StyleSheetCache cache, ArcConfigProvider? config)
        {
            ArcGlobalToken token = ResolveArcToken(in theme, config, out _);
            if (!_root.IsNone && arena.IsAlive(_root))
            {
                StyleResolver.SetInlineStyle(arena, _root, new StyleDeclaration { IsFlexRow = false, Gap = token.Space2 });
            }
            if (!_targetNode.IsNone && arena.IsAlive(_targetNode))
            {
                StyleResolver.SetInlineStyle(arena, _targetNode, new StyleDeclaration
                {
                    FontFamily = "Cascadia Mono",
                    FontSize = token.TypeXS,
                    Color = token.TextSecondary
                });
            }
            if (!_instructionNode.IsNone && arena.IsAlive(_instructionNode))
            {
                StyleResolver.SetInlineStyle(arena, _instructionNode, new StyleDeclaration
                {
                    FontSize = token.TypeSM,
                    Color = token.Foreground
                });
            }
            foreach (NodeId n in _labelNodes)
            {
                if (arena.IsAlive(n))
                {
                    StyleResolver.SetInlineStyle(arena, n, new StyleDeclaration { FontSize = token.TypeXS, Color = token.TextSecondary });
                }
            }
        }
    }
}
