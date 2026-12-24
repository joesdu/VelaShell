using VelaShell.Plugin.Ai.Ui;
using WowUI.ArcDesign;
using WowUI.Style;

namespace VelaShell.Plugin.Ai.Tests;

/// <summary>
/// Verification tests for <see cref="ArcMarkdown"/> streaming rendering and <see cref="SyntaxHighlighter"/> tokenization.
/// </summary>
[TestClass]
[TestCategory("Plugins")]
public sealed class MarkdownAndSyntaxTests
{
    [TestMethod]
    public void ArcMarkdown_ParsesStreamingContentAndSwitchesThemesCleanly() => WowUiHeadlessHost.Run(host =>
    {
        int baseline = host.Arena.ActiveCount;
        var md = new ArcMarkdown { Content = "# Title\n\nParagraph with `code`.", Streaming = true };
        host.Mount(md);
        Assert.IsGreaterThanOrEqualTo(2, md.Blocks.Count);

        md.Content += "\n\n```csharp\nvar x = 42;\n```";
        host.VerifyThemesAndLayout(md);
        Assert.IsGreaterThanOrEqualTo(3, md.Blocks.Count);

        host.UnmountAndAssertZeroLeaks(md, baseline);
    });

    [TestMethod]
    public void SyntaxHighlighter_CSharpIsHighlightedAndUnknownStaysPlain()
    {
        IReadOnlyList<HighlightSpan>[]? lines = SyntaxHighlighter.HighlightLines(["public class A { int x = 1; }"], "src/A.cs", isDark: true);
        Assert.IsNotNull(lines);
        Assert.IsNotEmpty(lines![0]);
        Assert.AreEqual(0, lines[0][0].Start);

        Assert.IsNull(SyntaxHighlighter.HighlightLines(["whatever"], "notes.unknownext", isDark: true));
        Assert.IsNull(SyntaxHighlighter.HighlightLines(["x"], "Makefile-without-extension", isDark: true));
    }

    [TestMethod]
    public void SyntaxHighlighter_DarkAndLightThemesResolveDistinctTokenColors()
    {
        ColorRgba dark = SyntaxHighlighter.ColorFor(ArcSyntaxTokenKind.Keyword, isDark: true);
        ColorRgba light = SyntaxHighlighter.ColorFor(ArcSyntaxTokenKind.Keyword, isDark: false);
        Assert.AreNotEqual(dark, light);
    }

    [TestMethod]
    public void SyntaxHighlighter_SkipsOverLimitInputs()
    {
        string longLine = "var x = \"" + new string('a', SyntaxHighlighter.MaxLineLength + 10) + "\";";
        IReadOnlyList<HighlightSpan>[]? lines = SyntaxHighlighter.HighlightLines([longLine, "int y = 2;"], "a.cs", isDark: true);
        Assert.IsNotNull(lines);
        Assert.IsEmpty(lines![0]);
        Assert.IsNotEmpty(lines[1]);

        string[] many = [.. Enumerable.Repeat("int x;", SyntaxHighlighter.MaxLines + 1)];
        Assert.IsNull(SyntaxHighlighter.HighlightLines(many, "a.cs", isDark: true));
    }
}
