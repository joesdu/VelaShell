using System.Runtime.CompilerServices;
using ReactiveUI.Builder;
using ReactiveUI.Primitives.Concurrency;

// 本程序集的 UI 测试共用全局运行期宿主状态(VelaUiHost / VelaUiDispatcher / LocalizedStrings /
// 临时目录根),因此禁止程序集内并发执行测试,避免不同测试的 WowUiTestSession 相互覆写宿主状态。
[assembly: DoNotParallelize]

namespace VelaShell.Tests;

internal static class ModuleInit
{
    [ModuleInitializer]
    internal static void Initialize()
    {
        // 最先做:之后任何代码一碰 BuiltInEditTempFiles / RemoteEditSessionManager,临时根就定死了。
        TestSupport.TestTempBase.Initialize();
        try
        {
            RxAppBuilder.CreateReactiveUIBuilder()
                .WithMainThreadScheduler(CurrentThreadSequencer.Instance)
                .WithCoreServices()
                .BuildApp();
        }
        catch (InvalidOperationException)
        {
            // Already initialized by another path
        }
    }
}
