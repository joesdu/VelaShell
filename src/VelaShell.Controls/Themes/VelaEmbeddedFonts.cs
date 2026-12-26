using System.Collections.ObjectModel;
using System.Reflection;
using WowUI.Rendering.Abstractions;

namespace VelaShell.Controls.Themes;

/// <summary>
/// 内置静态字体资源(Cascadia Mono Regular / Bold / Italic / BoldItalic)的注册辅助类。
/// 供宿主在启动阶段写入 <c>WowUIDesktopOptions.Fonts</c>,确保三平台渲染一致且不依赖系统安装。
/// </summary>
public static class VelaEmbeddedFonts
{
    /// <summary>内置等宽字体的注册家族名。</summary>
    public const string CascadiaMonoFamily = "Cascadia Mono";

    /// <summary>默认比例界面字体回退栈(见 DESIGN.md §3)。</summary>
    public const string DefaultUiFontStack = "Inter, Segoe UI, Microsoft YaHei, sans-serif";

    /// <summary>默认等宽界面字体回退栈(见 DESIGN.md §3)。</summary>
    public const string DefaultUiMonoFontStack = "Cascadia Mono, JetBrains Mono, Consolas, monospace";

    private const string ResourcePrefix = "VelaShell.Controls.Assets.Fonts.";

    private static readonly (string FileName, int Weight, TextFontStyle Style)[] EmbeddedFaces =
    [
        ("CascadiaMono-Regular.ttf", 400, TextFontStyle.Normal),
        ("CascadiaMono-Bold.ttf", 700, TextFontStyle.Normal),
        ("CascadiaMono-Italic.ttf", 400, TextFontStyle.Italic),
        ("CascadiaMono-BoldItalic.ttf", 700, TextFontStyle.Italic),
    ];

    private static readonly Lazy<ReadOnlyCollection<FontRegistration>> s_registrations = new(LoadRegistrations);

    /// <summary>全部内置字体注册条目(已缓存,只读)。</summary>
    public static IReadOnlyList<FontRegistration> Registrations => s_registrations.Value;

    /// <summary>
    /// 返回内置 Cascadia Mono 四套静态字重/斜体的 <see cref="FontRegistration" /> 列表,
    /// 可直接传给 <see cref="FontRegistryOptions.CustomFonts" />。
    /// </summary>
    public static IReadOnlyList<FontRegistration> GetRegistrations() => s_registrations.Value;

    /// <summary>
    /// 构造包含内置 Cascadia Mono 字体的 <see cref="FontRegistryOptions" />,
    /// 供宿主写入 <c>WowUIDesktopOptions.Fonts</c>。
    /// </summary>
    /// <param name="includeSystemDefaultFonts">是否保留平台默认系统字体(CJK/Emoji 回退依赖)。</param>
    /// <param name="lazyLoadCjkFonts">是否按需延迟装载大体积系统 CJK 字体。</param>
    /// <param name="lazyLoadEmojiFonts">是否按需延迟装载系统彩色 Emoji 字体。</param>
    /// <returns>配置好的字体注册选项。</returns>
    public static FontRegistryOptions CreateFontRegistryOptions(
        bool includeSystemDefaultFonts = true,
        bool lazyLoadCjkFonts = true,
        bool lazyLoadEmojiFonts = true) =>
        new()
        {
            IncludeSystemDefaultFonts = includeSystemDefaultFonts,
            LazyLoadCjkFonts = lazyLoadCjkFonts,
            LazyLoadEmojiFonts = lazyLoadEmojiFonts,
            CustomFonts = GetRegistrations(),
        };

    private static ReadOnlyCollection<FontRegistration> LoadRegistrations()
    {
        Assembly assembly = typeof(VelaEmbeddedFonts).Assembly;
        var registrations = new FontRegistration[EmbeddedFaces.Length];
        for (int i = 0; i < EmbeddedFaces.Length; i++)
        {
            (string fileName, int weight, TextFontStyle style) = EmbeddedFaces[i];
            string resourceName = ResourcePrefix + fileName;
            using Stream stream = assembly.GetManifestResourceStream(resourceName)
                ?? throw new InvalidOperationException(
                    $"Embedded font resource '{resourceName}' was not found in assembly '{assembly.GetName().Name}'.");
            using var ms = new MemoryStream(stream.CanSeek ? (int)stream.Length : 0);
            stream.CopyTo(ms);
            byte[] bytes = ms.ToArray();
            registrations[i] = new FontRegistration(
                FamilyAlias: CascadiaMonoFamily,
                FilePath: null,
                FontData: bytes,
                LazyLoad: false,
                ScriptCoverage: FontScriptCoverage.Monospace | FontScriptCoverage.Latin,
                Weight: weight,
                Style: style);
        }
        return Array.AsReadOnly(registrations);
    }
}
