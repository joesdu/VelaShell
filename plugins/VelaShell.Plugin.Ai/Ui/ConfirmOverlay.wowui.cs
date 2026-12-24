using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Style;

namespace VelaShell.Plugin.Ai.Ui;

/// <summary>
/// Modal confirmation overlay backed by <see cref="ArcDialog"/> for destructive AI plugin actions.
/// </summary>
public sealed partial class ConfirmOverlay
{
    private readonly ArcScopedState<bool> _open = new(false);
    private readonly ArcScopedState<string> _title = new("");
    private readonly ArcScopedState<string> _message = new("");
    private readonly ArcScopedState<string> _confirmText = new("OK");
    private readonly ArcScopedState<string> _cancelText = new("Cancel");
    private TaskCompletionSource<bool>? _pending;

    /// <summary>Whether a confirmation prompt is currently open.</summary>
    public bool IsOpen => _open.Value;

    /// <summary>Active dialog title.</summary>
    public string DialogTitle => _title.Value;

    /// <summary>Active dialog message body.</summary>
    public string DialogMessage => _message.Value;

    /// <summary>Confirm action button label.</summary>
    public string ConfirmLabel => _confirmText.Value;

    /// <summary>Cancel action button label.</summary>
    public string CancelLabel => _cancelText.Value;

    /// <summary>Opens the confirmation dialog and resolves to true on confirm or false on cancel/dismiss/unmount.</summary>
    public Task<bool> AskAsync(string title, string message, string confirmText, string cancelText)
    {
        Close(false);
        var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending = pending;
        _title.Value = title;
        _message.Value = message;
        _confirmText.Value = confirmText;
        _cancelText.Value = cancelText;
        _open.Value = true;
        return pending.Task;
    }

    /// <summary>Sequentially asks two confirmations; returns true only if both are accepted.</summary>
    public async Task<bool> AskTwiceAsync(string firstTitle, string firstMessage, string firstConfirmText,
        string secondTitle, string secondMessage, string secondConfirmText, string cancelText)
    {
        bool first = await AskAsync(firstTitle, firstMessage, firstConfirmText, cancelText);
        if (!first)
        {
            return false;
        }
        return await AskAsync(secondTitle, secondMessage, secondConfirmText, cancelText);
    }

    /// <summary>Accepts the active prompt.</summary>
    public void Accept() => Close(true);

    /// <summary>Dismisses the active prompt with a false result.</summary>
    public void Dismiss() => Close(false);

    private void Close(bool result)
    {
        TaskCompletionSource<bool>? pending = _pending;
        _pending = null;
        _open.Value = false;
        pending?.TrySetResult(result);
    }

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        UiThreadDispatcher.CaptureCurrent();
        AttachArena(ctx.Arena);
        _open.Attach(ref disposables);
        _title.Attach(ref disposables);
        _message.Attach(ref disposables);
        _confirmText.Attach(ref disposables);
        _cancelText.Attach(ref disposables);
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        BindConfigThemeIfPresent(ctx.Arena, rootNode, ref disposables);
    }

    protected override void OnUnmounting()
    {
        Close(false);
        base.OnUnmounting();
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
