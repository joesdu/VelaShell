using System.Globalization;
using VelaShell.Core.Archives;
using VelaShell.Core.Resources;
using VelaShell.Localization;
using VelaShell.ViewModels;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Desktop;
using WowUI.Layout;
using WowUI.Reactive;
using WowUI.Style;

namespace VelaShell.Views;

/// <summary>
/// 压缩 / 解压的程序化弹窗集合（冲突询问、压缩为、解压问密码）。
/// 密码框遮罩输入并在关闭后清空，VelaShell 不保存这些密码。
/// </summary>
internal static class ArchiveDialogs
{
    /// <summary>
    /// 解压时目标已有同名文件：替换 / 全部替换 / 跳过 / 全部跳过 / 取消。
    /// </summary>
    public static async Task<ArchiveConflictChoice> PromptConflictAsync(
        ArchiveConflict conflict,
        WowUIDesktopSession? owner = null)
    {
        var body = new ArchiveConflictBody(conflict);
        int choice = await MessageDialog.ChooseAsync(
            LocalizedStrings.Instance["Sftp_FileExistsTitle"],
            LocalizedStrings.Instance["Archive_ConflictBody"],
            [
                LocalizedStrings.Instance["Sftp_ConflictOverwrite"],
                LocalizedStrings.Instance["Sftp_ConflictOverwriteAll"],
                LocalizedStrings.Instance["Sftp_ConflictSkip"],
                LocalizedStrings.Instance["Sftp_ConflictSkipAll"],
                LocalizedStrings.Instance["Cancel"],
            ],
            primaryIndex: 2, // 回车 = 跳过：顺手一个回车不该覆盖用户改过的文件。
            cancelResult: 4,
            kind: MessageDialogKind.Warning,
            body: body,
            owner: owner);
        return choice switch
        {
            0 => ArchiveConflictChoice.Replace,
            1 => ArchiveConflictChoice.ReplaceAll,
            2 => ArchiveConflictChoice.Skip,
            3 => ArchiveConflictChoice.SkipAll,
            _ => ArchiveConflictChoice.Cancel,
        };
    }

    /// <summary>弹出「压缩为」对话框；取消时返回 null。</summary>
    public static async Task<ArchiveCompressAnswer?> PromptCompressAsync(
        ArchiveCompressPrompt prompt,
        WowUIDesktopSession? owner = null)
    {
        var form = new ArchiveCompressForm(prompt);
        try
        {
            int height = prompt.Password == ArchivePasswordSupport.None ? 230 : 440;
            bool accepted = await MessageDialog.ShowCustomAsync(
                prompt.Title,
                form,
                LocalizedStrings.Instance["OK"],
                LocalizedStrings.Instance["Cancel"],
                kind: MessageDialogKind.Question,
                configureConfirm: form.AttachConfirmController,
                width: 480,
                height: height,
                owner: owner);
            if (!accepted || string.IsNullOrWhiteSpace(form.PathText))
            {
                return null;
            }
            ArchiveEncryption? encryption = form.EncryptEnabled
                ? new ArchiveEncryption(
                    form.PasswordText,
                    form.LegacyEncryption ? ArchiveEncryptionMethod.ZipCrypto : ArchiveEncryptionMethod.Aes256)
                : null;
            return new ArchiveCompressAnswer(form.PathText, encryption);
        }
        finally
        {
            form.ClearSecrets();
        }
    }

    /// <summary>问压缩包的密码；用户取消返回 null（跳过这个包）。</summary>
    public static async Task<string?> PromptPasswordAsync(
        ArchivePasswordPrompt prompt,
        WowUIDesktopSession? owner = null)
    {
        var form = new ArchivePasswordForm(prompt);
        try
        {
            bool accepted = await MessageDialog.ShowCustomAsync(
                LocalizedStrings.Instance["Archive_PasswordTitle"],
                form,
                LocalizedStrings.Instance["OK"],
                LocalizedStrings.Instance["Cancel"],
                kind: MessageDialogKind.Question,
                configureConfirm: form.AttachConfirmController,
                width: 470,
                height: prompt.Remote ? 340 : 290,
                owner: owner);
            return accepted && !string.IsNullOrEmpty(form.PasswordText) ? form.PasswordText : null;
        }
        finally
        {
            form.ClearSecrets();
        }
    }

    /// <summary>
    /// 密码有什么问题：null = 没问题；空串 = 还没填完（按钮灰着但不报错）；其余是要显示的提示。
    /// </summary>
    internal static string? PasswordProblem(string? password, string? confirm, bool remote)
    {
        string first = password ?? string.Empty;
        string second = confirm ?? string.Empty;
        if (first.Length == 0)
        {
            return string.Empty;
        }
        if (remote && !ArchiveEncryption.IsRemotePassable(first))
        {
            return Strings.Get("Archive_RemoteAsciiOnly");
        }
        if (second.Length == 0)
        {
            return string.Empty;
        }
        return string.Equals(first, second, StringComparison.Ordinal) ? null : Strings.Get("Archive_PasswordMismatch");
    }

    private sealed class ArchiveConflictBody(ArchiveConflict conflict) : ArcComponentBase
    {
        private NodeId _root = NodeId.None;
        private NodeId _pathText = NodeId.None;
        private readonly List<NodeId> _labelNodes = [];
        private readonly List<NodeId> _valueNodes = [];

        protected override NodeId Build(ref ComponentMountContext ctx, ref DisposableBag disposables)
        {
            AttachArena(ctx.Arena);
            _root = ctx.CreateElement(ElementTag.Div, "ArchiveConflictBody");
            _pathText = ctx.CreateText(_root, conflict.RelativePath, "ArchiveConflictPath");
            AddFactRow(ref ctx, "Archive_ConflictExisting", conflict.Existing);
            AddFactRow(ref ctx, "Archive_ConflictIncoming", conflict.Incoming);
            BindConfigThemeIfPresent(ctx.Arena, _root, ref disposables);
            return _root;
        }

        private void AddFactRow(ref ComponentMountContext ctx, string labelKey, ArchiveFileFacts? facts)
        {
            NodeId row = ctx.CreateElement(ElementTag.Div, "ArchiveConflictRow");
            ctx.Arena.AppendChild(_root, row);
            StyleResolver.SetInlineStyle(ctx.Arena, row, new StyleDeclaration { IsFlexRow = true, Gap = 12f });
            NodeId label = ctx.CreateText(row, Strings.Get(labelKey), "ArchiveConflictLabel");
            string valueText = facts is null
                ? Strings.Get("Archive_ConflictUnknown")
                : Strings.Format("Archive_ConflictFacts", LocalFileEntry.FormatSize(facts.Size), facts.Modified.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.CurrentCulture));
            NodeId value = ctx.CreateText(row, valueText, "ArchiveConflictValue");
            _labelNodes.Add(label);
            _valueNodes.Add(value);
        }

        protected override void RegisterOwnStyleSheet(NodeArena arena, in ResolvedTheme theme, StyleSheetCache cache, ArcConfigProvider? config)
        {
            ArcGlobalToken token = ResolveArcToken(in theme, config, out _);
            if (!_root.IsNone && arena.IsAlive(_root))
            {
                StyleResolver.SetInlineStyle(arena, _root, new StyleDeclaration { IsFlexRow = false, Gap = token.Space2 });
            }
            if (!_pathText.IsNone && arena.IsAlive(_pathText))
            {
                StyleResolver.SetInlineStyle(arena, _pathText, new StyleDeclaration
                {
                    FontFamily = "Cascadia Mono",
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
            foreach (NodeId n in _valueNodes)
            {
                if (arena.IsAlive(n))
                {
                    StyleResolver.SetInlineStyle(arena, n, new StyleDeclaration { FontSize = token.TypeXS, Color = token.Foreground });
                }
            }
        }
    }

    private sealed class ArchiveCompressForm(ArchiveCompressPrompt prompt) : ArcComponentBase
    {
        private readonly ArcScopedState<int> _rev = new(0);
        private MessageDialogConfirmController? _confirm;
        private NodeId _root = NodeId.None;
        private NodeId _detailsBox = NodeId.None;
        private NodeId _hintText = NodeId.None;
        private NodeId _remoteWarnText = NodeId.None;
        private NodeId _errorText = NodeId.None;
        private readonly List<NodeId> _labelNodes = [];
        private ArcPasswordField? _passwordField;
        private ArcPasswordField? _confirmField;

        public string PathText { get; private set; } = prompt.SuggestedPath;
        public bool EncryptEnabled { get; private set; }
        public bool LegacyEncryption { get; private set; }
        public string PasswordText { get; private set; } = string.Empty;
        public string ConfirmPasswordText { get; private set; } = string.Empty;

        public void AttachConfirmController(MessageDialogConfirmController controller)
        {
            _confirm = controller;
            Validate();
        }

        public void ClearSecrets()
        {
            PasswordText = string.Empty;
            ConfirmPasswordText = string.Empty;
            if (_passwordField is not null) _passwordField.Value = string.Empty;
            if (_confirmField is not null) _confirmField.Value = string.Empty;
        }

        protected override NodeId Build(ref ComponentMountContext ctx, ref DisposableBag disposables)
        {
            AttachArena(ctx.Arena);
            _rev.Attach(ref disposables);
            NodeArena arena = ctx.Arena;

            _root = ctx.CreateElement(ElementTag.Div, "ArchiveCompressForm");
            var pathInput = new ArcInput
            {
                Value = PathText,
                Size = ArcControlSize.Medium,
                AriaLabel = prompt.Title,
                OnChange = val => { PathText = val; Validate(); },
                OnSubmit = _ => _confirm?.Confirm()
            };
            ctx.MountChild(pathInput, _root, ref disposables);

            if (prompt.Password != ArchivePasswordSupport.None)
            {
                var encryptCheck = new ArcCheckbox
                {
                    Checked = false,
                    Label = Strings.Get("Archive_SetPassword"),
                    Size = ArcControlSize.Small,
                    OnChange = val =>
                    {
                        EncryptEnabled = val;
                        Validate();
                        _rev.Value = _rev.Peek() + 1;
                    }
                };
                ctx.MountChild(encryptCheck, _root, ref disposables);

                _detailsBox = ctx.CreateElement(ElementTag.Div, "ArchiveEncryptDetails");
                arena.AppendChild(_root, _detailsBox);

                NodeId pwdLabel = ctx.CreateText(_detailsBox, Strings.Get("Archive_Password"), "PwdLabel");
                _labelNodes.Add(pwdLabel);
                _passwordField = new ArcPasswordField
                {
                    Value = string.Empty,
                    Size = ArcControlSize.Medium,
                    AriaLabel = Strings.Get("Archive_Password"),
                    OnChange = val => { PasswordText = val; Validate(); _rev.Value = _rev.Peek() + 1; },
                    OnSubmit = _ => _confirm?.Confirm()
                };
                ctx.MountChild(_passwordField, _detailsBox, ref disposables);

                NodeId confirmLabel = ctx.CreateText(_detailsBox, Strings.Get("Archive_ConfirmPassword"), "ConfirmLabel");
                _labelNodes.Add(confirmLabel);
                _confirmField = new ArcPasswordField
                {
                    Value = string.Empty,
                    Size = ArcControlSize.Medium,
                    AriaLabel = Strings.Get("Archive_ConfirmPassword"),
                    OnChange = val => { ConfirmPasswordText = val; Validate(); _rev.Value = _rev.Peek() + 1; },
                    OnSubmit = _ => _confirm?.Confirm()
                };
                ctx.MountChild(_confirmField, _detailsBox, ref disposables);

                if (prompt.Password == ArchivePasswordSupport.Zip)
                {
                    var legacyCheck = new ArcCheckbox
                    {
                        Checked = false,
                        Label = Strings.Get("Archive_LegacyEncryption"),
                        Size = ArcControlSize.Small,
                        OnChange = val =>
                        {
                            LegacyEncryption = val;
                            Validate();
                            _rev.Value = _rev.Peek() + 1;
                        }
                    };
                    ctx.MountChild(legacyCheck, _detailsBox, ref disposables);
                }

                _hintText = ctx.CreateText(_detailsBox, ResolveHint(), "ArchiveEncryptHint");
                if (prompt.Remote)
                {
                    _remoteWarnText = ctx.CreateText(_detailsBox, Strings.Get("Archive_RemoteProcessWarning"), "ArchiveRemoteWarn");
                }
                _errorText = ctx.CreateText(_detailsBox, string.Empty, "ArchivePasswordError");

                disposables.Add(new ReactiveEffect(() =>
                {
                    _ = _rev.Value;
                    if (!arena.IsAlive(_detailsBox)) return;
                    StyleResolver.SetInlineStyle(arena, _detailsBox, new StyleDeclaration
                    {
                        IsFlexRow = false,
                        Gap = 6f,
                        Height = EncryptEnabled ? Optional<float>.None : 0f
                    });
                    if (arena.IsAlive(_hintText))
                    {
                        arena.SetText(_hintText, ResolveHint());
                    }
                    if (arena.IsAlive(_errorText))
                    {
                        string? problem = EncryptEnabled ? PasswordProblem(PasswordText, ConfirmPasswordText, prompt.Remote) : null;
                        arena.SetText(_errorText, problem ?? string.Empty);
                    }
                }, ReactiveScheduler.Current));
            }

            BindConfigThemeIfPresent(arena, _root, ref disposables);
            Validate();
            return _root;
        }

        private string ResolveHint() =>
            Strings.Get(prompt.Password == ArchivePasswordSupport.Rar ? "Archive_RarHint"
                : LegacyEncryption ? "Archive_LegacyHint" : "Archive_AesHint");

        private void Validate()
        {
            bool valid = !string.IsNullOrWhiteSpace(PathText);
            if (prompt.Password != ArchivePasswordSupport.None && EncryptEnabled)
            {
                string? problem = PasswordProblem(PasswordText, ConfirmPasswordText, prompt.Remote);
                valid &= problem is null;
            }
            if (_confirm is not null)
            {
                _confirm.IsEnabled = valid;
            }
        }

        protected override void RegisterOwnStyleSheet(NodeArena arena, in ResolvedTheme theme, StyleSheetCache cache, ArcConfigProvider? config)
        {
            ArcGlobalToken token = ResolveArcToken(in theme, config, out _);
            if (!_root.IsNone && arena.IsAlive(_root))
            {
                StyleResolver.SetInlineStyle(arena, _root, new StyleDeclaration { IsFlexRow = false, Gap = token.Space2 });
            }
            foreach (NodeId n in _labelNodes)
            {
                if (arena.IsAlive(n))
                {
                    StyleResolver.SetInlineStyle(arena, n, new StyleDeclaration { FontSize = token.TypeXS, Color = token.TextSecondary });
                }
            }
            if (!_hintText.IsNone && arena.IsAlive(_hintText))
            {
                StyleResolver.SetInlineStyle(arena, _hintText, new StyleDeclaration { FontSize = token.TypeXS, Color = token.TextSecondary });
            }
            if (!_remoteWarnText.IsNone && arena.IsAlive(_remoteWarnText))
            {
                StyleResolver.SetInlineStyle(arena, _remoteWarnText, new StyleDeclaration { FontSize = token.TypeXS, Color = token.TextSecondary });
            }
            if (!_errorText.IsNone && arena.IsAlive(_errorText))
            {
                StyleResolver.SetInlineStyle(arena, _errorText, new StyleDeclaration { FontSize = token.TypeXS, Color = token.Danger });
            }
        }
    }

    private sealed class ArchivePasswordForm(ArchivePasswordPrompt prompt) : ArcComponentBase
    {
        private readonly ArcScopedState<int> _rev = new(0);
        private MessageDialogConfirmController? _confirm;
        private NodeId _root = NodeId.None;
        private NodeId _promptText = NodeId.None;
        private NodeId _retryText = NodeId.None;
        private NodeId _errorText = NodeId.None;
        private NodeId _remoteWarnText = NodeId.None;
        private NodeId _notStoredText = NodeId.None;
        private ArcPasswordField? _passwordField;

        public string PasswordText { get; private set; } = string.Empty;

        public void AttachConfirmController(MessageDialogConfirmController controller)
        {
            _confirm = controller;
            Validate();
        }

        public void ClearSecrets()
        {
            PasswordText = string.Empty;
            if (_passwordField is not null) _passwordField.Value = string.Empty;
        }

        protected override NodeId Build(ref ComponentMountContext ctx, ref DisposableBag disposables)
        {
            AttachArena(ctx.Arena);
            _rev.Attach(ref disposables);
            NodeArena arena = ctx.Arena;

            _root = ctx.CreateElement(ElementTag.Div, "ArchivePasswordForm");
            _promptText = ctx.CreateText(_root, Strings.Format("Archive_PasswordPrompt", prompt.ArchiveName), "ArchivePasswordPrompt");

            if (prompt.Retry)
            {
                _retryText = ctx.CreateText(_root, Strings.Get("Archive_PasswordRetry"), "ArchivePasswordRetry");
            }

            _passwordField = new ArcPasswordField
            {
                Value = string.Empty,
                Size = ArcControlSize.Medium,
                AriaLabel = Strings.Get("Archive_Password"),
                OnChange = val =>
                {
                    PasswordText = val;
                    Validate();
                    _rev.Value = _rev.Peek() + 1;
                },
                OnSubmit = _ => _confirm?.Confirm()
            };
            ctx.MountChild(_passwordField, _root, ref disposables);

            _errorText = ctx.CreateText(_root, string.Empty, "ArchivePasswordError");
            if (prompt.Remote)
            {
                _remoteWarnText = ctx.CreateText(_root, Strings.Get("Archive_RemoteProcessWarning"), "ArchiveRemoteWarning");
            }
            _notStoredText = ctx.CreateText(_root, Strings.Get("Archive_PasswordNotStored"), "ArchiveNotStored");

            disposables.Add(new ReactiveEffect(() =>
            {
                _ = _rev.Value;
                if (!arena.IsAlive(_errorText)) return;
                bool asciiProblem = prompt.Remote && PasswordText.Length > 0 && !ArchiveEncryption.IsRemotePassable(PasswordText);
                arena.SetText(_errorText, asciiProblem ? Strings.Get("Archive_RemoteAsciiOnly") : string.Empty);
            }, ReactiveScheduler.Current));

            BindConfigThemeIfPresent(arena, _root, ref disposables);
            Validate();
            return _root;
        }

        private void Validate()
        {
            bool asciiProblem = prompt.Remote && PasswordText.Length > 0 && !ArchiveEncryption.IsRemotePassable(PasswordText);
            if (_confirm is not null)
            {
                _confirm.IsEnabled = PasswordText.Length > 0 && !asciiProblem;
            }
        }

        protected override void RegisterOwnStyleSheet(NodeArena arena, in ResolvedTheme theme, StyleSheetCache cache, ArcConfigProvider? config)
        {
            ArcGlobalToken token = ResolveArcToken(in theme, config, out _);
            if (!_root.IsNone && arena.IsAlive(_root))
            {
                StyleResolver.SetInlineStyle(arena, _root, new StyleDeclaration { IsFlexRow = false, Gap = token.Space2 });
            }
            if (!_promptText.IsNone && arena.IsAlive(_promptText))
            {
                StyleResolver.SetInlineStyle(arena, _promptText, new StyleDeclaration { FontSize = token.TypeSM, Color = token.Foreground });
            }
            if (!_retryText.IsNone && arena.IsAlive(_retryText))
            {
                StyleResolver.SetInlineStyle(arena, _retryText, new StyleDeclaration { FontSize = token.TypeXS, Color = token.Danger });
            }
            if (!_errorText.IsNone && arena.IsAlive(_errorText))
            {
                StyleResolver.SetInlineStyle(arena, _errorText, new StyleDeclaration { FontSize = token.TypeXS, Color = token.Danger });
            }
            if (!_remoteWarnText.IsNone && arena.IsAlive(_remoteWarnText))
            {
                StyleResolver.SetInlineStyle(arena, _remoteWarnText, new StyleDeclaration { FontSize = token.TypeXS, Color = token.TextSecondary });
            }
            if (!_notStoredText.IsNone && arena.IsAlive(_notStoredText))
            {
                StyleResolver.SetInlineStyle(arena, _notStoredText, new StyleDeclaration { FontSize = token.TypeXS, Color = token.TextSecondary });
            }
        }
    }
}
