namespace VelaShell.Core.ZModem.Protocol;

/// <summary>
/// CRC-16/XMODEM(多项式 0x1021,初值 0x0000,无反转,无最终异或),
/// 用于 ZMODEM 的十六进制帧头、CRC16 二进制帧头及 CRC16 数据子包(大端上链)。
/// </summary>
public static class Crc16Xmodem
{
    private static readonly ushort[] Table = BuildTable();

    private static ushort[] BuildTable()
    {
        ushort[] table = new ushort[256];
        for (int i = 0; i < 256; i++)
        {
            ushort crc = (ushort)(i << 8);
            for (int bit = 0; bit < 8; bit++)
            {
                crc = (crc & 0x8000) != 0
                    ? (ushort)((crc << 1) ^ 0x1021)
                    : (ushort)(crc << 1);
            }
            table[i] = crc;
        }
        return table;
    }

    /// <summary>对单字节增量更新 CRC16。</summary>
    public static ushort Update(ushort crc, byte value) =>
        (ushort)((crc << 8) ^ Table[((crc >> 8) ^ value) & 0xFF]);

    /// <summary>对一段字节增量更新 CRC16。</summary>
    public static ushort Update(ushort crc, ReadOnlySpan<byte> data)
    {
        foreach (byte b in data)
        {
            crc = (ushort)((crc << 8) ^ Table[((crc >> 8) ^ b) & 0xFF]);
        }
        return crc;
    }

    /// <summary>计算整段数据的 CRC16(大端上链值,与 lrzsz 一致)。</summary>
    public static ushort Compute(ReadOnlySpan<byte> data) => Update(0, data);
}
