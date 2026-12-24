using VelaShell.Controls.Controls;
using VelaShell.Controls.Themes;
using VelaShell.Core.Models;
using WowUI.Core;
using WowUI.Reactive;
using WowUI.Style;

namespace VelaShell.Controls.Tests;

[TestClass]
public class LucideIconTests
{
    private static readonly ColorRgba SampleRed = new(0xFF, 0x00, 0x00, 0xFF);
    private static readonly ColorRgba SampleCyan = new(0x8B, 0xE9, 0xFD, 0xFF);

    [TestMethod]
    public void NewIcon_HasNoGeometryOrForegroundByDefault()
    {
        LucideIcon icon = new();
        Assert.IsNull(icon.Data);
        Assert.IsNull(icon.Foreground);
        Assert.IsNull(icon.IconKey);
        Assert.IsNull(icon.Glyph);
    }

    [TestMethod]
    public void ForegroundProperty_RoundTrips()
    {
        LucideIcon icon = new() { Foreground = SampleRed };
        Assert.AreEqual(SampleRed, icon.Foreground);
    }

    [TestMethod]
    public void ViewBoxDefaultsToLucidesTwentyFour() =>
        // 宿主自己的图标集全是 24。默认值一变,满屏图标当场改大小。
        Assert.AreEqual(24d, new LucideIcon().ViewBoxSize);

    [TestMethod]
    public void FillAndViewBoxRoundTrip()
    {
        // 这两个口子是给插件的实心品牌 logo 开的:那些 logo 的视图框往往是 1024 之类。
        LucideIcon icon = new() { Fill = SampleRed, ViewBoxSize = 1030 };
        Assert.AreEqual(SampleRed, icon.Fill);
        Assert.AreEqual(1030d, icon.ViewBoxSize);
    }

    [TestMethod]
    public void FillIsNullByDefaultSoTheHostIconsStayStroked() =>
        // 默认不填充 —— 描边才是 lucide 的语言,填充会把每个字形变成一团实心块。
        Assert.IsNull(new LucideIcon().Fill);

    [TestMethod]
    public void VelaIcons_AllBuiltInEntries_ResolveAndParseToNonEmptyPaths()
    {
        Assert.IsGreaterThanOrEqualTo(110, VelaIcons.Count, "应包含原 Icons.axaml 的全部图标条目。");

        foreach (string key in VelaIcons.Keys)
        {
            Assert.IsTrue(VelaIcons.TryGetPathData(key, out string? data), $"缺少图标路径: {key}");
            Assert.IsFalse(string.IsNullOrWhiteSpace(data), $"图标路径为空: {key}");
            Assert.IsTrue(VelaIcons.TryGetVectorPath(key, out VectorPath? path), $"解析失败: {key}");
            Assert.IsGreaterThan(0, path.VerbCount, $"解析后无矢量指令: {key}");

            // 去掉 Icon. 前缀的短名也应能命中同一路径
            string shortName = key[VelaIcons.KeyPrefix.Length..];
            Assert.IsTrue(VelaIcons.TryGetVectorPath(shortName, out VectorPath? byShort), $"短名未命中: {shortName}");
            Assert.AreSame(path, byShort);
        }

        Assert.IsTrue(VelaIcons.IsFilledIcon("Icon.xorg"));
        Assert.IsTrue(VelaIcons.IsFilledIcon("xorg"));
        Assert.IsFalse(VelaIcons.IsFilledIcon("Icon.terminal"));
    }

    [TestMethod]
    public void VelaTabLogos_AllBuiltInLogos_AndSessionTabIcons_ResolveWithValidLayers()
    {
        Assert.AreEqual(35, VelaTabLogos.Count, "应包含原 TabLogoIcons.axaml 的全部 35 枚品牌 logo。");

        foreach (string key in VelaTabLogos.Keys)
        {
            Assert.IsTrue(VelaTabLogos.TryGet(key, out ColorGlyph? glyph), $"缺少 logo: {key}");
            Assert.IsGreaterThan(0, glyph.Layers.Count, $"logo 无图层: {key}");
            Assert.IsGreaterThan(0f, glyph.ViewBoxWidth);
            Assert.IsGreaterThan(0f, glyph.ViewBoxHeight);
            foreach (ColorGlyphLayer layer in glyph.Layers)
            {
                Assert.IsNotNull(layer.Data, $"logo 图层矢量为空: {key}");
                Assert.IsGreaterThan(0, layer.Data.VerbCount, $"logo 图层指令为空(可能残留 F1 前缀): {key}");
            }

            string shortName = key[VelaIcons.KeyPrefix.Length..];
            Assert.IsTrue(VelaTabLogos.TryGet(shortName, out ColorGlyph? byShort), $"logo 短名未命中: {shortName}");
            Assert.AreSame(glyph, byShort);
        }

        // Core 的 SessionTabIcons 清单中每一项都必须可解析
        foreach (SessionTabIconChoice choice in SessionTabIcons.All)
        {
            if (choice.IsLogo)
            {
                Assert.IsTrue(VelaTabLogos.TryGet(choice.Id, out _), $"SessionTabIcons logo 未在 VelaTabLogos 中找到: {choice.Id}");
            }
            else
            {
                Assert.IsTrue(VelaIcons.TryGetVectorPath(choice.Id, out _), $"SessionTabIcons 图标未在 VelaIcons 中找到: {choice.Id}");
            }
        }
    }

    [TestMethod]
    public void LucideIcon_HeadlessMount_HandlesStrokedFilledLogoAndLucideData()
    {
        var scheduler = new ReactiveScheduler();
        using var scope = scheduler.EnterScope();
        var arena = new NodeArena();
        NodeId host = arena.CreateNode(ElementTag.Root, "Host");

        var icon = new LucideIcon
        {
            IconKey = "Icon.terminal",
            Size = 16,
            Foreground = SampleCyan,
        };
        NodeId node = icon.Mount(arena, host);
        Assert.AreEqual(ElementTag.Path, arena.GetTag(node));

        VectorPathTable? table = VectorPathTable.TryGetFor(arena);
        Assert.IsNotNull(table);
        Assert.IsTrue(table.TryGet(arena, node, out NodeVectorPathSpec? spec));
        Assert.IsNotNull(spec);
        Assert.AreEqual(1, spec.Layers.Length);
        Assert.AreEqual(SampleCyan.Packed, spec.Layers[0].StrokeRgba);
        Assert.AreEqual(0u, spec.Layers[0].FillRgba);
        Assert.AreEqual(2f, spec.Layers[0].StrokeWidth);

        // 切换为多色品牌 logo(Windows 四色方块)
        icon.IconKey = "Icon.logo-windows";
        scheduler.FlushFrame();
        Assert.IsTrue(table.TryGet(arena, node, out NodeVectorPathSpec? logoSpec));
        Assert.IsNotNull(logoSpec);
        Assert.AreEqual(4, logoSpec.Layers.Length);
        Assert.AreEqual(0f, logoSpec.Layers[0].StrokeWidth);
        Assert.AreNotEqual(0u, logoSpec.Layers[0].FillRgba);

        // 切换为实心 Icon.xorg(只填充不描边)
        icon.IconKey = "xorg";
        scheduler.FlushFrame();
        Assert.IsTrue(table.TryGet(arena, node, out NodeVectorPathSpec? xorgSpec));
        Assert.IsNotNull(xorgSpec);
        Assert.AreEqual(1, xorgSpec.Layers.Length);
        Assert.AreEqual(SampleCyan.Packed, xorgSpec.Layers[0].FillRgba);
        Assert.AreEqual(0f, xorgSpec.Layers[0].StrokeWidth);

        // 直接传入 WowUI.Lucide.Icons 强类型数据
        icon.IconKey = null;
        icon.LucideData = WowUI.Lucide.Icons.LucideTerminal.Data;
        scheduler.FlushFrame();
        Assert.IsTrue(table.TryGet(arena, node, out NodeVectorPathSpec? lucideSpec));
        Assert.IsNotNull(lucideSpec);
        Assert.IsGreaterThan(0, lucideSpec.Layers.Length);

        icon.Unmount(arena);
        icon.Dispose();
        Assert.IsFalse(arena.IsAlive(node));
    }
}
