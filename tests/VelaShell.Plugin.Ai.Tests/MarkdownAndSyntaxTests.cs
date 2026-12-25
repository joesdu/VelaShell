using VelaShell.Plugin.Ai.Ui;
using UiSyntaxHighlighter = VelaShell.Plugin.Ai.Ui.SyntaxHighlighter;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.LiveMarkdown;
using WowUI.Rendering.Abstractions;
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
    public void ChatProse_PreservesCodeCardListBulletsInlineHighlightAndNoOverlapAcrossResolveTree() => WowUiHeadlessHost.Run(host =>
    {
        int baseline = host.Arena.ActiveCount;
        string? copiedCode = null;
        string sample = """
            `203/EXEC` 的原因已经确定：systemd 当前仍在直接执行 `mysqld_safe`，而它是一个 shell 脚本；手工用 `/bin/sh /opt/polardbx_engine/bin/mysqld_safe ...` 可以正常启动，说明 PolarDB-X 本身和配置文件没有问题。我要把 unit 改成显式通过 `/bin/sh -c` 启动，然后 `daemon-reload`、重启并验证端口。

            原因：`/opt/polardbx_engine/bin/mysqld_safe` 是一个 Shell 脚本，systemd 直接执行时返回 `203/EXEC`。

            ```ini
            ExecStart=/bin/sh -c 'exec mysqld_safe'
            ExecStop=/bin/sh -c 'exec mysqladmin shutdown'
            ```

            > 引用提示 `TMOUT=180`

            - PolarDB-X 版本正常：`8.0.42-X-Cluster-8.4.21-20260830`
            - `4886` 正常监听
            - `SHOW DATABASES` 已看到 `dldb`、`hisdb`
            """;

        var prose = new ChatProse
        {
            Content = sample,
            Streaming = false,
            OnCopyCode = text => copiedCode = text
        };
        host.Mount(prose, 420, 900);
        host.Pump(420, 900);

        // Simulate global stylesheet registration + full StyleResolver.ResolveTree (which previously wiped LiveMarkdown!)
        var globalSheet = new StyleSheetBuilder(scopeId: 0);
        globalSheet.Rule(".dummy-global-rule").Padding(2f);
        ResolvedStyleSheet sheet = globalSheet.Build();
        StyleResolver.AddGlobalStyleSheet(host.Arena, sheet);
        try
        {
            StyleResolver.ResolveTree(host.Arena, host.Root);
            host.Pump(420, 900);

            ArcGlobalToken expectedToken = ArcThemeConfig.DarkCompact.ResolveArcToken();
            Assert.AreEqual(expectedToken.Accent, prose.Renderer.Theme.InlineCodeForeground,
                "Inline code foreground must use theme Accent highlight instead of plain white.");

            // Verify inline code TextSpanRun actually carries Accent highlight color and background pill
            MarkdownTextBlock firstParagraph = prose.Renderer.EnumerateTextBlocks().First();
            TextParagraphStyle? ts = host.Session.Pipeline.GetNodeTextStyle(firstParagraph.NodeId);
            Assert.IsNotNull(ts?.Spans);
            Assert.IsTrue(ts!.Spans!.Any(s => s.BackgroundRgba != 0u && s.ColorRgba == expectedToken.Accent.Packed),
                "Inline code spans must be highlighted with theme Accent foreground and pill background.");

            // Verify consecutive top-level blocks have positive vertical gap and NEVER overlap
            NodeId doc = prose.Renderer.RootNode;
            List<LayoutRect> blockBoxes = [];
            for (NodeId c = host.Arena.GetTopology(doc).FirstChild; !c.IsNone; c = host.Arena.GetTopology(c).NextSibling)
            {
                blockBoxes.Add(host.Arena.GetBoxModel(c).BorderBox);
            }
            Assert.IsGreaterThanOrEqualTo(5, blockBoxes.Count);
            for (int i = 1; i < blockBoxes.Count; i++)
            {
                float gap = blockBoxes[i].Y - (blockBoxes[i - 1].Y + blockBoxes[i - 1].Height);
                Assert.IsGreaterThanOrEqualTo(6f, gap,
                    $"Markdown block {i} overlapped or collapsed against block {i - 1} (gap={gap:0.##}).");
            }

            // Verify code block card retains border, rounded corners, and horizontal header (language left, Copy right)
            NodeId codeBlock = FindByClass(host.Arena, doc, "md-codeblock");
            Assert.IsFalse(codeBlock.IsNone);
            Assert.AreEqual(1f, host.Arena.GetLayoutSpec(codeBlock).Border.Top, 0.1f, "Code block must retain 1px border after ResolveTree.");
            Assert.IsGreaterThan(0f, host.Arena.GetVisualStyle(codeBlock).BorderRadius, "Code block must retain rounded corners.");
            NodeId codeHeader = FindByClass(host.Arena, codeBlock, "md-codeblock-header");
            Assert.IsTrue(host.Arena.GetLayoutSpec(codeHeader).IsFlexRow, "Code block header must stay horizontal.");
            NodeId langNode = host.Arena.GetTopology(codeHeader).FirstChild;
            NodeId copyBtn = host.Arena.GetTopology(langNode).NextSibling;
            LayoutRect langBox = host.Arena.GetBoxModel(langNode).BorderBox;
            LayoutRect copyBox = host.Arena.GetBoxModel(copyBtn).BorderBox;
            Assert.IsGreaterThan(langBox.X + langBox.Width, copyBox.X, "Copy button must sit to the right of language label.");
            Assert.IsLessThan(8f, MathF.Abs(langBox.Y - copyBox.Y), "Language label and Copy button must share the same row.");

            // Verify Copy button triggers OnCopyCode callback
            host.Arena.DispatchEvent(new RoutedEvent(EventKind.Click, copyBtn));
            host.Pump(420, 900);
            Assert.IsNotNull(copiedCode);
            Assert.Contains("mysqld_safe", copiedCode);

            // Verify unordered list renders a clearly visible circular bullet centered on line 1 to the left of text
            NodeId listItem = FindByClass(host.Arena, doc, "md-list-item");
            Assert.IsFalse(listItem.IsNone);
            Assert.IsTrue(host.Arena.GetLayoutSpec(listItem).IsFlexRow, "List item must stay horizontal after ResolveTree.");
            NodeId bulletNode = host.Arena.GetTopology(listItem).FirstChild;
            NodeId itemContent = host.Arena.GetTopology(bulletNode).NextSibling;
            LayoutRect bulletBox = host.Arena.GetBoxModel(bulletNode).BorderBox;
            LayoutRect contentBox = host.Arena.GetBoxModel(itemContent).BorderBox;
            Assert.IsGreaterThanOrEqualTo(5f, bulletBox.Width, "Bullet dot must be clearly visible (>= 5px).");
            Assert.AreEqual(bulletBox.Width, bulletBox.Height, 0.5f, "Bullet dot must be circular.");
            Assert.IsGreaterThanOrEqualTo(bulletBox.X + bulletBox.Width, contentBox.X, "List content must sit to the right of bullet.");
            float bulletCenterY = bulletBox.Y + (bulletBox.Height * 0.5f);
            float firstLineCenterY = contentBox.Y + (expectedToken.TypeBase * 1.45f * 0.5f);
            Assert.IsLessThan(2f, MathF.Abs(bulletCenterY - firstLineCenterY),
                $"List bullet center ({bulletCenterY:0.##}) must align vertically with first line center ({firstLineCenterY:0.##}).");

            // Verify blockquote retains horizontal layout and visible left accent bar
            NodeId quote = FindByClass(host.Arena, doc, "md-blockquote");
            Assert.IsFalse(quote.IsNone);
            Assert.IsTrue(host.Arena.GetLayoutSpec(quote).IsFlexRow);
            NodeId quoteBar = host.Arena.GetTopology(quote).FirstChild;
            LayoutRect barBox = host.Arena.GetBoxModel(quoteBar).BorderBox;
            Assert.IsGreaterThanOrEqualTo(2f, barBox.Width);
            Assert.IsGreaterThan(10f, barBox.Height, "Blockquote left accent bar must not collapse to 0 height.");

            // Verify dark <-> light theme switch preserves all layouts
            host.VerifyThemesAndLayout(prose);
            Assert.IsTrue(host.Arena.GetLayoutSpec(listItem).IsFlexRow);
            Assert.IsTrue(host.Arena.GetLayoutSpec(codeHeader).IsFlexRow);
        }
        finally
        {
            StyleResolver.RemoveGlobalStyleSheet(host.Arena, sheet);
        }

        host.UnmountAndAssertZeroLeaks(prose, baseline);
    }, 420, 900);

    [TestMethod]
    public void ChatProse_LongMultiLineInlineCodeParagraphsNeverOverlapNextBlock() => WowUiHeadlessHost.Run(host =>
    {
        int baseline = host.Arena.ActiveCount;
        string longTranscript = """
            我先确认当前 SSH 会话和部署目录结构，再读取各目录中的部署说明与脚本清单，核对系统版本、现有服务和依赖后按说明执行。涉及数据库初始化、服务配置和在线安装，我会在每个阶段完成后做验证，避免把脚本顺序或服务依赖弄错。系统是 BigCloud Enterprise Linux V25 x86_64，资源和磁盘空间充足。说明确认了：dotnet 是随包离线部署；PolarDB-X RPM 只提供 x86_64 包，服务端口是 `4886`；DeepLogic 有 4 个 .NET 服务；pymodels 是 Docker 离线安装并由 `deploy/deploy.sh` 启动。已发现部署包里包含会重建表的 SQL（建表脚本带 `DROP TABLE IF EXISTS`）。SQL 文件的真实顺序线索已明确：先 `2_createdb.sql`，再两份 `3_*_mysql.sql` 建表，之后 `4_*_init.sql` 及组件初始化数据；另外包中还有 `3_*_mysql_update.sql`、`4_dldb_init_update.sql` 和 `5_translation_upsert.sql`。收到，两个 `4_ed_com_*.sql` 也必须执行。我会把它们放在 `2_createdb` → `3_dldb_mysql` / `3_hisdb_mysql` → `4_dldb_init` / `4_translation_init` → 两个 `4_ed_com_*.sql` → `3_dldb_mysql_update` / `3_hisdb_mysql_update` / `4_dldb_init_update` → `5_translation_upsert`。

            我现在开始写入 dotnet、PolarDB-X 和 DeepLogic 文件目录，随后初始化数据库并逐个检查 SQL 返回码。RPM 签名校验拦截报错为 `package ... does not verify: no signature`，继续用 `--nosignature` 安装。明白，`/root/国产系统部署文件x86` 只作为安装源，dotnet 到 `/usr/share/dotnet`，PolarDB-X 到 `/opt/polardbx_engine` 与 `/deeplogic-polardbx-engine`，DeepLogic 到 `/deeplogic`，pymodels 到 `/deeplogic.py.models`，systemd 单元到 `/etc/systemd/system`，nginx 配置到 `/etc/nginx/conf.d`，不再依赖 `/root/国产系统部署文件x86`。
            """;

        var prose = new ChatProse { Content = longTranscript, Streaming = false };
        host.Mount(prose, 520, 1200);
        for (int i = 0; i < 4; i++) host.Pump(520, 1200);

        NodeId doc = prose.Renderer.RootNode;
        NodeId p1 = host.Arena.GetTopology(doc).FirstChild;
        NodeId p2 = host.Arena.GetTopology(p1).NextSibling;
        Assert.IsFalse(p1.IsNone);
        Assert.IsFalse(p2.IsNone);
        LayoutRect b1 = host.Arena.GetBoxModel(p1).BorderBox;
        LayoutRect b2 = host.Arena.GetBoxModel(p2).BorderBox;
        Assert.IsGreaterThan(150f, b1.Height, "Long multi-line Chinese + inline code paragraph must expand vertically.");
        Assert.IsGreaterThanOrEqualTo(6f, b2.Y - (b1.Y + b1.Height), "Second long paragraph must not overlap the first.");
        Assert.IsGreaterThanOrEqualTo(b2.Y + b2.Height - 1f, host.Arena.GetBoxModel(prose.RootNode).BorderBox.Height,
            "ChatProse root box must fully enclose the final paragraph so nothing overlaps the message footer.");

        host.UnmountAndAssertZeroLeaks(prose, baseline);
    }, 520, 1200);

    private static NodeId FindByClass(NodeArena arena, NodeId root, string className)
    {
        ushort atom = CssAtomRegistry.Intern(className);
        if (arena.GetClassAtoms(root).Contains(atom)) return root;
        for (NodeId c = arena.GetTopology(root).FirstChild; !c.IsNone; c = arena.GetTopology(c).NextSibling)
        {
            NodeId found = FindByClass(arena, c, className);
            if (!found.IsNone) return found;
        }
        return NodeId.None;
    }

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
