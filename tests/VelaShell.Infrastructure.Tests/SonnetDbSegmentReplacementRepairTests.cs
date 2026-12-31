using SonnetDB.Catalog;
using SonnetDB.Engine;
using SonnetDB.Model;
using SonnetDB.Storage.Format;
using VelaShell.Core.Data;
using VelaShell.Core.Models;
using VelaShell.Infrastructure.Persistence;
using VelaShell.PluginSdk.TimeSeries;

namespace VelaShell.Infrastructure.Tests;

/// <summary>
/// SonnetDB.Core 多跳段替换链开库自愈与运行期防剪枝回归测试。
/// </summary>
[TestClass]
public sealed class SonnetDbSegmentReplacementRepairTests
{
    private sealed class PassthroughProtector : ISecretProtector
    {
        public string? Protect(string? plaintext) => plaintext;
        public string? Unprotect(string? ciphertext) => ciphertext;
    }

    private string _root = null!;

    [TestInitialize]
    public void Setup()
    {
        _root = Path.Combine(Path.GetTempPath(), $"vela-segrepl-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    [TestCleanup]
    public void Cleanup()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // Windows 上若残留内存映射句柄释放延迟,交由系统清理临时目录。
        }
    }

    [TestMethod]
    public async Task Open_SelfHealsDatabaseWedgedByMultiHopSegmentReplacementChain()
    {
        // 1. 先建好业务文档与保留的时序点。
        using (SonnetDbEngine seed = new(_root))
        {
            var repo = new SonnetDbSessionRepository(seed, new AesSecretProtector(Path.Combine(_root, "secret.key")));
            await repo.SaveSessionAsync(new SessionProfile { Name = "prod-db", Host = "10.0.0.9", Username = "admin" });
            await seed.WritePointAsync(
                SonnetDbEngine.ConnHistoryMeasurement,
                DateTimeOffset.FromUnixTimeSeconds(1_700_000_000),
                new Dictionary<string, string>
                {
                    ["profile_id"] = "p1",
                    ["host"] = "10.0.0.9",
                    ["username"] = "admin"
                },
                new Dictionary<string, FieldValue>
                {
                    ["name"] = FieldValue.FromString("prod-db"),
                    ["group_name"] = FieldValue.FromString("default"),
                    ["port"] = FieldValue.FromLong(22),
                    ["connection_type"] = FieldValue.FromLong(0),
                    ["success"] = FieldValue.FromBool(true),
                    ["duration_ms"] = FieldValue.FromLong(120)
                });
        }

        // 2. 直接经底层 Tsdb 构造「检查点段经历 2 跳替换(S1 → S2 → S3)」的真实卡死现场:
        //    模拟升级前已落入该状态的旧库,或后台多轮 Compaction 留下的多跳替换链。
        TsdbOptions rawOptions = SonnetDbEngine.CreateOptions(_root, fsync: false);
        using (Tsdb rawDb = Tsdb.Open(rawOptions))
        {
            rawDb.CreateMeasurement(CreateSimpleMeasurement("temp_m1"));
            rawDb.CreateMeasurement(CreateSimpleMeasurement("temp_m2"));
            rawDb.Write(CreateSimplePoint("temp_m1", 1_700_000_001_000, 1));
            rawDb.Write(CreateSimplePoint("temp_m2", 1_700_000_002_000, 2));
            // 额外写一条保留表的数据点,保证同段内始终有存活序列,触发改写(S1 → S2 → S3)而非整段删除。
            rawDb.Write(Point.Create(
                SonnetDbEngine.ConnHistoryMeasurement,
                1_700_000_003_000,
                new Dictionary<string, string>
                {
                    ["profile_id"] = "p2",
                    ["host"] = "10.0.0.10",
                    ["username"] = "root"
                },
                new Dictionary<string, FieldValue>
                {
                    ["name"] = FieldValue.FromString("jump"),
                    ["group_name"] = FieldValue.FromString("default"),
                    ["port"] = FieldValue.FromLong(22),
                    ["connection_type"] = FieldValue.FromLong(0),
                    ["success"] = FieldValue.FromBool(true),
                    ["duration_ms"] = FieldValue.FromLong(80)
                }));
            rawDb.FlushNow();

            Assert.IsTrue(rawDb.DropMeasurement("temp_m1"));
            Assert.IsTrue(rawDb.DropMeasurement("temp_m2"));
        }

        // SonnetDB.Core 5.3.0 在此现场会抛 InvalidDataException;5.4.0 已在底层修复该问题,
        // 因此回归测试同时兼容修复前后的上游版本,并继续验证 VelaShell 的开库与数据恢复路径。
        try
        {
            using Tsdb _ = Tsdb.Open(rawOptions);
        }
        catch (InvalidDataException ex)
        {
            StringAssert.Contains(ex.Message, "exceeds the highest verified durable checkpoint LSN 0");
        }

        // 3. SonnetDbEngine 开库应自动折叠多跳替换链并无损恢复。
        using (SonnetDbEngine healed = new(_root))
        {
            var repo = new SonnetDbSessionRepository(healed, new AesSecretProtector(Path.Combine(_root, "secret.key")));
            List<SessionProfile> sessions = await repo.GetAllSessionsAsync();
            Assert.HasCount(1, sessions);
            Assert.AreEqual("prod-db", sessions[0].Name);

            var queryResult = await healed.QueryAsync($"SELECT port FROM {SonnetDbEngine.ConnHistoryMeasurement}");
            Assert.HasCount(2, queryResult.Rows);
        }

        // 4. 自愈写回磁盘后,即便直接用原生 Tsdb.Open 也能一次打开。
        using (Tsdb verifiedRaw = Tsdb.Open(rawOptions))
        {
            Assert.IsGreaterThan(0L, verifiedRaw.CheckpointLsn);
        }
    }

    [TestMethod]
    public async Task PurgePlugin_DroppingFourMeasurementsOnSmallSegments_DoesNotPruneCheckpointLineage()
    {
        // 非内存映射小段(< 1 MB)连续 drop 4 张插件时序表会产生 S1 → S2 → S3 → S4 → S5:
        // 若不在每次 DropMeasurement 后即时折叠,第 3 次 drop 时 SonnetDB 的 PruneObsoleteRecords
        // 就会把首跳 [S1] → S2 从清单里剪掉,事后连开库自愈也无从恢复。
        using (SonnetDbEngine engine = new(_root))
        {
            var store = new SonnetDbPluginDataStore(engine, new PassthroughProtector());
            await engine.WritePointAsync(
                SonnetDbEngine.ConnHistoryMeasurement,
                DateTimeOffset.FromUnixTimeSeconds(1_700_000_100),
                new Dictionary<string, string>
                {
                    ["profile_id"] = "keep",
                    ["host"] = "192.168.1.1",
                    ["username"] = "ops"
                },
                new Dictionary<string, FieldValue>
                {
                    ["name"] = FieldValue.FromString("bastion"),
                    ["group_name"] = FieldValue.FromString("core"),
                    ["port"] = FieldValue.FromLong(22),
                    ["connection_type"] = FieldValue.FromLong(0),
                    ["success"] = FieldValue.FromBool(true),
                    ["duration_ms"] = FieldValue.FromLong(45)
                });

            ITimeSeriesApi ts = store.CreateTimeSeries("acme.telemetry");
            for (int i = 1; i <= 4; i++)
            {
                string table = $"metrics_{i}";
                ITimeSeries series = await ts.OpenAsync(new TimeSeriesDefinition(
                    table,
                    [
                        new TimeSeriesColumn("node", TimeSeriesColumnRole.Tag, TimeSeriesValueKind.Text),
                        new TimeSeriesColumn("val", TimeSeriesColumnRole.Field, TimeSeriesValueKind.Integer)
                    ]));
                await series.WriteAsync(new TimeSeriesPoint(
                    DateTimeOffset.FromUnixTimeSeconds(1_700_000_100 + i),
                    new Dictionary<string, string> { ["node"] = "n1" },
                    new Dictionary<string, TimeSeriesValue> { ["val"] = TimeSeriesValue.FromInteger(i) }));
            }

            // 刷成同一个小段并立下 WAL 检查点,再一次性清理该插件名下的全部 4 张时序表。
            await engine.FlushAsync();
            await store.PurgeAsync("acme.telemetry");
        }

        using (SonnetDbEngine reopened = new(_root))
        {
            var rows = await reopened.QueryAsync($"SELECT port FROM {SonnetDbEngine.ConnHistoryMeasurement}");
            Assert.HasCount(1, rows.Rows);
        }
    }

    [TestMethod]
    public async Task DropMeasurement_WhenCheckpointSegmentIsCompletelyDroppedBeforeAnotherDrop_PreservesCheckpointCoverage()
    {
        // 段 1 只含 m1,段 2 只含 m2(检查点落在段 2)。先删 m2(段 2 → 0 整段丢弃),再删 m1(段 1 → 0):
        // 第二次删除会触发 SonnetDB 的 PruneObsoleteRecords 把已无实体文件的 [2] → 0 剪掉;
        // DropMeasurementLocked 必须保住仍覆盖当前检查点段 2 的 [2] → 0 证明。
        using (SonnetDbEngine engine = new(_root))
        {
            await engine.EnsureMeasurementAsync(CreateSimpleMeasurement("only_m1"));
            await engine.EnsureMeasurementAsync(CreateSimpleMeasurement("only_m2"));

            await engine.WritePointAsync(
                "only_m1",
                DateTimeOffset.FromUnixTimeSeconds(1_700_000_201),
                new Dictionary<string, string> { ["k"] = "a" },
                new Dictionary<string, FieldValue> { ["v"] = FieldValue.FromLong(10) });
            await engine.FlushAsync();

            await engine.WritePointAsync(
                "only_m2",
                DateTimeOffset.FromUnixTimeSeconds(1_700_000_202),
                new Dictionary<string, string> { ["k"] = "b" },
                new Dictionary<string, FieldValue> { ["v"] = FieldValue.FromLong(20) });
            await engine.FlushAsync();

            bool droppedSecond = await engine.DropMeasurementAsync("only_m2");
            bool droppedFirst = await engine.DropMeasurementAsync("only_m1");
            Assert.IsTrue(droppedSecond);
            Assert.IsTrue(droppedFirst);
        }

        using (SonnetDbEngine reopened = new(_root))
        {
            IReadOnlyList<MeasurementSchema> remaining = await reopened.ListMeasurementsAsync();
            Assert.DoesNotContain(m => m.Name is "only_m1" or "only_m2", remaining);
        }
    }

    [TestMethod]
    public void CollapseRecords_PreservesPendingRecords_AndCollapsesMultiHopCommittedChains()
    {
        SonnetDbSegmentReplacementRepair.ReplacementRecord[] input =
        [
            new(SonnetDbSegmentReplacementRepair.StateCommitted, 0x51F, [0x51B, 0x51C, 0x51D, 0x51E]),
            new(SonnetDbSegmentReplacementRepair.StateCommitted, 0x520, [0x51F]),
            new(SonnetDbSegmentReplacementRepair.StateCommitted, 0x521, [0x520]),
            new(SonnetDbSegmentReplacementRepair.StateCommitted, 0x522, [0x521]),
            new(SonnetDbSegmentReplacementRepair.StatePending, 0x523, [0x522])
        ];

        List<SonnetDbSegmentReplacementRepair.ReplacementRecord> collapsed =
            SonnetDbSegmentReplacementRepair.CollapseRecords(input);

        Assert.HasCount(2, collapsed);
        Assert.AreEqual(SonnetDbSegmentReplacementRepair.StatePending, collapsed[0].State);
        Assert.AreEqual(0x523L, collapsed[0].ReplacementSegmentId);
        Assert.AreSequenceEqual([0x522L], collapsed[0].SourceSegmentIds);

        Assert.AreEqual(SonnetDbSegmentReplacementRepair.StateCommitted, collapsed[1].State);
        Assert.AreEqual(0x522L, collapsed[1].ReplacementSegmentId);
        Assert.AreSequenceEqual(
            [0x51BL, 0x51CL, 0x51DL, 0x51EL, 0x51FL, 0x520L, 0x521L],
            collapsed[1].SourceSegmentIds);

        // 序列化后再反序列化应保持逐字段与 CRC32 一致。
        string manifestPath = Path.Combine(_root, SonnetDbSegmentReplacementRepair.ManifestFileName);
        byte[] bytes = SonnetDbSegmentReplacementRepair.SerializeManifest(collapsed);
        File.WriteAllBytes(manifestPath, bytes);
        bool loaded = SonnetDbSegmentReplacementRepair.TryLoadManifest(
            manifestPath,
            out List<SonnetDbSegmentReplacementRepair.ReplacementRecord>? roundTripped,
            out _);

        Assert.IsTrue(loaded);
        Assert.HasCount(2, roundTripped!);
        Assert.AreEqual(0x522L, roundTripped[1].ReplacementSegmentId);
        Assert.AreSequenceEqual(collapsed[1].SourceSegmentIds, roundTripped[1].SourceSegmentIds);
    }

    [TestMethod]
    public void TryLoadManifest_RejectsCorruptedCrc_AndDoesNotOverwriteFile()
    {
        string manifestPath = Path.Combine(_root, SonnetDbSegmentReplacementRepair.ManifestFileName);
        byte[] valid = SonnetDbSegmentReplacementRepair.SerializeManifest(
        [
            new(SonnetDbSegmentReplacementRepair.StateCommitted, 2, [1]),
            new(SonnetDbSegmentReplacementRepair.StateCommitted, 3, [2])
        ]);
        valid[^16] ^= 0xFF; // 破坏尾部 CRC32
        File.WriteAllBytes(manifestPath, valid);

        bool healed = SonnetDbSegmentReplacementRepair.TryCollapseForOpenRecovery(_root, fsync: false);

        Assert.IsFalse(healed, "CRC 损坏的清单不得被改写掩盖");
        CollectionAssert.AreEqual(valid, File.ReadAllBytes(manifestPath));
    }

    private static MeasurementSchema CreateSimpleMeasurement(string name) =>
        MeasurementSchema.Create(name,
        [
            new("k", MeasurementColumnRole.Tag, FieldType.String),
            new("v", MeasurementColumnRole.Field, FieldType.Int64)
        ]);

    private static Point CreateSimplePoint(string measurement, long timestampMs, long value) =>
        Point.Create(
            measurement,
            timestampMs,
            new Dictionary<string, string> { ["k"] = "tag" },
            new Dictionary<string, FieldValue> { ["v"] = FieldValue.FromLong(value) });
}
