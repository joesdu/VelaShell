using WowUI.ArcDesign;
using WowUI.Style;

namespace VelaShell.Plugin.Ai.Ui;

/// <summary>Highlighted token span within a single line of source code.</summary>
internal readonly record struct HighlightSpan(int Start, int Length, ArcSyntaxTokenKind Kind, ColorRgba Color);

/// <summary>
/// Zero-reflection syntax highlighter backed by <see cref="ArcSyntaxHighlighter"/>.
/// Maps file paths/extensions to <see cref="ArcSyntaxLanguage"/> and resolves semantic colors from <see cref="ArcGlobalToken"/>.
/// </summary>
internal static class SyntaxHighlighter
{
    /// <summary>Skip highlighting lines longer than this threshold (minified bundles, base64 dumps).</summary>
    internal const int MaxLineLength = 2000;

    /// <summary>Skip highlighting files with more lines than this threshold.</summary>
    internal const int MaxLines = 10_000;

    /// <summary>Detects an <see cref="ArcSyntaxLanguage"/> from a file path or extension; returns null for unknown files.</summary>
    public static ArcSyntaxLanguage? LanguageForPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }
        string ext = Path.GetExtension(path);
        if (string.IsNullOrEmpty(ext))
        {
            return null;
        }
        return ext.ToLowerInvariant() switch
        {
            ".cs" or ".csx" => ArcSyntaxLanguage.CSharp,
            ".ts" or ".tsx" or ".mts" or ".cts" => ArcSyntaxLanguage.TypeScript,
            ".js" or ".jsx" or ".mjs" or ".cjs" => ArcSyntaxLanguage.JavaScript,
            ".json" or ".jsonc" => ArcSyntaxLanguage.Json,
            ".xml" or ".csproj" or ".props" or ".targets" or ".html" or ".htm" or ".svg" or ".wowui" => ArcSyntaxLanguage.Xml,
            ".css" or ".less" or ".scss" => ArcSyntaxLanguage.Css,
            ".sql" => ArcSyntaxLanguage.Sql,
            ".py" => ArcSyntaxLanguage.Python,
            ".md" or ".markdown" => ArcSyntaxLanguage.Markdown,
            _ => null
        };
    }

    /// <summary>Returns the syntax color for <paramref name="kind"/> under light or dark theme.</summary>
    public static ColorRgba ColorFor(ArcSyntaxTokenKind kind, bool isDark)
    {
        ArcGlobalToken token = (isDark ? ArcThemeConfig.DarkDefault : ArcThemeConfig.LightDefault).ResolveArcToken();
        return ColorFor(kind, in token);
    }

    /// <summary>Returns the syntax color for <paramref name="kind"/> derived from <paramref name="token"/>.</summary>
    public static ColorRgba ColorFor(ArcSyntaxTokenKind kind, in ArcGlobalToken token) => kind switch
    {
        ArcSyntaxTokenKind.Keyword => token.Accent,
        ArcSyntaxTokenKind.Type => token.Info,
        ArcSyntaxTokenKind.StringLiteral => token.Success,
        ArcSyntaxTokenKind.Number => token.Warning,
        ArcSyntaxTokenKind.Comment => token.TextMuted,
        ArcSyntaxTokenKind.Operator => token.TextSecondary,
        ArcSyntaxTokenKind.Punctuation => token.TextSecondary,
        ArcSyntaxTokenKind.Property => token.Series3,
        ArcSyntaxTokenKind.Tag => token.Danger,
        _ => token.Foreground
    };

    /// <summary>Tokenizes every line in <paramref name="lines"/> for <paramref name="path"/>; returns null when unsupported or over limits.</summary>
    public static IReadOnlyList<HighlightSpan>[]? HighlightLines(IReadOnlyList<string> lines, string? path, bool isDark)
    {
        if (lines.Count > MaxLines || LanguageForPath(path) is not { } language)
        {
            return null;
        }
        ArcGlobalToken token = (isDark ? ArcThemeConfig.DarkDefault : ArcThemeConfig.LightDefault).ResolveArcToken();
        var result = new IReadOnlyList<HighlightSpan>[lines.Count];
        for (int i = 0; i < lines.Count; i++)
        {
            string line = lines[i];
            if (line.Length == 0 || line.Length > MaxLineLength)
            {
                result[i] = [];
                continue;
            }
            IReadOnlyList<ArcSyntaxSpan> tokens = ArcSyntaxHighlighter.TokenizeLine(line, language);
            if (tokens.Count == 0)
            {
                result[i] = [];
                continue;
            }
            var spans = new HighlightSpan[tokens.Count];
            for (int t = 0; t < tokens.Count; t++)
            {
                ArcSyntaxSpan tok = tokens[t];
                spans[t] = new HighlightSpan(tok.Start, tok.Length, tok.Kind, ColorFor(tok.Kind, in token));
            }
            result[i] = spans;
        }
        return result;
    }
}
