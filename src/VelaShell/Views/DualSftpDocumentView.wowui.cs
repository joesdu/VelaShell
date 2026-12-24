using ReactiveUI.Primitives;
using System.ComponentModel;
using VelaShell.Localization;
using VelaShell.Services;
using VelaShell.ViewModels;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Reactive;
using WowUI.Rendering.Abstractions;
using WowUI.Style;

namespace VelaShell.Views;

/// <summary>「远程 + 远程」双栏文件标签的视图：两栏各是一个完整的远程文件浏览器，中间可拖动分隔。</summary>
public partial class DualSftpDocumentView
{
    private readonly ArcScopedState<int> _rev = new(0);
    private readonly ArcScopedState<float> _splitRatio = new(0.5f);
    private readonly ArcScopedState<float> _splitContainerSize = new(1000f);
    private NodeId _splitNode = NodeId.None;
    private DualSftpDocumentViewModel? _observedVm;

    /// <summary>初始化双栏远程文档视图；分栏比例与本地 + 远程的文件标签共用一份记忆。</summary>
    public DualSftpDocumentView() { }

    /// <summary>使用指定的双栏远程视图模型初始化视图。</summary>
    public DualSftpDocumentView(DualSftpDocumentViewModel viewModel) => ViewModel = viewModel;

    /// <summary>兼容旧调用方的数据上下文别名。</summary>
    public DualSftpDocumentViewModel? DataContext
    {
        get => ViewModel;
        set => ViewModel = value;
    }

    internal float SplitRatio => _splitRatio.Value;
    internal float SplitContainerSizePx => _splitContainerSize.Value;
    internal FileBrowserViewModel? LeftFiles { get { _ = _rev.Value; return ViewModel?.LeftFiles; } }
    internal FileBrowserViewModel? RightFiles { get { _ = _rev.Value; return ViewModel?.RightFiles; } }
    internal string? CompareSummary { get { _ = _rev.Value; return ViewModel?.CompareSummary; } }

    internal static string CompareText => LocalizedStrings.Instance["Sync_CompareDirectories"];
    internal static string CompareTip => LocalizedStrings.Instance["Sync_CompareDirectoriesTip"];
    internal static string CopyToRightText => LocalizedStrings.Instance["DualSftp_CopyToRight"];
    internal static string CopyToRightTip => LocalizedStrings.Instance["DualSftp_CopyToRightTip"];
    internal static string CopyToLeftText => LocalizedStrings.Instance["DualSftp_CopyToLeft"];
    internal static string CopyToLeftTip => LocalizedStrings.Instance["DualSftp_CopyToLeftTip"];
    internal static ColorRgba AccentColor => VelaUiHost.ThemeState.Tokens.Value.Accent;

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        AttachArena(ctx.Arena);
        _rev.Attach(ref disposables);
        _splitRatio.Attach(ref disposables);
        _splitContainerSize.Attach(ref disposables);
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        FilePaneLayoutMemory.RestoreSplit(ratio => _splitRatio.Value = ratio);

        ReactiveScheduler scheduler = ReactiveScheduler.Current;
        disposables.Add(new ReactiveEffect(() => BindViewModel(ViewModel), scheduler));
        disposables.Add(new ActionDisposable(() => BindViewModel(null)));
        if (VelaUiHost.MainSession is { } session && ReferenceEquals(session.Arena, ctx.Arena))
        {
            session.FrameRendered += OnFrameRendered;
            disposables.Add(new ActionDisposable(() => session.FrameRendered -= OnFrameRendered));
        }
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

    private void BindViewModel(DualSftpDocumentViewModel? next)
    {
        if (ReferenceEquals(_observedVm, next))
        {
            return;
        }
        if (_observedVm is not null)
        {
            _observedVm.PropertyChanged -= OnVmPropertyChanged;
        }
        _observedVm = next;
        if (_observedVm is not null)
        {
            _observedVm.PropertyChanged += OnVmPropertyChanged;
        }
        BumpRevision();
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e) => BumpRevision();

    private void OnFrameRendered(FrameMetrics _)
    {
        if (MountedArena is not { } arena || _splitNode.IsNone || !arena.IsAlive(_splitNode))
        {
            return;
        }
        float width = arena.GetBoxModel(_splitNode).BorderBox.Width;
        if (width > 0f && MathF.Abs(_splitContainerSize.Peek() - width) > 0.5f)
        {
            _splitContainerSize.Value = width;
        }
    }

    private void BumpRevision() => VelaUiDispatcher.Post(() => _rev.Value++);

    private void HandleCompareClick() => ViewModel?.CompareDirectoriesCommand.Execute().Subscribe(_ => { }, _ => { });
    private void HandleCopyLeftToRightClick() => ViewModel?.CopyLeftToRightCommand.Execute().Subscribe(_ => { }, _ => { });
    private void HandleCopyRightToLeftClick() => ViewModel?.CopyRightToLeftCommand.Execute().Subscribe(_ => { }, _ => { });

    private void HandleSplitChange(float ratio)
    {
        _splitRatio.Value = ratio;
        FilePaneLayoutMemory.SaveSplit(ratio);
    }

    private sealed class ActionDisposable(Action onDispose) : IDisposable
    {
        private Action? _onDispose = onDispose;

        public void Dispose() => Interlocked.Exchange(ref _onDispose, null)?.Invoke();
    }
}
