using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media;
using VelaShell.Controls.Controls;
using VelaShell.Tests.TestSupport;

namespace VelaShell.Tests.Views;

[TestClass]
public sealed class ChartGeometryReuseTests
{
    private static HeadlessUnitTestSession _session = null!;

    [ClassInitialize]
    public static void Init(TestContext _) =>
        _session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(ChartGeometryReuseTests).Assembly);

    [TestMethod]
    public Task RepaintsReuseGeometry_WhileDataScaleAndMirrorChangesRebuildIt() => _session.RunOnUiAsync(() =>
    {
        double[] values = [10, 20, 30];
        var series = new ChartSeries { Values = values, Stroke = Brushes.Blue, Fill = Brushes.Gray };
        var chart = new TimeSeriesChart { Capacity = 3, Maximum = 100, Children = { series } };
        chart.Measure(new Size(300, 100));
        chart.Arrange(new Rect(0, 0, 300, 100));
        Geometry[] first = Render();
        Geometry[] repeated = Render();
        Assert.HasCount(2, first);
        Assert.AreEqual(first[0].Bounds, repeated[0].Bounds);
        Assert.AreEqual(first[1].Bounds, repeated[1].Bounds);
        long steadyAllocation = Allocated(() => { _ = Render(); });
        int tick = 0;
        long changingAllocation = Allocated(() =>
        {
            values[1] = tick++ % 2 == 0 ? 20 : 80;
            _ = Render();
        });
        Assert.IsLessThan(changingAllocation, steadyAllocation,
            "相同数据重画不应重新创建曲线路径;DrawingGroup 的平台快照仍会分配。");

        values[1] = 80;
        Geometry[] changed = Render();
        Assert.AreNotEqual(first[1].Bounds, changed[1].Bounds);
        chart.Maximum = 200;
        Geometry[] scaled = Render();
        Assert.AreNotEqual(changed[1].Bounds, scaled[1].Bounds);
        chart.Mirrored = true;
        series.Mirror = true;
        Geometry[] mirrored = Render();
        Assert.AreNotEqual(scaled[1].Bounds, mirrored[1].Bounds);
        series.Stroke = Brushes.Red;
        Geometry[] recolored = Render();
        Assert.AreEqual(mirrored[1].Bounds, recolored[1].Bounds);
        return;

        Geometry[] Render()
        {
            var drawing = new DrawingGroup();
            using (DrawingContext context = drawing.Open()) series.Render(context);
            return [.. drawing.Children.OfType<GeometryDrawing>().Select(d => d.Geometry!)];
        }

        static long Allocated(Action render)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 100; i++) render();
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }
    });
}
