using System.Text.Json;
using VelaShell.Core.Models;

namespace VelaShell.Core.Tests.Models;

/// <summary>
/// 设置载入后的规整(<see cref="AppSettings.Normalize" />):把旧字段迁移到唯一权威字段。
/// </summary>
[TestClass]
[TestCategory("DataStore")]
public class AppSettingsNormalizeTests
{
    private static readonly JsonSerializerOptions LegacySettingsOptions = new() { PropertyNameCaseInsensitive = true };

    [TestMethod]
    public void VisualBell_IsMigratedToBellMode()
    {
        AppSettings settings = new();
        settings.TerminalBehavior.VisualBell = true;

        settings.Normalize();

        Assert.AreEqual("visual", settings.TerminalBehavior.BellMode);
        Assert.IsFalse(settings.TerminalBehavior.VisualBell);
    }

    /// <summary>
    /// 旧版把下载目录的默认值硬写成 "~/Downloads",Windows 上把"下载"文件夹改到别处的用户
    /// 因此永远拿不到自己指定的位置(#257)。存量配置里的这个字面默认值要迁成空串 = 跟随系统。
    /// </summary>
    [TestMethod]
    [DataRow("~/Downloads")]
    [DataRow("~\\Downloads")]
    [DataRow("  ~/Downloads  ")]
    public void LegacyDefaultDownloadDirectory_IsMigratedToFollowSystem(string legacy)
    {
        AppSettings settings = new();
        settings.Transfer.LocalDownloadDirectory = legacy;

        settings.Normalize();

        Assert.AreEqual(string.Empty, settings.Transfer.LocalDownloadDirectory);
        Assert.AreEqual(UserPathResolver.Downloads, UserPathResolver.ResolveOrDownloads(settings.Transfer.LocalDownloadDirectory));
    }

    [TestMethod]
    public void ExplicitDownloadDirectory_IsKept()
    {
        string chosen = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "vela-dl"));
        AppSettings settings = new();
        settings.Transfer.LocalDownloadDirectory = chosen;

        settings.Normalize();

        Assert.AreEqual(chosen, settings.Transfer.LocalDownloadDirectory);
    }

    [TestMethod]
    public void DefaultDownloadDirectory_IsEmpty_MeaningFollowSystem() =>
        Assert.AreEqual(string.Empty, new AppSettings().Transfer.LocalDownloadDirectory);

    /// <summary>新装用户不该被默认打开录制:录制把终端原始输出整份落库,一开就是按 GB 长。</summary>
    [TestMethod]
    public void SessionRecording_IsOffByDefault() =>
        Assert.IsFalse(new AppSettings().Security.RecordProductionSessions);

    /// <summary>
    /// 存量配置里的 <c>true</c> 分不清是用户选的还是旧默认值带的(这开关早年默认开启且从未征求同意),
    /// 因此统一关一次。
    /// </summary>
    [TestMethod]
    public void LegacyRecordingDefault_IsTurnedOffOnce()
    {
        AppSettings settings = new();
        settings.Security.RecordProductionSessions = true;
        settings.Security.RecordingOptInMigrated = false;

        settings.Normalize();

        Assert.IsFalse(settings.Security.RecordProductionSessions);
        Assert.IsTrue(settings.Security.RecordingOptInMigrated, "迁移标记要落下,之后不再插手用户的选择");
    }

    /// <summary>迁移只做一次:用户此后自己打开录制,再次载入设置不能又给关掉。</summary>
    [TestMethod]
    public void RecordingOptIn_AfterMigration_IsRespected()
    {
        AppSettings settings = new();
        settings.Security.RecordProductionSessions = true;
        settings.Security.RecordingOptInMigrated = true;

        settings.Normalize();

        Assert.IsTrue(settings.Security.RecordProductionSessions);
    }

    /// <summary>自动下载更新多一次几十 MB 的外呼下载,默认关(维护约定第 6 条)。</summary>
    [TestMethod]
    public void AutoDownloadUpdates_IsOffByDefault() =>
        Assert.IsFalse(new AppSettings().General.AutoDownloadUpdates);

    /// <summary>
    /// 这个字段早年默认 true,却没有界面、也没有消费者:存量配置里落盘的 true 只能是旧默认值,统一关一次。
    /// </summary>
    [TestMethod]
    public void LegacyAutoDownloadDefault_IsTurnedOffOnce()
    {
        AppSettings settings = new();
        settings.General.AutoDownloadUpdates = true;
        settings.General.AutoDownloadUpdatesOptInMigrated = false;

        settings.Normalize();

        Assert.IsFalse(settings.General.AutoDownloadUpdates);
        Assert.IsTrue(settings.General.AutoDownloadUpdatesOptInMigrated, "迁移标记要落下,之后不再插手用户的选择");
    }

    /// <summary>迁移只做一次:用户此后在设置页打开自动下载,再次载入设置不能又给关掉。</summary>
    [TestMethod]
    public void AutoDownloadOptIn_AfterMigration_IsRespected()
    {
        AppSettings settings = new();
        settings.General.AutoDownloadUpdates = true;
        settings.General.AutoDownloadUpdatesOptInMigrated = true;

        settings.Normalize();

        Assert.IsTrue(settings.General.AutoDownloadUpdates);
    }

    /// <summary>
    /// 「换了台服务器、IP 没变」是最常见的正当指纹变更(#476)。默认直接阻断会把它报成一条
    /// 连接错误,用户只能去删数据库里的记录 —— 默认改为弹窗裁决。
    /// </summary>
    [TestMethod]
    public void FingerprintChange_IsNotBlockedByDefault() =>
        Assert.IsFalse(new AppSettings().Security.BlockOnFingerprintChange);

    /// <summary>存量配置里的 <c>true</c> 分不清是用户选的还是旧默认值,统一关一次。</summary>
    [TestMethod]
    public void LegacyFingerprintBlock_IsTurnedOffOnce()
    {
        AppSettings settings = new();
        settings.Security.BlockOnFingerprintChange = true;
        settings.Security.FingerprintChangeDefaultMigrated = false;

        settings.Normalize();

        Assert.IsFalse(settings.Security.BlockOnFingerprintChange);
        Assert.IsTrue(settings.Security.FingerprintChangeDefaultMigrated, "迁移标记要落下,之后不再插手用户的选择");
    }

    /// <summary>迁移只做一次:用户此后自己打开阻断,再次载入设置不能又给关掉。</summary>
    [TestMethod]
    public void FingerprintBlock_AfterMigration_IsRespected()
    {
        AppSettings settings = new();
        settings.Security.BlockOnFingerprintChange = true;
        settings.Security.FingerprintChangeDefaultMigrated = true;

        settings.Normalize();

        Assert.IsTrue(settings.Security.BlockOnFingerprintChange);
    }

    /// <summary>
    /// 首次连接没见过的主机先弹窗核对指纹(与 OpenSSH 的 ask 一致;维护者 2026-10-25 定):
    /// 首次即信任记下的,正是路上有人时那把冒名的钥。
    /// </summary>
    [TestMethod]
    public void FirstFingerprint_IsConfirmedByDefault() =>
        Assert.IsTrue(new AppSettings().Security.ConfirmFirstFingerprint);

    /// <summary>
    /// 存量配置里的 <c>false</c> 分不清是用户主动关的还是旧默认值(早先默认关),统一打开一次 ——
    /// 落盘的 JSON 照原样读进来再规整,与真实升级同一条路。
    /// </summary>
    [TestMethod]
    public void LegacyFirstFingerprintDefault_IsTurnedOnOnce()
    {
        AppSettings settings = JsonSerializer.Deserialize<AppSettings>(
            """{"security":{"confirmFirstFingerprint":false}}""", LegacySettingsOptions)!;
        Assert.IsFalse(settings.Security.ConfirmFirstFingerprint, "前提:旧配置里落盘的是 false");

        settings.Normalize();

        Assert.IsTrue(settings.Security.ConfirmFirstFingerprint);
        Assert.IsTrue(settings.Security.FirstFingerprintDefaultMigrated, "迁移标记要落下,之后不再插手用户的选择");
    }

    /// <summary>迁移只做一次:用户此后自己关掉首次确认(改回 TOFU),再次载入设置不能又给打开。</summary>
    [TestMethod]
    public void FirstFingerprintOptOut_AfterMigration_IsRespected()
    {
        AppSettings settings = new();
        settings.Security.ConfirmFirstFingerprint = false;
        settings.Security.FirstFingerprintDefaultMigrated = true;

        settings.Normalize();

        Assert.IsFalse(settings.Security.ConfirmFirstFingerprint);
    }

    /// <summary>
    /// 侧栏竖线从折叠里拆出来(#586)之前,开着折叠的人一直看得到这条线:迁移时线跟着折叠走,
    /// 升级后看到的侧栏和以前一模一样。
    /// </summary>
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void FoldGuideLine_FollowsFoldMarkerOnce(bool foldOn)
    {
        AppSettings settings = new();
        settings.TerminalBehavior.ShowFoldMarker = foldOn;
        settings.TerminalBehavior.ShowFoldGuideLine = !foldOn;
        settings.TerminalBehavior.FoldGuideLineMigrated = false;

        settings.Normalize();

        Assert.AreEqual(foldOn, settings.TerminalBehavior.ShowFoldGuideLine);
        Assert.IsTrue(settings.TerminalBehavior.FoldGuideLineMigrated, "迁移标记要落下,之后不再插手用户的选择");
    }

    /// <summary>迁移只做一次:此后「只要线不要折叠」或「只要折叠不要线」都得留得住。</summary>
    [TestMethod]
    [DataRow(true, false)]
    [DataRow(false, true)]
    public void FoldGuideLine_AfterMigration_IsIndependent(bool foldOn, bool lineOn)
    {
        AppSettings settings = new();
        settings.TerminalBehavior.ShowFoldMarker = foldOn;
        settings.TerminalBehavior.ShowFoldGuideLine = lineOn;
        settings.TerminalBehavior.FoldGuideLineMigrated = true;

        settings.Normalize();

        Assert.AreEqual(foldOn, settings.TerminalBehavior.ShowFoldMarker);
        Assert.AreEqual(lineOn, settings.TerminalBehavior.ShowFoldGuideLine);
    }
}
