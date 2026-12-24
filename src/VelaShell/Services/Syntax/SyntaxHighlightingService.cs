using System.Collections.Frozen;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using VelaShell.Controls.Controls;
using VelaShell.Controls.Themes;
using VelaShell.Core.Models;
using WowUI.Style;

namespace VelaShell.Services.Syntax;

/// <summary>单个语法高亮词法片段（字符区间 + 主题解析后的颜色与粗斜体标志）。</summary>
public readonly record struct SyntaxToken(int Start, int Length, ColorRgba Color, bool Bold = false, bool Italic = false);

/// <summary>语法定义中的命名样式条目。</summary>
public sealed record SyntaxNamedColor(string Name, ColorRgba? DefaultForeground, bool Bold = false, bool Italic = false);

/// <summary>绑定了当前主题配色的已解析语法高亮方案。</summary>
public sealed class SyntaxHighlightPlan(SyntaxDefinition definition, SyntaxPalette palette)
{
    /// <summary>语言语法定义。</summary>
    public SyntaxDefinition Definition { get; } = definition;

    /// <summary>当前主题派生的语法配色板。</summary>
    public SyntaxPalette Palette { get; } = palette;

    /// <summary>语法名称（如 <c>Shell</c>、<c>YAML</c>、<c>Json</c>）。</summary>
    public string Name => Definition.Name;

    /// <summary>对单行文本分词并返回有序不重叠的 <see cref="SyntaxToken" /> 列表。</summary>
    public IReadOnlyList<SyntaxToken> TokenizeLine(string line) => Definition.TokenizeLine(line, Palette);

    /// <summary>对多行文档分词并返回有序不重叠的 <see cref="SyntaxToken" /> 列表（支持多行注释/字符串跨度）。</summary>
    public IReadOnlyList<SyntaxToken> Tokenize(string text) => Definition.Tokenize(text, Palette);
}

/// <summary>零 Avalonia 依赖的语法高亮定义（支持嵌入 <c>.xshd</c> 规则与内置主流语言规则）。</summary>
public sealed class SyntaxDefinition
{
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(250);

    private readonly IReadOnlyList<SpanRule> _spans;
    private readonly IReadOnlyList<RegexRule> _rules;
    private readonly IReadOnlyList<KeywordGroup> _keywords;
    private readonly Dictionary<string, SyntaxNamedColor> _colorMap;

    internal SyntaxDefinition(
        string name,
        IReadOnlyList<string> extensions,
        IReadOnlyList<SyntaxNamedColor> namedColors,
        bool ignoreCase,
        IReadOnlyList<SpanRule> spans,
        IReadOnlyList<KeywordGroup> keywords,
        IReadOnlyList<RegexRule> rules)
    {
        Name = name;
        Extensions = extensions;
        NamedColors = namedColors;
        IgnoreCase = ignoreCase;
        _spans = spans;
        _keywords = keywords;
        _rules = rules;
        _colorMap = new Dictionary<string, SyntaxNamedColor>(StringComparer.Ordinal);
        foreach (SyntaxNamedColor c in namedColors)
        {
            _colorMap[c.Name] = c;
        }
    }

    /// <summary>语法定义名称。</summary>
    public string Name { get; }

    /// <summary>关联的文件扩展名集合。</summary>
    public IReadOnlyList<string> Extensions { get; }

    /// <summary>全部命名颜色角色。</summary>
    public IReadOnlyList<SyntaxNamedColor> NamedColors { get; }

    /// <summary>规则匹配是否忽略大小写。</summary>
    public bool IgnoreCase { get; }

    /// <summary>对单行文本执行语法分词。</summary>
    public IReadOnlyList<SyntaxToken> TokenizeLine(string line, SyntaxPalette palette)
    {
        ArgumentNullException.ThrowIfNull(palette);
        if (string.IsNullOrEmpty(line))
        {
            return [];
        }
        return TokenizeCore(line, palette, allowMultiline: false);
    }

    /// <summary>对完整多行文本执行语法分词。</summary>
    public IReadOnlyList<SyntaxToken> Tokenize(string text, SyntaxPalette palette)
    {
        ArgumentNullException.ThrowIfNull(palette);
        if (string.IsNullOrEmpty(text))
        {
            return [];
        }
        return TokenizeCore(text, palette, allowMultiline: true);
    }

    private List<SyntaxToken> TokenizeCore(string text, SyntaxPalette palette, bool allowMultiline)
    {
        var raw = new List<RawSpan>();

        // 1. Span 规则（优先级最高：注释、字符串等，防止内部被关键字或数字规则撕裂）
        var occupied = new List<(int Start, int End)>();
        foreach (SpanRule span in _spans)
        {
            if (span.Begin is null)
            {
                continue;
            }
            int pos = 0;
            while (pos < text.Length)
            {
                Match beginMatch = SafeMatch(span.Begin, text, pos);
                if (!beginMatch.Success)
                {
                    break;
                }
                int start = beginMatch.Index;
                if (IsOccupied(occupied, start))
                {
                    pos = start + Math.Max(1, beginMatch.Length);
                    continue;
                }

                int searchFrom = start + beginMatch.Length;
                int end;
                if (span.End is null)
                {
                    int nl = text.IndexOfAny(['\r', '\n'], searchFrom);
                    end = nl >= 0 ? nl : text.Length;
                }
                else
                {
                    end = FindSpanEnd(text, span, searchFrom, allowMultiline);
                }

                if (end > start)
                {
                    occupied.Add((start, end));
                    raw.Add(new RawSpan(start, end - start, span.ColorName, Priority: 0));
                    pos = end;
                }
                else
                {
                    pos = start + Math.Max(1, beginMatch.Length);
                }
            }
        }

        // 2. 正则规则
        foreach (RegexRule rule in _rules)
        {
            int pos = 0;
            while (pos < text.Length)
            {
                Match match = SafeMatch(rule.Pattern, text, pos);
                if (!match.Success)
                {
                    break;
                }
                int len = match.Length;
                if (len <= 0)
                {
                    pos = match.Index + 1;
                    continue;
                }
                if (!OverlapsAny(occupied, match.Index, match.Index + len))
                {
                    raw.Add(new RawSpan(match.Index, len, rule.ColorName, Priority: 1));
                }
                pos = match.Index + len;
            }
        }

        // 3. 关键字组（按标识符词边界快速扫描）
        if (_keywords.Count > 0)
        {
            int i = 0;
            while (i < text.Length)
            {
                if (!IsWordStart(text[i]))
                {
                    i++;
                    continue;
                }
                int start = i;
                i++;
                while (i < text.Length && IsWordPart(text[i]))
                {
                    i++;
                }
                if (OverlapsAny(occupied, start, i))
                {
                    continue;
                }
                string word = text[start..i];
                for (int g = 0; g < _keywords.Count; g++)
                {
                    if (_keywords[g].Words.Contains(word))
                    {
                        raw.Add(new RawSpan(start, i - start, _keywords[g].ColorName, Priority: 2));
                        break;
                    }
                }
            }
        }

        if (raw.Count == 0)
        {
            return [];
        }

        // 按起始位置与优先级排序并消解重叠
        raw.Sort(static (a, b) =>
        {
            int cmp = a.Start.CompareTo(b.Start);
            if (cmp != 0)
            {
                return cmp;
            }
            cmp = a.Priority.CompareTo(b.Priority);
            return cmp != 0 ? cmp : b.Length.CompareTo(a.Length);
        });

        var tokens = new List<SyntaxToken>(raw.Count);
        int cursor = 0;
        foreach (RawSpan span in raw)
        {
            if (span.Start < cursor || span.Length <= 0)
            {
                continue;
            }
            (ColorRgba color, bool bold, bool italic) = ResolveStyle(span.ColorName, palette);
            tokens.Add(new SyntaxToken(span.Start, span.Length, color, bold, italic));
            cursor = span.Start + span.Length;
        }
        return tokens;
    }

    private static int FindSpanEnd(string text, SpanRule span, int startIndex, bool allowMultiline)
    {
        int lineEnd = text.IndexOfAny(['\r', '\n'], startIndex);
        int limit = (allowMultiline && span.Multiline) || lineEnd < 0 ? text.Length : lineEnd;
        int pos = startIndex;
        while (pos < limit)
        {
            if (span.HasBackslashEscape && text[pos] == '\\' && pos + 1 < limit)
            {
                pos += 2;
                continue;
            }
            Match endMatch = SafeMatch(span.End!, text, pos);
            if (!endMatch.Success || endMatch.Index >= limit)
            {
                return limit;
            }
            if (span.HasBackslashEscape && IsPrecededByOddBackslashes(text, startIndex, endMatch.Index))
            {
                pos = endMatch.Index + Math.Max(1, endMatch.Length);
                continue;
            }
            return endMatch.Index + endMatch.Length;
        }
        return limit;
    }

    private static bool IsPrecededByOddBackslashes(string text, int minIndex, int index)
    {
        int count = 0;
        for (int i = index - 1; i >= minIndex && text[i] == '\\'; i--)
        {
            count++;
        }
        return (count & 1) == 1;
    }

    private static Match SafeMatch(Regex regex, string input, int startAt)
    {
        try
        {
            return regex.Match(input, startAt);
        }
        catch (RegexMatchTimeoutException)
        {
            return Match.Empty;
        }
    }

    private static bool IsOccupied(List<(int Start, int End)> occupied, int pos)
    {
        for (int i = 0; i < occupied.Count; i++)
        {
            if (pos >= occupied[i].Start && pos < occupied[i].End)
            {
                return true;
            }
        }
        return false;
    }

    private static bool OverlapsAny(List<(int Start, int End)> occupied, int start, int end)
    {
        for (int i = 0; i < occupied.Count; i++)
        {
            if (start < occupied[i].End && end > occupied[i].Start)
            {
                return true;
            }
        }
        return false;
    }

    private (ColorRgba Color, bool Bold, bool Italic) ResolveStyle(string? colorName, SyntaxPalette palette)
    {
        bool bold = false;
        bool italic = false;
        ColorRgba? fallback = null;
        if (colorName is not null && _colorMap.TryGetValue(colorName, out SyntaxNamedColor? named))
        {
            bold = named.Bold;
            italic = named.Italic;
            fallback = named.DefaultForeground;
        }
        if (palette.ForRole(colorName) is { } roleColor)
        {
            return (roleColor, bold, italic);
        }
        if (fallback is { } fg && SyntaxPalette.Contrast(fg, palette.Background) >= SyntaxPalette.MinimumContrast)
        {
            return (fg, bold, italic);
        }
        return (palette.Default, bold, italic);
    }

    private static bool IsWordStart(char c) => char.IsLetter(c) || c == '_';
    private static bool IsWordPart(char c) => char.IsLetterOrDigit(c) || c is '_' or '-';

    internal static Regex? TryCompileRegex(string? pattern, bool ignoreCase)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return null;
        }
        RegexOptions options = RegexOptions.CultureInvariant | RegexOptions.Multiline;
        if (ignoreCase)
        {
            options |= RegexOptions.IgnoreCase;
        }
        try
        {
            return new Regex(pattern.Trim(), options, MatchTimeout);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private readonly record struct RawSpan(int Start, int Length, string? ColorName, int Priority);

    internal sealed record SpanRule(string? ColorName, Regex? Begin, Regex? End, bool Multiline, bool HasBackslashEscape);
    internal sealed record RegexRule(string? ColorName, Regex Pattern);
    internal sealed record KeywordGroup(string? ColorName, FrozenSet<string> Words);
}

/// <summary>
/// 语法高亮的装配点:加载本项目嵌入的 <c>.xshd</c> 语法定义与内置主流语言规则，
/// 并按当前界面主题(<see cref="VelaUiHost.ThemeState" /> 或显式 <see cref="UiTheme" />)输出
/// <see cref="SyntaxToken" /> 词法高亮片段。
/// </summary>
public static class SyntaxHighlightingService
{
    private static readonly (string Resource, string[] Extensions)[] BundledDefinitions =
    [
        ("VelaShell.Syntax.Shell.xshd", [".sh", ".bash", ".zsh", ".ksh"]),
        ("VelaShell.Syntax.Yaml.xshd", [".yaml", ".yml"]),
        ("VelaShell.Syntax.Ini.xshd", [".ini", ".conf", ".cfg", ".properties", ".env"]),
        ("VelaShell.Syntax.Dockerfile.xshd", [".dockerfile"]),
        ("VelaShell.Syntax.Log.xshd", [".log"]),
        ("VelaShell.Syntax.Nginx.xshd", [".nginx"]),
        ("VelaShell.Syntax.Toml.xshd", [".toml"]),
        ("VelaShell.Syntax.Makefile.xshd", [".mk", ".mak"]),
        ("VelaShell.Syntax.Go.xshd", [".go"]),
        ("VelaShell.Syntax.Rust.xshd", [".rs"]),
        ("VelaShell.Syntax.Lua.xshd", [".lua"]),
        ("VelaShell.Syntax.Ruby.xshd", [".rb", ".rake", ".gemspec"]),
        ("VelaShell.Syntax.Perl.xshd", [".pl", ".pm"]),
        ("VelaShell.Syntax.Sql.xshd", [".sql"]),
        ("VelaShell.Syntax.Hcl.xshd", [".tf", ".tfvars", ".hcl"]),
    ];

    private static readonly Lock RegistrationGate = new();
    private static Dictionary<string, SyntaxDefinition>? _definitions;

    /// <summary>解析文件应使用的语法高亮方案;无法判定类型时返回 <c>null</c>(纯文本)。</summary>
    public static SyntaxHighlightPlan? Resolve(string? fileName, string? firstLine = null, UiTheme? theme = null)
    {
        string? name = FileTypeDetector.Detect(fileName, firstLine);
        if (name is null)
        {
            return null;
        }
        SyntaxDefinition? definition = GetDefinition(name);
        if (definition is null)
        {
            return null;
        }
        SyntaxPalette palette = theme is not null ? SyntaxPalette.From(theme) : SyntaxPalette.Current;
        return new SyntaxHighlightPlan(definition, palette);
    }

    /// <summary>按语法名直接查找已注册的定义。</summary>
    public static SyntaxDefinition? GetDefinition(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }
        return EnsureRegistered().GetValueOrDefault(name);
    }

    /// <summary>按文件名对单行文本快速分词。</summary>
    public static IReadOnlyList<SyntaxToken> TokenizeLine(
        string? fileName,
        string? firstLine,
        string line,
        UiTheme? theme = null) =>
        Resolve(fileName, firstLine, theme) is { } plan ? plan.TokenizeLine(line) : [];

    /// <summary>按文件名对整段文本分词。</summary>
    public static IReadOnlyList<SyntaxToken> Tokenize(
        string? fileName,
        string? firstLine,
        string text,
        UiTheme? theme = null) =>
        Resolve(fileName, firstLine, theme) is { } plan ? plan.Tokenize(text) : [];

    /// <summary>全部已注册的语法定义(内置 + 嵌入 .xshd)。</summary>
    internal static IReadOnlyCollection<SyntaxDefinition> AllDefinitions => EnsureRegistered().Values;

    private static Dictionary<string, SyntaxDefinition> EnsureRegistered()
    {
        if (_definitions is { } cached)
        {
            return cached;
        }
        lock (RegistrationGate)
        {
            if (_definitions is not null)
            {
                return _definitions;
            }
            var map = new Dictionary<string, SyntaxDefinition>(StringComparer.OrdinalIgnoreCase);
            RegisterBuiltIns(map);

            Assembly assembly = typeof(SyntaxHighlightingService).Assembly;
            foreach ((string resource, string[] extensions) in BundledDefinitions)
            {
                try
                {
                    using Stream? stream = assembly.GetManifestResourceStream(resource);
                    if (stream is null)
                    {
                        continue;
                    }
                    if (LoadXshd(stream, extensions) is { } def)
                    {
                        map[def.Name] = def;
                    }
                }
                catch (Exception)
                {
                    // 单份定义解析失败不影响其余语言。
                }
            }

            _definitions = map;
            return map;
        }
    }

    private static SyntaxDefinition? LoadXshd(Stream stream, string[] extensions)
    {
        XDocument doc = XDocument.Load(stream);
        XElement? root = doc.Root;
        if (root is null)
        {
            return null;
        }
        string name = root.Attribute("name")?.Value?.Trim() ?? string.Empty;
        if (name.Length == 0)
        {
            return null;
        }

        var colors = new List<SyntaxNamedColor>();
        foreach (XElement colorEl in root.Elements().Where(static e => e.Name.LocalName == "Color"))
        {
            string? cname = colorEl.Attribute("name")?.Value;
            if (string.IsNullOrWhiteSpace(cname))
            {
                continue;
            }
            ColorRgba? fg = ColorHex.TryParseHex(colorEl.Attribute("foreground")?.Value, out ColorRgba parsed) ? parsed : null;
            bool bold = string.Equals(colorEl.Attribute("fontWeight")?.Value, "bold", StringComparison.OrdinalIgnoreCase);
            bool italic = string.Equals(colorEl.Attribute("fontStyle")?.Value, "italic", StringComparison.OrdinalIgnoreCase);
            colors.Add(new SyntaxNamedColor(cname, fg, bold, italic));
        }

        XElement? mainRuleSet = root.Elements().FirstOrDefault(static e =>
            e.Name.LocalName == "RuleSet" && e.Attribute("name") is null);
        bool ignoreCase = string.Equals(mainRuleSet?.Attribute("ignoreCase")?.Value, "true", StringComparison.OrdinalIgnoreCase);

        var spans = new List<SyntaxDefinition.SpanRule>();
        var keywords = new List<SyntaxDefinition.KeywordGroup>();
        var rules = new List<SyntaxDefinition.RegexRule>();

        if (mainRuleSet is not null)
        {
            StringComparer wordComparer = ignoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            foreach (XElement child in mainRuleSet.Elements())
            {
                switch (child.Name.LocalName)
                {
                    case "Span":
                    {
                        string? color = child.Attribute("color")?.Value;
                        bool multiline = string.Equals(child.Attribute("multiline")?.Value, "true", StringComparison.OrdinalIgnoreCase);
                        string? beginText = child.Attribute("begin")?.Value
                            ?? child.Elements().FirstOrDefault(static e => e.Name.LocalName == "Begin")?.Value;
                        string? endText = child.Attribute("end")?.Value
                            ?? child.Elements().FirstOrDefault(static e => e.Name.LocalName == "End")?.Value;
                        bool hasEscape = child.Descendants().Any(static e =>
                            e.Name.LocalName == "Span" && e.Attribute("begin")?.Value == "\\\\");
                        Regex? begin = SyntaxDefinition.TryCompileRegex(beginText, ignoreCase);
                        Regex? end = SyntaxDefinition.TryCompileRegex(endText, ignoreCase);
                        if (begin is not null)
                        {
                            spans.Add(new SyntaxDefinition.SpanRule(color, begin, end, multiline, hasEscape));
                        }
                        break;
                    }
                    case "Keywords":
                    {
                        string? color = child.Attribute("color")?.Value;
                        string[] words = [.. child.Elements()
                            .Where(static e => e.Name.LocalName == "Word")
                            .Select(static e => e.Value.Trim())
                            .Where(static w => w.Length > 0)];
                        if (words.Length > 0)
                        {
                            keywords.Add(new SyntaxDefinition.KeywordGroup(color, words.ToFrozenSet(wordComparer)));
                        }
                        break;
                    }
                    case "Rule":
                    {
                        string? color = child.Attribute("color")?.Value;
                        Regex? regex = SyntaxDefinition.TryCompileRegex(child.Value, ignoreCase);
                        if (regex is not null)
                        {
                            rules.Add(new SyntaxDefinition.RegexRule(color, regex));
                        }
                        break;
                    }
                }
            }
        }

        return new SyntaxDefinition(name, extensions, colors, ignoreCase, spans, keywords, rules);
    }

    private static void RegisterBuiltIns(Dictionary<string, SyntaxDefinition> map)
    {
        AddBuiltIn(map, "Json", [".json", ".jsonc", ".json5"], ignoreCase: false,
            spans: [LineComment("//"), BlockComment(), DoubleQuotedString()],
            keywords: [("Bool", ["true", "false", "null"])],
            rules: [("Variable", @"""(?:\\.|[^""\\])*""(?=\s*:)"), ("Number", @"-?\b\d+(?:\.\d+)?(?:[eE][+-]?\d+)?\b")]);

        AddBuiltIn(map, "XML", [".xml", ".csproj", ".xaml", ".svg"], ignoreCase: false,
            spans: [Span("Comment", "<!--", "-->", multiline: true), DoubleQuotedString(), SingleQuotedString()],
            keywords: [],
            rules: [("Type", @"</?[\w:.-]+|/?>"), ("Variable", @"\b[\w:.-]+(?=\s*=)")]);

        AddBuiltIn(map, "HTML", [".html", ".htm", ".vue", ".svelte"], ignoreCase: true,
            spans: [Span("Comment", "<!--", "-->", multiline: true), DoubleQuotedString(), SingleQuotedString()],
            keywords: [],
            rules: [("Type", @"</?[\w:.-]+|/?>"), ("Variable", @"\b[\w:.-]+(?=\s*=)")]);

        AddBuiltIn(map, "CSS", [".css", ".scss", ".less"], ignoreCase: true,
            spans: [BlockComment(), LineComment("//"), DoubleQuotedString(), SingleQuotedString()],
            keywords: [],
            rules: [("Function", @"(?:^|[\s,{])([.#]?[A-Za-z_-][\w-]*)(?=\s*[{,:])"), ("Variable", @"[\w-]+(?=\s*:)"), ("Number", @"#[0-9A-Fa-f]{3,8}\b|\b\d+(?:\.\d+)?(?:px|em|rem|%|vh|vw|s|ms)?\b")]);

        AddBuiltIn(map, "JavaScript", [".js", ".ts", ".jsx", ".tsx", ".mjs"], ignoreCase: false,
            spans: [LineComment("//"), BlockComment(), DoubleQuotedString(), SingleQuotedString(), Span("String", "`", "`", multiline: true, escape: true)],
            keywords: [
                ("Keyword", ["async", "await", "break", "case", "catch", "class", "const", "continue", "default", "delete", "do", "else", "export", "extends", "finally", "for", "from", "function", "if", "import", "in", "instanceof", "interface", "let", "new", "of", "return", "static", "super", "switch", "this", "throw", "try", "type", "typeof", "var", "void", "while", "yield"]),
                ("Bool", ["true", "false", "null", "undefined"])
            ],
            rules: [("Number", @"\b0x[0-9a-fA-F]+\b|\b\d+(?:\.\d+)?\b")]);

        AddBuiltIn(map, "Python", [".py", ".pyw"], ignoreCase: false,
            spans: [LineComment("#"), Span("String", "\"\"\"", "\"\"\"", multiline: true), Span("String", "'''", "'''", multiline: true), DoubleQuotedString(), SingleQuotedString()],
            keywords: [
                ("Keyword", ["and", "as", "assert", "async", "await", "break", "class", "continue", "def", "del", "elif", "else", "except", "finally", "for", "from", "global", "if", "import", "in", "is", "lambda", "nonlocal", "not", "or", "pass", "raise", "return", "try", "while", "with", "yield"]),
                ("Bool", ["True", "False", "None"])
            ],
            rules: [("Number", @"\b0x[0-9a-fA-F]+\b|\b\d+(?:\.\d+)?\b"), ("Function", @"(?<=\bdef\s+)[A-Za-z_]\w*")]);

        AddBuiltIn(map, "PowerShell", [".ps1", ".psm1", ".psd1"], ignoreCase: true,
            spans: [Span("Comment", "<#", "#>", multiline: true), LineComment("#"), DoubleQuotedString(), SingleQuotedString()],
            keywords: [
                ("Keyword", ["begin", "break", "catch", "class", "continue", "do", "else", "elseif", "end", "enum", "exit", "filter", "finally", "for", "foreach", "function", "if", "in", "param", "process", "return", "switch", "throw", "trap", "try", "until", "using", "while"])
            ],
            rules: [("Variable", @"\$[A-Za-z_][\w:]*"), ("Number", @"\b\d+(?:\.\d+)?\b")]);

        AddBuiltIn(map, "MarkDown", [".md", ".markdown"], ignoreCase: false,
            spans: [Span("String", "```", "```", multiline: true), Span("String", "`", "`", multiline: false)],
            keywords: [],
            rules: [("Heading", @"^#{1,6}\s+.*$"), ("Link", @"https?://\S+|\[[^\]]+\]\([^)]+\)")]);

        AddBuiltIn(map, "C#", [".cs"], ignoreCase: false,
            spans: [LineComment("//"), BlockComment(), DoubleQuotedString(), SingleQuotedString()],
            keywords: [
                ("Keyword", ["abstract", "as", "async", "await", "base", "break", "case", "catch", "checked", "class", "const", "continue", "default", "delegate", "do", "else", "enum", "event", "explicit", "extern", "finally", "fixed", "for", "foreach", "goto", "if", "implicit", "in", "interface", "internal", "is", "lock", "namespace", "new", "operator", "out", "override", "params", "partial", "private", "protected", "public", "readonly", "record", "ref", "required", "return", "sealed", "sizeof", "stackalloc", "static", "struct", "switch", "this", "throw", "try", "typeof", "unchecked", "unsafe", "using", "var", "virtual", "void", "volatile", "where", "while", "yield"]),
                ("Type", ["bool", "byte", "char", "decimal", "double", "float", "int", "long", "nint", "nuint", "object", "sbyte", "short", "string", "uint", "ulong", "ushort"]),
                ("Bool", ["true", "false", "null"])
            ],
            rules: [("Number", @"\b0x[0-9a-fA-F_]+\b|\b\d[\d_]*(?:\.\d[\d_]*)?[fFdDmMuUlL]*\b")]);

        AddBuiltIn(map, "C++", [".c", ".h", ".cpp", ".hpp", ".cc"], ignoreCase: false,
            spans: [LineComment("//"), BlockComment(), DoubleQuotedString(), SingleQuotedString()],
            keywords: [
                ("Keyword", ["alignas", "alignof", "auto", "break", "case", "catch", "class", "const", "constexpr", "continue", "default", "delete", "do", "else", "enum", "explicit", "extern", "for", "friend", "goto", "if", "inline", "mutable", "namespace", "new", "noexcept", "operator", "private", "protected", "public", "return", "sizeof", "static", "struct", "switch", "template", "this", "throw", "try", "typedef", "typename", "union", "using", "virtual", "volatile", "while"]),
                ("Type", ["bool", "char", "double", "float", "int", "long", "short", "signed", "size_t", "uint8_t", "uint16_t", "uint32_t", "uint64_t", "int32_t", "int64_t", "unsigned", "void"]),
                ("Bool", ["true", "false", "nullptr", "NULL"])
            ],
            rules: [("Function", @"^\s*#\s*\w+"), ("Number", @"\b0x[0-9a-fA-F]+\b|\b\d+(?:\.\d+)?[uUlLfF]*\b")]);

        AddBuiltIn(map, "Java", [".java"], ignoreCase: false,
            spans: [LineComment("//"), BlockComment(), DoubleQuotedString(), SingleQuotedString()],
            keywords: [
                ("Keyword", ["abstract", "assert", "break", "case", "catch", "class", "continue", "default", "do", "else", "enum", "extends", "final", "finally", "for", "if", "implements", "import", "instanceof", "interface", "native", "new", "package", "private", "protected", "public", "record", "return", "sealed", "static", "super", "switch", "synchronized", "this", "throw", "throws", "transient", "try", "var", "void", "volatile", "while"]),
                ("Type", ["boolean", "byte", "char", "double", "float", "int", "long", "short", "String"]),
                ("Bool", ["true", "false", "null"])
            ],
            rules: [("Number", @"\b0x[0-9a-fA-F_]+\b|\b\d[\d_]*(?:\.\d[\d_]*)?[lLfFdD]?\b")]);

        AddBuiltIn(map, "PHP", [".php"], ignoreCase: false,
            spans: [LineComment("//"), LineComment("#"), BlockComment(), DoubleQuotedString(), SingleQuotedString()],
            keywords: [
                ("Keyword", ["abstract", "array", "as", "break", "case", "catch", "class", "const", "continue", "default", "do", "echo", "else", "elseif", "extends", "final", "finally", "fn", "for", "foreach", "function", "if", "implements", "include", "interface", "match", "namespace", "new", "private", "protected", "public", "readonly", "require", "return", "static", "switch", "throw", "trait", "try", "use", "while"]),
                ("Bool", ["true", "false", "null"])
            ],
            rules: [("Variable", @"\$[A-Za-z_]\w*"), ("Number", @"\b\d+(?:\.\d+)?\b")]);

        AddBuiltIn(map, "Patch", [".patch", ".diff"], ignoreCase: false,
            spans: [],
            keywords: [],
            rules: [("Function", @"^\+.*$"), ("Error", @"^-.*$"), ("Type", @"^@@.*@@")]);

        AddBuiltIn(map, "VB", [".vb"], ignoreCase: true,
            spans: [LineComment("'"), DoubleQuotedString()],
            keywords: [
                ("Keyword", ["As", "Boolean", "ByRef", "ByVal", "Case", "Catch", "Class", "Const", "Dim", "Do", "Each", "Else", "ElseIf", "End", "Enum", "Finally", "For", "Function", "If", "Imports", "In", "Integer", "Interface", "Loop", "Module", "Namespace", "New", "Next", "Nothing", "Private", "Property", "Protected", "Public", "Return", "Select", "Shared", "String", "Structure", "Sub", "Then", "Throw", "True", "False", "Try", "Using", "While"])
            ],
            rules: [("Number", @"\b\d+(?:\.\d+)?\b")]);
    }

    private static void AddBuiltIn(
        Dictionary<string, SyntaxDefinition> map,
        string name,
        string[] extensions,
        bool ignoreCase,
        List<SyntaxDefinition.SpanRule> spans,
        List<(string Color, string[] Words)> keywords,
        List<(string Color, string Pattern)> rules)
    {
        StringComparer comparer = ignoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var kwGroups = keywords
            .Select(k => new SyntaxDefinition.KeywordGroup(k.Color, k.Words.ToFrozenSet(comparer)))
            .ToList();
        var regexRules = new List<SyntaxDefinition.RegexRule>(rules.Count);
        foreach ((string color, string pattern) in rules)
        {
            if (SyntaxDefinition.TryCompileRegex(pattern, ignoreCase) is { } compiled)
            {
                regexRules.Add(new SyntaxDefinition.RegexRule(color, compiled));
            }
        }
        var namedColors = new List<SyntaxNamedColor>
        {
            new("Comment", null),
            new("String", null),
            new("Keyword", null),
            new("Number", null),
            new("Variable", null),
            new("Function", null),
            new("Type", null),
            new("Bool", null),
            new("Error", null),
            new("Link", null),
            new("Heading", null, Bold: true),
        };
        map[name] = new SyntaxDefinition(name, extensions, namedColors, ignoreCase, spans, kwGroups, regexRules);
    }

    private static SyntaxDefinition.SpanRule LineComment(string prefix) =>
        new("Comment", SyntaxDefinition.TryCompileRegex(Regex.Escape(prefix), false), null, Multiline: false, HasBackslashEscape: false);

    private static SyntaxDefinition.SpanRule BlockComment() =>
        Span("Comment", "/*", "*/", multiline: true);

    private static SyntaxDefinition.SpanRule DoubleQuotedString() =>
        Span("String", "\"", "\"", multiline: false, escape: true);

    private static SyntaxDefinition.SpanRule SingleQuotedString() =>
        Span("String", "'", "'", multiline: false, escape: true);

    private static SyntaxDefinition.SpanRule Span(string color, string begin, string end, bool multiline, bool escape = false) =>
        new(color,
            SyntaxDefinition.TryCompileRegex(Regex.Escape(begin), false),
            SyntaxDefinition.TryCompileRegex(Regex.Escape(end), false),
            multiline,
            escape);
}

/// <summary>
/// 语法配色:从当前界面主题的种子色或 <see cref="VelaThemeTokens" /> 派生,与终端配色、界面令牌同源。
/// </summary>
public sealed record SyntaxPalette(
    ColorRgba Background,
    ColorRgba Default,
    ColorRgba Comment,
    ColorRgba String,
    ColorRgba Keyword,
    ColorRgba Number,
    ColorRgba Variable,
    ColorRgba Function,
    ColorRgba Type,
    ColorRgba Error,
    ColorRgba Link)
{
    /// <summary>每个语法角色压在编辑器底色上的最低对比度(WCAG 图形/组件档 3:1)。</summary>
    public const double MinimumContrast = 3.0;

    /// <summary>按运行期 <see cref="VelaUiHost.ThemeState" /> 派生的当前语法配色板。</summary>
    public static SyntaxPalette Current => From(VelaUiHost.ThemeState.Tokens.Peek());

    /// <summary>从 <see cref="VelaThemeTokens" /> 派生语法配色。</summary>
    public static SyntaxPalette From(VelaThemeTokens tokens)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        ColorRgba background = tokens.BgTerminal;
        ColorRgba text = tokens.TextPrimary;
        ColorRgba yellow = tokens.ShellYellow;
        ColorRgba warning = tokens.Warning;
        ColorRgba error = tokens.Error;
        ColorRgba info = tokens.Info;
        ColorRgba variable = warning == yellow ? Blend(warning, error, 0.5) : warning;

        ColorRgba Readable(ColorRgba color) => EnsureReadable(color, background, text);
        return new(
            Background: background,
            Default: text,
            Comment: Readable(tokens.TextTertiary),
            String: Readable(yellow),
            Keyword: Readable(tokens.ShellMagenta),
            Number: Readable(tokens.Accent),
            Variable: Readable(variable),
            Function: Readable(tokens.StatusConnected),
            Type: Readable(info),
            Error: Readable(error),
            Link: Readable(info));
    }

    /// <summary>从界面主题派生语法配色;不够 <see cref="MinimumContrast" /> 的角色向正文色靠拢到够为止。</summary>
    public static SyntaxPalette From(UiTheme theme)
    {
        ArgumentNullException.ThrowIfNull(theme);
        UiThemePalette p = theme.Palette;
        ColorRgba background = Parse(p.BgTerminal);
        ColorRgba text = Parse(p.TextPrimary);
        ColorRgba yellow = Parse(p.Yellow);
        ColorRgba warning = Parse(p.Warning);
        ColorRgba error = Parse(p.Error);
        ColorRgba info = Parse(p.Info);

        ColorRgba variable = warning == yellow ? Blend(warning, error, 0.5) : warning;

        ColorRgba Readable(ColorRgba color) => EnsureReadable(color, background, text);
        return new(
            Background: background,
            Default: text,
            Comment: Readable(Parse(p.TextTertiary)),
            String: Readable(yellow),
            Keyword: Readable(Parse(p.Magenta)),
            Number: Readable(Parse(p.Accent)),
            Variable: Readable(variable),
            Function: Readable(Parse(p.Success)),
            Type: Readable(info),
            Error: Readable(error),
            Link: Readable(info));
    }

    /// <summary>把语法定义里的命名颜色归到调色板角色。</summary>
    public ColorRgba? ForRole(string? name) => name switch
    {
        null => null,
        "Comment" or "Comments" or "XmlDoc" or "DocComment" or "Debug" or "BlockQuote"
            or "CommentTags" or "JavaDocTags" or "XmlString" or "KnownDocTags" or "XmlPunctuation" => Comment,
        "String" or "Strings" or "Char" or "Character" or "StringInterpolation" or "Regex"
            or "AttributeValue" or "Code" or "DateLiteral" or "Value" => String,
        "Keyword" or "Keywords" or "ControlFlow" or "ExceptionKeywords" or "GotoKeywords"
            or "ThisOrBaseReference" or "NullOrValueKeywords" or "ContextKeywords"
            or "ReferenceTypeKeywords" or "ValueTypeKeywords" or "OperatorKeywords"
            or "ParameterModifiers" or "Modifiers" or "Visibility" or "NamespaceKeywords"
            or "TrueFalse" or "SemanticKeywords" or "CompoundKeywords" or "This" or "LoopKeywords"
            or "JumpKeywords" or "ExceptionHandling" or "CheckedKeyword" or "UnsafeKeywords"
            or "GetSetAddRemove" or "AccessKeywords" or "SelectionStatements" or "IterationStatements"
            or "ExceptionHandlingStatements" or "JumpStatements" or "AccessModifiers"
            or "ControlStatements" or "FunctionKeywords" or "JavaScriptKeyWords" or "Friend"
            or "Namespace" or "Package" or "StrongEmphasis" => Keyword,
        "Number" or "NumberLiteral" or "Digits" or "Constant" or "Constants" or "Bool" or "Null"
            or "BooleanConstants" or "Literals" or "JavaScriptLiterals" => Number,
        "Variable" or "Variables" or "AttributeName" or "FieldName" or "Key" or "Entity"
            or "Entities" or "EntityReference" or "Attributes" or "UnknownAttribute" or "Property"
            or "Class" or "Emphasis" or "Warning" => Variable,
        "Function" or "MethodCall" or "MethodName" or "FunctionCall" or "Command" or "Preprocessor"
            or "Section" or "Heading" or "Heading1" or "Heading2" or "Heading3" or "Heading4"
            or "Heading5" or "Heading6" or "Success" or "JavaScriptGlobalFunctions"
            or "JavaScriptIntrinsics" or "Selector" or "AddedText" or "Image" => Function,
        "Type" or "TypeKeywords" or "XmlTag" or "CData" or "DocType" or "XmlDeclaration"
            or "TagName" or "ElementName" or "ValueTypes" or "ReferenceTypes" or "OtherTypes"
            or "Void" or "DataTypes" or "HtmlTag" or "Tags" or "ScriptTag" or "JavaScriptTag"
            or "JScriptTag" or "VBScriptTag" or "UnknownScriptTag" or "ASPSectionStartEndTags"
            or "Position" or "Header" or "FileName" or "Info" => Type,
        "Error" or "Errors" or "Invalid" or "RemovedText" or "BrokenEntity" => Error,
        "Link" or "Url" or "Hyperlink" => Link,
        "Punctuation" or "Operator" or "Operators" or "Text" or "Default" or "CurlyBraces"
            or "Colon" or "Slash" or "Assignment" or "LineBreak" or "ASPSection" or "UnchangedText" => Default,
        _ => null,
    };

    /// <summary>WCAG 相对对比度(1:1 ~ 21:1)。</summary>
    public static double Contrast(ColorRgba a, ColorRgba b) => VelaThemeBridge.ContrastRatio(a, b);

    private static ColorRgba EnsureReadable(ColorRgba color, ColorRgba background, ColorRgba text)
    {
        for (int step = 0; step <= 10; step++)
        {
            ColorRgba candidate = Blend(text, color, step / 10.0);
            if (Contrast(candidate, background) >= MinimumContrast)
            {
                return candidate;
            }
        }
        return text;
    }

    private static ColorRgba Blend(ColorRgba top, ColorRgba bottom, double ratio) =>
        VelaThemeBridge.Blend(top, bottom, ratio);

    private static ColorRgba Parse(string hex) =>
        ColorHex.TryParseHex(hex, out ColorRgba color)
            ? new ColorRgba(color.R, color.G, color.B, 255)
            : throw new ArgumentException($"Invalid theme color literal: '{hex}'.", nameof(hex));
}
