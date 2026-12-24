using System.Reflection;
using VelaShell.Core.Resources;
using WowUI.Platform.Abstractions;
using WowUI.Rendering.Abstractions;

namespace VelaShell.Services;

/// <summary>
/// 系统托盘图标(设置 → 常规 → 关闭时最小化到托盘)。基于 WowUI <see cref="ISystemTrayIcon" />，
/// 使用嵌入的应用图标资源(<c>VelaShell.Splash.logo.png</c>)。仅在设置开启时挂载，关闭时隐藏。
/// </summary>
public sealed class TrayIconService(ISystemTrayIcon? systemTray = null) : IDisposable
{
    private const string MenuShowId = "show";
    private const string MenuExitId = "exit";
    private const string LogoResourceName = "VelaShell.Splash.logo.png";

    private ISystemTrayIcon? _activeTray;
    private IDisposable? _tooltipRestoreHandle;
    private bool _hiddenNotificationShown;

    /// <summary>托盘图标当前是否已挂载并可见。</summary>
    public bool IsActive => _activeTray is not null;

    /// <summary>点击托盘图标 / “显示主窗口”菜单。</summary>
    public event Action? ShowRequested;

    /// <summary>“退出”菜单:调用方负责绕过托盘拦截真正退出。</summary>
    public event Action? ExitRequested;

    /// <summary>根据设置挂载或隐藏系统托盘图标。</summary>
    /// <param name="enabled">true 挂载托盘图标并绑定右键菜单;false 隐藏。</param>
    public void SetEnabled(bool enabled)
    {
        if (enabled == IsActive)
        {
            return;
        }
        if (enabled)
        {
            ISystemTrayIcon? tray = systemTray ?? VelaUiHost.SystemTray;
            if (tray is null || !tray.IsSupported)
            {
                return;
            }
            tray.SetIcon(LoadAppIcon());
            tray.SetTooltip("VelaShell");
            tray.SetMenu(BuildMenu());
            tray.Clicked += OnTrayClicked;
            tray.MenuItemActivated += OnMenuItemActivated;
            if (tray.Show())
            {
                _activeTray = tray;
                VelaUiHost.TrayIconActive = true;
            }
            else
            {
                tray.Clicked -= OnTrayClicked;
                tray.MenuItemActivated -= OnMenuItemActivated;
            }
        }
        else
        {
            DetachTray();
        }
    }

    /// <summary>换语言后重建托盘菜单(「显示主窗口」「退出」是建菜单时取好的)。</summary>
    public void RefreshLocalizedText() => _activeTray?.SetMenu(BuildMenu());

    /// <summary>首次隐藏到托盘时短暂更新提示，让用户知道窗口仍在运行。</summary>
    public void NotifyHidden()
    {
        if (_activeTray is not { } tray || _hiddenNotificationShown)
        {
            return;
        }
        _hiddenNotificationShown = true;
        string original = string.IsNullOrEmpty(tray.Tooltip) ? "VelaShell" : tray.Tooltip;
        tray.SetTooltip(Strings.Get("Tray_HiddenToTray"));
        _tooltipRestoreHandle?.Dispose();
        _tooltipRestoreHandle = VelaUiDispatcher.RunOnce(TimeSpan.FromSeconds(5), () =>
        {
            if (ReferenceEquals(_activeTray, tray))
            {
                tray.SetTooltip(original);
            }
        });
    }

    /// <summary>隐藏并解绑托盘图标(若已挂载)。</summary>
    public void Dispose() => DetachTray();

    private void DetachTray()
    {
        _tooltipRestoreHandle?.Dispose();
        _tooltipRestoreHandle = null;
        if (_activeTray is not { } tray)
        {
            return;
        }
        tray.Clicked -= OnTrayClicked;
        tray.MenuItemActivated -= OnMenuItemActivated;
        tray.Hide();
        _activeTray = null;
        VelaUiHost.TrayIconActive = false;
    }

    private void OnTrayClicked(TrayClickKind kind)
    {
        if (kind is TrayClickKind.LeftClick or TrayClickKind.DoubleClick)
        {
            VelaUiDispatcher.Post(() => ShowRequested?.Invoke());
        }
    }

    private void OnMenuItemActivated(string itemId)
    {
        switch (itemId)
        {
            case MenuShowId:
                VelaUiDispatcher.Post(() => ShowRequested?.Invoke());
                break;
            case MenuExitId:
                VelaUiDispatcher.Post(() => ExitRequested?.Invoke());
                break;
        }
    }

    private static IReadOnlyList<TrayMenuItem> BuildMenu() =>
    [
        TrayMenuItem.Action(MenuShowId, Strings.Get("Tray_ShowMainWindow")),
        TrayMenuItem.Separator(),
        TrayMenuItem.Action(MenuExitId, Strings.Get("Tray_ExitApp"))
    ];

    private static TrayIconImage LoadAppIcon()
    {
        try
        {
            Assembly assembly = typeof(TrayIconService).Assembly;
            using Stream? stream = assembly.GetManifestResourceStream(LogoResourceName);
            if (stream is not null)
            {
                using var ms = new MemoryStream(stream.CanSeek ? (int)stream.Length : 0);
                stream.CopyTo(ms);
                if (SimdCodecsImageDecoder.Default.TryDecode(ms.ToArray(), out DecodedImage? decoded, premultiplyAlpha: false)
                    && decoded is not null)
                {
                    return new TrayIconImage(decoded.Width, decoded.Height, decoded.Rgba8888Memory);
                }
            }
        }
        catch
        {
            // 嵌入资源读取或解码异常时回退到内置品牌徽标。
        }
        return TrayIconImage.CreateDefaultBrandIcon(32);
    }
}
