using System.Globalization;
using VelaShell.PluginSdk.Theming;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Rendering.Abstractions;
using WowUI.Style;

namespace VelaShell.Plugin.Ai.Ui;

/// <summary>
/// Image preview view using <see cref="ElementTag.Image"/> and <see cref="DecodedImage"/> with zoom controls.
/// </summary>
public sealed partial class ImagePreviewView
{
    private readonly Loc _loc;
    private readonly Func<Task>? _copyImage;
    private readonly UiPixelSize _pixels;
    private readonly double _screenScaling;
    private readonly ImageKey _imageKey = ImageKey.FromUri($"velashell://ai-image-preview/{Guid.NewGuid():N}");
    private readonly ArcScopedState<double> _zoom = new(1.0);
    private NodeId _imageNode = NodeId.None;
    private RenderFramePipeline? _pipeline;
    private RenderFramePipeline? _attachedPipeline;
    private IDisposable? _themeSub;

    internal DecodedImage? Image { get; private set; }
    internal NodeId ImageNode => _imageNode;
    internal ImageKey ImageKey => _imageKey;
    internal double Zoom => _zoom.Value;

    internal ImagePreviewView(DecodedImage image, Loc loc, double screenScaling = 1.0, Func<Task>? copyImage = null, IHostThemeApi? themeApi = null)
    {
        Image = image ?? throw new ArgumentNullException(nameof(image));
        _pixels = new UiPixelSize(image.Width, image.Height);
        _loc = loc;
        _screenScaling = screenScaling > 0 ? screenScaling : 1.0;
        _copyImage = copyImage;
        if (themeApi is not null)
        {
            _themeSub = AiThemeBridge.Attach(this, themeApi, out _);
        }
    }

    internal static ImagePreviewView? FromBytes(ReadOnlySpan<byte> encoded, Loc loc, double screenScaling = 1.0, Func<Task>? copyImage = null, IHostThemeApi? themeApi = null)
    {
        if (!SimdCodecsImageDecoder.Default.TryDecode(encoded, out DecodedImage? decoded) || decoded is null)
        {
            return null;
        }
        return new ImagePreviewView(decoded, loc, screenScaling, copyImage, themeApi);
    }

    public float DisplayWidthPx => (float)Math.Max(1.0, _pixels.Width * _zoom.Value / _screenScaling);
    public float DisplayHeightPx => (float)Math.Max(1.0, _pixels.Height * _zoom.Value / _screenScaling);
    public string PercentageText => (_zoom.Value * 100.0).ToString("0.#", CultureInfo.CurrentCulture) + "%";
    public string ZoomOutLabel => _loc["ImageZoomOut"];
    public string ZoomInLabel => _loc["ImageZoomIn"];
    public string ActualSizeLabel => _loc["ImageActualSize"];
    public string FitWindowLabel => _loc["ImageFitWindow"];
    public string CopyLabel => _loc["CopyGeneratedImage"];
    public bool CanCopy => _copyImage is not null;

    internal static double FitScale(UiPixelSize pixels, UiSize viewport, double screenScaling)
        => Math.Min(1, Math.Min(Math.Max(1, viewport.Width) * screenScaling / Math.Max(1, pixels.Width),
            Math.Max(1, viewport.Height) * screenScaling / Math.Max(1, pixels.Height)));

    internal static UiSize InitialWindowSize(UiPixelSize pixels, UiSize available, double screenScaling)
    {
        double scale = FitScale(pixels, new UiSize(Math.Max(1, available.Width - 48), Math.Max(1, available.Height - 128)), screenScaling);
        return new UiSize(Math.Min(available.Width, Math.Max(320, pixels.Width * scale / screenScaling + 48)),
            Math.Min(available.Height, Math.Max(240, pixels.Height * scale / screenScaling + 128)));
    }

    internal void ReleaseImage()
    {
        ClearImageFromPipeline();
        Image = null;
    }

    public void ZoomIn() => SetZoom(_zoom.Peek() * 1.25);
    public void ZoomOut() => SetZoom(_zoom.Peek() / 1.25);
    public void SetActualSize() => SetZoom(1.0);

    public void Fit()
    {
        LayoutRect viewport = ResolveViewportRect(default);
        double w = Math.Max(1, viewport.Width - 32);
        double h = Math.Max(1, viewport.Height - 80);
        SetZoom(FitScale(_pixels, new UiSize(w, h), _screenScaling));
    }

    public void SetZoom(double zoom) => _zoom.Value = Math.Clamp(zoom, 0.01, 8.0);

    private void CopyAsync()
    {
        if (_copyImage is { } copy)
        {
            _ = copy();
        }
    }

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        UiThreadDispatcher.CaptureCurrent();
        AttachArena(ctx.Arena);
        AiThemeBridge.UseWindowTheme(this, ctx.Arena, ref _themeSub);
        _zoom.Attach(ref disposables);
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        ApplyRootSemantics(ctx.Arena, rootNode, role: SemanticsRole.Group, name: "Image Preview");
        _pipeline = NodeImageBinding.TryGetPipeline(ctx.Arena);
        BindImage();
        disposables.Add(new ActionDisposable(ClearImageFromPipeline));
        BindConfigThemeIfPresent(ctx.Arena, rootNode, ref disposables);
    }

    private void BindImage()
    {
        if (_pipeline is not { } pipeline || _imageNode.IsNone || Image is not { } image)
        {
            return;
        }

        pipeline.SetNodeImage(_imageNode, _imageKey, image, ImageFit.Contain, ImageSampling.Linear);
        _attachedPipeline = pipeline;
    }

    private void ClearImageFromPipeline()
    {
        if (_attachedPipeline is { } pipeline)
        {
            pipeline.ClearNodeImage(_imageNode);
            pipeline.Images.Unregister(_imageKey);
            _attachedPipeline = null;
        }
        _pipeline = null;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            ClearImageFromPipeline();
            _themeSub?.Dispose();
            _themeSub = null;
        }
        base.Dispose(disposing);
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
