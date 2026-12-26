using System.Buffers.Binary;
using Microsoft.Extensions.Logging;
using VelaShell.Core.Logging;

namespace VelaShell.Infrastructure.Persistence;

/// <summary>
/// 折叠 SonnetDB <c>segment-replacements.sdbmanifest</c> 中的多跳段替换链,规避 SonnetDB.Core 5.3.0
/// 单跳检查点校验与过早剪枝导致的开库 <see cref="InvalidDataException" />。
/// </summary>
/// <remarks>
/// <para>
/// <b>上游缺陷成因</b>:当 <c>wal/checkpoint.SDBWCKP</c> 指向段 <c>S1</c>,而此后在没有新 MemTable
/// 刷盘推进检查点的情况下,段文件因后台 Compaction 或连续 <c>DropMeasurement</c> 经历两次及以上替换
/// (<c>S1 → S2 → S3</c>,或先改写 <c>S1 → S2</c> 再整段丢弃 <c>S2 → 0</c>)时:
/// </para>
/// <list type="number">
/// <item>
/// <description>
/// <c>SegmentReplacementManifest.CoversCheckpointSegment</c> 只查单跳直接后继(<c>S1 → S2</c>),
/// 一旦中间段 <c>S2.SDBSEG</c> 已被下一跳替换并删除,就误判检查点段不存在,使
/// <c>GetVerifiedDurableCheckpointLsn</c> 返回 <c>0</c>,进而在 WAL 回放遇到检查点记录时抛
/// <c>WAL checkpoint LSN … exceeds the highest verified durable checkpoint LSN 0</c>。
/// </description>
/// </item>
/// <item>
/// <description>
/// <c>SegmentReplacementManifest.PruneObsoleteRecords</c> 只检查单条记录自身的源段或目标段是否仍在盘上:
/// 非内存映射小段连续替换三次及以上(<c>S1 → S2 → S3 → S4</c>),或整段丢弃(<c>S2 → 0</c>)后再触发一次替换时,
/// 首跳记录会被提前剪掉,直接剪断检查点段的追溯链。
/// </description>
/// </item>
/// </list>
/// <para>
/// <b>修复不变式</b>:只对清单内经魔法字与 CRC32 校验通过的 <c>Committed</c>(<c>State == 1</c>)记录求传递闭包
/// (<c>S1 → S2</c> 与 <c>S2 → S3</c> 折叠为 <c>[S1, S2] → S3</c>;终态为 <c>0</c> 时折叠到 <c>0</c>),
/// 绝不凭空伪造未经引擎提交的替换关系;在 <c>DropMeasurement</c> 前后额外保留仍覆盖当前
/// <c>checkpoint.SDBWCKP</c> 段号的已提交边,防止被 <c>PruneObsoleteRecords</c> 误删。
/// </para>
/// </remarks>
internal static class SonnetDbSegmentReplacementRepair
{
    private static readonly ILogger Log = AppLog.For("VelaShell");

    internal const string ManifestFileName = "segment-replacements.sdbmanifest";
    private const string LockFileName = "sonnetdb.lock";
    private const int ManifestFormatVersion = 1;
    private const int ManifestHeaderSize = 32;
    private const int ManifestRecordHeaderSize = 24;
    private const int ManifestFooterSize = 16;

    private const int CheckpointFormatVersion = 1;
    private const int CheckpointHeaderSize = 64;

    internal const int StatePending = 0;
    internal const int StateCommitted = 1;

    private static ReadOnlySpan<byte> ManifestMagic => "SDBREPL1"u8;
    private static ReadOnlySpan<byte> CheckpointMagic => "SDBWCKP1"u8;

    /// <summary>单条段替换清单记录(<paramref name="ReplacementSegmentId" /> 为 0 表示源段已整段丢弃)。</summary>
    internal readonly record struct ReplacementRecord(int State, long ReplacementSegmentId, long[] SourceSegmentIds);

    /// <summary><c>DropMeasurement</c> 执行前的检查点段号与已提交替换记录快照。</summary>
    internal readonly record struct Snapshot(long? CheckpointSegmentId, ReplacementRecord[]? CommittedRecords);

    /// <summary>在 <c>DropMeasurement</c> 执行前抓取当前检查点段号与已提交的替换清单快照。</summary>
    internal static Snapshot CaptureSnapshot(string rootDirectory)
    {
        long? checkpointSegmentId = TryReadCheckpointSegmentId(rootDirectory);
        string manifestPath = Path.Combine(rootDirectory, ManifestFileName);
        if (!TryLoadManifest(manifestPath, out List<ReplacementRecord>? records, out _))
        {
            return new Snapshot(checkpointSegmentId, null);
        }
        ReplacementRecord[] committed =
        [
            .. records.Where(static r => r.State == StateCommitted)
        ];
        return new Snapshot(checkpointSegmentId, committed.Length == 0 ? null : committed);
    }

    /// <summary>
    /// 在持有数据库独占锁(<c>sonnetdb.lock</c>)的前提下折叠多跳替换链;用于开库失败自愈与关库收尾。
    /// 若另一进程正占着锁、清单不存在、格式不识别或无需折叠,均返回 <see langword="false" />。
    /// </summary>
    internal static bool TryCollapseForOpenRecovery(string rootDirectory, bool fsync)
    {
        string manifestPath = Path.Combine(rootDirectory, ManifestFileName);
        if (!File.Exists(manifestPath))
        {
            return false;
        }
        try
        {
            string lockPath = Path.Combine(rootDirectory, LockFileName);
            using FileStream lockGuard = new(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            return TryCollapseCore(manifestPath, before: default, fsync);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return false;
        }
    }

    /// <summary>
    /// 在本进程已持库锁的 <c>DropMeasurement</c> 之后折叠替换链,并救回仍覆盖当前检查点段号但被
    /// <c>PruneObsoleteRecords</c> 提前剪掉的已提交边。
    /// </summary>
    internal static bool TryCollapseAfterMutation(string rootDirectory, Snapshot before, bool fsync)
    {
        string manifestPath = Path.Combine(rootDirectory, ManifestFileName);
        try
        {
            long? checkpointSegmentId = TryReadCheckpointSegmentId(rootDirectory) ?? before.CheckpointSegmentId;
            return TryCollapseCore(
                manifestPath,
                new Snapshot(checkpointSegmentId, before.CommittedRecords),
                fsync);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Log.LogWarning("Could not collapse SonnetDB segment replacement manifest at {Path}: {Error}", manifestPath, ex.Message);
            return false;
        }
    }

    private static bool TryCollapseCore(string manifestPath, Snapshot before, bool fsync)
    {
        byte[]? rawBytes = null;
        List<ReplacementRecord> current;
        if (File.Exists(manifestPath))
        {
            if (!TryLoadManifest(manifestPath, out List<ReplacementRecord>? loaded, out rawBytes))
            {
                return false;
            }
            current = loaded;
        }
        else if (before.CheckpointSegmentId is > 0 && before.CommittedRecords is { Length: > 0 })
        {
            current = [];
        }
        else
        {
            return false;
        }

        if (!NeedsCollapse(current, before.CommittedRecords, before.CheckpointSegmentId))
        {
            return false;
        }

        List<ReplacementRecord> collapsed = CollapseRecords(current, before.CommittedRecords, before.CheckpointSegmentId);
        if (collapsed.Count == 0 && rawBytes is null)
        {
            return false;
        }

        byte[] newBytes = SerializeManifest(collapsed);
        if (rawBytes is not null && newBytes.AsSpan().SequenceEqual(rawBytes))
        {
            return false;
        }

        WriteManifestAtomically(manifestPath, newBytes, fsync);
        return true;
    }

    private static bool NeedsCollapse(
        IReadOnlyList<ReplacementRecord> current,
        IReadOnlyList<ReplacementRecord>? previousCommitted,
        long? protectedCheckpointSegmentId)
    {
        HashSet<long> committedSources = [];
        foreach (ReplacementRecord record in current)
        {
            if (record.State != StateCommitted)
            {
                continue;
            }
            foreach (long src in record.SourceSegmentIds)
            {
                committedSources.Add(src);
            }
        }

        foreach (ReplacementRecord record in current)
        {
            if (record.State == StateCommitted
                && record.ReplacementSegmentId > 0
                && committedSources.Contains(record.ReplacementSegmentId))
            {
                return true;
            }
        }

        if (protectedCheckpointSegmentId is > 0
            && !committedSources.Contains(protectedCheckpointSegmentId.Value)
            && previousCommitted is not null)
        {
            long ckptId = protectedCheckpointSegmentId.Value;
            foreach (ReplacementRecord prev in previousCommitted)
            {
                if (prev.State == StateCommitted && Array.IndexOf(prev.SourceSegmentIds, ckptId) >= 0)
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// 计算 <c>Committed</c> 替换记录的传递闭包;<c>Pending</c> 记录按原样保留。
    /// </summary>
    internal static List<ReplacementRecord> CollapseRecords(
        IReadOnlyList<ReplacementRecord> current,
        IReadOnlyList<ReplacementRecord>? previousCommitted = null,
        long? protectedCheckpointSegmentId = null)
    {
        Dictionary<long, long> forward = [];
        if (previousCommitted is not null)
        {
            foreach (ReplacementRecord prev in previousCommitted)
            {
                if (prev.State != StateCommitted)
                {
                    continue;
                }
                foreach (long src in prev.SourceSegmentIds)
                {
                    forward[src] = prev.ReplacementSegmentId;
                }
            }
        }

        foreach (ReplacementRecord record in current)
        {
            if (record.State != StateCommitted)
            {
                continue;
            }
            foreach (long src in record.SourceSegmentIds)
            {
                forward[src] = record.ReplacementSegmentId;
            }
        }

        List<ReplacementRecord> result = [];
        Dictionary<long, SortedSet<long>> byTerminal = [];
        List<long> terminalOrder = [];

        void AddToTerminal(long terminal, long sourceId)
        {
            if (sourceId <= 0 || (terminal > 0 && sourceId == terminal))
            {
                return;
            }
            if (!byTerminal.TryGetValue(terminal, out SortedSet<long>? sources))
            {
                sources = [];
                byTerminal[terminal] = sources;
                terminalOrder.Add(terminal);
            }
            sources.Add(sourceId);
        }

        foreach (ReplacementRecord record in current)
        {
            if (record.State != StateCommitted)
            {
                result.Add(record);
                continue;
            }

            long terminal = record.ReplacementSegmentId == 0
                ? 0
                : ResolveTerminal(record.ReplacementSegmentId, forward);

            foreach (long src in record.SourceSegmentIds)
            {
                long srcTerminal = ResolveTerminal(src, forward);
                AddToTerminal(srcTerminal, src);
            }

            if (record.ReplacementSegmentId > 0 && record.ReplacementSegmentId != terminal)
            {
                AddToTerminal(terminal, record.ReplacementSegmentId);
            }
        }

        if (protectedCheckpointSegmentId is > 0 && forward.ContainsKey(protectedCheckpointSegmentId.Value))
        {
            long ckptId = protectedCheckpointSegmentId.Value;
            long terminal = ResolveTerminal(ckptId, forward);
            AddToTerminal(terminal, ckptId);
        }

        foreach (long terminal in terminalOrder)
        {
            SortedSet<long> sources = byTerminal[terminal];
            if (sources.Count > 0)
            {
                result.Add(new ReplacementRecord(StateCommitted, terminal, [.. sources]));
            }
        }

        return result;
    }

    private static long ResolveTerminal(long segmentId, Dictionary<long, long> forward)
    {
        HashSet<long> visited = [];
        long current = segmentId;
        while (current > 0 && forward.TryGetValue(current, out long next) && visited.Add(current))
        {
            current = next;
        }
        return current;
    }

    internal static long? TryReadCheckpointSegmentId(string rootDirectory)
    {
        string checkpointPath = Path.Combine(rootDirectory, "wal", "checkpoint.SDBWCKP");
        if (!File.Exists(checkpointPath))
        {
            return null;
        }
        try
        {
            byte[] bytes = ReadAllBytesShared(checkpointPath);
            if (bytes.Length < CheckpointHeaderSize
                || !bytes.AsSpan(0, 8).SequenceEqual(CheckpointMagic))
            {
                return null;
            }
            int version = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(8, 4));
            int size = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(12, 4));
            if (version != CheckpointFormatVersion || size != CheckpointHeaderSize)
            {
                return null;
            }
            uint actualCrc = ComputeCrc32(bytes.AsSpan(0, 48));
            uint expectedCrc = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(48, 4));
            if (expectedCrc != actualCrc)
            {
                return null;
            }
            long segmentId = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(24, 8));
            return segmentId > 0 ? segmentId : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static bool TryLoadManifest(
        string manifestPath,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out List<ReplacementRecord>? records,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out byte[]? rawBytes)
    {
        records = null;
        rawBytes = null;
        if (!File.Exists(manifestPath))
        {
            return false;
        }

        byte[] bytes = ReadAllBytesShared(manifestPath);
        if (bytes.Length < ManifestHeaderSize + ManifestFooterSize
            || !bytes.AsSpan(0, 8).SequenceEqual(ManifestMagic))
        {
            return false;
        }

        int version = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(8, 4));
        int headerSize = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(12, 4));
        int recordCount = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(16, 4));
        if (version != ManifestFormatVersion || headerSize != ManifestHeaderSize || recordCount < 0)
        {
            return false;
        }

        int bodyEnd = bytes.Length - ManifestFooterSize;
        int offset = ManifestHeaderSize;
        uint crcState = Crc32Seed;
        List<ReplacementRecord> parsed = new(recordCount);

        for (int i = 0; i < recordCount; i++)
        {
            if (offset > bodyEnd - ManifestRecordHeaderSize)
            {
                return false;
            }

            ReadOnlySpan<byte> recHeader = bytes.AsSpan(offset, ManifestRecordHeaderSize);
            crcState = UpdateCrc32(crcState, recHeader);
            int state = BinaryPrimitives.ReadInt32LittleEndian(recHeader[..4]);
            long replacementId = BinaryPrimitives.ReadInt64LittleEndian(recHeader.Slice(4, 8));
            int sourceCount = BinaryPrimitives.ReadInt32LittleEndian(recHeader.Slice(12, 4));
            offset += ManifestRecordHeaderSize;

            if (state is not (StatePending or StateCommitted) || replacementId < 0 || sourceCount < 0)
            {
                return false;
            }
            if (sourceCount > (bodyEnd - offset) / sizeof(long))
            {
                return false;
            }

            int sourceByteCount = sourceCount * sizeof(long);
            ReadOnlySpan<byte> sourceBytes = bytes.AsSpan(offset, sourceByteCount);
            crcState = UpdateCrc32(crcState, sourceBytes);
            long[] sources = new long[sourceCount];
            for (int j = 0; j < sourceCount; j++)
            {
                long srcId = BinaryPrimitives.ReadInt64LittleEndian(sourceBytes.Slice(j * sizeof(long), sizeof(long)));
                if (srcId <= 0)
                {
                    return false;
                }
                sources[j] = srcId;
            }
            offset += sourceByteCount;
            parsed.Add(new ReplacementRecord(state, replacementId, sources));
        }

        if (offset != bodyEnd)
        {
            return false;
        }

        uint expectedCrc = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset, 4));
        if (!bytes.AsSpan(offset + 4, 8).SequenceEqual(ManifestMagic)
            || expectedCrc != FinalizeCrc32(crcState))
        {
            return false;
        }

        records = parsed;
        rawBytes = bytes;
        return true;
    }

    internal static byte[] SerializeManifest(IReadOnlyList<ReplacementRecord> records)
    {
        using MemoryStream stream = new();
        Span<byte> header = stackalloc byte[ManifestHeaderSize];
        header.Clear();
        ManifestMagic.CopyTo(header);
        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(8, 4), ManifestFormatVersion);
        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(12, 4), ManifestHeaderSize);
        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(16, 4), records.Count);
        stream.Write(header);

        uint crcState = Crc32Seed;
        Span<byte> recordHeader = stackalloc byte[ManifestRecordHeaderSize];
        foreach (ReplacementRecord record in records)
        {
            recordHeader.Clear();
            BinaryPrimitives.WriteInt32LittleEndian(recordHeader[..4], record.State);
            BinaryPrimitives.WriteInt64LittleEndian(recordHeader.Slice(4, 8), record.ReplacementSegmentId);
            BinaryPrimitives.WriteInt32LittleEndian(recordHeader.Slice(12, 4), record.SourceSegmentIds.Length);
            BinaryPrimitives.WriteInt32LittleEndian(recordHeader.Slice(16, 4), 0);
            stream.Write(recordHeader);
            crcState = UpdateCrc32(crcState, recordHeader);

            byte[] sourceBuffer = new byte[record.SourceSegmentIds.Length * sizeof(long)];
            for (int i = 0; i < record.SourceSegmentIds.Length; i++)
            {
                BinaryPrimitives.WriteInt64LittleEndian(
                    sourceBuffer.AsSpan(i * sizeof(long), sizeof(long)),
                    record.SourceSegmentIds[i]);
            }
            stream.Write(sourceBuffer);
            crcState = UpdateCrc32(crcState, sourceBuffer);
        }

        Span<byte> footer = stackalloc byte[ManifestFooterSize];
        footer.Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(footer[..4], FinalizeCrc32(crcState));
        ManifestMagic.CopyTo(footer.Slice(4, 8));
        stream.Write(footer);
        return stream.ToArray();
    }

    private const uint Crc32Seed = 0xFFFF_FFFFu;
    private static readonly uint[] Crc32Table = CreateCrc32Table();

    // 直接计算 IEEE 802.3 CRC-32,不直接绑定 System.IO.Hashing:
    // SonnetDB.Core 5.3.0 依赖 System.IO.Hashing 10.0.14,测试与其它包可能携带 11.x,避免给主工程引入 MSB3277 版本冲突。
    private static uint[] CreateCrc32Table()
    {
        uint[] table = new uint[256];
        for (uint i = 0; i < table.Length; i++)
        {
            uint entry = i;
            for (int bit = 0; bit < 8; bit++)
            {
                entry = (entry & 1u) != 0 ? (entry >> 1) ^ 0xEDB8_8320u : entry >> 1;
            }
            table[i] = entry;
        }
        return table;
    }

    private static uint UpdateCrc32(uint state, ReadOnlySpan<byte> data)
    {
        uint[] table = Crc32Table;
        foreach (byte b in data)
        {
            state = table[(byte)(state ^ b)] ^ (state >> 8);
        }
        return state;
    }

    private static uint FinalizeCrc32(uint state) => ~state;

    private static uint ComputeCrc32(ReadOnlySpan<byte> data) => FinalizeCrc32(UpdateCrc32(Crc32Seed, data));

    private static byte[] ReadAllBytesShared(string path)
    {
        using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        long length = stream.Length;
        if (length > 64 * 1024 * 1024)
        {
            throw new InvalidDataException("Manifest exceeds maximum expected size.");
        }
        byte[] buffer = new byte[(int)length];
        stream.ReadExactly(buffer);
        return buffer;
    }

    private static void WriteManifestAtomically(string manifestPath, byte[] content, bool fsync)
    {
        string? directory = Path.GetDirectoryName(manifestPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        // 不用 ".tmp" 后缀,避免与 SonnetDB 自身的 SegmentReplacementManifest.Save("<path>.tmp") 撞名。
        string tempPath = $"{manifestPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (FileStream stream = new(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(content);
                stream.Flush(flushToDisk: fsync);
            }
            File.Move(tempPath, manifestPath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 尽力清理残留临时文件。
            }
        }
    }
}
