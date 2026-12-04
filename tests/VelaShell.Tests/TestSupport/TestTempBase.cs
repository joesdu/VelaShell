using VelaShell.Services;

namespace VelaShell.Tests.TestSupport;

/// <summary>
/// 把宿主临时副本的公共父目录(<see cref="BuiltInEditTempFiles.TempBase" />,以及它下面的 <c>remote-edit</c> / <c>builtin-edit</c>)
/// 换到这次测试运行独占的目录。
/// </summary>
/// <remarks>
/// 真实的 <c>%TEMP%/VelaShell/remote-edit</c> 会在宿主启动时被扫描,里面的草稿逐份列进消息中心。
/// 测试以前直接写在那里:<c>ReopeningWithUnuploadedChanges_KeepsTheLocalDraft</c> 故意让回传一直失败,收尾时按规则保留草稿,
/// 于是每跑一次测试,开发者的消息中心就多一条「外部编辑的改动没传回服务器」(/etc/app.conf,内容是 my unsaved work)。
/// 由 <see cref="ModuleInit" /> 在任何测试碰到这两个类之前调用。
/// </remarks>
[TestClass]
public static class TestTempBase
{
    private const string Prefix = "vela-tests-tempbase-";

    /// <summary>崩溃、被强杀的运行来不及清理;这么久之前的同类目录在下次运行开始时顺手清掉(时限内的可能是另一个正在跑的测试进程)。</summary>
    private static readonly TimeSpan LeftoverAfter = TimeSpan.FromDays(1);

    /// <summary>这次运行用的目录;<see cref="Initialize" /> 之前为 null。</summary>
    public static string? Path { get; private set; }

    /// <summary>设好 <see cref="BuiltInEditTempFiles.TempBaseOverrideKey" />。必须早于第一次访问 <see cref="BuiltInEditTempFiles" />。</summary>
    internal static void Initialize()
    {
        if (Path is not null)
        {
            return;
        }
        SweepLeftovers();
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), Prefix + Guid.NewGuid().ToString("N")[..12]);
        AppContext.SetData(BuiltInEditTempFiles.TempBaseOverrideKey, Path);
    }

    /// <summary>整套测试跑完删掉这次的目录(里面刻意留下的草稿也一起删)。</summary>
    [AssemblyCleanup]
    public static void Cleanup()
    {
        if (Path is { } path)
        {
            TryDelete(new DirectoryInfo(path));
        }
    }

    private static void SweepLeftovers()
    {
        try
        {
            foreach (DirectoryInfo directory in new DirectoryInfo(System.IO.Path.GetTempPath()).EnumerateDirectories(Prefix + "*"))
            {
                if (DateTime.UtcNow - directory.LastWriteTimeUtc > LeftoverAfter)
                {
                    TryDelete(directory);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 扫不了就算了:只是 %TEMP% 里多几个没人看的目录。
        }
    }

    private static void TryDelete(DirectoryInfo directory)
    {
        try
        {
            if (directory.Exists)
            {
                directory.Delete(recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 被占用就留给下一次运行的 SweepLeftovers。
        }
    }
}
