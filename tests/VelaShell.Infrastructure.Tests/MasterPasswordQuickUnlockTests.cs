using System.Security.Cryptography;
using System.Text;
using VelaShell.Core.Data;
using VelaShell.Infrastructure.Persistence;
using static VelaShell.Infrastructure.Tests.MasterPasswordTestKit;

namespace VelaShell.Infrastructure.Tests;

/// <summary>
/// 快速解锁(Windows Hello / Touch ID):包裹里多一条「任选其一」的记录。开启要核对主密码、登记失败或中途写不进时什么都不留;
/// 修改主密码、恢复码设新主密码之后照样能用;取消与平台那一份失效不计输错,主密码那条路始终都在;关闭在锁着时也能做。
/// 平台本身用假的(真的 Windows Hello / Touch ID 只能在真机上验证)。
/// </summary>
[TestClass]
public sealed class MasterPasswordQuickUnlockTests
{
    private const string Password = "correct horse battery staple";
    private const string NewPassword = "a different long passphrase";
    private const string Prompt = "unlock saved passwords";

    private string _root = null!;
    private string _keyFile = null!;

    [TestInitialize]
    public void Setup()
    {
        _root = Path.Combine(Path.GetTempPath(), "velashell-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _keyFile = Path.Combine(_root, "secret.key");
    }

    [TestCleanup]
    public void Cleanup()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // 留给临时目录清理。
        }
    }

    private string HeaderFile => _keyFile + MasterKeyResolver.HeaderSuffix;

    private MasterPasswordHeader Header => MasterPasswordHeader.Parse(File.ReadAllText(HeaderFile))!;

    private AesSecretProtector Protector(IMasterKeyStore? store, TimeProvider? time = null) =>
        new(new MasterKeyResolver(_keyFile, store), time, TestCost);

    /// <summary>密钥链里一把密钥、加密一段,开好主密码(带恢复码);返回密文与恢复码。</summary>
    private (string Cipher, string RecoveryCode) EnabledWithPassword(MemoryKeychain store)
    {
        string cipher = Protector(store).Protect("hunter2")!;
        MasterPasswordChangeResult enabled = Protector(store).Vault.Enable(Utf8(Password), withRecoveryCode: true);
        Assert.AreEqual(MasterPasswordChangeStatus.Done, enabled.Status);
        return (cipher, enabled.RecoveryCode!);
    }

    private static int CountRecords(MemoryKeychain store, WrapKind kind) => store.Entries.Values.Sum(v =>
        MasterKeyEnvelope.TryParse(v, out MasterKeyEnvelope? e) ? e!.Records.Count(r => r.Kind == kind) : 0);

    // ———— 开启与解锁 ————

    [TestMethod]
    public void Enable_ThenTheNextStart_UnlocksWithQuickUnlock_AndThePasswordStillWorks()
    {
        var store = new MemoryKeychain();
        (string cipher, _) = EnabledWithPassword(store);
        var platform = new FakeQuickUnlock();

        MasterPasswordChangeResult result = Protector(store).Vault.EnableQuickUnlock(Utf8(Password), platform, 0, Prompt);

        Assert.AreEqual(MasterPasswordChangeStatus.Done, result.Status);
        Assert.HasCount(1, platform.Keys, "系统里登记了一份");
        Assert.AreEqual(1, platform.RetrieveCount, "登记之后取回核对了一次(与写存储的读回核对同一规矩)");
        Assert.IsNotNull(Header.QuickUnlock);
        Assert.AreEqual(QuickUnlockKind.WindowsHello, Header.QuickUnlock!.Kind);
        Assert.AreEqual(1, CountRecords(store, WrapKind.QuickUnlock));
        Assert.AreEqual(1, CountRecords(store, WrapKind.Password), "主密码那一条还在");
        Assert.AreEqual(1, CountRecords(store, WrapKind.Recovery), "恢复码那一条还在");

        AesSecretProtector next = Protector(store);
        Assert.IsTrue(next.IsLocked);
        Assert.IsNotNull(next.Vault.QuickUnlock);
        Assert.AreEqual(MasterPasswordUnlockStatus.Unlocked, next.Vault.UnlockWithQuickUnlock(platform, 0, Prompt).Status);
        Assert.IsFalse(next.Vault.UnlockedWithRecoveryCode, "快速解锁不是恢复码:不要求设新主密码");
        Assert.AreEqual("hunter2", next.Unprotect(cipher));

        AesSecretProtector viaPassword = Protector(store);
        Assert.AreEqual(MasterPasswordUnlockStatus.Unlocked, viaPassword.Vault.Unlock(Utf8(Password)).Status);
        Assert.AreEqual("hunter2", viaPassword.Unprotect(cipher));
    }

    [TestMethod]
    public void Enable_WithTheWrongPassword_RegistersNothing()
    {
        var store = new MemoryKeychain();
        EnabledWithPassword(store);
        var platform = new FakeQuickUnlock();

        MasterPasswordChangeResult result = Protector(store).Vault.EnableQuickUnlock(Utf8("not the password"), platform, 0, Prompt);

        Assert.AreEqual(MasterPasswordChangeStatus.WrongPassword, result.Status);
        Assert.IsEmpty(platform.Keys, "主密码不对就不去系统里登记");
        Assert.IsNull(Header.QuickUnlock);
        Assert.AreEqual(0, CountRecords(store, WrapKind.QuickUnlock));
    }

    [TestMethod]
    public void Enable_CanceledInTheSystemPrompt_LeavesNothingBehind()
    {
        var store = new MemoryKeychain();
        EnabledWithPassword(store);
        var before = store.Entries.ToDictionary(static e => e.Key, static e => e.Value.ToArray());
        string headerBefore = File.ReadAllText(HeaderFile);
        var platform = new FakeQuickUnlock { NextRetrieve = QuickUnlockSecretStatus.Canceled };

        MasterPasswordChangeResult result = Protector(store).Vault.EnableQuickUnlock(Utf8(Password), platform, 0, Prompt);

        Assert.AreEqual(MasterPasswordChangeStatus.Canceled, result.Status);
        Assert.IsEmpty(platform.Keys, "取回核对时取消:刚登记的那份删掉");
        Assert.AreEqual(headerBefore, File.ReadAllText(HeaderFile));
        foreach ((string id, byte[] value) in before)
        {
            CollectionAssert.AreEqual(value, store.Entries[id]);
        }
    }

    [TestMethod]
    public void Enable_WhenThePlatformIsUnavailable_SaysWhy()
    {
        var store = new MemoryKeychain();
        EnabledWithPassword(store);
        var platform = new FakeQuickUnlock { UnavailableReason = "no biometric hardware" };

        MasterPasswordChangeResult result = Protector(store).Vault.EnableQuickUnlock(Utf8(Password), platform, 0, Prompt);

        Assert.AreEqual(MasterPasswordChangeStatus.QuickUnlockUnavailable, result.Status);
        Assert.AreEqual("no biometric hardware", result.Detail);
        Assert.IsEmpty(platform.Keys);
    }

    [TestMethod]
    public void Enable_FailingToWriteASlot_RestoresEverything_AndRemovesTheRegistration()
    {
        var store = new MemoryKeychain();
        string first = Protector(store).Protect("first")!;
        store.Unavailable = "locked keyring";
        string second = Protector(store).Protect("second")!;
        store.Unavailable = null;
        _ = Protector(store).GetKeyStatus();
        Assert.AreEqual(MasterPasswordChangeStatus.Done, Protector(store).Vault.Enable(Utf8(Password), withRecoveryCode: false).Status);
        var before = store.Entries.ToDictionary(static e => e.Key, static e => e.Value.ToArray());
        string headerBefore = File.ReadAllText(HeaderFile);
        var platform = new FakeQuickUnlock();
        store.FailOneSaveAfter = 1; // 第一个条目加上了,第二个写不进去(写回原样写得进去)

        MasterPasswordChangeResult result = Protector(store).Vault.EnableQuickUnlock(Utf8(Password), platform, 0, Prompt);

        Assert.AreEqual(MasterPasswordChangeStatus.StorageFailed, result.Status);
        Assert.IsEmpty(platform.Keys, "登记删掉了");
        Assert.AreEqual(headerBefore, File.ReadAllText(HeaderFile), "头没换");
        foreach ((string id, byte[] value) in before)
        {
            CollectionAssert.AreEqual(value, store.Entries[id], "每个条目写回原样");
        }
        AesSecretProtector next = Protector(store);
        Assert.AreEqual(MasterPasswordUnlockStatus.Unlocked, next.Vault.Unlock(Utf8(Password)).Status);
        Assert.AreEqual("first", next.Unprotect(first));
        Assert.AreEqual("second", next.Unprotect(second));
    }

    [TestMethod]
    public void EnablingAgain_ReplacesTheRegistration_AndRemovesTheOldOne()
    {
        var store = new MemoryKeychain();
        (string cipher, _) = EnabledWithPassword(store);
        var platform = new FakeQuickUnlock();
        Assert.AreEqual(MasterPasswordChangeStatus.Done, Protector(store).Vault.EnableQuickUnlock(Utf8(Password), platform, 0, Prompt).Status);
        string oldId = Header.QuickUnlock!.CredentialId;

        Assert.AreEqual(MasterPasswordChangeStatus.Done, Protector(store).Vault.EnableQuickUnlock(Utf8(Password), platform, 0, Prompt).Status);

        Assert.AreNotEqual(oldId, Header.QuickUnlock!.CredentialId);
        Assert.IsFalse(platform.Keys.ContainsKey(oldId), "旧的那份从系统里删掉了");
        Assert.HasCount(1, platform.Keys);
        Assert.AreEqual(1, CountRecords(store, WrapKind.QuickUnlock), "旧登记那一条清掉了");
        AesSecretProtector next = Protector(store);
        Assert.AreEqual(MasterPasswordUnlockStatus.Unlocked, next.Vault.UnlockWithQuickUnlock(platform, 0, Prompt).Status);
        Assert.AreEqual("hunter2", next.Unprotect(cipher));
    }

    // ———— 与主密码那几项操作的关系 ————

    [TestMethod]
    public void QuickUnlock_SurvivesChangingTheMasterPassword()
    {
        var store = new MemoryKeychain();
        (string cipher, _) = EnabledWithPassword(store);
        var platform = new FakeQuickUnlock();
        Assert.AreEqual(MasterPasswordChangeStatus.Done, Protector(store).Vault.EnableQuickUnlock(Utf8(Password), platform, 0, Prompt).Status);

        Assert.AreEqual(MasterPasswordChangeStatus.Done, Protector(store).Vault.Change(Utf8(Password), Utf8(NewPassword)).Status);

        Assert.IsNotNull(Header.QuickUnlock, "新头带着快速解锁的登记");
        AesSecretProtector viaQuick = Protector(store);
        Assert.AreEqual(MasterPasswordUnlockStatus.Unlocked, viaQuick.Vault.UnlockWithQuickUnlock(platform, 0, Prompt).Status);
        Assert.AreEqual("hunter2", viaQuick.Unprotect(cipher));
        AesSecretProtector viaNew = Protector(store);
        Assert.AreEqual(MasterPasswordUnlockStatus.Unlocked, viaNew.Vault.Unlock(Utf8(NewPassword)).Status);
    }

    [TestMethod]
    public void QuickUnlock_SurvivesSettingANewPasswordAfterTheRecoveryCode()
    {
        var store = new MemoryKeychain();
        (string cipher, string code) = EnabledWithPassword(store);
        var platform = new FakeQuickUnlock();
        Assert.AreEqual(MasterPasswordChangeStatus.Done, Protector(store).Vault.EnableQuickUnlock(Utf8(Password), platform, 0, Prompt).Status);
        AesSecretProtector recovered = Protector(store);
        Assert.AreEqual(MasterPasswordUnlockStatus.Unlocked, recovered.Vault.UnlockWithRecoveryCode(code).Status);

        Assert.AreEqual(MasterPasswordChangeStatus.Done, recovered.Vault.SetPasswordAfterRecovery(Utf8(NewPassword)).Status);

        AesSecretProtector viaQuick = Protector(store);
        Assert.AreEqual(MasterPasswordUnlockStatus.Unlocked, viaQuick.Vault.UnlockWithQuickUnlock(platform, 0, Prompt).Status);
        Assert.AreEqual("hunter2", viaQuick.Unprotect(cipher));
    }

    [TestMethod]
    public void TurningTheMasterPasswordOff_RemovesTheQuickUnlockKey()
    {
        var store = new MemoryKeychain();
        EnabledWithPassword(store);
        var platform = new FakeQuickUnlock();
        AesSecretProtector protector = Protector(store);
        var service = new MasterPasswordService(protector, prompt: null, audit: null, platform);
        Assert.AreEqual(MasterPasswordChangeStatus.Done, service.EnableQuickUnlockAsync(Utf8(Password), 0).GetAwaiter().GetResult().Status);
        Assert.IsTrue(service.HasQuickUnlock);

        Assert.AreEqual(MasterPasswordChangeStatus.Done, service.DisableAsync(Utf8(Password)).GetAwaiter().GetResult().Status);

        Assert.IsEmpty(platform.Keys, "主密码关掉之后,系统里那份没有东西可开了:删掉");
        Assert.IsFalse(service.HasQuickUnlock);
        Assert.IsFalse(File.Exists(HeaderFile));
    }

    // ———— 取消、失效、退避 ————

    [TestMethod]
    public void Canceling_IsNotAWrongGuess_AndQuickUnlockIsNotHeldBackByThePasswordBackoff()
    {
        var store = new MemoryKeychain();
        EnabledWithPassword(store);
        var platform = new FakeQuickUnlock();
        Assert.AreEqual(MasterPasswordChangeStatus.Done, Protector(store).Vault.EnableQuickUnlock(Utf8(Password), platform, 0, Prompt).Status);
        var clock = new ManualClock();
        AesSecretProtector next = Protector(store, clock);

        platform.NextRetrieve = QuickUnlockSecretStatus.Canceled;
        Assert.AreEqual(MasterPasswordUnlockStatus.Canceled, next.Vault.UnlockWithQuickUnlock(platform, 0, Prompt).Status);
        Assert.AreEqual(TimeSpan.Zero, next.Vault.RetryAfter, "取消不计输错");

        Assert.AreEqual(MasterPasswordUnlockStatus.WrongSecret, next.Vault.Unlock(Utf8("wrong")).Status);
        Assert.IsGreaterThan(TimeSpan.Zero, next.Vault.RetryAfter);
        Assert.AreEqual(MasterPasswordUnlockStatus.Unlocked, next.Vault.UnlockWithQuickUnlock(platform, 0, Prompt).Status,
            "输错主密码之后的退避挡的是一个个试口令,不挡快速解锁");
    }

    [TestMethod]
    public void AGoneSystemKey_ReportsUnavailable_AndThePasswordStillWorks()
    {
        var store = new MemoryKeychain();
        (string cipher, _) = EnabledWithPassword(store);
        var platform = new FakeQuickUnlock();
        Assert.AreEqual(MasterPasswordChangeStatus.Done, Protector(store).Vault.EnableQuickUnlock(Utf8(Password), platform, 0, Prompt).Status);
        platform.Keys.Clear(); // 重置了 Windows Hello / 改了指纹
        AesSecretProtector next = Protector(store);

        Assert.AreEqual(MasterPasswordUnlockStatus.QuickUnlockUnavailable, next.Vault.UnlockWithQuickUnlock(platform, 0, Prompt).Status);
        Assert.AreEqual(TimeSpan.Zero, next.Vault.RetryAfter);
        Assert.IsTrue(next.IsLocked);
        Assert.AreEqual(MasterPasswordUnlockStatus.Unlocked, next.Vault.Unlock(Utf8(Password)).Status);
        Assert.AreEqual("hunter2", next.Unprotect(cipher));
    }

    [TestMethod]
    public void TheSystemReturningDifferentBytes_DoesNotUnlock_AndIsNotAWrongGuess()
    {
        var store = new MemoryKeychain();
        EnabledWithPassword(store);
        var platform = new FakeQuickUnlock();
        Assert.AreEqual(MasterPasswordChangeStatus.Done, Protector(store).Vault.EnableQuickUnlock(Utf8(Password), platform, 0, Prompt).Status);
        string id = Header.QuickUnlock!.CredentialId;
        platform.Keys[id] = RandomNumberGenerator.GetBytes(32);
        AesSecretProtector next = Protector(store);

        Assert.AreEqual(MasterPasswordUnlockStatus.QuickUnlockUnavailable, next.Vault.UnlockWithQuickUnlock(platform, 0, Prompt).Status);
        Assert.AreEqual(TimeSpan.Zero, next.Vault.RetryAfter);
        Assert.IsTrue(next.IsLocked);
    }

    [TestMethod]
    public void ADataFolderFromAnotherPlatform_DoesNotTryTheWrongKindOfQuickUnlock()
    {
        var store = new MemoryKeychain();
        EnabledWithPassword(store);
        Assert.AreEqual(MasterPasswordChangeStatus.Done,
            Protector(store).Vault.EnableQuickUnlock(Utf8(Password), new FakeQuickUnlock(QuickUnlockKind.TouchId), 0, Prompt).Status);
        var windows = new FakeQuickUnlock();

        Assert.AreEqual(MasterPasswordUnlockStatus.QuickUnlockUnavailable, Protector(store).Vault.UnlockWithQuickUnlock(windows, 0, Prompt).Status);
        Assert.AreEqual(0, windows.RetrieveCount, "种类对不上就不去问系统");
    }

    // ———— 关闭 ————

    [TestMethod]
    public void Disable_WorksWhileLocked_StripsTheRecords_AndRemovesTheSystemKey()
    {
        var store = new MemoryKeychain();
        (string cipher, string code) = EnabledWithPassword(store);
        var platform = new FakeQuickUnlock();
        Assert.AreEqual(MasterPasswordChangeStatus.Done, Protector(store).Vault.EnableQuickUnlock(Utf8(Password), platform, 0, Prompt).Status);
        AesSecretProtector locked = Protector(store);
        Assert.IsTrue(locked.IsLocked);

        Assert.AreEqual(MasterPasswordChangeStatus.Done, locked.Vault.DisableQuickUnlock(platform).Status);

        Assert.IsTrue(locked.IsLocked, "关闭快速解锁不解锁任何东西");
        Assert.IsNull(Header.QuickUnlock);
        Assert.AreEqual(0, CountRecords(store, WrapKind.QuickUnlock));
        Assert.IsEmpty(platform.Keys);
        Assert.AreEqual(MasterPasswordUnlockStatus.QuickUnlockUnavailable, locked.Vault.UnlockWithQuickUnlock(platform, 0, Prompt).Status);
        Assert.AreEqual(MasterPasswordUnlockStatus.Unlocked, locked.Vault.Unlock(Utf8(Password)).Status, "同一个进程里照样能用主密码解开");
        Assert.AreEqual("hunter2", locked.Unprotect(cipher));
        AesSecretProtector viaCode = Protector(store);
        Assert.AreEqual(MasterPasswordUnlockStatus.Unlocked, viaCode.Vault.UnlockWithRecoveryCode(code).Status);
    }

    [TestMethod]
    public void Disable_WhenTheSlotsCannotBeRewritten_StillTurnsItOff_AndThePasswordUnlockCleansUp()
    {
        var store = new MemoryKeychain();
        EnabledWithPassword(store);
        var platform = new FakeQuickUnlock();
        Assert.AreEqual(MasterPasswordChangeStatus.Done, Protector(store).Vault.EnableQuickUnlock(Utf8(Password), platform, 0, Prompt).Status);
        store.FailSavesAfter = 0;

        Assert.AreEqual(MasterPasswordChangeStatus.Done, Protector(store).Vault.DisableQuickUnlock(platform).Status);

        Assert.IsNull(Header.QuickUnlock, "头先换掉:这一刻起那一条再也用不上");
        Assert.AreEqual(1, CountRecords(store, WrapKind.QuickUnlock), "条目写不进,残留着");
        store.FailSavesAfter = -1;
        Assert.AreEqual(MasterPasswordUnlockStatus.Unlocked, Protector(store).Vault.Unlock(Utf8(Password)).Status);
        Assert.AreEqual(0, CountRecords(store, WrapKind.QuickUnlock), "用主密码解锁之后的收尾清掉了残留");
    }

    // ———— 格式 ————

    [TestMethod]
    public void Header_RoundTripsTheQuickUnlockRegistration()
    {
        var quick = new QuickUnlockHeader(QuickUnlockKind.WindowsHello, RandomNumberGenerator.GetBytes(16), QuickUnlockHeader.NewCredentialId(),
            RandomNumberGenerator.GetBytes(256));
        MasterPasswordHeader header = MasterPasswordHeader.CreateNew(null, MasterPasswordHeaderState.Active, TestCost).WithQuickUnlock(quick);

        MasterPasswordHeader parsed = MasterPasswordHeader.Parse(header.Serialize())!;

        Assert.IsNotNull(parsed.QuickUnlock);
        Assert.AreEqual(quick.Kind, parsed.QuickUnlock!.Kind);
        Assert.AreEqual(quick.CredentialId, parsed.QuickUnlock.CredentialId);
        CollectionAssert.AreEqual(quick.Salt, parsed.QuickUnlock.Salt);
        CollectionAssert.AreEqual(quick.Blob, parsed.QuickUnlock.Blob);
        CollectionAssert.AreEqual(quick.WrapId, parsed.QuickUnlock.WrapId);
        Assert.IsNotNull(parsed.WithState(MasterPasswordHeaderState.Disabling).QuickUnlock, "换进度不丢登记");
    }

    [TestMethod]
    public void Header_WithBrokenQuickUnlockLines_StillReadsForThePassword()
    {
        MasterPasswordHeader header = MasterPasswordHeader.CreateNew(null, MasterPasswordHeaderState.Active, TestCost);
        string text = header.Serialize() + "quick-unlock=touch-id\nquick-unlock-salt=not base64!\nquick-unlock-id=xyz\n";

        MasterPasswordHeader? parsed = MasterPasswordHeader.Parse(text);

        Assert.IsNotNull(parsed, "快速解锁那几行坏了不能连主密码一起读不出来");
        Assert.IsNull(parsed!.QuickUnlock);
        CollectionAssert.AreEqual(header.Salt, parsed.Salt);
    }

    [TestMethod]
    public void Envelope_KeepsRecordsOfKindsItDoesNotKnow()
    {
        byte[] dek = RandomNumberGenerator.GetBytes(32);
        byte[] kek = RandomNumberGenerator.GetBytes(32);
        WrapRecord password = MasterKeyEnvelope.Wrap(WrapKind.Password, MasterKeyEnvelope.WrapIdOf(WrapKind.Password, new byte[16]), kek, dek);
        WrapRecord future = password with { Kind = (WrapKind)0x5A };
        byte[] bytes = new MasterKeyEnvelope([password, future]).ToBytes();

        Assert.IsTrue(MasterKeyEnvelope.TryParse(bytes, out MasterKeyEnvelope? parsed), "以后的版本再加一种钥匙,这一版也认得出这是包裹");
        Assert.HasCount(2, parsed!.Records);
        Assert.IsTrue(MasterKeyEnvelope.TryUnwrap(parsed.Find(WrapKind.Password, password.WrapId)!, kek, out byte[] opened));
        CollectionAssert.AreEqual(dek, opened);
    }

    /// <summary>假的平台:把登记的 32 字节放在内存里,「blob」是编号的 UTF-8(取回时核对交回来的是不是这一份)。</summary>
    private sealed class FakeQuickUnlock(QuickUnlockKind kind = QuickUnlockKind.WindowsHello) : IQuickUnlockPlatform
    {
        public Dictionary<string, byte[]> Keys { get; } = [];

        /// <summary>非 null 时下一次取回交回这个结果(一次性)。</summary>
        public QuickUnlockSecretStatus? NextRetrieve { get; set; }

        /// <summary>非 null 时整个平台用不了。</summary>
        public string? UnavailableReason { get; set; }

        public int RetrieveCount { get; private set; }

        public QuickUnlockKind Kind => kind;

        public QuickUnlockAvailability CheckAvailability() =>
            UnavailableReason is { } reason ? new(kind, false, reason) : new(kind, true);

        public QuickUnlockSecretResult Enroll(string credentialId, ReadOnlySpan<byte> secret, nint ownerWindow, string prompt)
        {
            Keys[credentialId] = secret.ToArray();
            return QuickUnlockSecretResult.Ok(Encoding.UTF8.GetBytes(credentialId));
        }

        public QuickUnlockSecretResult Retrieve(string credentialId, ReadOnlySpan<byte> blob, nint ownerWindow, string prompt)
        {
            RetrieveCount++;
            if (NextRetrieve is { } forced)
            {
                NextRetrieve = null;
                return new(forced, Error: "forced");
            }
            Assert.AreEqual(credentialId, Encoding.UTF8.GetString(blob), "解锁时把登记时交回的字节原样交回来");
            return Keys.TryGetValue(credentialId, out byte[]? secret) ? QuickUnlockSecretResult.Ok([.. secret]) : QuickUnlockSecretResult.Missing("gone");
        }

        public bool Remove(string credentialId)
        {
            Keys.Remove(credentialId);
            return true;
        }
    }
}
