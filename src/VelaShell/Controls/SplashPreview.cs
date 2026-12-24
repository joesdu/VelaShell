using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.Logging;
using VelaShell.Controls.Themes;
using VelaShell.Core.Logging;
using VelaShell.Services;
using VelaShell.Splash;
using VelaShell.Themes;
using WowUI.Core;
using WowUI.Layout;
using WowUI.Reactive;
using WowUI.Rendering.Abstractions;
using WowUI.Style;

namespace VelaShell.Controls;

/// <summary>
/// 设置页里的启动画面实时预览：按「一般」速度循环播放一次模拟启动，
/// 使用与原生启动画面同一份 <see cref="SplashRenderer" /> 离屏渲染为 <see cref="DecodedImage" />，
/// 再经 <see cref="RenderFramePipeline.SetNodeImage(NodeId, ImageKey, DecodedImage, ImageFit, ImageSampling)" /> 提交到 <see cref="ElementTag.Image" /> 节点显示。
/// </summary>
public sealed class SplashPreview : WowComponent
{
    private static readonly ILogger Log = AppLog.For("Splash");
    private static long s_nextInstanceId;

    private readonly Lock _gate = new();
    private readonly SplashSimulation _simulation = new();
    private readonly ImageKey _imageKey;

    private string? _splashStyle;
    private Signal<string?>? _splashStyleSig;

    private string? _themeId;
    private Signal<string?>? _themeIdSig;

    private string? _accentColor;
    private Signal<string?>? _accentColorSig;

    private double _width = SplashRenderer.Width;
    private Signal<double>? _widthSig;

    private double? _height;
    private Signal<double?>? _heightSig;

    private bool _isVisible = true;
    private Signal<bool>? _isVisibleSig;

    private RenderFramePipeline? _pipeline;
    private Signal<RenderFramePipeline?>? _pipelineSig;

    private SplashRenderer? _renderer;
    private long _startedAt = Stopwatch.GetTimestamp();
    private IDisposable? _timer;
    private NodeArena? _mountedArena;
    private RenderFramePipeline? _attachedPipeline;

    /// <summary>创建启动画面预览控件。</summary>
    public SplashPreview()
    {
        long id = Interlocked.Increment(ref s_nextInstanceId);
        _imageKey = ImageKey.FromUri($"velashell://splash-preview/{id}");
    }

    /// <summary>启动画面样式（<c>Core.Models.SplashStyles</c>）。</summary>
    public string? SplashStyle
    {
        get => _splashStyleSig is not null ? _splashStyleSig.Value : _splashStyle;
        set
        {
            if (_splashStyleSig is not null) _splashStyleSig.Value = value;
            _splashStyle = value;
        }
    }

    /// <summary>主题 Id（含 <c>system</c>）。</summary>
    public string? ThemeId
    {
        get => _themeIdSig is not null ? _themeIdSig.Value : _themeId;
        set
        {
            if (_themeIdSig is not null) _themeIdSig.Value = value;
            _themeId = value;
        }
    }

    /// <summary>强调色覆盖；空表示跟随主题。</summary>
    public string? AccentColor
    {
        get => _accentColorSig is not null ? _accentColorSig.Value : _accentColor;
        set
        {
            if (_accentColorSig is not null) _accentColorSig.Value = value;
            _accentColor = value;
        }
    }

    /// <summary>逻辑宽度（像素）；默认 600，高度未显式指定时按 600:340 自动换算。</summary>
    public double Width
    {
        get => _widthSig is not null ? _widthSig.Value : _width;
        set
        {
            double safe = double.IsFinite(value) && value > 0d ? value : SplashRenderer.Width;
            if (_widthSig is not null) _widthSig.Value = safe;
            _width = safe;
        }
    }

    /// <summary>可选逻辑高度（像素）；为 null 时按 600:340 比例由 <see cref="Width" /> 推导。</summary>
    public double? Height
    {
        get => _heightSig is not null ? _heightSig.Value : _height;
        set
        {
            double? safe = value.HasValue && double.IsFinite(value.Value) && value.Value > 0d ? value.Value : null;
            if (_heightSig is not null) _heightSig.Value = safe;
            _height = safe;
        }
    }

    /// <summary>是否可见；为 false 时暂停动画帧渲染。</summary>
    public bool IsVisible
    {
        get => _isVisibleSig is not null ? _isVisibleSig.Value : _isVisible;
        set
        {
            if (_isVisibleSig is not null) _isVisibleSig.Value = value;
            _isVisible = value;
        }
    }

    /// <summary>可选显式渲染管线；省略时使用 <see cref="VelaUiHost.MainPipeline" />。</summary>
    public RenderFramePipeline? Pipeline
    {
        get => _pipelineSig is not null ? _pipelineSig.Value : _pipeline;
        set
        {
            if (_pipelineSig is not null) _pipelineSig.Value = value;
            _pipeline = value;
        }
    }

    /// <summary>按指定时间点与像素尺寸离屏渲染一帧为不可变 <see cref="DecodedImage" />。</summary>
    public DecodedImage? RenderFrameToImage(double elapsedMs, int pixelWidth = 600, int pixelHeight = 340)
    {
        int w = Math.Max(1, pixelWidth);
        int h = Math.Max(1, pixelHeight);

        lock (_gate)
        {
            if (_renderer is null)
            {
                bool prefersDark = VelaShellDesignTokens.ResolveTokens(_mountedArena).IsDark;
                RebuildRendererLocked(SplashStyle, ThemeId, AccentColor, prefersDark);
            }
            if (_renderer is null)
            {
                return null;
            }
            SplashFrame frame = _simulation.At(elapsedMs % SplashSimulation.CycleMs);
            return _renderer.RenderToImage(frame, w, h);
        }
    }

    /// <inheritdoc />
    protected override NodeId Build(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        NodeArena arena = ctx.Arena;
        ReactiveScheduler scheduler = ReactiveScheduler.Current;
        _mountedArena = arena;
        InitializeSignals(scheduler);

        NodeId imageNode = ctx.CreateElement(ElementTag.Image, "SplashPreview");
        ref ExtendedLayoutStyle ext = ref LayoutStyleTable.Edit(arena, imageNode);
        ext.SetOverflow(OverflowMode.Hidden);

        disposables.Add(new ActionDisposable(() =>
        {
            StopTimer();
            ClearImageFromPipeline(imageNode);
            DisposeRenderer();
            _mountedArena = null;
            ClearSignals();
        }));

        string? lastStyle = null;
        disposables.Add(new ReactiveEffect(() =>
        {
            if (!arena.IsAlive(imageNode))
            {
                return;
            }

            string? style = SplashStyle;
            string? themeId = ThemeId;
            string? accent = AccentColor;
            VelaThemeTokens hostTokens = VelaShellDesignTokens.ResolveTokens(arena);
            float w = (float)Width;
            float h = Height is { } eh ? (float)eh : w * (SplashRenderer.Height / SplashRenderer.Width);
            bool visible = IsVisible;

            StyleResolver.SetInlineStyle(arena, imageNode, new StyleDeclaration
            {
                Width = w,
                Height = h,
                BorderRadius = SplashRenderer.CornerRadius,
                Opacity = visible ? 1f : 0f,
            });

            bool styleChanged = !string.Equals(lastStyle, style, StringComparison.Ordinal);
            lastStyle = style;

            lock (_gate)
            {
                RebuildRendererLocked(style, themeId, accent, hostTokens.IsDark);
                if (styleChanged)
                {
                    _startedAt = Stopwatch.GetTimestamp();
                }
            }

            if (visible)
            {
                UploadCurrentFrame(imageNode);
                EnsureTimerRunning(imageNode);
            }
            else
            {
                StopTimer();
            }
        }, scheduler));

        return imageNode;
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        try
        {
            if (disposing)
            {
                StopTimer();
                DisposeRenderer();
            }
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

    private void EnsureTimerRunning(NodeId imageNode)
    {
        if (_timer is not null)
        {
            return;
        }
        _timer = VelaUiDispatcher.StartPeriodic(
            TimeSpan.FromMilliseconds(66),
            () => UploadCurrentFrame(imageNode));
    }

    private void StopTimer()
    {
        _timer?.Dispose();
        _timer = null;
    }

    private static bool IsAttachedToRoot(NodeArena arena, NodeId node)
    {
        NodeId cur = node;
        while (!cur.IsNone && arena.IsAlive(cur))
        {
            if (arena.GetTag(cur) == ElementTag.Root)
            {
                return true;
            }
            cur = arena.GetTopology(cur).Parent;
        }
        return false;
    }

    private RenderFramePipeline? ResolveTargetPipeline(NodeArena arena)
    {
        if (Pipeline is { } explicitPipeline)
        {
            return explicitPipeline;
        }
        if (VelaUiHost.Windows is { } windows)
        {
            foreach (WowUI.Desktop.WowUIDesktopSession open in windows.OpenWindows)
            {
                if (!open.IsClosed && ReferenceEquals(open.Arena, arena))
                {
                    return open.Pipeline;
                }
            }
        }
        if (VelaUiHost.MainSession is { IsClosed: false } main && ReferenceEquals(main.Arena, arena))
        {
            return main.Pipeline;
        }
        return null;
    }

    private void UploadCurrentFrame(NodeId imageNode)
    {
        if (_mountedArena is not { } arena || !arena.IsAlive(imageNode) || !IsVisible || !IsAttachedToRoot(arena, imageNode))
        {
            return;
        }

        RenderFramePipeline? pipeline = ResolveTargetPipeline(arena);
        if (_attachedPipeline is not null && !ReferenceEquals(_attachedPipeline, pipeline))
        {
            ClearImageFromPipeline(imageNode);
        }
        if (pipeline is null)
        {
            return;
        }

        LayoutRect box = arena.GetBoxModel(imageNode).BorderBox;
        int targetW = Math.Clamp((int)MathF.Round(box.Width > 0f ? box.Width : (float)Width), 1, 1200);
        int targetH = Math.Clamp(
            (int)MathF.Round(box.Height > 0f ? box.Height : targetW * (SplashRenderer.Height / SplashRenderer.Width)),
            1,
            680);

        double elapsedMs = Stopwatch.GetElapsedTime(_startedAt).TotalMilliseconds % SplashSimulation.CycleMs;
        DecodedImage? decoded;
        lock (_gate)
        {
            if (_renderer is null)
            {
                return;
            }
            SplashFrame frame = _simulation.At(elapsedMs);
            decoded = _renderer.RenderToImage(frame, targetW, targetH);
        }

        if (decoded is not null)
        {
            pipeline.SetNodeImage(imageNode, _imageKey, decoded, ImageFit.Contain, ImageSampling.Linear);
            _attachedPipeline = pipeline;
        }
    }

    private void RebuildRendererLocked(string? style, string? themeId, string? accent, bool systemPrefersDark)
    {
        SplashRenderer? next = null;
        try
        {
            SplashPalette palette = SplashPalette.Resolve(themeId, accent, systemPrefersDark);
            next = SplashRenderer.Create(
                style ?? string.Empty,
                palette,
                SplashStrings.Load(),
                SplashResources.Create(CultureInfo.CurrentUICulture));
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "Preview renderer failed");
        }
        _renderer?.Dispose();
        _renderer = next;
    }

    private void ClearImageFromPipeline(NodeId imageNode)
    {
        if (_attachedPipeline is { } pipeline)
        {
            pipeline.ClearNodeImage(imageNode);
            pipeline.Images.Unregister(_imageKey);
            _attachedPipeline = null;
        }
    }

    private void DisposeRenderer()
    {
        lock (_gate)
        {
            _renderer?.Dispose();
            _renderer = null;
        }
    }

    private void InitializeSignals(ReactiveScheduler scheduler)
    {
        _splashStyleSig = new Signal<string?>(_splashStyle, scheduler);
        _themeIdSig = new Signal<string?>(_themeId, scheduler);
        _accentColorSig = new Signal<string?>(_accentColor, scheduler);
        _widthSig = new Signal<double>(_width, scheduler);
        _heightSig = new Signal<double?>(_height, scheduler);
        _isVisibleSig = new Signal<bool>(_isVisible, scheduler);
        _pipelineSig = new Signal<RenderFramePipeline?>(_pipeline, scheduler);
    }

    private void ClearSignals()
    {
        _splashStyleSig = null;
        _themeIdSig = null;
        _accentColorSig = null;
        _widthSig = null;
        _heightSig = null;
        _isVisibleSig = null;
        _pipelineSig = null;
    }
}
