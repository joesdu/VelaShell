namespace VelaShell.Core.ZModem.Protocol;

/// <summary>
/// ZMODEM 5 字节帧头核心(1 字节类型 + 4 字节参数)。
/// 位置类帧(ZRPOS/ZDATA/ZEOF/ZACK)将 P0..P3 解释为小端 32 位偏移(ZP0..ZP3);
/// 标志类帧(ZRINIT/ZSINIT/ZFILE)中 ZF0 位于 P3、ZF3 位于 P0(按 ZMODEM 规范与 lrzsz 布局)。
/// </summary>
public readonly record struct ZModemHeader(
    ZModemFrameType Type,
    byte P0,
    byte P1,
    byte P2,
    byte P3)
{
    /// <summary>小端 32 位位置偏移(ZP0..ZP3)。</summary>
    public uint Position => (uint)(P0 | (P1 << 8) | (P2 << 16) | (P3 << 24));

    /// <summary>ZRINIT 宣告的接收缓冲窗口字节数(ZP0/ZP1 小端 16 位;0 表示无固定窗口/流式)。</summary>
    public ushort ReceiveBufferSize => (ushort)(P0 | (P1 << 8));

    /// <summary>构造参数全为 0 的帧头。</summary>
    public static ZModemHeader Empty(ZModemFrameType type) => new(type, 0, 0, 0, 0);

    /// <summary>构造带 32 位小端位置偏移的帧头(ZRPOS / ZDATA / ZEOF / ZACK)。</summary>
    public static ZModemHeader WithPosition(ZModemFrameType type, uint position) =>
        new(
            type,
            (byte)(position & 0xFF),
            (byte)((position >> 8) & 0xFF),
            (byte)((position >> 16) & 0xFF),
            (byte)((position >> 24) & 0xFF));
}
