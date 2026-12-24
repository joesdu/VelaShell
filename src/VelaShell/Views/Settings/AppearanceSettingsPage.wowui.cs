using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using VelaShell.Controls.Controls;
using VelaShell.Core.Resources;
using VelaShell.Services;
using VelaShell.ViewModels;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Platform.Abstractions;
using WowUI.Style;
using FireAndForget = VelaShell.Services.FireAndForget;

namespace VelaShell.Views.Settings;

/// <summary>外观设置页：主题（12 套目录主题 + 跟随系统）、强调色、背景图与透明度、渲染、界面字体、窗口、启动画面预览、终端配色方案与 ANSI 16 色。</summary>
public partial class AppearanceSettingsPage
{
    internal sealed record SwatchRow(int Index, string Hex, ColorRgba Color, bool IsSelected);

    /// <summary>初始化外观设置页。</summary>
    public AppearanceSettingsPage()
    {
    }

    /// <summary>以指定视图模型初始化外观设置页。</summary>
    public AppearanceSettingsPage(SettingsViewModel viewModel)
    {
        ViewModel = viewModel;
    }

    /// <inheritdoc />
    protected override void CollectWatches(
        SettingsViewModel viewModel,
        ICollection<INotifyPropertyChanged> npcTargets,
        ICollection<INotifyCollectionChanged> nccTargets)
    {
        npcTargets.Add(viewModel);
        npcTargets.Add(viewModel.Appearance);
    }

    private static string PageTitle => L("SetAppear_Title");
    private static string PageSubtitle => L("SetAppear_Subtitle");
    private static string ThemeSectionTitle => L("Theme");
    private static string ThemeModeLabel => L("SetAppear_ThemeMode");
    private static string ThemeModeDesc => L("SetAppear_ThemeModeDesc");
    private static string AccentColorLabel => L("SetAppear_AccentColor");
    private static string AccentColorDesc => L("SetAppear_AccentColorDesc");
    private static string AccentFollowThemeLabel => L("SetAppear_AccentFollowTheme");
    private static string BackgroundImageLabel => L("SetAppear_BackgroundImage");
    private static string BackgroundImageDesc => L("SetAppear_BackgroundImageDesc");
    private static string BackgroundImageBrowseLabel => L("SetAppear_BackgroundImageBrowse");
    private static string BackgroundImageClearLabel => L("SetAppear_BackgroundImageClear");
    private static string BackgroundImageOpacityLabel => L("SetAppear_BackgroundImageOpacity");
    private static string BackgroundImageOpacityDesc => L("SetAppear_BackgroundImageOpacityDesc");
    private static string ContentBgOpacityLabel => L("SetAppear_ContentBgOpacity");
    private static string ContentBgOpacityDesc => L("SetAppear_ContentBgOpacityDesc");
    private static string RenderSectionTitle => L("SetAppear_RenderSection");
    private static string HardwareAccelerationLabel => L("SetAppear_HardwareAcceleration");
    private static string HardwareAccelerationDesc => L("SetAppear_HardwareAccelerationDesc");
    private static string FontSectionTitle => L("Font");
    private static string UiFontLabel => L("SetAppear_UiFont");
    private static string UiFontDesc => L("SetAppear_UiFontDesc");
    private static string UiFontSizeLabel => L("SetAppear_UiFontSize");
    private static string UiFontSizeDesc => L("SetAppear_UiFontSizeDesc");
    private static string WindowSectionTitle => L("SetAppear_WindowSection");
    private static string WindowOpacityLabel => L("SetAppear_WindowOpacity");
    private static string WindowOpacityDesc => L("SetAppear_WindowOpacityDesc");
    private static string SidebarPositionLabel => L("SetAppear_SidebarPosition");
    private static string SidebarPositionDesc => L("SetAppear_SidebarPositionDesc");
    private static string TabBarPositionLabel => L("SetAppear_TabBarPosition");
    private static string TabBarPositionDesc => L("SetAppear_TabBarPositionDesc");
    private static string MultiRowTabsLabel => L("Dock_MultiRowTabs");
    private static string MultiRowTabsDesc => L("SetAppear_MultiRowTabsDesc");
    private static string WindowStateLabel => L("SetAppear_WindowState");
    private static string WindowStateDesc => L("SetAppear_WindowStateDesc");
    private static string SplashStyleLabel => L("SetAppear_SplashStyle");
    private static string SplashStyleDesc => L("SetAppear_SplashStyleDesc");
    private static string TerminalColorsSectionTitle => L("SetAppear_TerminalColorsSection");
    private static string ColorSchemeLabel => L("SetAppear_ColorScheme");
    private static string ColorSchemeDesc => L("SetAppear_ColorSchemeDesc");
    private static string ColorSchemePlaceholder => L("SetAppear_ColorSchemePlaceholder");
    private static string ForegroundLabel => L("SetAppear_Foreground");
    private static string ForegroundDesc => L("SetAppear_ForegroundDesc");
    private static string BackgroundLabel => L("SetAppear_Background");
    private static string BackgroundDesc => L("SetAppear_BackgroundDesc");
    private static string CursorColorLabel => L("SetAppear_CursorColor");
    private static string CursorColorDesc => L("SetAppear_CursorColorDesc");
    private static string SelectionColorLabel => L("SetAppear_SelectionColor");
    private static string SelectionColorDesc => L("SetAppear_SelectionColorDesc");
    private static string AnsiSectionTitle => L("SetAppear_AnsiSection");
    private static string Ansi16Label => L("SetAppear_Ansi16");
    private static string Ansi16Desc => L("SetAppear_Ansi16Desc");
    private static string AnsiNormalLabel => L("SetAppear_AnsiNormal");
    private static string AnsiBrightLabel => L("SetAppear_AnsiBright");

    private int ThemeIndex { get { TrackRevision(); return ViewModel?.ThemeIndex ?? 0; } }
    private IReadOnlyList<ArcSelectOption<int>> ThemeOptions
    {
        get
        {
            TrackRevision();
            string[] names = ViewModel?.AvailableThemeNames ?? [];
            var options = new ArcSelectOption<int>[names.Length];
            for (int i = 0; i < names.Length; i++)
            {
                options[i] = new ArcSelectOption<int>(i, names[i]);
            }
            return options;
        }
    }

    internal IReadOnlyList<SwatchRow> AccentSwatches
    {
        get
        {
            TrackRevision();
            string[] raw = ViewModel?.AccentSwatches ?? [];
            string current = ViewModel?.AccentColor?.Trim() ?? string.Empty;
            var rows = new SwatchRow[raw.Length];
            for (int i = 0; i < raw.Length; i++)
            {
                string hex = raw[i];
                ColorRgba color = ParseColorOrFallback(hex, CurrentArcToken.Accent);
                rows[i] = new SwatchRow(i, hex, color, string.Equals(current, hex, StringComparison.OrdinalIgnoreCase));
            }
            return rows;
        }
    }

    private static IReadOnlyList<ColorRgba> AccentPresetColors => ConnectionAccent.PaletteColors();

    private ColorRgba AccentPickerColor
    {
        get
        {
            TrackRevision();
            return ParseColorOrFallback(ViewModel?.AccentColor, VelaUiHost.ThemeState.Tokens.Peek().Accent);
        }
    }

    private string BackgroundImagePath { get { TrackRevision(); return ViewModel?.Appearance.BackgroundImagePath ?? string.Empty; } }
    private bool HasBackgroundImage => !string.IsNullOrWhiteSpace(BackgroundImagePath);
    private double BackgroundImageOpacity { get { TrackRevision(); return ViewModel?.Appearance.BackgroundImageOpacity ?? 30; } }
    private string BackgroundImageOpacityText => string.Create(CultureInfo.InvariantCulture, $"{(int)Math.Round(BackgroundImageOpacity)}%");
    private double ContentBackgroundOpacity { get { TrackRevision(); return ViewModel?.Appearance.ContentBackgroundOpacity ?? 85; } }
    private string ContentBackgroundOpacityText => string.Create(CultureInfo.InvariantCulture, $"{(int)Math.Round(ContentBackgroundOpacity)}%");
    private bool HardwareAcceleration { get { TrackRevision(); return ViewModel?.Appearance.HardwareAcceleration ?? true; } }
    private string UiFont { get { TrackRevision(); return ViewModel?.Appearance.UiFont ?? string.Empty; } }
    private decimal UiFontSize { get { TrackRevision(); return ViewModel?.Appearance.UiFontSize ?? 13; } }
    private double WindowOpacityPercent { get { TrackRevision(); return ViewModel?.Appearance.WindowOpacityPercent ?? 100; } }
    private string WindowOpacityText => string.Create(CultureInfo.InvariantCulture, $"{(int)Math.Round(WindowOpacityPercent)}%");

    private int SidebarPositionIndex { get { TrackRevision(); return ViewModel?.SidebarPositionIndex ?? 0; } }
    private static IReadOnlyList<ArcSelectOption<int>> SidebarPositionOptions =>
    [
        new(0, L("SetAppear_SidebarLeft")),
        new(1, L("SetAppear_SidebarRight"))
    ];

    private int TabBarPositionIndex { get { TrackRevision(); return ViewModel?.TabBarPositionIndex ?? 0; } }
    private static IReadOnlyList<ArcSelectOption<int>> TabBarPositionOptions =>
    [
        new(0, L("Dock_TabsTop")),
        new(1, L("Dock_TabsBottom")),
        new(2, L("Dock_TabsLeft")),
        new(3, L("Dock_TabsRight"))
    ];

    private bool MultiRowTabs { get { TrackRevision(); return ViewModel?.Appearance.MultiRowTabs ?? false; } }

    private int WindowStateIndex { get { TrackRevision(); return ViewModel?.WindowStateIndex ?? 0; } }
    private static IReadOnlyList<ArcSelectOption<int>> WindowStateOptions =>
    [
        new(0, L("SetAppear_WindowStateRemember")),
        new(1, L("SetAppear_WindowStateMaximized")),
        new(2, L("SetAppear_WindowStateDefault"))
    ];

    private static bool IsSplashScreenSupported => SettingsViewModel.IsSplashScreenSupported;
    private int SplashStyleIndex { get { TrackRevision(); return ViewModel?.SplashStyleIndex ?? 0; } }
    private bool ShowSplashPreview { get { TrackRevision(); return ViewModel?.ShowSplashPreview ?? false; } }
    private string SplashStyleValue { get { TrackRevision(); return ViewModel?.Appearance.SplashStyle ?? string.Empty; } }
    private string ThemeValue { get { TrackRevision(); return ViewModel?.Theme ?? string.Empty; } }
    private string AccentColorValue { get { TrackRevision(); return ViewModel?.AccentColor ?? string.Empty; } }

    private static IReadOnlyList<ArcSelectOption<int>> SplashStyleOptions =>
    [
        new(0, L("SetAppear_SplashClassic")),
        new(1, L("SetAppear_SplashTerminal")),
        new(2, L("SetAppear_SplashConstellation")),
        new(3, L("SetAppear_SplashPrompt")),
        new(4, L("SetAppear_SplashMascot")),
        new(5, L("SetAppear_SplashNone"))
    ];

    private int ColorSchemeIndex { get { TrackRevision(); return ViewModel?.ColorSchemeIndex ?? -1; } }
    private IReadOnlyList<ArcSelectOption<int>> ColorSchemeOptions
    {
        get
        {
            TrackRevision();
            string[] schemes = ViewModel?.AvailableColorSchemes ?? [];
            var options = new ArcSelectOption<int>[schemes.Length];
            for (int i = 0; i < schemes.Length; i++)
            {
                options[i] = new ArcSelectOption<int>(i, schemes[i]);
            }
            return options;
        }
    }

    private IReadOnlyList<ColorRgba> TerminalSchemeSwatchColors
    {
        get
        {
            TrackRevision();
            IReadOnlyList<string> hexes = ViewModel?.TerminalSchemeSwatches ?? [];
            var colors = new List<ColorRgba>(hexes.Count);
            for (int i = 0; i < hexes.Count; i++)
            {
                if (ColorHex.TryParseHex(hexes[i], out ColorRgba parsed))
                {
                    colors.Add(parsed);
                }
            }
            return colors;
        }
    }

    private ColorRgba TerminalForegroundColor
    {
        get { TrackRevision(); return ParseColorOrFallback(ViewModel?.Appearance.TerminalForeground, VelaUiHost.ThemeState.Tokens.Peek().TextPrimary); }
    }

    private ColorRgba TerminalBackgroundColor
    {
        get { TrackRevision(); return ParseColorOrFallback(ViewModel?.Appearance.TerminalBackground, VelaUiHost.ThemeState.Tokens.Peek().BgTerminal); }
    }

    private ColorRgba CursorColorValue
    {
        get { TrackRevision(); return ParseColorOrFallback(ViewModel?.Appearance.CursorColor, VelaUiHost.ThemeState.Tokens.Peek().Accent); }
    }

    private ColorRgba SelectionColorValue
    {
        get { TrackRevision(); return ParseColorOrFallback(ViewModel?.Appearance.SelectionColor, VelaUiHost.ThemeState.Tokens.Peek().AccentDim); }
    }

    internal IReadOnlyList<SwatchRow> AnsiNormalSwatches => BuildAnsiSwatches(ViewModel?.Appearance.AnsiNormal?.ToArray());
    internal IReadOnlyList<SwatchRow> AnsiBrightSwatches => BuildAnsiSwatches(ViewModel?.Appearance.AnsiBright?.ToArray());

    private SwatchRow[] BuildAnsiSwatches(string[]? source)
    {
        TrackRevision();
        if (source is null || source.Length == 0)
        {
            return [];
        }
        ColorRgba fallback = CurrentArcToken.SurfaceMuted;
        var rows = new SwatchRow[source.Length];
        for (int i = 0; i < source.Length; i++)
        {
            string hex = source[i] ?? string.Empty;
            rows[i] = new SwatchRow(i, hex, ParseColorOrFallback(hex, fallback), false);
        }
        return rows;
    }

    private void OnThemeIndexChanged(int value) { if (ViewModel is { } vm) vm.ThemeIndex = value; }
    private void HandleAccentFollowTheme() => ExecuteCommand(ViewModel?.SetAccentCommand, string.Empty);
    private void SelectAccentSwatch(string hex) => ExecuteCommand(ViewModel?.SetAccentCommand, hex);
    private void OnAccentPickerChanged(ColorRgba color) { if (ViewModel is { } vm) vm.AccentColor = ColorHex.ToHex(color); }
    private void OnBackgroundImageOpacityChanged(double value) { if (ViewModel is { } vm) vm.Appearance.BackgroundImageOpacity = (int)Math.Round(value); }
    private void OnContentBackgroundOpacityChanged(double value) { if (ViewModel is { } vm) vm.Appearance.ContentBackgroundOpacity = (int)Math.Round(value); }
    private void OnHardwareAccelerationChanged(bool value) { if (ViewModel is { } vm) vm.Appearance.HardwareAcceleration = value; }
    private void OnUiFontChanged(string value) { if (ViewModel is { } vm) vm.Appearance.UiFont = value; }
    private void OnUiFontSizeChanged(decimal value) { if (ViewModel is { } vm) vm.Appearance.UiFontSize = (int)value; }
    private void OnWindowOpacityChanged(double value) { if (ViewModel is { } vm) vm.Appearance.WindowOpacityPercent = (int)Math.Round(value); }
    private void OnSidebarPositionChanged(int value) { if (ViewModel is { } vm) vm.SidebarPositionIndex = value; }
    private void OnTabBarPositionChanged(int value) { if (ViewModel is { } vm) vm.TabBarPositionIndex = value; }
    private void OnMultiRowTabsChanged(bool value) { if (ViewModel is { } vm) vm.Appearance.MultiRowTabs = value; }
    private void OnWindowStateChanged(int value) { if (ViewModel is { } vm) vm.WindowStateIndex = value; }
    private void OnSplashStyleChanged(int value) { if (ViewModel is { } vm) vm.SplashStyleIndex = value; }
    private void OnColorSchemeChanged(int value) { if (ViewModel is { } vm) vm.ColorSchemeIndex = value; }
    private void OnTerminalForegroundChanged(ColorRgba color) { if (ViewModel is { } vm) vm.Appearance.TerminalForeground = ColorHex.ToHex(color); }
    private void OnTerminalBackgroundChanged(ColorRgba color) { if (ViewModel is { } vm) vm.Appearance.TerminalBackground = ColorHex.ToHex(color); }
    private void OnCursorColorChanged(ColorRgba color) { if (ViewModel is { } vm) vm.Appearance.CursorColor = ColorHex.ToHex(color); }
    private void OnSelectionColorChanged(ColorRgba color) { if (ViewModel is { } vm) vm.Appearance.SelectionColor = ColorHex.ToHex(color); }

    /// <summary>“浏览…”：选一张本地图片作为应用背景；写入 Appearance.BackgroundImagePath（触发即时预览与保存）。</summary>
    private void HandlePickBackgroundImage() => FireAndForget.Run(async () =>
    {
        if (ViewModel is not { } vm)
        {
            return;
        }
        IReadOnlyList<SelectedFileInfo> files = await VelaUiHost.FileDialogs.ShowOpenFileDialogAsync(new OpenFileDialogOptions
        {
            Title = Strings.Get("SetAppear_BackgroundImage"),
            AllowMultiple = false,
            InitialDirectory = StorageDefaults.PicturesDirectory(),
            Filters = [new FileDialogFilter("Images", ["png", "jpg", "jpeg", "bmp", "gif", "webp"])],
            OwnerWindowHandle = OwnerSession?.Window.NativeWindowHandle ?? 0
        });
        if (files.Count > 0 && !string.IsNullOrEmpty(files[0].Path))
        {
            vm.Appearance.BackgroundImagePath = files[0].Path;
        }
    });

    /// <summary>“清除”：移除背景图，恢复纯色主题背景。</summary>
    private void HandleClearBackgroundImage()
    {
        if (ViewModel is { } vm)
        {
            vm.Appearance.BackgroundImagePath = string.Empty;
        }
    }

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables) =>
        BeginPageBuild(ref ctx, ref disposables);

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables) =>
        CompletePageBuild(ref ctx, rootNode, ref disposables);

    /// <inheritdoc />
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
