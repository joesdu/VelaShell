using ReactiveUI.Primitives;
using VelaShell.Core.Ssh;
using VelaShell.Localization;
using VelaShell.Services;
using VelaShell.ViewModels;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Desktop;
using WowUI.Reactive;
using WowUI.Style;

namespace VelaShell.Views;

/// <summary>
/// agent 转发的逐次确认对话框:远端要用本机 agent 里的钥签名时向用户确认。
/// Enter 与 Escape 均默认拒绝，防止终端输入时误批准签名。
/// </summary>
public partial class AgentSignPromptView
{
    private readonly ArcScopedState<int> _vmRevision = new(0);
    private ArcButton? _denyButton;

    /// <summary>以模态窗口展示 agent 签名确认框并返回裁决；取消或超时时返回 <see cref="AgentSignDecision.Deny" />。</summary>
    public static async Task<AgentSignDecision> ShowAsync(
        AgentSignPromptViewModel viewModel,
        CancellationToken cancellationToken = default,
        WowUIDesktopSession? owner = null)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        if (cancellationToken.IsCancellationRequested)
        {
            return AgentSignDecision.Deny;
        }
        var dialog = new AgentSignPromptView { ViewModel = viewModel };
        using CancellationTokenRegistration registration = cancellationToken.Register(() =>
            VelaUiDispatcher.Post(() => dialog.Close(AgentSignDecision.Deny)));

        AgentSignDecision? result = await VelaWindowHost.ShowModalAsync(
            dialog,
            LocalizedStrings.Instance["AgentSign_Title"],
            width: 500,
            height: 410,
            minWidth: 420f,
            minHeight: 320f,
            owner: owner);
        return cancellationToken.IsCancellationRequested ? AgentSignDecision.Deny : result ?? AgentSignDecision.Deny;
    }

    private string TargetText { get { _ = _vmRevision.Value; return ViewModel?.Target ?? string.Empty; } }
    private string PurposeText { get { _ = _vmRevision.Value; return ViewModel?.Purpose ?? string.Empty; } }
    private bool IsLogin { get { _ = _vmRevision.Value; return ViewModel?.IsLogin == true; } }
    private string DestinationText { get { _ = _vmRevision.Value; return ViewModel?.Destination ?? string.Empty; } }
    private bool IsDestinationUnfamiliar { get { _ = _vmRevision.Value; return ViewModel?.IsDestinationUnfamiliar == true; } }
    private string KeyTypeText { get { _ = _vmRevision.Value; return ViewModel?.KeyType ?? string.Empty; } }
    private string FingerprintText { get { _ = _vmRevision.Value; return ViewModel?.Fingerprint ?? string.Empty; } }
    private bool HasComment { get { _ = _vmRevision.Value; return ViewModel?.HasComment == true; } }
    private string CommentText { get { _ = _vmRevision.Value; return ViewModel?.Comment ?? string.Empty; } }
    private string TimeoutText { get { _ = _vmRevision.Value; return ViewModel?.TimeoutText ?? string.Empty; } }

    private static string Loc(string key) => LocalizedStrings.Instance[key];

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        AttachArena(ctx.Arena);
        _vmRevision.Attach(ref disposables);
        if (ViewModel is { } vm)
        {
            disposables.Add(DialogReactiveHelper.Observe(vm, _vmRevision, propName =>
            {
                if (propName == nameof(AgentSignPromptViewModel.Result) && vm.Result is { } decision)
                {
                    Close(decision);
                }
            }));
        }
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        BindConfigThemeIfPresent(ctx.Arena, rootNode, ref disposables);
        VelaUiDispatcher.Post(() =>
        {
            if (!IsCompleted && _denyButton is { } btn && !btn.RootNode.IsNone)
            {
                DialogSession?.Context.Focus.Focus(btn.RootNode);
            }
        });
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

    private void HandleDeny()
    {
        if (ViewModel is { } vm)
        {
            vm.DenyCommand.Execute().Subscribe();
            if (vm.Result is { } decision)
            {
                Close(decision);
            }
            return;
        }
        Close(AgentSignDecision.Deny);
    }

    private void HandleAllowForSession()
    {
        if (ViewModel is { } vm)
        {
            vm.AllowForSessionCommand.Execute().Subscribe();
            if (vm.Result is { } decision)
            {
                Close(decision);
            }
            return;
        }
        Close(AgentSignDecision.AllowForSession);
    }

    private void HandleAllowOnce()
    {
        if (ViewModel is { } vm)
        {
            vm.AllowOnceCommand.Execute().Subscribe();
            if (vm.Result is { } decision)
            {
                Close(decision);
            }
            return;
        }
        Close(AgentSignDecision.AllowOnce);
    }

    private void HandleKeyDown(RoutedEvent evt)
    {
        var key = (VirtualKey)evt.KeyCode;
        // 安全约束：Escape 与默认 Enter 均落在拒绝上，避免终端打字时误批准签名。
        if ((key == VirtualKey.Escape || key == VirtualKey.Enter) && evt.Modifiers == KeyModifiers.None)
        {
            evt.StopPropagation();
            HandleDeny();
        }
    }
}
