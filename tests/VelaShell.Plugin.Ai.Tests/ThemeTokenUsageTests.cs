using System.Text.RegularExpressions;

namespace VelaShell.Plugin.Ai.Tests;

/// <summary>
/// Enforces WowUI + ArcDesign theming hygiene for the AI plugin:
/// every <c>.wowui</c> component uses <c>ArcGlobalToken</c> (no raw hex color literals),
/// and zero legacy <c>.axaml</c> files remain.
/// </summary>
[TestClass]
[TestCategory("Plugins")]
public sealed partial class ThemeTokenUsageTests
{
    [GeneratedRegex(@"#[0-9A-Fa-f]{3,8}\b")]
    private static partial Regex HexColorLiteral { get; }

    [GeneratedRegex(@"font-size\s*:\s*\d+(?:\.\d+)?px\b", RegexOptions.IgnoreCase)]
    private static partial Regex HardcodedPixelFontSize { get; }

    private static DirectoryInfo RepositoryRoot()
    {
        for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "VelaShell.slnx")))
            {
                return dir;
            }
        }
        throw new InvalidOperationException($"Could not find VelaShell.slnx above '{AppContext.BaseDirectory}'.");
    }

    [TestMethod]
    public void AllPluginWowUiComponents_UseArcGlobalTokenWithoutRawHexLiterals()
    {
        string uiDir = Path.Combine(RepositoryRoot().FullName, "plugins", "VelaShell.Plugin.Ai", "Ui");
        string[] wowuiFiles = Directory.GetFiles(uiDir, "*.wowui", SearchOption.AllDirectories);
        Assert.IsGreaterThanOrEqualTo(10, wowuiFiles.Length, "Expected all migrated plugin views as .wowui components.");

        foreach (string file in wowuiFiles)
        {
            string text = File.ReadAllText(file);
            Assert.Contains("token=\"ArcGlobalToken\"", text, $"{Path.GetFileName(file)} must bind ArcGlobalToken.");
            int styleIdx = text.IndexOf("<style", StringComparison.Ordinal);
            if (styleIdx >= 0)
            {
                string styleBlock = text[styleIdx..];
                Assert.IsFalse(HexColorLiteral.IsMatch(styleBlock),
                    $"{Path.GetFileName(file)} must not hardcode hex color literals in <style>; use {{token.*}}.");
                Assert.IsFalse(HardcodedPixelFontSize.IsMatch(styleBlock),
                    $"{Path.GetFileName(file)} must not hardcode pixel font-size in <style>; use {{token.Type*}} so UI font scaling follows the host.");
            }
        }
    }

    [TestMethod]
    public void PluginAndTests_ContainZeroLegacyAxamlFiles()
    {
        DirectoryInfo root = RepositoryRoot();
        string pluginDir = Path.Combine(root.FullName, "plugins", "VelaShell.Plugin.Ai");
        string testsDir = Path.Combine(root.FullName, "tests", "VelaShell.Plugin.Ai.Tests");

        foreach (string dir in new[] { pluginDir, testsDir })
        {
            string[] axaml = [.. Directory.EnumerateFiles(dir, "*.axaml", SearchOption.AllDirectories)
                .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                         && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))];
            Assert.IsEmpty(axaml, "Legacy .axaml files must be removed: " + string.Join(", ", axaml));
        }
    }
}
