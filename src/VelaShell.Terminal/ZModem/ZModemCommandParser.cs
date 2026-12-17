using VelaShell.Core.ZModem;

namespace VelaShell.Terminal.ZModem;

/// <summary>
/// 轻量级 <c>rz</c>/<c>sz</c> 命令行意图识别器:仅用于为用户刚敲过的 <c>rz</c>/<c>sz</c>
/// 授予短暂的检测器尾锚定放宽窗(加分信号,非硬门槛 —— 脚本/别名/堡垒机菜单吐出的引导照样可自动识别)。
/// </summary>
public static class ZModemCommandParser
{
    /// <summary>识别提交的一行命令是否是 <c>rz</c>/<c>sz</c>(支持常见前缀如 <c>sudo</c>、<c>env</c> 与绝对路径)。</summary>
    public static ZModemDirection? TryParse(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
        {
            return null;
        }
        string[] tokens = commandLine.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        int index = 0;

        // 跳过环境变量赋值(如 LC_ALL=C sz foo)与 sudo / env / command 前缀。
        while (index < tokens.Length)
        {
            string token = tokens[index];
            if (token.Contains('=', StringComparison.Ordinal) && !token.StartsWith('-'))
            {
                index++;
                continue;
            }
            if (token is "sudo" or "env" or "command" or "exec")
            {
                index++;
                // 跳过 sudo/env 的短选项(如 sudo -u root / sudo -E)。
                while (index < tokens.Length && tokens[index].StartsWith('-'))
                {
                    string flag = tokens[index++];
                    if (flag is "-u" or "-g" or "-C" && index < tokens.Length)
                    {
                        index++;
                    }
                }
                continue;
            }
            break;
        }

        if (index >= tokens.Length)
        {
            return null;
        }

        string cmd = tokens[index];
        int slash = Math.Max(cmd.LastIndexOf('/'), cmd.LastIndexOf('\\'));
        if (slash >= 0)
        {
            cmd = cmd[(slash + 1)..];
        }

        return cmd switch
        {
            "sz" or "lsz" => ZModemDirection.Receive,
            "rz" or "lrz" => ZModemDirection.Send,
            _ => null
        };
    }
}
