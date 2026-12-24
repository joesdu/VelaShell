using System.Text.RegularExpressions;

namespace VelaShell.Services;

/// <summary>外部 Markdown:不执行 HTML、不读取远程图片,仅保留 https 链接（零 Markdig 依赖，适配 WowUI <c>ArcMarkdown</c>）。</summary>
internal static partial class RemoteMarkdown
{
    /// <summary>清洗来自远端的 Markdown 文本：移除图片与原始 HTML 标签，剥离非 https 链接。</summary>
    public static string Sanitize(string? body)
    {
        if (string.IsNullOrEmpty(body))
        {
            return string.Empty;
        }
        // 移除图片语法 ![alt](url) -> alt
        string result = ImageRegex().Replace(body, static m => m.Groups[1].Value);
        // 仅保留 https 链接；其余协议剥离目标地址仅保留文字
        result = LinkRegex().Replace(result, static m =>
            IsAllowedLink(m.Groups[2].Value.Trim()) ? m.Value : m.Groups[1].Value);
        // 去除尖括号里的非 https 自动链接和原始 HTML 标签
        result = AutoLinkOrTagRegex().Replace(result, static m =>
        {
            string inner = m.Groups[1].Value.Trim();
            return IsAllowedLink(inner) ? m.Value : string.Empty;
        });
        return result;
    }

    /// <summary>返回链接地址是否为允许打开的 <c>https://</c> 地址。</summary>
    public static bool IsAllowedLink(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) && uri.Scheme == Uri.UriSchemeHttps;

    [GeneratedRegex(@"!\[([^\]]*)\]\(([^)]*)\)", RegexOptions.CultureInvariant)]
    private static partial Regex ImageRegex();

    [GeneratedRegex(@"\[([^\]]+)\]\(([^)]+)\)", RegexOptions.CultureInvariant)]
    private static partial Regex LinkRegex();

    [GeneratedRegex(@"<([^>\r\n]+)>", RegexOptions.CultureInvariant)]
    private static partial Regex AutoLinkOrTagRegex();
}
