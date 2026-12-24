using VelaShell.Controls.Themes;
using VelaShell.Services;
using VelaShell.Terminal.Emulation;
using VelaShell.Themes;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Layout;
using WowUI.Reactive;
using WowUI.Style;

namespace VelaShell.Controls;

/// <summary>
/// 快捷键录键框：捕获 <see cref="TerminalKey" /> + <see cref="KeyModifiers" /> 并生成
/// <see cref="VelaKeyGesture" />。仅按修饰键时实时展示已按住的键帽前缀（如 <c>Ctrl+Shift+…</c>），
/// 单独按 <c>Esc</c> 或失焦时取消录键，所有按键在录键期间均被阻断防止触发窗口默认动作。
/// </summary>
public sealed class ShortcutRecorder : ArcComponentBase
{
    private string? _prompt;
    private Signal<string?>? _promptSig;

    private VelaKeyGesture? _value;
    private Signal<VelaKeyGesture?>? _valueSig;

    private bool _isRecording;
    private Signal<bool>? _isRecordingSig;

    private bool _isVisible = true;
    private Signal<bool>? _isVisibleSig;

    private KeyModifiers _heldModifiers;
    private Signal<KeyModifiers>? _heldModifiersSig;

    private string? _className;
    private Signal<string?>? _classNameSig;

    private NodeId _textNode = NodeId.None;
    private NodeArena? _arena;

    /// <summary>没按任何键时显示的提示文案。</summary>
    public string? Prompt
    {
        get => _promptSig is not null ? _promptSig.Value : _prompt;
        set
        {
            if (_promptSig is not null) _promptSig.Value = value;
            _prompt = value;
        }
    }

    /// <summary>当前已捕获的快捷键手势（可空）。</summary>
    public VelaKeyGesture? Value
    {
        get => _valueSig is not null ? _valueSig.Value : _value;
        set
        {
            if (_valueSig is not null) _valueSig.Value = value;
            _value = value;
        }
    }

    /// <summary>是否正在等待录键输入。</summary>
    public bool IsRecording
    {
        get => _isRecordingSig is not null ? _isRecordingSig.Value : _isRecording;
        set
        {
            if (_isRecordingSig is not null) _isRecordingSig.Value = value;
            _isRecording = value;
            if (!value)
            {
                SetHeldModifiers(KeyModifiers.None);
            }
        }
    }

    /// <summary>是否可见；切为 true 时自动聚焦以便立即开始录键。</summary>
    public bool IsVisible
    {
        get => _isVisibleSig is not null ? _isVisibleSig.Value : _isVisible;
        set
        {
            bool becameVisible = value && !_isVisible;
            if (_isVisibleSig is not null) _isVisibleSig.Value = value;
            _isVisible = value;
            if (becameVisible)
            {
                SetHeldModifiers(KeyModifiers.None);
                IsRecording = true;
                FocusSelfDeferred();
            }
        }
    }

    /// <summary>可选附加到根节点的 CSS 类名。</summary>
    public string? ClassName
    {
        get => _classNameSig is not null ? _classNameSig.Value : _className;
        set
        {
            if (_classNameSig is not null) _classNameSig.Value = value;
            _className = value;
        }
    }

    /// <summary>录到一个组合键（不含只按修饰键的情况）时触发。</summary>
    public event EventHandler<VelaKeyGesture>? GestureCaptured;

    /// <summary>用户放弃录键（Esc 或失焦）时触发。</summary>
    public event EventHandler? Cancelled;

    /// <summary>主动进入录键态并请求焦点。</summary>
    public void StartRecording()
    {
        SetHeldModifiers(KeyModifiers.None);
        IsRecording = true;
        FocusSelfDeferred();
    }

    /// <summary>取消录键并触发 <see cref="Cancelled" />。</summary>
    public void CancelRecording()
    {
        SetHeldModifiers(KeyModifiers.None);
        IsRecording = false;
        Cancelled?.Invoke(this, EventArgs.Empty);
    }

    /// <inheritdoc />
    protected override NodeId Build(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        NodeArena arena = ctx.Arena;
        ReactiveScheduler scheduler = ReactiveScheduler.Current;
        _arena = arena;
        AttachArena(arena);
        InitializeSignals(scheduler);

        NodeId root = ctx.CreateElement(ElementTag.Div, "ShortcutRecorder");
        NodeId text = ctx.CreateText(root, Prompt ?? string.Empty, "ShortcutRecorder.Text");
        _textNode = text;

        arena.SetTabIndex(root, 0);
        ref ExtendedLayoutStyle rootExt = ref LayoutStyleTable.Edit(arena, root);
        rootExt.MinHeight = LayoutLength.Px(VelaShellDesignTokens.ControlHeightDefault);
        rootExt.SetOverflow(OverflowMode.Hidden);

        Action<RoutedEvent> onClick = _ => StartRecording();
        Action<RoutedEvent> onKeyDown = HandleKeyDown;
        Action<RoutedEvent> onKeyUp = HandleKeyUp;
        Action<RoutedEvent> onTextInput = static evt =>
        {
            evt.PreventDefault();
            evt.StopPropagation();
        };
        Action<RoutedEvent> onBlur = HandleBlur;

        arena.AddEventListener(root, EventKind.Click, onClick);
        arena.AddEventListener(root, EventKind.KeyDown, onKeyDown);
        arena.AddEventListener(root, EventKind.KeyUp, onKeyUp);
        arena.AddEventListener(root, EventKind.TextInput, onTextInput);
        arena.AddEventListener(root, EventKind.Blur, onBlur);

        disposables.Add(new ActionDisposable(() =>
        {
            if (arena.IsAlive(root))
            {
                arena.RemoveEventListener(root, EventKind.Click, onClick);
                arena.RemoveEventListener(root, EventKind.KeyDown, onKeyDown);
                arena.RemoveEventListener(root, EventKind.KeyUp, onKeyUp);
                arena.RemoveEventListener(root, EventKind.TextInput, onTextInput);
                arena.RemoveEventListener(root, EventKind.Blur, onBlur);
            }
            _textNode = NodeId.None;
            _arena = null;
            ClearSignals();
        }));

        disposables.Add(new ReactiveEffect(() =>
        {
            if (!arena.IsAlive(root) || !arena.IsAlive(text))
            {
                return;
            }

            VelaThemeTokens tokens = VelaShellDesignTokens.ResolveTokens(arena);
            VelaThemeState? themeState = VelaThemeState.TryGet(arena) ?? VelaUiHost.ThemeState;
            bool recording = IsRecording;
            bool visible = IsVisible;
            KeyModifiers held = _heldModifiersSig?.Value ?? _heldModifiers;
            VelaKeyGesture? gesture = Value;
            string? prompt = Prompt;

            string displayText;
            bool isMuted;
            if (held != KeyModifiers.None)
            {
                string[] caps = ShortcutGestures.Keycaps(
                    new VelaKeyGesture(TerminalKey.None, held),
                    OperatingSystem.IsMacOS());
                if (caps.Length > 0)
                {
                    caps[^1] = "…";
                }
                displayText = string.Join('+', caps);
                isMuted = false;
            }
            else if (recording)
            {
                displayText = prompt ?? string.Empty;
                isMuted = true;
            }
            else if (gesture is not null)
            {
                displayText = ShortcutGestures.Display(gesture, OperatingSystem.IsMacOS());
                isMuted = false;
            }
            else
            {
                displayText = prompt ?? string.Empty;
                isMuted = true;
            }

            arena.SetText(text, displayText);

            var rootStyle = new StyleDeclaration
            {
                IsFlexRow = true,
                AlignItems = (byte)WowUI.Layout.AlignItems.Center,
                Height = VelaShellDesignTokens.ControlHeightDefault,
                Padding = EdgeInsets.Symmetric(0f, 8f),
                Border = EdgeInsets.All(1f),
                BorderRadius = VelaShellDesignTokens.ControlRadius,
                Background = recording ? tokens.AccentDim : tokens.BgInput,
                BorderColor = recording ? tokens.Accent : tokens.BorderPrimary,
                Opacity = visible ? 1f : 0f,
            };
            StyleResolver.SetInlineStyle(arena, root, rootStyle);

            var textStyle = new StyleDeclaration
            {
                Color = isMuted ? tokens.TextMuted : (recording ? tokens.Accent : tokens.TextPrimary),
                FontSize = themeState?.FontSize11 ?? 11f,
                FontWeight = recording && !isMuted ? 500 : 400,
            };
            string? monoFont = themeState?.UiMonoFontFamily.Value;
            if (!string.IsNullOrWhiteSpace(monoFont))
            {
                textStyle.FontFamily = monoFont;
            }
            StyleResolver.SetInlineStyle(arena, text, textStyle);

            ApplyRootSemantics(
                arena,
                root,
                role: SemanticsRole.TextBox,
                name: AriaLabel ?? prompt ?? "Shortcut",
                value: displayText,
                isEnabled: true,
                isFocusable: true);
        }, scheduler));

        ushort[]? prevClasses = null;
        disposables.Add(new ReactiveEffect(() =>
        {
            if (!arena.IsAlive(root))
            {
                return;
            }
            if (prevClasses is not null)
            {
                for (int i = 0; i < prevClasses.Length; i++)
                {
                    arena.ToggleClass(root, prevClasses[i], false);
                }
                prevClasses = null;
            }
            string? cls = ClassName;
            if (string.IsNullOrWhiteSpace(cls))
            {
                return;
            }
            string[] parts = cls.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            prevClasses = new ushort[parts.Length];
            for (int i = 0; i < parts.Length; i++)
            {
                ushort atom = CssAtomRegistry.Intern(parts[i]);
                prevClasses[i] = atom;
                arena.ToggleClass(root, atom, true);
            }
        }, scheduler));

        BindConfigThemeIfPresent(arena, root, ref disposables);
        return root;
    }

    /// <inheritdoc />
    protected override void RegisterOwnStyleSheet(
        NodeArena arena,
        in ResolvedTheme theme,
        StyleSheetCache cache,
        ArcConfigProvider? config)
    {
        // 所有样式由响应式 VelaThemeTokens 直接驱动。
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        try
        {
            base.Dispose(disposing);
        }
        finally
        {
            if (disposing)
            {
                ClearSignals();
            }
        }
    }

    private void HandleKeyDown(RoutedEvent evt)
    {
        evt.PreventDefault();
        evt.StopPropagation();

        TerminalKey key = TerminalKeyExtensions.FromKeyCode(evt.KeyCode);
        if (key is TerminalKey.None or TerminalKey.ImeProcessed)
        {
            return;
        }

        if (ShortcutGestures.IsModifierKey(key))
        {
            SetHeldModifiers(evt.Modifiers | ModifierOf(key));
            return;
        }

        if (key == TerminalKey.Escape && evt.Modifiers == KeyModifiers.None)
        {
            CancelRecording();
            return;
        }

        var captured = new VelaKeyGesture(key, evt.Modifiers);
        SetHeldModifiers(KeyModifiers.None);
        Value = captured;
        IsRecording = false;
        GestureCaptured?.Invoke(this, captured);
    }

    private void HandleKeyUp(RoutedEvent evt)
    {
        evt.PreventDefault();
        evt.StopPropagation();

        TerminalKey key = TerminalKeyExtensions.FromKeyCode(evt.KeyCode);
        if (ShortcutGestures.IsModifierKey(key))
        {
            SetHeldModifiers(evt.Modifiers & ~ModifierOf(key));
        }
    }

    private void HandleBlur(RoutedEvent _)
    {
        if (IsVisible && IsRecording)
        {
            CancelRecording();
        }
    }

    private void SetHeldModifiers(KeyModifiers modifiers)
    {
        _heldModifiers = modifiers;
        if (_heldModifiersSig is not null)
        {
            _heldModifiersSig.Value = modifiers;
        }
    }

    private void FocusSelfDeferred()
    {
        VelaUiDispatcher.Post(() =>
        {
            if (_arena is { } arena && !RootNode.IsNone && arena.IsAlive(RootNode))
            {
                VelaUiHost.MainContext?.Focus.Focus(RootNode, FocusOrigin.Programmatic);
            }
        });
    }

    private static KeyModifiers ModifierOf(TerminalKey key) => key switch
    {
        TerminalKey.Control or TerminalKey.LeftCtrl or TerminalKey.RightCtrl => KeyModifiers.Control,
        TerminalKey.Shift or TerminalKey.LeftShift or TerminalKey.RightShift => KeyModifiers.Shift,
        TerminalKey.Alt or TerminalKey.LeftAlt or TerminalKey.RightAlt => KeyModifiers.Alt,
        TerminalKey.LWin or TerminalKey.RWin => KeyModifiers.Meta,
        _ => KeyModifiers.None,
    };

    private void InitializeSignals(ReactiveScheduler scheduler)
    {
        _promptSig = new Signal<string?>(_prompt, scheduler);
        _valueSig = new Signal<VelaKeyGesture?>(_value, scheduler);
        _isRecordingSig = new Signal<bool>(_isRecording, scheduler);
        _isVisibleSig = new Signal<bool>(_isVisible, scheduler);
        _heldModifiersSig = new Signal<KeyModifiers>(_heldModifiers, scheduler);
        _classNameSig = new Signal<string?>(_className, scheduler);
    }

    private void ClearSignals()
    {
        _promptSig = null;
        _valueSig = null;
        _isRecordingSig = null;
        _isVisibleSig = null;
        _heldModifiersSig = null;
        _classNameSig = null;
    }
}
