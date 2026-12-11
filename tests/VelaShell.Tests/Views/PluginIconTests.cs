using System.Buffers.Binary;
using System.Reflection;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SkiaSharp;
using VelaShell.Infrastructure.Plugins;
using VelaShell.Services.Plugins;
using VelaShell.Tests.TestSupport;
using VelaShell.ViewModels;
using VelaShell.Views;

namespace VelaShell.Tests.Views;

/// <summary>插件包根目录的 <c>icon.png</c>:不可信图片的核对、插件管理窗口里的显示、位图与文件的归还。</summary>
[TestClass]
[DoNotParallelize]
public sealed class PluginIconTests
{
    private static HeadlessUnitTestSession _session = null!;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vela-plugin-icon", Guid.NewGuid().ToString("N"));

    private string UserRoot => Path.Combine(_root, "plugins");

    [ClassInitialize]
    public static void ClassInit(TestContext _) =>
        _session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(PluginIconTests).Assembly);

    [TestCleanup]
    public void Cleanup()
    {
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, true);
        }
        catch (IOException)
        {
            // 留给临时目录。
        }
    }

    // ---- 文件核对 ----

    [TestMethod]
    public void Read_NoIcon_ReturnsNull()
    {
        Directory.CreateDirectory(_root);
        Assert.IsNull(PluginIconFile.Read(_root));
        // 同名的目录不是图标。
        Directory.CreateDirectory(Path.Combine(_root, PluginIconFile.FileName));
        Assert.IsNull(PluginIconFile.Read(_root));
    }

    [TestMethod]
    public void Read_ValidIcon_ReturnsTheFile()
    {
        byte[] png = Png(64, 64, SKColors.Red);
        WriteIcon(_root, png);
        byte[]? read = PluginIconFile.Read(_root);
        Assert.AreSequenceEqual(png, read!);
    }

    [TestMethod]
    public void Read_SizeLimit_IsInclusive()
    {
        byte[] png = Png(16, 16, SKColors.Red);
        Array.Resize(ref png, PluginIconFile.MaxBytes);
        WriteIcon(_root, png);
        Assert.IsNotNull(PluginIconFile.Read(_root));

        Array.Resize(ref png, PluginIconFile.MaxBytes + 1);
        WriteIcon(_root, png);
        Assert.Contains("bytes", Assert.ThrowsExactly<InvalidDataException>(() => PluginIconFile.Read(_root)).Message);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("GIF89a")]
    [DataRow("<svg xmlns='http://www.w3.org/2000/svg' width='36' height='36'></svg>")]
    public void Read_NotPng_IsRejected(string content)
    {
        WriteIcon(_root, System.Text.Encoding.ASCII.GetBytes(content));
        Assert.Contains("PNG", Assert.ThrowsExactly<InvalidDataException>(() => PluginIconFile.Read(_root)).Message);
    }

    [TestMethod]
    public void Read_PngWithoutLeadingHeaderChunk_IsRejected()
    {
        byte[] png = Png(16, 16, SKColors.Red);
        png[12] = (byte)'X';
        WriteIcon(_root, png);
        Assert.Contains("PNG", Assert.ThrowsExactly<InvalidDataException>(() => PluginIconFile.Read(_root)).Message);
    }

    [TestMethod]
    [DataRow(1024u, 1024u, true)]
    [DataRow(1025u, 16u, false)]
    [DataRow(16u, 1025u, false)]
    [DataRow(0u, 16u, false)]
    [DataRow(16u, 0u, false)]
    [DataRow(uint.MaxValue, 16u, false)]
    [DataRow(16u, uint.MaxValue, false)]
    public void Read_PixelLimit_IsCheckedFromTheHeader(uint width, uint height, bool accepted)
    {
        byte[] png = Png(16, 16, SKColors.Red);
        BinaryPrimitives.WriteUInt32BigEndian(png.AsSpan(16), width);
        BinaryPrimitives.WriteUInt32BigEndian(png.AsSpan(20), height);
        WriteIcon(_root, png);
        if (accepted)
        {
            Assert.IsNotNull(PluginIconFile.Read(_root));
        }
        else
        {
            Assert.Contains("pixels", Assert.ThrowsExactly<InvalidDataException>(() => PluginIconFile.Read(_root)).Message);
        }
    }

    [TestMethod]
    public void Read_Link_IsNotFollowed()
    {
        string outside = Path.Combine(_root, "outside");
        string plugin = Path.Combine(_root, "plugin");
        WriteIcon(outside, Png(16, 16, SKColors.Red));
        Directory.CreateDirectory(plugin);
        try
        {
            File.CreateSymbolicLink(Path.Combine(plugin, PluginIconFile.FileName), Path.Combine(outside, PluginIconFile.FileName));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Assert.Inconclusive($"[SKIP] 这台机器不让建符号链接:{ex.Message}");
        }
        Assert.Contains("link", Assert.ThrowsExactly<InvalidDataException>(() => PluginIconFile.Read(plugin)).Message);
    }

    [TestMethod]
    [DataRow(512, 512, 108, 108)]
    [DataRow(512, 256, 108, 54)]
    [DataRow(256, 512, 54, 108)]
    [DataRow(48, 32, 48, 32)]
    public Task Decode_ShrinksToTheDisplaySize_KeepingTheRatio(int width, int height, int expectedWidth, int expectedHeight) =>
        _session.RunOnUiAsync(() =>
        {
            using Bitmap bitmap = PluginIconFile.Decode(Png(width, height, SKColors.Red));
            Assert.AreEqual(new PixelSize(expectedWidth, expectedHeight), bitmap.PixelSize);
        });

    // ---- 窗口 ----

    [TestMethod]
    public Task Window_ShowsIcon_FallsBackToInitial_AndDimsWhenNotRunning() => _session.RunOnUiAsync(async () =>
    {
        DropPlugin("acme.alpha", "Alpha", Png(256, 256, SKColors.Red));
        DropPlugin("acme.bravo", "Bravo", Png(256, 256, SKColors.Red));
        DropPlugin("acme.charlie", "Charlie", null);
        // 左半透明、右半红的宽图:四周留白处不许露出首字母方块的底色。
        DropPlugin("acme.delta", "Delta", Png(256, 128, SKColors.Transparent, canvas =>
            canvas.DrawRect(128, 0, 128, 128, new SKPaint { Color = SKColors.Red })));
        await using PluginManager manager = NewManager();
        await manager.StartAsync();
        MarkRunning(manager, "acme.alpha", "acme.delta");
        using var vm = new PluginManagerViewModel(manager, null);
        var window = new PluginManagerWindow { DataContext = vm, Width = 980, Height = 640 };
        window.Show();
        try
        {
            await Until(() => vm.Plugins.Count(p => p.HasIcon) == 3);
            window.UpdateLayout();

            foreach (PluginRowViewModel row in vm.Plugins)
            {
                (Border tile, Image image, TextBlock initial) = Tile(window, row);
                Assert.AreEqual(new Size(36, 36), tile.Bounds.Size, row.Id);
                Assert.IsTrue(tile.ClipToBounds, row.Id);
                Assert.AreEqual(new CornerRadius(6), tile.CornerRadius, row.Id);
                Assert.AreEqual(row.HasIcon, image.IsEffectivelyVisible, row.Id);
                Assert.AreEqual(!row.HasIcon, initial.IsEffectivelyVisible, row.Id);
                Assert.AreEqual(row.HasIcon, tile.Background is null, $"{row.Id}:有图标时不留首字母的底色。");
                Assert.AreEqual(row.IsOk ? 1 : 0.5, image.Opacity, row.Id);
            }
            Assert.IsFalse(vm.Plugins.Single(p => p.Id == "acme.charlie").HasIcon);

            (_, Image wide, _) = Tile(window, vm.Plugins.Single(p => p.Id == "acme.delta"));
            Assert.AreEqual(new Size(36, 18), wide.Bounds.Size, "按比例缩放,不拉伸。");

            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            using WriteableBitmap frame = window.CaptureRenderedFrame()
                ?? throw new AssertFailedException("Skia headless 渲染器没有出帧。");
            Point origin = Origin(vm.Plugins.Single(p => p.Id == "acme.alpha"));
            Color card = Pixel(frame, origin + new Point(-3, 18));
            Assert.AreEqual(Colors.Red, Pixel(frame, origin + new Point(18, 18)), "方图占满整块。");
            Assert.AreEqual(Colors.Red, Pixel(frame, origin + new Point(1, 18)));
            Assert.AreEqual(Colors.Red, Pixel(frame, origin + new Point(18, 34)));
            Assert.AreEqual(card, Pixel(frame, origin), "圆角外不许有图。");

            Color dimmed = Pixel(frame, Origin(vm.Plugins.Single(p => p.Id == "acme.bravo")) + new Point(18, 18));
            Assert.AreNotEqual(Colors.Red, dimmed, "没在运行的要变淡。");
            Assert.AreNotEqual(card, dimmed);

            Point delta = Origin(vm.Plugins.Single(p => p.Id == "acme.delta"));
            Assert.AreEqual(card, Pixel(frame, delta + new Point(9, 18)), "透明处露出的是卡片底色。");
            Assert.AreEqual(card, Pixel(frame, delta + new Point(27, 2)), "留白处露出的是卡片底色。");
            Assert.AreEqual(Colors.Red, Pixel(frame, delta + new Point(27, 18)));

            Point Origin(PluginRowViewModel row) => Tile(window, row).Tile.TranslatePoint(default, window)!.Value;
        }
        finally { window.Close(); }
    });

    [TestMethod]
    public Task Window_UnusableIcons_FallBackQuietly_AndLogOnce() => _session.RunOnUiAsync(async () =>
    {
        // 文件头合法、后面是乱的:核对过得去,解码时才失败。
        byte[] corrupt = Png(64, 64, SKColors.Red);
        new Random(7).NextBytes(corrupt.AsSpan(33));
        byte[] oversized = Png(16, 16, SKColors.Red);
        Array.Resize(ref oversized, PluginIconFile.MaxBytes + 1);
        DropPlugin("icontest.corrupt", "Corrupt", corrupt);
        DropPlugin("icontest.oversized", "Oversized", oversized);
        DropPlugin("icontest.text", "Text", "not an image, not an image, not an image"u8.ToArray());
        DropPlugin("icontest.good", "Good", Png(64, 64, SKColors.Red));
        using LogCapture log = new("PluginIcon");
        await using PluginManager manager = NewManager();
        await manager.StartAsync();
        using var vm = new PluginManagerViewModel(manager, null);
        var window = new PluginManagerWindow { DataContext = vm, Width = 980, Height = 640 };
        window.Show();
        try
        {
            await Until(() => Logged().Length == 3 && vm.Plugins.Any(p => p.HasIcon));
            Assert.AreEqual("icontest.good", vm.Plugins.Single(p => p.HasIcon).Id);
            foreach (string id in new[] { "icontest.corrupt", "icontest.oversized", "icontest.text" })
            {
                PluginRowViewModel row = vm.Plugins.Single(p => p.Id == id);
                Assert.IsTrue(Tile(window, row).Initial.IsEffectivelyVisible, id);
                Assert.AreEqual(1, Logged().Count(line => line.Contains(id, StringComparison.Ordinal)), id);
            }

            // 列表再重建一次:图标立即就在(不先闪首字母),同样的毛病不再记一遍。
            PluginRowViewModel before = vm.Plugins.Single(p => p.Id == "icontest.good");
            await manager.DisableAsync("icontest.good");
            await Until(() => !vm.Plugins.Contains(before) && vm.Plugins.Count == 4);
            PluginRowViewModel after = vm.Plugins.Single(p => p.Id == "icontest.good");
            Assert.AreSame(before.Icon, after.Icon);
            await Task.Delay(200);
            Assert.HasCount(3, Logged());
        }
        finally { window.Close(); }

        string[] Logged() => [.. log.Lines.Where(line => line.Contains("icontest.", StringComparison.Ordinal))];
    });

    [TestMethod]
    public Task Window_DoesNotLockTheFile_AndPicksUpTheReplacement() => _session.RunOnUiAsync(async () =>
    {
        DropPlugin("acme.alpha", "Alpha", Png(64, 64, SKColors.Red));
        DropPlugin("acme.bravo", "Bravo", Png(64, 64, SKColors.Red));
        await using PluginManager manager = NewManager();
        await manager.StartAsync();
        await manager.DisableAsync("acme.bravo");
        using var vm = new PluginManagerViewModel(manager, null);
        var window = new PluginManagerWindow { DataContext = vm, Width = 980, Height = 640 };
        window.Show();
        try
        {
            await Until(() => vm.Plugins.Count(p => p.HasIcon) == 2);
            Bitmap alpha = vm.Plugins.Single(p => p.Id == "acme.alpha").Icon!;
            Bitmap bravo = vm.Plugins.Single(p => p.Id == "acme.bravo").Icon!;

            // 升级的动作:旧目录换名、新目录就位、旧目录删掉。图标正显示着。
            string directory = Path.Combine(UserRoot, "acme.alpha");
            Directory.Move(directory, Path.Combine(_root, "backup"));
            DropPlugin("acme.alpha", "Alpha", Png(64, 64, SKColors.Blue));
            Directory.Delete(Path.Combine(_root, "backup"), true);

            // 卸载的动作。
            bool uninstalled = await manager.UninstallAsync("acme.bravo");
            Assert.IsTrue(uninstalled);
            await Until(() => vm.Plugins.Count == 1 && vm.Plugins[0].Icon is { } icon && icon != alpha);
            window.UpdateLayout();
            Assert.IsFalse(Directory.Exists(Path.Combine(UserRoot, "acme.bravo")));
            Assert.ThrowsExactly<ObjectDisposedException>(() => alpha.PixelSize, "换下来的位图要释放。");
            Assert.ThrowsExactly<ObjectDisposedException>(() => bravo.PixelSize, "卸载掉的插件的位图要释放。");

            // 升级后不带图标了:回到首字母。
            File.Delete(Path.Combine(directory, PluginIconFile.FileName));
            await manager.DisableAsync("acme.alpha");
            await Until(() => vm.Plugins.Count == 1 && !vm.Plugins[0].HasIcon);
            Assert.IsTrue(Tile(window, vm.Plugins[0]).Initial.IsEffectivelyVisible);
        }
        finally { window.Close(); }
    });

    [TestMethod]
    public Task Window_Close_ReleasesTheBitmaps() => _session.RunOnUiAsync(async () =>
    {
        DropPlugin("acme.alpha", "Alpha", Png(64, 64, SKColors.Red));
        await using PluginManager manager = NewManager();
        await manager.StartAsync();
        var vm = new PluginManagerViewModel(manager, null);
        var window = new PluginManagerWindow { DataContext = vm, Width = 980, Height = 640 };
        window.Show();
        await Until(() => vm.Plugins.Count == 1 && vm.Plugins[0].HasIcon);
        Bitmap icon = vm.Plugins[0].Icon!;
        window.Close();
        Assert.IsFalse(vm.Plugins[0].HasIcon);
        Assert.ThrowsExactly<ObjectDisposedException>(() => icon.PixelSize);
        Directory.Delete(UserRoot, true);
    });

    [TestMethod]
    public Task Window_ClosedWhileLoading_LeavesNothingBehind() => _session.RunOnUiAsync(async () =>
    {
        DropPlugin("acme.alpha", "Alpha", Png(512, 512, SKColors.Red));
        await using PluginManager manager = NewManager();
        await manager.StartAsync();
        var vm = new PluginManagerViewModel(manager, null);
        var window = new PluginManagerWindow { DataContext = vm };
        window.Show();
        await Until(() => vm.Plugins.Count == 1);
        window.Close();
        await Task.Delay(300);
        Dispatcher.UIThread.RunJobs();
        Assert.HasCount(1, vm.Plugins);
        Assert.IsFalse(vm.Plugins.Any(p => p.HasIcon), "关了的窗口不再挂图标。");
    });

    // ---- 夹具 ----

    private PluginManager NewManager() => new(new()
    {
        PluginRoots = [UserRoot],
        UserPluginRoot = UserRoot,
        DataRootDirectory = Path.Combine(_root, "data"),
        HostVersion = "2.0.0"
    });

    /// <summary>落一个只有清单与占位入口的插件目录(惰性激活,不会真的装载)。</summary>
    private void DropPlugin(string id, string name, byte[]? icon)
    {
        string directory = Path.Combine(UserRoot, id);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "entry.dll"), "");
        File.WriteAllText(Path.Combine(directory, "plugin.json"), $$"""
            { "id": "{{id}}", "version": "1.0.0", "displayName": "{{name}}", "author": "Acme",
              "entry": "entry.dll", "hostMode": "inProcess",
              "contributes": { "workspaces": [{ "id": "{{id}}", "displayName": "{{name}}" }] },
              "activationEvents": ["onWorkspace:{{id}}"] }
            """);
        if (icon is not null)
        {
            WriteIcon(directory, icon);
        }
    }

    private static void WriteIcon(string directory, byte[] content)
    {
        Directory.CreateDirectory(directory);
        File.WriteAllBytes(Path.Combine(directory, PluginIconFile.FileName), content);
    }

    /// <summary>把插件标成运行中:只影响显示,不去装载占位的入口。状态只有运行时自己能改,这里走反射。</summary>
    private static void MarkRunning(PluginManager manager, params string[] ids)
    {
        PropertyInfo state = typeof(PluginDescriptor).GetProperty(nameof(PluginDescriptor.State))!;
        foreach (PluginDescriptor descriptor in manager.Plugins.Where(p => ids.Contains(p.Id)))
        {
            state.SetValue(descriptor, PluginState.Active);
        }
    }

    private static (Border Tile, Image Image, TextBlock Initial) Tile(Window window, PluginRowViewModel row)
    {
        Border tile = window.GetVisualDescendants().OfType<Border>()
                            .Single(b => b.Classes.Contains("avatar") && ReferenceEquals(b.DataContext, row));
        return (tile, tile.GetVisualDescendants().OfType<Image>().Single(),
            tile.GetVisualDescendants().OfType<TextBlock>().Single());
    }

    private static async Task Until(Func<bool> condition)
    {
        for (int i = 0; i < 250 && !condition(); i++)
        {
            await Task.Delay(20);
            Dispatcher.UIThread.RunJobs();
        }
        Assert.IsTrue(condition(), "没等到。");
    }

    private static byte[] Png(int width, int height, SKColor fill, Action<SKCanvas>? draw = null)
    {
        using SKBitmap bitmap = new(width, height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using SKCanvas canvas = new(bitmap);
        canvas.Clear(fill);
        draw?.Invoke(canvas);
        canvas.Flush();
        using SKData data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static Color Pixel(WriteableBitmap frame, Point at)
    {
        using ILockedFramebuffer buffer = frame.Lock();
        byte[] pixel = new byte[4];
        Marshal.Copy(buffer.Address + ((int)at.Y * buffer.RowBytes) + ((int)at.X * 4), pixel, 0, 4);
        return buffer.Format == PixelFormat.Bgra8888
            ? Color.FromArgb(pixel[3], pixel[2], pixel[1], pixel[0])
            : Color.FromArgb(pixel[3], pixel[0], pixel[1], pixel[2]);
    }
}
