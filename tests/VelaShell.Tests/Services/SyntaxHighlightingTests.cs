using VelaShell.Controls.Controls;
using VelaShell.Core.Models;
using VelaShell.Services.Syntax;
using WowUI.Style;

namespace VelaShell.Tests.Services;

/// <summary>
/// 语法高亮:文件类型判定 + 自带 xshd 与内置语言的可加载性与真实分词着色 + 配色跟随主题且读得出来。
/// </summary>
[TestClass]
[TestCategory("Syntax")]
public class SyntaxHighlightingTests
{
    private static ColorRgba Hex(string literal)
    {
        Assert.IsTrue(ColorHex.TryParseHex(literal, out ColorRgba parsed), $"非法色值:{literal}");
        return parsed;
    }

    // ---- 扩展名判定 ----

    [TestMethod]
    [DataRow("deploy.sh", SyntaxNames.Shell)]
    [DataRow("docker-compose.yml", SyntaxNames.Yaml)]
    [DataRow("values.yaml", SyntaxNames.Yaml)]
    [DataRow("app.ini", SyntaxNames.Ini)]
    [DataRow("backup.timer", SyntaxNames.Ini)]
    [DataRow("Cargo.toml", SyntaxNames.Toml)]
    [DataRow("syslog.log", SyntaxNames.Log)]
    [DataRow("main.go", SyntaxNames.Go)]
    [DataRow("lib.rs", SyntaxNames.Rust)]
    [DataRow("init.lua", SyntaxNames.Lua)]
    [DataRow("deploy.rb", SyntaxNames.Ruby)]
    [DataRow("check_disk.pl", SyntaxNames.Perl)]
    [DataRow("schema.sql", SyntaxNames.Sql)]
    [DataRow("main.tf", SyntaxNames.Hcl)]
    [DataRow("rules.mk", SyntaxNames.Makefile)]
    [DataRow("site.nginx", SyntaxNames.Nginx)]
    [DataRow("package.json", "Json")]
    [DataRow("events.jsonl", "Json")]
    [DataRow("main.py", "Python")]
    [DataRow("pom.xml", "XML")]
    [DataRow("App.xaml", "XML")]
    [DataRow("App.tsx", "JavaScript")]
    [DataRow("theme.scss", "CSS")]
    public void Detect_ByExtension(string fileName, string expected) =>
        Assert.AreEqual(expected, FileTypeDetector.Detect(fileName));

    // ---- 特殊文件名(无扩展名)----

    [TestMethod]
    [DataRow("Dockerfile", SyntaxNames.Dockerfile)]
    [DataRow("dockerfile", SyntaxNames.Dockerfile)]
    [DataRow("Makefile", SyntaxNames.Makefile)]
    [DataRow(".bashrc", SyntaxNames.Shell)]
    [DataRow("sshd_config", SyntaxNames.Ini)]
    [DataRow("fstab", SyntaxNames.Ini)]
    [DataRow("known_hosts", SyntaxNames.Ini)]
    [DataRow("nginx.conf", SyntaxNames.Nginx)]
    [DataRow("Gemfile", SyntaxNames.Ruby)]
    [DataRow("Vagrantfile", SyntaxNames.Ruby)]
    [DataRow("Cargo.lock", SyntaxNames.Toml)]
    public void Detect_BySpecialFileName(string fileName, string expected) =>
        Assert.AreEqual(expected, FileTypeDetector.Detect(fileName));

    /// <summary>远端路径要能剥掉目录再判定 —— 传进来的往往是完整远端路径。</summary>
    [TestMethod]
    [DataRow("/etc/nginx/nginx.conf", SyntaxNames.Nginx)]
    [DataRow("/home/deploy/scripts/backup.sh", SyntaxNames.Shell)]
    [DataRow(@"C:\temp\vela\app.yaml", SyntaxNames.Yaml)]
    public void Detect_StripsDirectories(string path, string expected) =>
        Assert.AreEqual(expected, FileTypeDetector.Detect(path));

    /// <summary>
    /// nginx 的站点配置文件名千奇百怪(<c>default</c>、<c>api.conf</c>),只有所在目录说明它是 nginx;
    /// 而别处的 .conf 仍按 Ini 着色。
    /// </summary>
    [TestMethod]
    [DataRow("/etc/nginx/conf.d/api.conf", SyntaxNames.Nginx)]
    [DataRow("/etc/nginx/sites-available/default", SyntaxNames.Nginx)]
    [DataRow("/usr/local/openresty/nginx/conf/upstream.conf", SyntaxNames.Nginx)]
    [DataRow("/etc/supervisor/conf.d/app.conf", SyntaxNames.Ini)]
    [DataRow("/etc/nginx/mime.types", null)]
    public void Detect_NginxByDirectory(string path, string? expected) =>
        Assert.AreEqual(expected, FileTypeDetector.Detect(path));

    // ---- shebang(服务器上大量脚本没有扩展名,只有首行能说明类型)----

    [TestMethod]
    [DataRow("#!/bin/bash", SyntaxNames.Shell)]
    [DataRow("#!/bin/sh", SyntaxNames.Shell)]
    [DataRow("#!/usr/bin/env bash", SyntaxNames.Shell)]
    [DataRow("#!/usr/bin/env python3", "Python")]
    [DataRow("#!/usr/bin/python3.11", "Python")]
    [DataRow("#!/usr/bin/env -S node --experimental", "JavaScript")]
    [DataRow("#!/usr/bin/pwsh", "PowerShell")]
    [DataRow("#!/usr/bin/env ruby", SyntaxNames.Ruby)]
    [DataRow("#!/usr/bin/perl -w", SyntaxNames.Perl)]
    [DataRow("#!/usr/bin/lua5.4", SyntaxNames.Lua)]
    [DataRow("#!/usr/bin/make -f", SyntaxNames.Makefile)]
    public void Detect_ByShebang(string firstLine, string expected) =>
        Assert.AreEqual(expected, FileTypeDetector.Detect("deploy", firstLine));

    [TestMethod]
    public void Detect_ExtensionWinsOverShebang() =>
        Assert.AreEqual("Python", FileTypeDetector.Detect("tool.py", "#!/bin/bash"));

    [TestMethod]
    [DataRow("notes", null)]
    [DataRow("data.bin", null)]
    [DataRow("", null)]
    [DataRow(null, null)]
    public void Detect_UnknownReturnsNull(string? fileName, string? expected) =>
        Assert.AreEqual(expected, FileTypeDetector.Detect(fileName));

    [TestMethod]
    public void Detect_MalformedShebangDoesNotThrow()
    {
        Assert.IsNull(FileTypeDetector.Detect("script", "#!"));
        Assert.IsNull(FileTypeDetector.Detect("script", "#!/usr/bin/env"));
        Assert.IsNull(FileTypeDetector.Detect("script", "#!   "));
        Assert.IsNull(FileTypeDetector.Detect("script", "not a shebang"));
    }

    // ---- 自带 xshd 必须真的能加载 ----

    [TestMethod]
    [DataRow(SyntaxNames.Shell)]
    [DataRow(SyntaxNames.Yaml)]
    [DataRow(SyntaxNames.Ini)]
    [DataRow(SyntaxNames.Dockerfile)]
    [DataRow(SyntaxNames.Log)]
    [DataRow(SyntaxNames.Nginx)]
    [DataRow(SyntaxNames.Toml)]
    [DataRow(SyntaxNames.Makefile)]
    [DataRow(SyntaxNames.Go)]
    [DataRow(SyntaxNames.Rust)]
    [DataRow(SyntaxNames.Lua)]
    [DataRow(SyntaxNames.Ruby)]
    [DataRow(SyntaxNames.Perl)]
    [DataRow(SyntaxNames.Sql)]
    [DataRow(SyntaxNames.Hcl)]
    public void BundledDefinitions_Load(string expectedName)
    {
        SyntaxHighlightPlan? plan = ResolveFor(expectedName);

        Assert.IsNotNull(plan, $"{expectedName} 的 xshd 没能加载 —— 多半是正则或 XML 写错了");
        Assert.AreEqual(expectedName, plan.Name);
        Assert.IsNotEmpty(plan.Definition.NamedColors, "定义应当声明命名颜色,否则无法跟随主题换肤");
    }

    /// <summary>自带定义必须真的能对文本分词着色,而不只是"能加载但规则一条都不命中"。</summary>
    [TestMethod]
    public void ShellDefinition_ActuallyHighlights()
    {
        SyntaxHighlightPlan? plan = ResolveFor(SyntaxNames.Shell);
        Assert.IsNotNull(plan);

        string script = "#!/bin/bash\nNAME=\"world\"\nif [ -n \"$NAME\" ]; then\n  echo \"hi $NAME\"\nfi\n";
        IReadOnlyList<SyntaxToken> tokens = plan.Tokenize(script);

        Assert.IsNotEmpty(tokens, "Shell 定义一个高亮词法片段都没产生,规则没生效");
    }

    /// <summary>每种语言都要把具体的词染成对应调色板角色的颜色。</summary>
    [TestMethod]
    [DataRow("main.go", "package main\n\nfunc main() {\n\tfmt.Println(\"hi\")\n}\n", "func", "Keyword")]
    [DataRow("main.go", "package main\n\nfunc main() {\n\tfmt.Println(\"hi\")\n}\n", "Println", "Function")]
    [DataRow("main.go", "package main\n\nfunc main() {\n\tfmt.Println(\"hi\")\n}\n", "\"hi\"", "String")]
    [DataRow("lib.rs", "fn main() {\n    let v: Vec<u8> = vec![1];\n}\n", "let", "Keyword")]
    [DataRow("lib.rs", "fn main() {\n    let v: Vec<u8> = vec![1];\n}\n", "vec!", "Function")]
    [DataRow("lib.rs", "fn main() {\n    let v: Vec<u8> = vec![1];\n}\n", "u8", "Type")]
    [DataRow("init.lua", "local x = 1 -- note\nprint(x)\n", "local", "Keyword")]
    [DataRow("init.lua", "local x = 1 -- note\nprint(x)\n", "-- note", "Comment")]
    [DataRow("app.rb", "def hello\n  puts \"hi #{@name}\"\nend\n", "def", "Keyword")]
    [DataRow("app.rb", "class Greeter\n  attr_reader :name\nend\n", ":name", "Constant")]
    [DataRow("tool.pl", "my $name = 'x';\nprint \"$name\\n\";\n", "my", "Keyword")]
    [DataRow("tool.pl", "my $name = 'x';\nprint \"$name\\n\";\n", "$name", "Variable")]
    [DataRow("q.sql", "SELECT id FROM users WHERE name = 'bob'; -- hi\n", "SELECT", "Keyword")]
    [DataRow("q.sql", "SELECT id FROM users WHERE name = 'bob'; -- hi\n", "'bob'", "String")]
    [DataRow("q.sql", "SELECT id FROM users WHERE name = 'bob'; -- hi\n", "-- hi", "Comment")]
    [DataRow("Cargo.toml", "[package]\nname = \"vela\"\n", "[package]", "Section")]
    [DataRow("Cargo.toml", "[package]\nname = \"vela\"\n", "name", "Key")]
    [DataRow("Makefile", "CC := gcc\n\nbuild: main.o\n\t$(CC) -o app $(wildcard *.o)\n", "CC", "Key")]
    [DataRow("Makefile", "CC := gcc\n\nbuild: main.o\n\t$(CC) -o app $(wildcard *.o)\n", "build", "Function")]
    [DataRow("Makefile", "CC := gcc\n\nbuild: main.o\n\t$(CC) -o app $(wildcard *.o)\n", "$(CC)", "Variable")]
    [DataRow("/etc/nginx/conf.d/api.conf", "server {\n    listen 443 ssl;\n    root $document_root;\n}\n", "server", "Section")]
    [DataRow("/etc/nginx/conf.d/api.conf", "server {\n    listen 443 ssl;\n    root $document_root;\n}\n", "listen", "Key")]
    [DataRow("/etc/nginx/conf.d/api.conf", "server {\n    listen 443 ssl;\n    root $document_root;\n}\n", "$document_root", "Variable")]
    [DataRow("main.tf", "resource \"aws_instance\" \"web\" {\n  ami = var.ami_id\n}\n", "resource", "Keyword")]
    [DataRow("main.tf", "resource \"aws_instance\" \"web\" {\n  ami = var.ami_id\n}\n", "ami", "Key")]
    [DataRow("main.tf", "resource \"aws_instance\" \"web\" {\n  ami = var.ami_id\n}\n", "var.ami_id", "Variable")]
    [DataRow("plugin.log", "2026-10-24 [ERROR] Exception failed\n", "ERROR", "Error")]
    [DataRow("plugin.log", "2026-10-24 [WARNING] retrying\n", "WARNING", "Warning")]
    [DataRow("plugin.log", "2026-10-24 [SUCCESS] connected\n", "SUCCESS", "Success")]
    public void BundledDefinitions_ColourTheRightTokens(string fileName, string text, string token, string expectedRole)
    {
        SyntaxHighlightPlan? plan = SyntaxHighlightingService.Resolve(fileName, null, UiThemeCatalog.DefaultDark);
        Assert.IsNotNull(plan, $"{fileName} 没解析出定义");

        ColorRgba? expectedColor = plan.Palette.ForRole(expectedRole);
        Assert.IsNotNull(expectedColor, $"未知语法角色: {expectedRole}");

        ColorRgba? actual = ColorAt(plan, text, token);
        Assert.AreEqual(expectedColor, actual, $"{plan.Name} 里的 '{token}' 应染成 {expectedRole}({expectedColor})");
    }

    // ---- 配色 ----

    [TestMethod]
    public void EveryNamedColour_InEveryDefinition_HasAPaletteRole()
    {
        var palette = SyntaxPalette.From(UiThemeCatalog.DefaultDark);
        var missing = new SortedSet<string>(StringComparer.Ordinal);
        foreach (SyntaxDefinition definition in SyntaxHighlightingService.AllDefinitions)
        {
            foreach (SyntaxNamedColor color in definition.NamedColors)
            {
                if (palette.ForRole(color.Name) is null)
                {
                    missing.Add($"{definition.Name}.{color.Name}");
                }
            }
        }
        Assert.IsEmpty(missing, "这些颜色名没有调色板角色:" + string.Join(", ", missing));
    }

    [TestMethod]
    public void SyntaxRoles_AreReadableOnTheEditorBackground_InEveryTheme()
    {
        var failures = new List<string>();
        foreach (UiTheme theme in UiThemeCatalog.All)
        {
            var p = SyntaxPalette.From(theme);
            (string Role, ColorRgba Value)[] roles =
            [
                ("Comment", p.Comment), ("String", p.String), ("Keyword", p.Keyword), ("Number", p.Number),
                ("Variable", p.Variable), ("Function", p.Function), ("Type", p.Type), ("Error", p.Error),
                ("Link", p.Link), ("Default", p.Default),
            ];
            foreach ((string role, ColorRgba value) in roles)
            {
                double ratio = SyntaxPalette.Contrast(value, p.Background);
                if (ratio < SyntaxPalette.MinimumContrast)
                {
                    failures.Add($"{theme.Name}.{role} = {ratio:F2}:1");
                }
            }
        }
        Assert.IsEmpty(failures, "对比度不足:" + string.Join("; ", failures));
    }

    [TestMethod]
    public void LinkToken_IsReadableOnTheEditorBackground_InEveryTheme()
    {
        var failures = new List<string>();
        foreach (UiTheme theme in UiThemeCatalog.All)
        {
            double ratio = SyntaxPalette.Contrast(
                Hex(theme.Palette.Info), Hex(theme.Palette.BgTerminal));
            if (ratio < SyntaxPalette.MinimumContrast)
            {
                failures.Add($"{theme.Name} = {ratio:F2}:1");
            }
        }
        Assert.IsEmpty(failures, "链接色对比度不足:" + string.Join("; ", failures));
        Assert.IsLessThan(SyntaxPalette.MinimumContrast,
            SyntaxPalette.Contrast(new ColorRgba(0, 0, 255, 255), Hex(UiThemeCatalog.DefaultDark.Palette.BgTerminal)),
            "对照组:缺省纯蓝在暗底上本来就读不出来,这正是改色的理由");
    }

    /// <summary>VelaDark / VelaLight 必须仍然是 Dracula / Alucard 的正典语法色。</summary>
    [TestMethod]
    public void DefaultThemes_KeepTheirCanonicalSyntaxColours()
    {
        var dark = SyntaxPalette.From(UiThemeCatalog.DefaultDark);
        Assert.AreEqual(Hex("#F1FA8C"), dark.String);
        Assert.AreEqual(Hex("#FF79C6"), dark.Keyword);
        Assert.AreEqual(Hex("#BD93F9"), dark.Number);
        Assert.AreEqual(Hex("#50FA7B"), dark.Function);
        Assert.AreEqual(Hex("#8BE9FD"), dark.Type);
        Assert.AreEqual(Hex("#FFB86C"), dark.Variable);
        Assert.AreEqual(Hex("#6272A4"), dark.Comment, "Dracula 注释色恰好压线 3:1,不能被可读性提亮悄悄改掉");
        Assert.AreEqual(Hex("#FF5555"), dark.Error);
        Assert.AreEqual(Hex("#8BE9FD"), dark.Link, "暗色链接是 Dracula 青,而不是纯蓝");

        var light = SyntaxPalette.From(UiThemeCatalog.DefaultLight);
        Assert.AreEqual(Hex("#6C664B"), light.Comment);
        Assert.AreEqual(Hex("#846E15"), light.String);
        Assert.AreEqual(Hex("#A3144D"), light.Keyword);
        Assert.AreEqual(Hex("#644AC9"), light.Number);
        Assert.AreEqual(Hex("#14710A"), light.Function);
        Assert.AreEqual(Hex("#036A96"), light.Type);
        Assert.AreEqual(Hex("#CB3A2A"), light.Error);
        Assert.AreEqual(Hex("#036A96"), light.Link);
        Assert.AreNotEqual(light.String, light.Variable, "亮色主题里 Warning 与 Yellow 同值,字符串与变量不能因此撞色");
    }

    /// <summary>换主题要能换出不同的前景色,否则暗色下会沿用浅色配色。</summary>
    [TestMethod]
    public void Recolor_FollowsThemeVariant()
    {
        ColorRgba? darkColor = CommentColor(UiThemeCatalog.DefaultDark);
        ColorRgba? lightColor = CommentColor(UiThemeCatalog.DefaultLight);

        Assert.IsNotNull(darkColor);
        Assert.IsNotNull(lightColor);
        Assert.AreNotEqual(darkColor, lightColor, "深浅主题的注释色应当不同");
    }

    /// <summary>同为暗色的两套具名主题也要各用各的语法色。</summary>
    [TestMethod]
    public void Recolor_FollowsTheNamedTheme_NotJustTheVariant()
    {
        UiTheme nord = UiThemeCatalog.Get("nord");
        Assert.IsTrue(nord.IsDark);

        SyntaxHighlightPlan? plan = SyntaxHighlightingService.Resolve("probe.go", null, nord);
        Assert.IsNotNull(plan);
        ColorRgba? keyword = ColorAt(plan, "func main() {}\n", "func");

        Assert.AreEqual(SyntaxPalette.From(nord).Keyword, keyword);
        Assert.AreNotEqual(SyntaxPalette.From(UiThemeCatalog.DefaultDark).Keyword, keyword);
    }

    private static ColorRgba? CommentColor(UiTheme theme)
    {
        SyntaxHighlightPlan? plan = SyntaxHighlightingService.Resolve("probe.sh", null, theme);
        Assert.IsNotNull(plan);
        return ColorAt(plan, "# hello\n", "# hello");
    }

    /// <summary>取 <paramref name="token" /> 首次出现处命中的词法高亮颜色(没被着色时为 null)。</summary>
    private static ColorRgba? ColorAt(SyntaxHighlightPlan plan, string text, string token)
    {
        int offset = text.IndexOf(token, StringComparison.Ordinal);
        Assert.AreNotEqual(-1, offset, $"样例文本里没有 '{token}'");
        IReadOnlyList<SyntaxToken> tokens = plan.Tokenize(text);
        SyntaxToken? hit = tokens.Cast<SyntaxToken?>()
            .FirstOrDefault(s => s!.Value.Start <= offset && offset < s.Value.Start + s.Value.Length);
        return hit?.Color;
    }

    [TestMethod]
    public void EveryDetectedType_ResolvesToALoadableDefinition()
    {
        var failures = new List<string>();
        foreach (string name in FileTypeDetector.KnownDefinitionNames.Order(StringComparer.Ordinal))
        {
            SyntaxDefinition? definition = SyntaxHighlightingService.GetDefinition(name);
            if (definition is null)
            {
                failures.Add($"{name}: 没有同名定义");
            }
        }
        Assert.IsEmpty(failures, "判定器指向了用不了的定义:" + string.Join("; ", failures));
    }

    private static SyntaxHighlightPlan? ResolveFor(string name)
    {
        string probeFile = name switch
        {
            SyntaxNames.Shell => "probe.sh",
            SyntaxNames.Yaml => "probe.yaml",
            SyntaxNames.Ini => "probe.ini",
            SyntaxNames.Dockerfile => "Dockerfile",
            SyntaxNames.Log => "probe.log",
            SyntaxNames.Nginx => "probe.nginx",
            SyntaxNames.Toml => "probe.toml",
            SyntaxNames.Makefile => "Makefile",
            SyntaxNames.Go => "probe.go",
            SyntaxNames.Rust => "probe.rs",
            SyntaxNames.Lua => "probe.lua",
            SyntaxNames.Ruby => "probe.rb",
            SyntaxNames.Perl => "probe.pl",
            SyntaxNames.Sql => "probe.sql",
            SyntaxNames.Hcl => "probe.tf",
            _ => "probe.txt",
        };
        return SyntaxHighlightingService.Resolve(probeFile, null, UiThemeCatalog.DefaultDark);
    }
}
