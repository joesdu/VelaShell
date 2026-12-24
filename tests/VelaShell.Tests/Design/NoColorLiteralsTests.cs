using System.Text.RegularExpressions;

namespace VelaShell.Tests.Design;

/// <summary>
/// 守门:WowUI 视图模板(<c>.wowui</c>)与视图/配色 C# 代码里不许再写死十六进制颜色字面量。
/// </summary>
/// <remarks>
/// <para>
/// DESIGN.md §2.0 定的规则是"全部语义令牌由种子色派生"。写死色值有两个后果:
/// 一是切到亮色主题(Alucard / GitHub Light / Rosé Pine Dawn / Sakura)后那一处整体失配;
/// 二是它绕过了 <c>UiThemeCatalogTests</c> 与 <c>ThemeTokenApplierTests</c> 的 WCAG AA 对比度尺子。
/// </para>
/// <para>
/// 扫描 <c>src/VelaShell/Views</c> 下全部 <c>.wowui</c> 与 <c>.cs</c> 文件中的裸 <c>#RRGGBB(AA)</c>,
/// 剥掉注释并排掉白名单占位提示(如 <c>Placeholder="#RRGGBB"</c>)与显式允许的主题/调色板定义。
/// </para>
/// </remarks>
[TestClass]
[TestCategory("Design")]
public sealed partial class NoColorLiteralsTests
{
    /// <summary>裸的十六进制色值:#RRGGBB 六位或带 alpha 八位。</summary>
    [GeneratedRegex(@"#[0-9A-Fa-f]{6}(?:[0-9A-Fa-f]{2})?\b")]
    private static partial Regex ColorLiteral { get; }

    /// <summary>XML/HTML 注释与 CSS/C# 块注释(设计说明里引用色号是正当的,不该被判违规)。</summary>
    [GeneratedRegex(@"<!--.*?-->|/\*.*?\*/", RegexOptions.Singleline)]
    private static partial Regex BlockComment { get; }

    /// <summary>
    /// 允许保留字面量的视图文件(如有品牌固定色等豁免时在此登记并写明理由)。
    /// </summary>
    private static readonly (string File, string Reason)[] AllowedFiles = [];

    /// <summary>
    /// 允许保留字面量的属性/占位提示:值长得像颜色,但根本不是实际用色。
    /// </summary>
    private static readonly string[] AllowedAttributes =
    [
        "Placeholder",
        "PlaceholderText"
    ];

    [TestMethod]
    public void ViewsContainNoColorLiterals()
    {
        string viewsRoot = Path.Combine(RepoRoot(), "src", "VelaShell", "Views");
        List<string> offenders = [];
        int scannedWowUi = 0;
        int scannedCs = 0;

        foreach (string file in Directory.EnumerateFiles(viewsRoot, "*.wowui", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(viewsRoot, file).Replace('\\', '/');
            if (AllowedFiles.Any(entry => string.Equals(entry.File, relative, StringComparison.Ordinal)))
            {
                continue;
            }
            scannedWowUi++;
            string content = BlockComment.Replace(File.ReadAllText(file), "");
            ScanLines(relative, content, offenders, stripLineComments: false);
        }

        foreach (string file in Directory.EnumerateFiles(viewsRoot, "*.cs", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(viewsRoot, file).Replace('\\', '/');
            if (AllowedFiles.Any(entry => string.Equals(entry.File, relative, StringComparison.Ordinal)))
            {
                continue;
            }
            scannedCs++;
            string content = BlockComment.Replace(File.ReadAllText(file), "");
            ScanLines(relative, content, offenders, stripLineComments: true);
        }

        Assert.IsGreaterThanOrEqualTo(50, scannedWowUi, $"只扫到 {scannedWowUi} 个 .wowui 视图文件,扫描路径可能失效。");
        Assert.IsGreaterThanOrEqualTo(50, scannedCs, $"只扫到 {scannedCs} 个视图 C# 文件,扫描路径可能失效。");
        Assert.IsEmpty(
            offenders,
            "Views 下不允许出现颜色字面量,请改用 ArcGlobalToken({token.*}) 或 VelaThemeTokens / ThemeBrushes:"
            + $"{Environment.NewLine}{string.Join(Environment.NewLine, offenders)}");
    }

    [TestMethod]
    public void ColorServicesContainNoColorLiterals()
    {
        // C# 侧配色服务一律走 ThemeBrushes.Resolve 取令牌;兜底色集中在类型顶部 Fallback 表里。
        string servicesRoot = Path.Combine(RepoRoot(), "src", "VelaShell", "Services");
        string[] files =
        [
            Path.Combine(servicesRoot, "SyncInputChannels.cs"),
            Path.Combine(servicesRoot, "ConnectionAccent.cs")
        ];

        List<string> offenders = [];
        foreach (string file in files)
        {
            Assert.IsTrue(File.Exists(file), $"配色服务文件不存在:{file}");
            string[] lines = File.ReadAllLines(file);
            for (int i = 0; i < lines.Length; i++)
            {
                string code = StripLineComment(lines[i]);
                if (code.Contains("ThemeBrushes.Resolve", StringComparison.Ordinal))
                {
                    continue;
                }
                if (ColorLiteral.IsMatch(code))
                {
                    offenders.Add($"{Path.GetFileName(file)}:{i + 1}  {lines[i].Trim()}");
                }
            }
        }

        Assert.IsEmpty(
            offenders,
            "配色服务里不允许写死十六进制色值,请改为 ThemeBrushes.Resolve(令牌名, 兜底色):"
            + $"{Environment.NewLine}{string.Join(Environment.NewLine, offenders)}");
    }

    [TestMethod]
    public void EveryAllowedFileStillExists()
    {
        string viewsRoot = Path.Combine(RepoRoot(), "src", "VelaShell", "Views");
        foreach ((string file, string reason) in AllowedFiles)
        {
            Assert.IsTrue(
                File.Exists(Path.Combine(viewsRoot, file.Replace('/', Path.DirectorySeparatorChar))),
                $"白名单条目 {file} 已不存在({reason}),请从 AllowedFiles 里移除。");
        }
    }

    private static void ScanLines(string relative, string content, List<string> offenders, bool stripLineComments)
    {
        string[] lines = content.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            string line = stripLineComments ? StripLineComment(lines[i]) : lines[i];
            if (!ColorLiteral.IsMatch(line) || IsAllowedAttribute(line))
            {
                continue;
            }
            offenders.Add($"{relative}:{i + 1}  {lines[i].Trim()}");
        }
    }

    private static string StripLineComment(string line)
    {
        string trimmed = line.TrimStart();
        if (trimmed.StartsWith("//", StringComparison.Ordinal) || trimmed.StartsWith('*'))
        {
            return "";
        }
        bool inString = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (inString)
            {
                if (c == '\\')
                {
                    i++;
                }
                else if (c == '"')
                {
                    inString = false;
                }
            }
            else if (c == '"')
            {
                inString = true;
            }
            else if (c == '/' && i + 1 < line.Length && line[i + 1] == '/')
            {
                return line[..i];
            }
        }
        return line;
    }

    private static bool IsAllowedAttribute(string line) =>
        AllowedAttributes.Any(attribute => line.Contains(attribute + "=\"#", StringComparison.Ordinal));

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
