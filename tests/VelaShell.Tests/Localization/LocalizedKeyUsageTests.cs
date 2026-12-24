using System.Collections;
using System.Globalization;
using System.Resources;
using System.Text.RegularExpressions;
using VelaShell.Core.Resources;

namespace VelaShell.Tests.Localization;

/// <summary>
/// 界面引用的每个本地化键都必须在资源里真实存在。
/// </summary>
/// <remarks>
/// 这是缺键唯一的兜底:Strings.cs 取不到键时回退成键名本身(GetString(key) ?? key),
/// 既不抛也不记日志 —— 界面在所有语言下都直接显示英文键名。
/// 迁移到 WowUI 后,视图与代码通过 <c>LocalizedStrings.Instance["Key"]</c>、<c>L["Key"]</c>、
/// <c>L("Key")</c>、<c>Strings.Get("Key")</c> 与 <c>Strings.Format("Key", ...)</c> 取词。
/// </remarks>
[TestClass]
[TestCategory("i18n")]
public partial class LocalizedKeyUsageTests
{
    /// <summary>
    /// 模板(.wowui)与代码(.cs)中的字面量取词写法:
    /// <c>LocalizedStrings.Instance["Key"]</c>、<c>L["Key"]</c>、<c>L("Key")</c>、
    /// <c>Strings.Get("Key")</c>、<c>Strings.Format("Key", ...)</c>。
    /// </summary>
    [GeneratedRegex(@"(?:LocalizedStrings\.Instance|L)\[""([A-Za-z0-9_]+)""\]|\b(?:Strings\.(?:Get|Format)|L)\(""([A-Za-z0-9_]+)""")]
    private static partial Regex LocalizedKeyCall { get; }

    /// <summary>旧 Avalonia XAML 遗留的 {loc:Localize ...} 或 {x:Static ...Strings...} 写法。</summary>
    [GeneratedRegex(@"\{(?:loc:Localize\s+[^}]+|x:Static\s+\w+:Strings\.\w+)\s*\}")]
    private static partial Regex LegacyXamlLocalizeSyntax { get; }

    /// <summary>XML / CSS / C# 块注释(可跨行)。</summary>
    [GeneratedRegex(@"<!--.*?-->|/\*.*?\*/", RegexOptions.Singleline)]
    private static partial Regex BlockComment { get; }

    /// <summary>含汉字的属性值或元素文本。</summary>
    [GeneratedRegex(@"=""([^""]*[一-鿿][^""]*)""|>([^<]*[一-鿿][^<]*)<")]
    private static partial Regex TemplateCjkText { get; }

    /// <summary>语言下拉里用各语言本名列出的条目,任何界面语言下都照原样显示。</summary>
    private static readonly HashSet<string> NativeLanguageNames = ["简体中文", "繁體中文", "日本語"];

    [TestMethod]
    public void EveryLocalizeKeyUsedInWowUiAndCode_ExistsInResources()
    {
        HashSet<string> defined = DefinedKeys();
        Dictionary<string, string> missing = [];
        var found = new HashSet<string>(StringComparer.Ordinal);
        int wowuiFiles = 0;

        foreach (string file in SourceFiles("*.wowui").Concat(SourceFiles("*.cs")))
        {
            if (Path.GetFileName(file) == "Strings.cs")
            {
                continue;
            }
            if (file.EndsWith(".wowui", StringComparison.OrdinalIgnoreCase))
            {
                wowuiFiles++;
            }
            foreach (Match match in LocalizedKeyCall.Matches(File.ReadAllText(file)))
            {
                string key = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
                found.Add(key);
                if (!defined.Contains(key))
                {
                    missing.TryAdd(key, Path.GetFileName(file));
                }
            }
        }

        Assert.IsGreaterThanOrEqualTo(50, wowuiFiles, $"只扫到 {wowuiFiles} 个 .wowui 文件,扫描路径可能失效。");
        Assert.IsGreaterThanOrEqualTo(500, found.Count,
            $"只在 .wowui / .cs 里扫到 {found.Count} 个本地化键,远低于预期 —— 扫描八成失效了。");
        Assert.IsEmpty(missing,
            "以下键被界面引用但资源里没有,会在所有语言下显示成英文键名:\n" +
            string.Join("\n", missing.Select(entry => $"  {entry.Key}  ({entry.Value})")));
    }

    /// <summary>WowUI 模板(.wowui)不得残留旧 Avalonia {loc:Localize} 或 {x:Static res:Strings.*} 写法。</summary>
    [TestMethod]
    public void WowUi_UsesLocalizedStringsNotLegacyXamlExtensions()
    {
        List<string> offenders = [];
        int scanned = 0;
        foreach (string file in SourceFiles("*.wowui"))
        {
            scanned++;
            offenders.AddRange(LegacyXamlLocalizeSyntax.Matches(File.ReadAllText(file))
                .Select(match => $"  {Path.GetFileName(file)}: {match.Value}"));
        }

        Assert.IsGreaterThanOrEqualTo(50, scanned, $"只扫到 {scanned} 个 .wowui 文件,扫描路径可能失效。");
        Assert.IsEmpty(offenders,
            "以下 .wowui 模板残留了旧 XAML 本地化语法,请改用 LocalizedStrings.Instance[\"Key\"] 或代码后置属性:\n"
            + string.Join("\n", offenders));
    }

    /// <summary>.wowui 模板里不许写死中文 —— 写死的不随界面语言变,切到英文照样是中文。</summary>
    [TestMethod]
    public void WowUi_HasNoHardcodedChineseText()
    {
        List<string> offenders = [];
        int scanned = 0;
        foreach (string file in SourceFiles("*.wowui"))
        {
            scanned++;
            string text = BlockComment.Replace(File.ReadAllText(file), "");
            offenders.AddRange(TemplateCjkText.Matches(text)
                .Select(match => (match.Groups[1].Success ? match.Groups[1] : match.Groups[2]).Value.Trim())
                .Where(value => !NativeLanguageNames.Contains(value))
                .Select(value => $"  {Path.GetFileName(file)}: {value}"));
        }

        Assert.IsGreaterThanOrEqualTo(50, scanned, $"只扫到 {scanned} 个 .wowui 文件,扫描路径可能失效。");
        Assert.IsEmpty(offenders,
            "以下 .wowui 模板文案写死了中文,请改用 LocalizedStrings.Instance[\"键名\"]:\n"
            + string.Join("\n", offenders));
    }

    /// <summary>含汉字的字符串字面量(含插值、逐字字符串)。</summary>
    [GeneratedRegex(@"\$?@?""(?:[^""\\]|\\.)*[一-鿿](?:[^""\\]|\\.)*""")]
    private static partial Regex CjkStringLiteral { get; }

    /// <summary>整行不是界面文案:诊断日志(<c>ILogger</c> 的 <c>LogXxx</c> 调用)、分析器豁免理由、正则特性(匹配的是对端输出)。</summary>
    [GeneratedRegex(@"\.Log(?:Trace|Debug|Information|Warning|Error|Critical)?\(|Trace\.WriteLine|Debug\.WriteLine|Justification\s*=|\[GeneratedRegex")]
    private static partial Regex NotUiTextLine { get; }

    /// <summary>允许出现中文字面量的文件,各附理由。</summary>
    private static readonly Dictionary<string, string> ChineseLiteralAllowed = new(StringComparer.OrdinalIgnoreCase)
    {
        ["InteractivePromptDetector.cs"] = "匹配远端输出里的中文提示词(密码 / 验证码 / 请选择)",
        ["FluentFtpInterop.cs"] = "匹配 FTP 服务器回复里的中文关键词",
        ["ConnectionDiagnosticsService.cs"] = "匹配错误原因里的中文关键词",
        ["RemoteProcessProbe.cs"] = "参数守卫,只在调用方写错时抛",
        ["SyncCrypto.cs"] = "调用方捕获后换成本地化的「口令错误」",
        ["ConPtyShellStream.cs"] = "仅 Windows 的平台守卫,别的平台走不到这个类",
        ["VelaTerminalControl.cs"] = "控件库自带的默认值,宿主下发设置时换成本地化文案",
        ["SessionCsvHeaderAliases.cs"] = "CSV 表头的中日韩别名:匹配用户自己做的表格里的列名,不是界面文案(#571)",
        ["QuickCommandVariableMemory.cs"] = "匹配用户起的占位名里的凭据字样(密码 / 令牌 / 验证码),这类的值不记;不是界面文案",
        ["OutputRuleSecretGuard.cs"] = "匹配远端输出里的口令提示原文(密码 / 口令 / 验证码),拦下会对密码提示自动应答的规则;不是界面文案",
    };

    /// <summary>C# 里的界面文案不许写死中文。</summary>
    [TestMethod]
    public void Code_HasNoHardcodedChineseText()
    {
        List<string> offenders = [];
        int scanned = 0;
        foreach (string file in SourceFiles("*.cs"))
        {
            string relative = Path.GetRelativePath(SourceRoot(), file);
            if (relative.StartsWith("VelaShell.Ssh" + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
                relative.StartsWith("VelaShell.XServer" + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
                ChineseLiteralAllowed.ContainsKey(Path.GetFileName(file)))
            {
                continue;
            }
            scanned++;
            string[] lines = File.ReadAllLines(file);
            bool inSuppression = false;
            for (int i = 0; i < lines.Length; i++)
            {
                if (lines[i].Contains("SuppressMessage(", StringComparison.Ordinal))
                {
                    inSuppression = true;
                }
                if (inSuppression)
                {
                    inSuppression = !lines[i].Contains(")]", StringComparison.Ordinal);
                    continue;
                }
                if (NotUiTextLine.IsMatch(lines[i]))
                {
                    continue;
                }
                offenders.AddRange(CjkStringLiteral.Matches(StripComment(lines[i]))
                    .Select(match => $"  {relative}:{i + 1}: {match.Value}"));
            }
        }

        Assert.IsGreaterThanOrEqualTo(300, scanned, $"只扫到 {scanned} 个 C# 文件,扫描八成失效了。");
        Assert.IsEmpty(offenders, "以下 C# 字符串写死了中文,不随界面语言变,改成 Strings.Get(\"键名\"):\n" + string.Join("\n", offenders));
    }

    /// <summary>去掉一行里的注释(不在字符串里的 // 之后、/// 与 * 开头的整行)。</summary>
    private static string StripComment(string line)
    {
        string trimmed = line.TrimStart();
        if (trimmed.StartsWith("//", StringComparison.Ordinal) || trimmed.StartsWith('*') || trimmed.StartsWith("/*", StringComparison.Ordinal))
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

    /// <summary>src 下匹配的源文件,跳过 bin / obj。</summary>
    private static IEnumerable<string> SourceFiles(string pattern) =>
        Directory.EnumerateFiles(SourceRoot(), pattern, SearchOption.AllDirectories)
                 .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
                                !file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal));

    /// <summary>中性(英文)资源里已定义的全部键。</summary>
    private static HashSet<string> DefinedKeys()
    {
        var manager = new ResourceManager("VelaShell.Core.Resources.Strings", typeof(Strings).Assembly);
        ResourceSet neutral = manager.GetResourceSet(CultureInfo.InvariantCulture, true, false)!;
        var keys = neutral.Cast<DictionaryEntry>().Select(entry => (string)entry.Key).ToHashSet(StringComparer.Ordinal);
        Assert.IsNotEmpty(keys, "中性资源为空,后面的比对就没意义了。");
        return keys;
    }

    /// <summary>从测试输出目录向上找到仓库里的 src 目录。</summary>
    private static string SourceRoot()
    {
        for (string? dir = AppContext.BaseDirectory; dir is not null; dir = Directory.GetParent(dir)?.FullName)
        {
            string candidate = Path.Combine(dir, "src");
            if (File.Exists(Path.Combine(dir, "VelaShell.slnx")) && Directory.Exists(candidate))
            {
                return candidate;
            }
        }
        throw new InvalidOperationException("未能从测试输出目录向上定位到仓库的 src 目录(找不到同级的 VelaShell.slnx)。");
    }
}
