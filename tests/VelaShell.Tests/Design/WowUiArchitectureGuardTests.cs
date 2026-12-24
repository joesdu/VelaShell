using System.Text.RegularExpressions;

namespace VelaShell.Tests.Design;

/// <summary>
/// WowUI + ArcDesign 架构守门测试:
/// 防止已彻底拆除的 Avalonia / SkiaSharp / .axaml 残留回流到 <c>src/</c> 与 <c>plugins/</c>。
/// </summary>
[TestClass]
[TestCategory("Design")]
public sealed partial class WowUiArchitectureGuardTests
{
    [GeneratedRegex(@"^\s*using\s+(?:global::)?Avalonia\b", RegexOptions.Multiline)]
    private static partial Regex UsingAvalonia { get; }

    [GeneratedRegex(@"^\s*using\s+(?:global::)?SkiaSharp\b", RegexOptions.Multiline)]
    private static partial Regex UsingSkiaSharp { get; }

    [GeneratedRegex(@"<PackageReference\s+[^>]*Include=""(?:Avalonia|SkiaSharp)[^""]*""", RegexOptions.IgnoreCase)]
    private static partial Regex LegacyPackageReference { get; }

    [GeneratedRegex(@"\{DynamicResource\s+[^}]+\}")]
    private static partial Regex LegacyDynamicResource { get; }

    [TestMethod]
    public void SrcAndPlugins_ContainZeroAxamlFiles()
    {
        List<string> leftover = [];
        foreach (string area in ProductionAreas())
        {
            foreach (string file in Directory.EnumerateFiles(area, "*.axaml", SearchOption.AllDirectories))
            {
                if (!IsBuildOutput(file))
                {
                    leftover.Add(Path.GetRelativePath(RepoRoot(), file).Replace('\\', '/'));
                }
            }
        }

        Assert.IsEmpty(
            leftover,
            "src/ 与 plugins/ 下不允许残留 .axaml 文件:"
            + Environment.NewLine + string.Join(Environment.NewLine, leftover));
    }

    [TestMethod]
    public void SrcAndPlugins_ContainZeroAvaloniaOrSkiaSharpUsings()
    {
        List<string> offenders = [];
        int scanned = 0;

        foreach (string area in ProductionAreas())
        {
            foreach (string file in Directory.EnumerateFiles(area, "*.cs", SearchOption.AllDirectories))
            {
                if (IsBuildOutput(file))
                {
                    continue;
                }
                scanned++;
                string text = File.ReadAllText(file);
                string rel = Path.GetRelativePath(RepoRoot(), file).Replace('\\', '/');
                if (UsingAvalonia.IsMatch(text))
                {
                    offenders.Add($"{rel}: using Avalonia");
                }
                if (UsingSkiaSharp.IsMatch(text))
                {
                    offenders.Add($"{rel}: using SkiaSharp");
                }
            }
        }

        Assert.IsGreaterThanOrEqualTo(300, scanned, $"只扫到 {scanned} 个生产 C# 源文件,扫描路径可能失效。");
        Assert.IsEmpty(
            offenders,
            "src/ 与 plugins/ 下不允许残留 Avalonia 或 SkiaSharp 引用:"
            + Environment.NewLine + string.Join(Environment.NewLine, offenders));
    }

    [TestMethod]
    public void SrcAndPlugins_ProjectsContainZeroAvaloniaOrSkiaSharpPackages()
    {
        List<string> offenders = [];
        int scanned = 0;

        foreach (string area in ProductionAreas())
        {
            foreach (string file in Directory.EnumerateFiles(area, "*.csproj", SearchOption.AllDirectories))
            {
                if (IsBuildOutput(file))
                {
                    continue;
                }
                scanned++;
                string text = File.ReadAllText(file);
                foreach (Match match in LegacyPackageReference.Matches(text))
                {
                    offenders.Add($"{Path.GetRelativePath(RepoRoot(), file).Replace('\\', '/')}: {match.Value}");
                }
            }
        }

        Assert.IsGreaterThanOrEqualTo(5, scanned, $"只扫到 {scanned} 个生产项目文件,扫描路径可能失效。");
        Assert.IsEmpty(
            offenders,
            "src/ 与 plugins/ 的 .csproj 不允许继续引用 Avalonia 或 SkiaSharp NuGet 包:"
            + Environment.NewLine + string.Join(Environment.NewLine, offenders));
    }

    [TestMethod]
    public void WowUiViews_UseWowUiTemplatesWithoutLegacyDynamicResourceSyntax()
    {
        string viewsRoot = Path.Combine(RepoRoot(), "src", "VelaShell", "Views");
        List<string> offenders = [];
        int scanned = 0;

        foreach (string file in Directory.EnumerateFiles(viewsRoot, "*.wowui", SearchOption.AllDirectories))
        {
            if (IsBuildOutput(file))
            {
                continue;
            }
            scanned++;
            string text = File.ReadAllText(file);
            foreach (Match match in LegacyDynamicResource.Matches(text))
            {
                offenders.Add($"{Path.GetRelativePath(viewsRoot, file).Replace('\\', '/')}: {match.Value}");
            }
        }

        Assert.IsGreaterThanOrEqualTo(50, scanned, $"只扫到 {scanned} 个 .wowui 视图文件,远低于预期。");
        Assert.IsEmpty(
            offenders,
            ".wowui 模板中不应出现旧 Avalonia {DynamicResource ...} 写法:"
            + Environment.NewLine + string.Join(Environment.NewLine, offenders));
    }

    private static IEnumerable<string> ProductionAreas()
    {
        string root = RepoRoot();
        foreach (string name in (string[])["src", "plugins"])
        {
            string dir = Path.Combine(root, name);
            if (Directory.Exists(dir))
            {
                yield return dir;
            }
        }
    }

    private static bool IsBuildOutput(string path) =>
        path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
        || path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase);

    private static string RepoRoot()
    {
        for (string? dir = AppContext.BaseDirectory; dir is not null; dir = Directory.GetParent(dir)?.FullName)
        {
            if (File.Exists(Path.Combine(dir, "VelaShell.slnx")))
            {
                return dir;
            }
        }
        throw new InvalidOperationException("未能从测试输出目录向上定位到仓库根目录(找不到 VelaShell.slnx)。");
    }
}
