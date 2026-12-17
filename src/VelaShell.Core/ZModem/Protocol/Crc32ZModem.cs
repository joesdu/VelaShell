namespace VelaShell.Core.ZModem.Protocol;

/// <summary>
/// ZMODEM CRC-32(IEEE 802.3 / ISO-HDLC:反转多项式 0xEDB88320,初值 0xFFFFFFFF,终值取反),
/// 用于 ZBIN32 帧头及 CRC32 数据子包(小端上链,与 lrzsz 一致)。
/// </summary>
public static class Crc32ZModem
{
    /// <summary>增量计算的初始寄存器值。</summary>
    public const uint Initial = 0xFFFFFFFF;

    private static readonly uint[] Table = BuildTable();

    private static uint[] BuildTable()
    {
        uint[] table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int bit = 0; bit < 8; bit++)
            {
                c = (c & 1) != 0 ? (c >> 1) ^ 0xEDB88320u : c >> 1;
            }
            table[i] = c;
        }
        return table;
    }

    /// <summary>对单字节更新运行中寄存器(尚未做最终取反)。</summary>
    public static uint UpdateRunning(uint running, byte value) =>
        (running >> 8) ^ Table[(running ^ value) & 0xFF];

    /// <summary>对一段字节更新运行中寄存器(尚未做最终取反)。</summary>
    public static uint UpdateRunning(uint running, ReadOnlySpan<byte> data)
    {
        foreach (byte b in data)
        {
            running = (running >> 8) ^ Table[(running ^ b) & 0xFF];
        }
        return running;
    }

    /// <summary>计算整段数据的 CRC32 最终值(小端上链)。</summary>
    public static uint Compute(ReadOnlySpan<byte> data) => UpdateRunning(Initial, data) ^ 0xFFFFFFFF;
}
