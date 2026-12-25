using VelaShell.Plugin.Ai.Ui;
using UiSyntaxHighlighter = VelaShell.Plugin.Ai.Ui.SyntaxHighlighter;
using WowUI.ArcDesign;
using WowUI.LiveMarkdown;
using WowUI.Style;

namespace VelaShell.Plugin.Ai.Tests;

/// <summary>
/// Verification tests for <see cref="ChatProse"/> streaming rendering and <see cref="VelaShell.Plugin.Ai.Ui.SyntaxHighlighter"/> tokenization.
/// </summary>
[TestClass]
[TestCategory("Plugins")]
public sealed class MarkdownAndSyntaxTests
{
    [TestMethod]
    public void ChatProse_UsesLiveMarkdownForStreamingRichContent() => WowUiHeadlessHost.Run(host =>
    {
        int baseline = host.Arena.ActiveCount;
        var prose = new ChatProse
        {
            Content = "Inline **bold** *italic* `code` [link](https://example.com)\nsoft line  \nhard line",
            Streaming = true
        };
        host.Mount(prose);

        MarkdownRenderer renderer = prose.Renderer;
        MarkdownParagraph paragraph = Assert.IsInstanceOfType<MarkdownParagraph>(renderer.Document.Blocks.Single());
        Assert.IsTrue(paragraph.Inlines.OfType<MarkdownStrong>().Any());
        Assert.IsTrue(paragraph.Inlines.OfType<MarkdownEmphasis>().Any());
        Assert.IsTrue(paragraph.Inlines.OfType<MarkdownCodeSpan>().Any());
        Assert.IsTrue(paragraph.Inlines.OfType<MarkdownLink>().Any(link => link.Destination == "https://example.com"));
        Assert.IsTrue(paragraph.Inlines.OfType<MarkdownLineBreak>().Any(lineBreak => lineBreak.IsHard));

        prose.Content += "\n\n| Name | Count |\n| --- | ---: |\n| item | 2 |";
        prose.OnParametersUpdated();
        host.Pump();
        Assert.IsInstanceOfType<MarkdownTable>(renderer.Document.Blocks[1]);
        Assert.IsGreaterThanOrEqualTo(1, renderer.Parser.ReusedPrefixBlockCount);

        prose.Content += "\n\n```csharp\nvar x = 42;\n";
        prose.OnParametersUpdated();
        host.Pump();
        MarkdownCodeBlock partialCode = Assert.IsInstanceOfType<MarkdownCodeBlock>(renderer.Document.Blocks[2]);
        Assert.AreEqual("csharp", partialCode.Language);
        Assert.Contains("var x = 42;", partialCode.Code);

        prose.Content += "```";
        prose.Streaming = false;
        prose.OnParametersUpdated();
        host.Pump();
        Assert.AreEqual(CodeBlockThemeName.DarkPlus, renderer.CodeBlockColorTheme);

        ResolvedTheme light = ArcThemeConfig.LightDefault.Resolve();
        prose.ApplyTheme(host.Arena, in light, new StyleSheetCache());
        host.Pump();
        Assert.AreEqual(CodeBlockThemeName.LightPlus, renderer.CodeBlockColorTheme);
        host.UnmountAndAssertZeroLeaks(prose, baseline);
    });

    [TestMethod]
    public void SyntaxHighlighter_CSharpIsHighlightedAndUnknownStaysPlain()
    {
        IReadOnlyList<HighlightSpan>[]? lines = UiSyntaxHighlighter.HighlightLines(["public class A { int x = 1; }"], "src/A.cs", isDark: true);
        Assert.IsNotNull(lines);
        Assert.IsNotEmpty(lines![0]);
        Assert.AreEqual(0, lines[0][0].Start);

        Assert.IsNull(UiSyntaxHighlighter.HighlightLines(["whatever"], "notes.unknownext", isDark: true));
        Assert.IsNull(UiSyntaxHighlighter.HighlightLines(["x"], "Makefile-without-extension", isDark: true));
    }

    [TestMethod]
    public void SyntaxHighlighter_DarkAndLightThemesResolveDistinctTokenColors()
    {
        ColorRgba dark = UiSyntaxHighlighter.ColorFor(ArcSyntaxTokenKind.Keyword, isDark: true);
        ColorRgba light = UiSyntaxHighlighter.ColorFor(ArcSyntaxTokenKind.Keyword, isDark: false);
        Assert.AreNotEqual(dark, light);
    }

    [TestMethod]
    public void SyntaxHighlighter_SkipsOverLimitInputs()
    {
        string longLine = "var x = \"" + new string('a', UiSyntaxHighlighter.MaxLineLength + 10) + "\";";
        IReadOnlyList<HighlightSpan>[]? lines = UiSyntaxHighlighter.HighlightLines([longLine, "int y = 2;"], "a.cs", isDark: true);
        Assert.IsNotNull(lines);
        Assert.IsEmpty(lines![0]);
        Assert.IsNotEmpty(lines[1]);

        string[] many = [.. Enumerable.Repeat("int x;", UiSyntaxHighlighter.MaxLines + 1)];
        Assert.IsNull(UiSyntaxHighlighter.HighlightLines(many, "a.cs", isDark: true));
    }
}
