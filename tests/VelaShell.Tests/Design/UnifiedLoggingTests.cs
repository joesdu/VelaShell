using System.Text.RegularExpressions;

namespace VelaShell.Tests.Design;

/// <summary>
/// 宿主里写日志一律经 <c>ILogger</c>(<c>AppLog.For(...)</c> 或注入的 <c>ILogger&lt;T&gt;</c>),不许再冒出 <c>Trace.WriteLine</c> / <c>Debug.WriteLine</c>。
/// </summary>
/// <remarks>
/// 2026-12-01 把全仓约 290 处 <c>Trace.WriteLine("[标签] …")</c> 收成了 <c>ILogger</c>(plan.md §367):有级别、能按类别分流到不同文件,
/// 测试里也能直接接住。新代码要是又写回 <c>Trace.WriteLine</c>,虽然 <c>TraceToLogListener</c> 兜得住、照样落盘,
/// 但类别全成了 <c>Trace</c>、级别全成了 Information,按模块筛日志与诊断包的分流都对它失效。
/// <para>
/// 不扫的:<c>VelaShell.PluginHost</c>(隔离插件宿主进程,只依赖 SDK,引用不到 <c>AppLog</c>)、<c>VelaShell.Ssh</c> 与
/// <c>VelaShell.XServer</c>(净室库,不写宿主日志)、注释里的提及。
/// </para>
/// </remarks>
[TestClass]
[TestCategory("Design")]
public sealed partial class UnifiedLoggingTests
{
    private static readonly string[] SkippedProjects = ["VelaShell.PluginHost", "VelaShell.Ssh", "VelaShell.XServer"];

    [GeneratedRegex(@"\b(?:System\.Diagnostics\.)?(?:Trace|Debug)\.(?:WriteLine|Write|WriteIf|WriteLineIf|TraceInformation|TraceWarning|TraceError)\s*\(")]
    private static partial Regex RawTraceCall { get; }

    [GeneratedRegex(@"\busing\s+Serilog\b|\bSerilog\.")]
    private static partial Regex DirectSerilogReference { get; }

    [TestMethod]
    public void HostCode_LogsThroughILogger_NotTraceOrDebug()
    {
        string root = SourceRoot();
        List<string> offenders = [];
        int scanned = 0;
        foreach (string file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(root, file);
            string project = relative.Split(Path.DirectorySeparatorChar)[0];
            if (SkippedProjects.Contains(project, StringComparer.Ordinal)
                || relative.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                || relative.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            {
                continue;
            }
            scanned++;
            bool isBootstrap = Path.GetFileName(file) == "DiagnosticLog.cs";
            string[] lines = File.ReadAllLines(file);
            for (int i = 0; i < lines.Length; i++)
            {
                string code = StripComment(lines[i]);
                if (RawTraceCall.IsMatch(code) || (!isBootstrap && DirectSerilogReference.IsMatch(code)))
                {
                    offenders.Add($"  {relative}:{i + 1}: {lines[i].Trim()}");
                }
            }
        }

        Assert.IsGreaterThanOrEqualTo(300, scanned, $"只扫到 {scanned} 个 C# 文件,扫描八成失效了。");
        Assert.IsEmpty(offenders,
            "以下代码直接写 Trace / Debug 或绕过 ILogger 直接调 Serilog(Serilog 只在 DiagnosticLog.cs 装配管道)。改成类里的 private static readonly ILogger Log = AppLog.For(\"类别\"); 再 Log.LogWarning(\"… {Name}\", value)(见 velashell-docs host/architecture.md §11):\n"
            + string.Join("\n", offenders));
    }

    /// <summary>去掉一行里的 <c>//</c> 注释;<c>///</c> 与 <c>*</c> 开头的整行算注释。</summary>
    private static string StripComment(string line)
    {
        string trimmed = line.TrimStart();
        if (trimmed.StartsWith("//", StringComparison.Ordinal) || trimmed.StartsWith('*'))
        {
            return "";
        }
        int comment = line.IndexOf("//", StringComparison.Ordinal);
        return comment >= 0 ? line[..comment] : line;
    }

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
