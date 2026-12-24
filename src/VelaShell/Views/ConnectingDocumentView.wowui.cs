using System.ComponentModel;
using VelaShell.Docking;
using VelaShell.Docking.Model;
using VelaShell.Localization;
using VelaShell.Services;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Reactive;
using WowUI.Style;

namespace VelaShell.Views;

/// <summary>
/// 文档型连接在握手完成前的占位视图：居中一张卡片，连接中转圈 + 「取消」，
/// 失败后换成原因 + 「重新连接 / 关闭标签页」（与终端标签页内的断开覆盖层同款）。
/// </summary>
public partial class ConnectingDocumentView
{
    private readonly ArcScopedState<int> _rev = new(0);
    private ConnectingDocument? _observedDoc;

    /// <summary>初始化「连接中」占位视图。</summary>
    public ConnectingDocumentView() { }

    /// <summary>使用指定的占位文档初始化视图。</summary>
    public ConnectingDocumentView(ConnectingDocument document) => Document = document;

    /// <summary>兼容旧代码访问的 DataContext 别名。</summary>
    public ConnectingDocument? DataContext
    {
        get => Document;
        set => Document = value;
    }

    internal bool IsConnecting { get { _ = _rev.Value; return Document?.IsConnecting == true; } }
    internal bool HasError { get { _ = _rev.Value; return Document?.HasError == true; } }
    internal bool HasAlgorithmRemedy { get { _ = _rev.Value; return Document?.HasAlgorithmRemedy == true; } }
    internal string OverlayTitle { get { _ = _rev.Value; return Document?.OverlayTitle ?? string.Empty; } }
    internal string TypeLabel { get { _ = _rev.Value; return Document?.TypeLabel ?? string.Empty; } }
    internal string OverlayDetail { get { _ = _rev.Value; return Document?.OverlayDetail ?? string.Empty; } }
    internal string AlgorithmRemedyTip { get { _ = _rev.Value; return Document?.AlgorithmRemedyTip ?? string.Empty; } }

    internal static string CancelText => LocalizedStrings.Instance["Cancel"];
    internal static string AlgoFixText => LocalizedStrings.Instance["SshAlgoFix_Button"];
    internal static string ReconnectText => LocalizedStrings.Instance["Reconnect"];
    internal static string CloseTabText => LocalizedStrings.Instance["CloseTab"];
    internal static ColorRgba ErrorColor => VelaUiHost.ThemeState.Tokens.Value.Error;

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        AttachArena(ctx.Arena);
        _rev.Attach(ref disposables);
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        ReactiveScheduler scheduler = ReactiveScheduler.Current;
        disposables.Add(new ReactiveEffect(() => BindDocument(Document), scheduler));
        disposables.Add(new ActionDisposable(() => BindDocument(null)));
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

    private void BindDocument(ConnectingDocument? next)
    {
        if (ReferenceEquals(_observedDoc, next))
        {
            return;
        }
        _observedDoc?.PropertyChanged -= OnDocPropertyChanged;
        _observedDoc = next;
        _observedDoc?.PropertyChanged += OnDocPropertyChanged;
        BumpRevision();
    }

    private void OnDocPropertyChanged(object? sender, PropertyChangedEventArgs e) => BumpRevision();
    private void BumpRevision() => VelaUiDispatcher.Post(() => _rev.Value++);

    private void HandleCancelClick() => Document?.Cancel();
    private void HandleRetryClick() => Document?.Retry();
    private void HandleAllowAlgorithmsClick() => Document?.AllowAlgorithms();

    /// <summary>
    /// 关闭这个占位标签。走工作区的 <see cref="DockWorkspace.RequestClose" />（与标签上的 × 同一条路），
    /// 而不是自己去调宿主 —— 关闭前的确认闸挂在工作区那一层。
    /// </summary>
    private void HandleCloseClick()
    {
        if (Document is { } document && VelaUiHost.MainViewModel?.Layout is { } workspace)
        {
            workspace.RequestClose(document);
        }
    }

    private sealed class ActionDisposable(Action onDispose) : IDisposable
    {
        private Action? _onDispose = onDispose;

        public void Dispose() => Interlocked.Exchange(ref _onDispose, null)?.Invoke();
    }
}
