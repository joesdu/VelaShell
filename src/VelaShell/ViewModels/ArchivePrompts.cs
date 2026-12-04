using VelaShell.Core.Archives;
using VelaShell.Core.Resources;

namespace VelaShell.ViewModels;

/// <summary>压缩弹窗里能不能设密码、设了是什么效果。</summary>
public enum ArchivePasswordSupport
{
    /// <summary>这个格式没有加密(tar / tar.gz)。</summary>
    None,

    /// <summary>zip:AES-256,可改用传统加密兼容旧工具;文件名不加密。</summary>
    Zip,

    /// <summary>RAR(WinRAR):AES-256,连文件名一起加密。</summary>
    Rar,
}

/// <summary>「压缩为」弹窗的参数。</summary>
/// <param name="Title">标题(带格式名)。</param>
/// <param name="SuggestedPath">预填的文件名或路径。</param>
/// <param name="Password">能不能设密码。</param>
/// <param name="Remote">在服务器上压缩:密码限可打印 ASCII,并提示会在服务器的进程列表里出现。</param>
public sealed record ArchiveCompressPrompt(string Title, string SuggestedPath, ArchivePasswordSupport Password, bool Remote);

/// <summary>「压缩为」弹窗的结果。</summary>
/// <param name="Path">填的文件名或路径(未规整)。</param>
/// <param name="Encryption">设了密码时的加密设置;没设为 null。</param>
public sealed record ArchiveCompressAnswer(string Path, ArchiveEncryption? Encryption);

/// <summary>解压时问密码的弹窗参数。</summary>
/// <param name="ArchiveName">压缩包的名字。</param>
/// <param name="Retry">上一次填的密码不对。</param>
/// <param name="Remote">在服务器上解压:密码限可打印 ASCII,并提示会在服务器的进程列表里出现。</param>
public sealed record ArchivePasswordPrompt(string ArchiveName, bool Retry, bool Remote);

/// <summary>两个文件栏共用的解压结果文案。</summary>
internal static class ArchiveMessages
{
    /// <summary>一边是文件夹、一边不是的同名项没有替换:点名前三个。</summary>
    public static string Mismatched(IReadOnlyList<string> items)
    {
        string sample = string.Join(", ", items.Take(3)) + (items.Count > 3 ? ", …" : string.Empty);
        return Strings.Format("Archive_MismatchedKept", items.Count, sample);
    }
}

/// <summary>两个文件栏共用的弹窗流程。</summary>
internal static class ArchivePromptFlow
{
    /// <summary>
    /// 问压缩包的名字(以及可选的密码):视图接了 <paramref name="compress" /> 就用它,否则退回单行输入(不加密)。
    /// 用户取消或什么都没填时为 null。
    /// </summary>
    public static async Task<ArchiveCompressAnswer?> AskAsync(
        Func<ArchiveCompressPrompt, Task<ArchiveCompressAnswer?>>? compress,
        Func<string, string, Task<string?>>? text,
        ArchiveCompressPrompt prompt)
    {
        if (compress is not null)
        {
            ArchiveCompressAnswer? answer = await compress(prompt);
            return answer is null || string.IsNullOrWhiteSpace(answer.Path) ? null : answer;
        }
        if (text is null)
        {
            return null;
        }
        string? input = await text(prompt.Title, prompt.SuggestedPath);
        return string.IsNullOrWhiteSpace(input) ? null : new ArchiveCompressAnswer(input, null);
    }
}

/// <summary>一次解压的结论在密码上意味着什么。</summary>
internal enum ArchivePasswordState
{
    /// <summary>与密码无关(完成、失败、取消……)。</summary>
    None,

    /// <summary>包有密码,还没给。</summary>
    Required,

    /// <summary>给的密码不对。</summary>
    Wrong,
}

/// <summary>同一批解压里上一个包用对了的密码:下一个包要密码时先悄悄试它,不对再问(一批包常是同一个密码)。只在内存里、只活一批。</summary>
internal sealed class ArchivePasswordMemo
{
    public string? Last { get; set; }
}

/// <summary>解压时的密码流程:要密码就问,错了再问,用户取消就跳过这个包。</summary>
internal static class ArchivePasswordFlow
{
    /// <summary>
    /// 跑 <paramref name="run" />(参数 = 密码,null 表示先不给);包要密码时先试 <paramref name="memo" /> 里的,再问用户。
    /// 返回最后一次的结论;<c>Skipped</c> 为 true 表示用户在问密码时取消了(这个包跳过,不算失败)。
    /// </summary>
    public static async Task<(T Outcome, bool Skipped)> RunAsync<T>(
        Func<string?, Task<T>> run,
        Func<T, ArchivePasswordState> classify,
        Func<ArchivePasswordPrompt, Task<string?>>? prompt,
        string archiveName,
        bool remote,
        ArchivePasswordMemo memo)
    {
        string? password = null;
        bool silent = false;
        while (true)
        {
            T outcome = await run(password);
            ArchivePasswordState state = classify(outcome);
            if (state == ArchivePasswordState.None)
            {
                if (password is not null)
                {
                    memo.Last = password;
                }
                return (outcome, false);
            }
            if (state == ArchivePasswordState.Required && password is null && memo.Last is { } last
                && (!remote || ArchiveEncryption.IsRemotePassable(last)))
            {
                password = last;
                silent = true;
                continue;
            }
            if (prompt is null)
            {
                return (outcome, false);
            }
            // 悄悄试的上一个密码不对,不算用户填错:照「要密码」问,不提示「密码不正确」。
            bool retry = state == ArchivePasswordState.Wrong && !silent;
            silent = false;
            string? typed = await prompt(new ArchivePasswordPrompt(archiveName, retry, remote));
            if (string.IsNullOrEmpty(typed))
            {
                return (outcome, true);
            }
            password = typed;
        }
    }
}
