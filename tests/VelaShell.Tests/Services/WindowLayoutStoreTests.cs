using System.Collections.Concurrent;
using System.Text.Json;
using NSubstitute;
using VelaShell.Core.Data;
using VelaShell.Services;
using VelaShell.Tests.TestSupport;
using WowUI.Desktop;
using WowUI.Platform.Abstractions;
using WowUI.Platform.Desktop;

namespace VelaShell.Tests.Services;

/// <summary>
/// 非模态工具窗口(任务管理器、资源监视、链路追踪、插件管理、审计日志、回放中心)的尺寸与位置记忆。
/// </summary>
[TestClass]
[TestCategory("WindowPlacement")]
public sealed class WindowLayoutStoreTests
{
    [TestMethod]
    public void Capture_NormalState_RecordsSizeAndView()
    {
        INativeDesktopWindow window = CreateFakeWindow(900f, 600f, WindowVisualState.Normal);

        WindowLayout layout = WindowLayoutStore.Capture(window, view: "Icons", previous: null);

        Assert.AreEqual(900, layout.Width);
        Assert.AreEqual(600, layout.Height);
        Assert.AreEqual("Icons", layout.View);
        Assert.IsFalse(layout.Maximized);
    }

    /// <summary>最大化时关掉:那时的尺寸是整屏,都沿用上次普通态记下的。</summary>
    [TestMethod]
    public void Capture_Maximized_KeepsThePreviousNormalBounds()
    {
        INativeDesktopWindow window = CreateFakeWindow(1920f, 1080f, WindowVisualState.Maximized);
        WindowLayout previous = new() { Width = 800, Height = 500, X = 300, Y = 200 };

        WindowLayout layout = WindowLayoutStore.Capture(window, view: null, previous);

        Assert.IsTrue(layout.Maximized);
        Assert.AreEqual(800, layout.Width);
        Assert.AreEqual(500, layout.Height);
        Assert.AreEqual(300, layout.X);
        Assert.AreEqual(200, layout.Y);
    }

    [TestMethod]
    public void Apply_ValidLayout_ResizesAndMaximizesWindow()
    {
        INativeDesktopWindow window = CreateFakeWindow(700f, 500f, WindowVisualState.Normal);
        WindowLayout layout = new() { Width = 800, Height = 520, Maximized = true };

        WindowLayoutStore.Apply(window, layout, restorePosition: false);

        _ = window.Received(1).SetClientSize(800, 520);
        window.Received(1).Maximize();
    }

    [TestMethod]
    public void Apply_LegacyRecordWithoutPosition_OnlySizes()
    {
        INativeDesktopWindow window = CreateFakeWindow(700f, 500f, WindowVisualState.Normal);
        WindowLayout legacy = JsonSerializer.Deserialize<WindowLayout>("""{"Width":820,"Height":540,"Maximized":false}""")!;

        WindowLayoutStore.Apply(window, legacy, restorePosition: true);

        Assert.IsNull(legacy.X);
        Assert.IsNull(legacy.Y);
        _ = window.Received(1).SetClientSize(820, 540);
        window.DidNotReceive().Maximize();
    }

    [TestMethod]
    public void ApplyToOpenOptions_ClampsBelowMinimumSize()
    {
        var options = new WowUIWindowOpenOptions { Width = 700, Height = 500 };

        WindowLayoutStore.ApplyToOpenOptions(new() { Width = 120, Height = 80 }, options, minWidth: 320, minHeight: 200);

        Assert.AreEqual(320, options.Width);
        Assert.AreEqual(200, options.Height);
    }

    /// <summary>挂上记忆的窗口会话关掉时写回尺寸;下一扇同类窗口打开时恢复上次保存的尺寸。</summary>
    [TestMethod]
    public Task Remember_ClosingSavesAndTheNextSessionRestoresSize() => HeadlessUi.RunOnUiAsync(async ui =>
    {
        MemoryStore store = new();
        WindowLayoutStore layouts = new(store);

        await layouts.RememberAsync("auditLog", ui.Session);
        _ = ui.Session.TryClose();
        await store.WaitForWriteAsync("auditLog");

        WindowLayout? persisted = await layouts.LoadAsync("auditLog");
        Assert.IsNotNull(persisted);
        Assert.AreEqual(760, persisted.Width);
        Assert.AreEqual(540, persisted.Height);
        Assert.IsFalse(persisted.Maximized);

        using (var second = WowUiTestSession.Create(width: 600, height: 400))
        {
            await layouts.RememberAsync("auditLog", second.Session);
            Assert.AreEqual(760f, second.Session.Window.LogicalWidth, 1f);
            Assert.AreEqual(540f, second.Session.Window.LogicalHeight, 1f);
        }
    }, width: 760, height: 540);

    private static INativeDesktopWindow CreateFakeWindow(float width, float height, WindowVisualState state)
    {
        INativeDesktopWindow window = Substitute.For<INativeDesktopWindow>();
        window.LogicalWidth.Returns(width);
        window.LogicalHeight.Returns(height);
        window.WindowState.Returns(state);
        window.ScaleFactor.Returns(1f);
        window.NativeWindowHandle.Returns(nint.Zero);
        return window;
    }

    /// <summary>按 JSON 往返存取的内存文档存储,与 SonnetDB 一样每次读出新对象。</summary>
    private sealed class MemoryStore : IAppDataStore
    {
        private readonly ConcurrentDictionary<string, string> _rows = new();
        private readonly ConcurrentDictionary<string, TaskCompletionSource> _written = new();

        public Task WaitForWriteAsync(string id) =>
            _written.GetOrAdd(id, _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).Task
                    .WaitAsync(TimeSpan.FromSeconds(5));

        public Task<T?> GetAsync<T>(string collection, string id, CancellationToken cancellationToken = default) where T : class =>
            Task.FromResult(_rows.TryGetValue($"{collection}/{id}", out string? json) ? JsonSerializer.Deserialize<T>(json) : null);

        public Task<List<T>> GetAllAsync<T>(string collection, CancellationToken cancellationToken = default) where T : class =>
            Task.FromResult(_rows.Where(r => r.Key.StartsWith(collection + "/", StringComparison.Ordinal))
                                 .Select(r => JsonSerializer.Deserialize<T>(r.Value)!).ToList());

        public Task UpsertAsync<T>(string collection, string id, T value, CancellationToken cancellationToken = default) where T : class
        {
            _rows[$"{collection}/{id}"] = JsonSerializer.Serialize(value);
            _written.GetOrAdd(id, _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
            return Task.CompletedTask;
        }

        public Task DeleteAsync(string collection, string id, CancellationToken cancellationToken = default)
        {
            _rows.TryRemove($"{collection}/{id}", out _);
            return Task.CompletedTask;
        }
    }
}
