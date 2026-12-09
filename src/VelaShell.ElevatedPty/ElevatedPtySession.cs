using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Text;
using VelaShell.Infrastructure.Pty;
using static VelaShell.Infrastructure.Pty.ElevatedPtyProtocol;

namespace VelaShell.ElevatedPty;

/// <summary>
/// 握手之后的那一段:启动 shell,两个方向转发字节,任一端收场就把整棵进程树带走(#854)。
/// </summary>
/// <param name="pipe">已经握过手的管道。</param>
/// <param name="arguments">命令行参数。</param>
[SupportedOSPlatform("windows")]
internal sealed class ElevatedPtySession(NamedPipeClientStream pipe, ElevatedPtyHostArguments arguments)
{
    /// <summary>shell 退出后给 conhost 的排空窗口:与普通本地终端(ConPtyShellStream)相同的 300 ms。</summary>
    private static readonly TimeSpan DrainDelay = TimeSpan.FromMilliseconds(300);

    /// <summary>关掉伪控制台后,等输出泵把尾巴送完的上限。</summary>
    private static readonly TimeSpan OutputFlushTimeout = TimeSpan.FromSeconds(5);

    private readonly SemaphoreSlim _sendLock = new(1, 1);

    /// <summary>跑完整个会话,返回进程退出码。</summary>
    public async Task<int> RunAsync()
    {
        if (ResolveTrustedShellPath(arguments.ShellId) is not { } executable)
        {
            await SendAsync(FrameType.Failed, Encoding.UTF8.GetBytes(
                $"'{arguments.ShellId}' was not found in a location only administrators can write to "
                + "(System32, Program Files, or a protected Microsoft.PowerShell WindowsApps package), so it cannot be started as administrator.")).ConfigureAwait(false);
            return Program.ExitCodes.ShellFailed;
        }

        string workingDirectory = arguments.ResolveWorkingDirectory();
        PseudoConsoleProcess pty;
        try
        {
            pty = PseudoConsoleProcess.Start(
                BuildShellCommandLine(arguments.ShellId, executable, workingDirectory),
                workingDirectory,
                arguments.Columns,
                arguments.Rows);
        }
        catch (Exception ex)
        {
            await SendAsync(FrameType.Failed, Encoding.UTF8.GetBytes(ex.Message)).ConfigureAwait(false);
            return Program.ExitCodes.ShellFailed;
        }

        try
        {
            // 先订上退出:WaitForExitAsync 会立刻打开进程句柄,之后才拿得到退出码。
            Task exited = pty.Process.WaitForExitAsync();
            if (!await SendAsync(FrameType.Started, EncodeInt32(pty.Process.Id)).ConfigureAwait(false))
            {
                return Program.ExitCodes.Ok;
            }

            Task output = PumpOutputAsync(pty);
            Task input = PumpInputAsync(pty);
            Task first = await Task.WhenAny(exited, input).ConfigureAwait(false);
            if (first == exited)
            {
                // shell 自己退了(exit、崩溃):排空尾部输出,报退出码,然后收场。
                await Task.Delay(DrainDelay).ConfigureAwait(false);
                pty.CloseConsole();
                // 最多等这么久;超时或输出泵出错都照样往下报退出码(SuppressThrowing 吞掉的就是这两种)。
                await output.WaitAsync(OutputFlushTimeout).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                await SendAsync(FrameType.Exited, EncodeInt32(ExitCodeOf(pty))).ConfigureAwait(false);
            }
            // 否则:主程序发了 Terminate,或者管道断了(主程序退出 / 崩溃)。下面的 finally 一样收场。
            return Program.ExitCodes.Ok;
        }
        finally
        {
            pty.TerminateTree();
            pty.CloseConsole();
            pty.ReleaseHandles();
        }
    }

    /// <summary>shell 输出 → Output 帧,直到读端断管。</summary>
    private async Task PumpOutputAsync(PseudoConsoleProcess pty)
    {
        byte[] buffer = new byte[16384];
        while (true)
        {
            int n;
            try
            {
                n = await pty.Output.ReadAsync(buffer).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                return;
            }
            if (n == 0 || !await SendAsync(FrameType.Output, buffer.AsSpan(0, n).ToArray()).ConfigureAwait(false))
            {
                return;
            }
        }
    }

    /// <summary>主程序的帧 → 伪控制台,直到 Terminate、管道断开或协议出错。</summary>
    private async Task PumpInputAsync(PseudoConsoleProcess pty)
    {
        while (true)
        {
            Frame? frame;
            try
            {
                frame = await ReadFrameAsync(pipe, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidDataException)
            {
                return;
            }
            switch (frame)
            {
                case null:
                case { Type: FrameType.Terminate }:
                    return;
                case { Type: FrameType.Input } input:
                    try
                    {
                        await pty.Input.WriteAsync(input.Payload).ConfigureAwait(false);
                        await pty.Input.FlushAsync().ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is IOException or ObjectDisposedException)
                    {
                        // shell 已退出:丢弃输入,退出那一支会收场。
                    }
                    break;
                case { Type: FrameType.Resize } resize when TryDecodeResize(resize.Payload, out int columns, out int rows):
                    pty.Resize(columns, rows);
                    break;
                default:
                    // 不认识的帧丢掉:不拿它当输入写进管理员 shell。
                    break;
            }
        }
    }

    /// <summary>发一帧;管道已断返回 false。</summary>
    private async Task<bool> SendAsync(FrameType type, byte[] payload)
    {
        byte[] frame = Encode(type, payload);
        await _sendLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await pipe.WriteAsync(frame).ConfigureAwait(false);
            await pipe.FlushAsync().ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            return false;
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private static int ExitCodeOf(PseudoConsoleProcess pty)
    {
        try
        {
            return pty.Process.ExitCode;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return -1;
        }
    }
}
