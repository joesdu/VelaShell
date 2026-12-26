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

/// <summary>主机密钥确认对话框（TOFU）：提示用户永久信任、仅本次信任或拒绝服务器主机密钥。</summary>
public partial class HostKeyPromptView
{
    private readonly ArcScopedState<int> _vmRevision = new(0);

    /// <summary>以模态窗口展示主机密钥验证对话框并返回用户裁决；关闭或按 Escape 返回 <see cref="HostKeyDecision.Reject" />。</summary>
    public static async Task<HostKeyDecision> ShowAsync(
        HostKeyPromptViewModel viewModel,
        WowUIDesktopSession? owner = null)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        var dialog = new HostKeyPromptView { ViewModel = viewModel };
        int height = viewModel.HasRandomArt ? 540 : 410;
        HostKeyDecision? result = await VelaWindowHost.ShowModalAsync(
            dialog,
            LocalizedStrings.Instance["HostKeyVerification"],
            width: 520,
            height: height,
            minWidth: 440f,
            minHeight: 320f,
            owner: owner);
        return result ?? HostKeyDecision.Reject;
    }

    private bool IsChanged { get { _ = _vmRevision.Value; return ViewModel?.IsChanged == true; } }
    private string WarningText { get { _ = _vmRevision.Value; return ViewModel?.WarningText ?? string.Empty; } }
    private string AdviceText { get { _ = _vmRevision.Value; return ViewModel?.AdviceText ?? string.Empty; } }
    private string KeyTypeText { get { _ = _vmRevision.Value; return ViewModel?.KeyType ?? string.Empty; } }
    private string FingerprintText { get { _ = _vmRevision.Value; return ViewModel?.Fingerprint ?? string.Empty; } }
    internal readonly record struct RandomArtLine(int Index, string Text);

    private bool HasRandomArt { get { _ = _vmRevision.Value; return ViewModel?.HasRandomArt == true; } }
    private IReadOnlyList<RandomArtLine> RandomArtLines
    {
        get
        {
            _ = _vmRevision.Value;
            string raw = ViewModel?.RandomArt ?? string.Empty;
            if (raw.Length == 0)
            {
                return [];
            }
            string[] lines = raw.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
            var result = new RandomArtLine[lines.Length];
            for (int i = 0; i < lines.Length; i++)
            {
                result[i] = new RandomArtLine(i, lines[i]);
            }
            return result;
        }
    }
    private bool HasKnownFingerprint { get { _ = _vmRevision.Value; return ViewModel?.HasKnownFingerprint == true; } }
    private string KnownFingerprintText { get { _ = _vmRevision.Value; return ViewModel?.KnownFingerprint ?? string.Empty; } }
    private bool HasCertificateAuthority { get { _ = _vmRevision.Value; return ViewModel?.HasCertificateAuthority == true; } }
    private string CertificateAuthorityText { get { _ = _vmRevision.Value; return ViewModel?.CertificateAuthority ?? string.Empty; } }

    private string HostEndpointText
    {
        get
        {
            _ = _vmRevision.Value;
            if (ViewModel is not { } vm)
            {
                return string.Empty;
            }
            string host = vm.Host ?? string.Empty;
            if (host.Contains(':') && !host.StartsWith('['))
            {
                host = $"[{host}]";
            }
            return $"{host}:{vm.Port}";
        }
    }

    private static string Loc(string key) => LocalizedStrings.Instance[key];

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        AttachArena(ctx.Arena);
        _vmRevision.Attach(ref disposables);
        if (ViewModel is { } vm)
        {
            disposables.Add(DialogReactiveHelper.Observe(vm, _vmRevision, propName =>
            {
                if (propName == nameof(HostKeyPromptViewModel.Result) && vm.Result is { } decision)
                {
                    Close(decision);
                }
            }));
        }
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        BindConfigThemeIfPresent(ctx.Arena, rootNode, ref disposables);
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

    private void HandleReject()
    {
        if (ViewModel is { } vm)
        {
            vm.CancelCommand.Execute().Subscribe();
            if (vm.Result is { } decision)
            {
                Close(decision);
            }
            return;
        }
        Close(HostKeyDecision.Reject);
    }

    private void HandleTrustOnce()
    {
        if (ViewModel is { } vm)
        {
            vm.TrustOnceCommand.Execute().Subscribe();
            if (vm.Result is { } decision)
            {
                Close(decision);
            }
            return;
        }
        Close(HostKeyDecision.TrustOnce);
    }

    private void HandleTrustPermanently()
    {
        if (ViewModel is { } vm)
        {
            vm.TrustPermanentlyCommand.Execute().Subscribe();
            if (vm.Result is { } decision)
            {
                Close(decision);
            }
            return;
        }
        Close(HostKeyDecision.TrustPermanently);
    }

    private void HandleKeyDown(RoutedEvent evt)
    {
        if (evt.KeyCode == (ushort)VirtualKey.Escape && evt.Modifiers == KeyModifiers.None)
        {
            evt.StopPropagation();
            HandleReject();
        }
    }
}
