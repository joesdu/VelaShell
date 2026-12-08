namespace VelaShell.Tests.TestSupport;

/// <summary>只在手动拨动时才走的钟:用到计时的逻辑(键入定位的前缀过期等)不受测试机快慢影响。</summary>
internal sealed class ManualClock : TimeProvider
{
    private long _ticks;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => _ticks;

    public void Advance(TimeSpan by) => _ticks += by.Ticks;
}
