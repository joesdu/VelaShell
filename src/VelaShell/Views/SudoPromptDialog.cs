using System.Globalization;
using System.Text;
using VelaShell.Core.Resources;
using VelaShell.Core.Ssh;
using VelaShell.Localization;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Desktop;
using WowUI.Style;

namespace VelaShell.Views;

/// <summary>宿主专用 sudo 弹窗，不接受远端可伪造的来源或密码提示文字。</summary>
public static class SudoPromptDialog
{
    /// <summary>root 确认框弹出后「批准」先灰着的时长：短到不碍事，长过一次手滑的点击。</summary>
    internal static readonly TimeSpan ApproveDelay = TimeSpan.FromMilliseconds(600);

    /// <summary>单行命令超过这个长度（文本元素）就在命令框下注明行数与长度，提醒滚动看完。</summary>
    internal const int LongCommandLength = 400;

    /// <summary>
    /// 把命令里看不见的字符写成 <c>⟨U+XXXX⟩</c>：控制字符（换行、制表符除外）、格式字符（双向控制、零宽字符等）、
    /// 行/段分隔符、普通空格以外的空白，以及几个常被拿来冒充空白的「空字母」。
    /// </summary>
    internal static string RevealCommand(string command, out int hidden)
    {
        StringBuilder shown = new(command.Length);
        hidden = 0;
        foreach (Rune rune in command.EnumerateRunes())
        {
            if (IsInvisible(rune))
            {
                hidden++;
                shown.Append(CultureInfo.InvariantCulture, $"⟨U+{rune.Value:X4}⟩");
            }
            else
            {
                shown.Append(rune);
            }
        }
        return shown.ToString();
    }

    private static bool IsInvisible(Rune rune) => rune.Value switch
    {
        '\n' or '\t' or ' ' => false,
        0x115F or 0x1160 or 0x3164 or 0xFFA0 or 0x2800 => true,
        _ => Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format
            or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or UnicodeCategory.SpaceSeparator
    };

    /// <summary>建立包含真实来源、目标及完整 root 命令的可信内容组件。</summary>
    public static WowComponent CreateContent(
        SudoExecutionContext context,
        string command,
        int? attempt,
        out Func<string> getPassword,
        out Action clearPassword)
    {
        var body = new SudoPromptBody(context, command, attempt);
        getPassword = () => body.PasswordValue;
        clearPassword = body.ClearPassword;
        return body;
    }

    /// <summary>逐次审批，即使 sudo 不需要密码也必须取得批准。</summary>
    public static async Task<bool> ConfirmAsync(
        SudoExecutionContext context,
        string command,
        CancellationToken cancellationToken,
        WowUIDesktopSession? owner = null)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        WowComponent content = CreateContent(context, command, null, out _, out _);
        // 审批框会在 Bridge/MCP 或免确认模式下异步弹出，用户手上可能正往终端里敲回车：
        // 回车与初始焦点都落在取消上，批准键延迟启用防止误点。
        bool approved = await MessageDialog.ShowCustomAsync(
            LocalizedStrings.Instance["Sudo_Title"],
            content,
            LocalizedStrings.Instance["Sudo_Approve"],
            LocalizedStrings.Instance["Cancel"],
            showCancel: true,
            kind: MessageDialogKind.Warning,
            cancelIsDefault: true,
            confirmDelay: ApproveDelay,
            cancellationToken: cancellationToken,
            width: 500,
            height: 380,
            owner: owner);
        return approved && !cancellationToken.IsCancellationRequested;
    }

    /// <summary>支持 UTF-8 的遮罩输入，关闭或取出后清空密码缓存。</summary>
    public static async Task<SudoPassword?> RequestPasswordAsync(
        SudoExecutionContext context,
        string command,
        int attempt,
        CancellationToken cancellationToken,
        WowUIDesktopSession? owner = null)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        var body = new SudoPromptBody(context, command, attempt);
        try
        {
            bool confirmed = await MessageDialog.ShowCustomAsync(
                LocalizedStrings.Instance["Sudo_Title"],
                body,
                LocalizedStrings.Instance["Sudo_Submit"],
                LocalizedStrings.Instance["Cancel"],
                showCancel: true,
                kind: MessageDialogKind.Question,
                configureConfirm: body.AttachConfirmController,
                cancellationToken: cancellationToken,
                width: 500,
                height: 450,
                owner: owner);
            if (!confirmed || cancellationToken.IsCancellationRequested)
            {
                return null;
            }
            try
            {
                return new SudoPassword(body.PasswordValue.AsSpan());
            }
            catch (ArgumentException)
            {
                // 不支持的控制字符直接拒绝，绝不悄悄改写密码再发送。
                return null;
            }
        }
        finally
        {
            body.ClearPassword();
        }
    }

    private sealed class SudoPromptBody(SudoExecutionContext context, string command, int? attempt) : ArcComponentBase
    {
        private NodeId _root = NodeId.None;
        private readonly List<NodeId> _infoNodes = [];
        private readonly List<NodeId> _warnNodes = [];
        private ArcPasswordField? _passwordField;
        private MessageDialogConfirmController? _confirm;

        public string PasswordValue { get; private set; } = string.Empty;

        public void AttachConfirmController(MessageDialogConfirmController controller) => _confirm = controller;

        public void ClearPassword()
        {
            PasswordValue = string.Empty;
            _passwordField?.Value = string.Empty;
        }

        protected override NodeId Build(ref ComponentMountContext ctx, ref DisposableBag disposables)
        {
            AttachArena(ctx.Arena);
            _root = ctx.CreateElement(ElementTag.Div, "SudoPromptBody");

            _infoNodes.Add(ctx.CreateText(_root, Strings.Format("Sudo_Source", context.SourcePluginId), "SudoSource"));
            _infoNodes.Add(ctx.CreateText(_root, Strings.Format("Sudo_Target", context.Target), "SudoTarget"));
            _warnNodes.Add(ctx.CreateText(_root, Strings.Get("Sudo_RootWarning"), "SudoWarning"));

            string shown = RevealCommand(command, out int hidden);
            var cmdArea = new ArcTextarea
            {
                Value = shown,
                ReadOnly = true,
                Rows = 5,
                AriaLabel = "SudoCommandText"
            };
            ctx.MountChild(cmdArea, _root, ref disposables);

            int lines = command.AsSpan().Count('\n') + 1;
            int length = new StringInfo(command).LengthInTextElements;
            if (lines > 1 || length > LongCommandLength)
            {
                _warnNodes.Add(ctx.CreateText(_root, Strings.Format("Sudo_CommandSize", lines, length), "SudoCommandSize"));
            }
            if (hidden > 0)
            {
                _warnNodes.Add(ctx.CreateText(_root, Strings.Format("Sudo_CommandHidden", hidden), "SudoCommandHidden"));
            }

            if (attempt.HasValue)
            {
                if (attempt.Value > 1)
                {
                    _warnNodes.Add(ctx.CreateText(_root, Strings.Get("Sudo_Retry"), "SudoRetry"));
                }
                _infoNodes.Add(ctx.CreateText(_root, Strings.Get("Sudo_Password"), "SudoPasswordLabel"));
                _passwordField = new ArcPasswordField
                {
                    Value = string.Empty,
                    Size = ArcControlSize.Medium,
                    AriaLabel = Strings.Get("Sudo_Password"),
                    ToggleTooltip = Strings.Get("Profile_ShowHidePassword"),
                    OnChange = val => PasswordValue = val,
                    OnSubmit = _ => _confirm?.Confirm()
                };
                ctx.MountChild(_passwordField, _root, ref disposables);
                _infoNodes.Add(ctx.CreateText(_root, Strings.Get("Sudo_NoStorage"), "SudoNoStorage"));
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
            foreach (NodeId n in _infoNodes)
            {
                if (arena.IsAlive(n))
                {
                    StyleResolver.SetInlineStyle(arena, n, new StyleDeclaration { FontSize = token.TypeXS, Color = token.TextSecondary });
                }
            }
            foreach (NodeId n in _warnNodes)
            {
                if (arena.IsAlive(n))
                {
                    StyleResolver.SetInlineStyle(arena, n, new StyleDeclaration { FontSize = token.TypeXS, Color = token.Warning });
                }
            }
        }
    }
}
