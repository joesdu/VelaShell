using System.Runtime.InteropServices;
using System.Text;
using VelaShell.Core.Ssh;
using VelaShell.Security;
using VelaShell.Services;
using VelaShell.Services.MasterPassword;

namespace VelaShell.Tests.Services;

[TestClass]
public sealed class SudoSessionCacheTests
{
    [TestMethod]
    public void DisabledByDefault_NeverAutoApprovesOrCachesPasswords()
    {
        using var cache = new SudoSessionCache();
        var ctx = new SudoExecutionContext("velashell.ai", "lenovo@10.0.0.1:22", "ssh:0001:lenovo@10.0.0.1:22");
        using var pwd = new SudoPassword("Secret#123".AsSpan());

        cache.StagePassword(ctx, pwd.Utf8.Span);
        cache.CommitAuthenticationSucceeded(ctx, autoAuthEnabled: false, TimeSpan.FromMinutes(15));

        Assert.IsFalse(cache.HasActiveTickets);
        Assert.IsFalse(cache.TryAutoApprove(ctx, autoAuthEnabled: false));
        Assert.IsNull(cache.TryTakeCachedPassword(ctx, attempt: 1, autoAuthEnabled: false));
    }

    [TestMethod]
    public void EnabledPolicy_ActivatesOnlyAfterVerifiedStart_IsolatesPerConnection_AndExpiresAtFixedDeadline()
    {
        var clock = new ManualTimeProvider();
        using var disconnectA = new CancellationTokenSource();
        using var cache = new SudoSessionCache(clock);
        var connA = new SudoExecutionContext("velashell.ai", "lenovo@host-a:22", "ssh:AAAA:lenovo@host-a:22", disconnectA.Token);
        var connB = new SudoExecutionContext("velashell.ai", "lenovo@host-b:22", "ssh:BBBB:lenovo@host-b:22");

        using (var typed = new SudoPassword("密碼é🙂".AsSpan()))
        {
            cache.StagePassword(connA, typed.Utf8.Span);
        }

        // 尚未收到远端 Running 启动标记前不得提前生效。
        Assert.IsFalse(cache.HasActiveTickets);
        Assert.IsFalse(cache.TryAutoApprove(connA, autoAuthEnabled: true));
        Assert.IsNull(cache.TryTakeCachedPassword(connA, attempt: 1, autoAuthEnabled: true));

        // 远端确认启动后激活 15 分钟票据。
        cache.CommitAuthenticationSucceeded(connA, autoAuthEnabled: true, TimeSpan.FromMinutes(15));
        Assert.IsTrue(cache.HasActiveTickets);
        Assert.HasCount(1, cache.GetActiveTickets());

        // 同一条活连接在 15 分钟内自动批准并还原 UTF-8 密码;另一台主机绝不串用。
        Assert.IsTrue(cache.TryAutoApprove(connA, autoAuthEnabled: true));
        Assert.IsTrue(cache.WasAutoApproved(connA));
        Assert.IsFalse(cache.TryAutoApprove(connB, autoAuthEnabled: true));
        Assert.IsNull(cache.TryTakeCachedPassword(connB, attempt: 1, autoAuthEnabled: true));

        using (SudoPassword? cached = cache.TryTakeCachedPassword(connA, attempt: 1, autoAuthEnabled: true))
        {
            Assert.IsNotNull(cached);
            Assert.AreEqual("密碼é🙂", Encoding.UTF8.GetString(cached.Utf8.Span));
        }

        // 推进 14 分钟仍在有效期内;再推进 2 分钟(共 16 分钟)立即到期失效。
        clock.Advance(TimeSpan.FromMinutes(14));
        Assert.IsTrue(cache.TryAutoApprove(connA, autoAuthEnabled: true));
        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.IsFalse(cache.TryAutoApprove(connA, autoAuthEnabled: true));
        Assert.IsNull(cache.TryTakeCachedPassword(connA, attempt: 1, autoAuthEnabled: true));
        Assert.IsFalse(cache.HasActiveTickets);
    }

    [TestMethod]
    public void SecondPasswordPromptOrDisconnect_ImmediatelyBurnsTicketToPreventAccountLockout()
    {
        using var disconnect = new CancellationTokenSource();
        using var cache = new SudoSessionCache();
        var ctx = new SudoExecutionContext("velashell.ai", "root@prod:22", "ssh:1234:root@prod:22", disconnect.Token);

        using (var typed = new SudoPassword("OldPass!9".AsSpan()))
        {
            cache.StagePassword(ctx, typed.Utf8.Span);
        }
        cache.CommitAuthenticationSucceeded(ctx, autoAuthEnabled: true, TimeSpan.FromMinutes(15));
        Assert.IsTrue(cache.HasActiveTickets);

        // 远端改了密码导致 attempt=2 二次索密:必须立即作废并清零,返回 null 交回人工输入。
        Assert.IsNull(cache.TryTakeCachedPassword(ctx, attempt: 2, autoAuthEnabled: true));
        Assert.IsFalse(cache.HasActiveTickets);
        Assert.IsFalse(cache.TryAutoApprove(ctx, autoAuthEnabled: true));

        // 再次建立票据后模拟 SSH 断线:Disconnected 令牌触发即刻销毁票据。
        using (var typed2 = new SudoPassword("NewPass!9".AsSpan()))
        {
            cache.StagePassword(ctx, typed2.Utf8.Span);
        }
        cache.CommitAuthenticationSucceeded(ctx, autoAuthEnabled: true, TimeSpan.FromMinutes(15));
        Assert.IsTrue(cache.HasActiveTickets);

        disconnect.Cancel();
        Assert.IsFalse(cache.HasActiveTickets);
        Assert.IsFalse(cache.TryAutoApprove(ctx, autoAuthEnabled: true));
    }

    [TestMethod]
    public void SealedMemory_HidesPlaintextAndLength_PinsSudoPasswordAgainstGcCompaction_AndUsesKernelProtection()
    {
        using var cache = new SudoSessionCache();
        const string shortCanary = "root";
        const string longCanary = "UniqueRootCanary#2026!NeverInPlainRam$42";
        var connShort = new SudoExecutionContext("velashell.ai", "ops@host-1:22", "ssh:0001:ops@host-1:22");
        var connLong = new SudoExecutionContext("velashell.ai", "ops@host-2:22", "ssh:0002:ops@host-2:22");

        using (var p1 = new SudoPassword(shortCanary.AsSpan()))
        {
            cache.StagePassword(connShort, p1.Utf8.Span);
        }
        cache.CommitAuthenticationSucceeded(connShort, autoAuthEnabled: true, TimeSpan.FromMinutes(15));

        using (var p2 = new SudoPassword(longCanary.AsSpan()))
        {
            cache.StagePassword(connLong, p2.Utf8.Span);
        }
        cache.CommitAuthenticationSucceeded(connLong, autoAuthEnabled: true, TimeSpan.FromMinutes(15));

        Assert.IsTrue(cache.TryInspectSealedTicketForTest(connShort.ConnectionKey, out byte[] rawShort, out bool shortLocked, out bool shortKernel));
        Assert.IsTrue(cache.TryInspectSealedTicketForTest(connLong.ConnectionKey, out byte[] rawLong, out bool longLocked, out bool longKernel));

        // 长度掩蔽:4 字节短口令与 40 字节长口令在内存中封装为相同尺寸(96 字节),不泄露短密码真实位数。
        Assert.AreEqual(96, rawShort.Length);
        Assert.AreEqual(rawShort.Length, rawLong.Length);

        // 原始密封页与两个异或密钥分片中均不包含 UTF-8 或 UTF-16 明文子串。
        byte[] utf8Needle = Encoding.UTF8.GetBytes("UniqueRootCanary");
        byte[] utf16Needle = Encoding.Unicode.GetBytes("UniqueRootCanary");
        (byte[] shareA, byte[] shareB) = cache.InspectRawKeySharesForTest();
        Assert.IsLessThan(0, rawLong.AsSpan().IndexOf(utf8Needle));
        Assert.IsLessThan(0, rawLong.AsSpan().IndexOf(utf16Needle));
        Assert.IsLessThan(0, shareA.AsSpan().IndexOf(utf8Needle));
        Assert.IsLessThan(0, shareB.AsSpan().IndexOf(utf8Needle));

        if (OperatingSystem.IsWindows())
        {
            Assert.IsTrue(cache.IsKernelMemoryProtectionActive, "Windows 下必须启用 CryptProtectMemory 内核级密钥隔离");
            Assert.IsTrue(shortKernel && longKernel, "Windows 下票据密封页必须经 CryptProtectMemory 二次加密");
            Assert.IsTrue(shortLocked && longLocked, "Windows 下敏感非托管页应通过 VirtualLock 锁入物理内存");
        }

        // 取出的 SudoPassword 固定在 Pinned Object Heap 上:经历强制紧缩 GC 后物理地址绝不移动,释放后原址全零。
        SudoPassword? taken = cache.TryTakeCachedPassword(connLong, attempt: 1, autoAuthEnabled: true);
        Assert.IsNotNull(taken);
        ReadOnlyMemory<byte> borrowed = taken.Utf8;
        Assert.IsTrue(MemoryMarshal.TryGetArray(borrowed, out ArraySegment<byte> seg));
        nint addrBeforeGc = Marshal.UnsafeAddrOfPinnedArrayElement(seg.Array!, seg.Offset);

        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);

        nint addrAfterGc = Marshal.UnsafeAddrOfPinnedArrayElement(seg.Array!, seg.Offset);
        Assert.AreEqual(addrBeforeGc, addrAfterGc, "SudoPassword 缓冲必须固定在 POH 上,禁止 GC 紧缩搬移留下明文副本");

        taken.Dispose();
        Assert.IsLessThan(0, borrowed.Span.IndexOfAnyExcept((byte)0));
    }

    [TestMethod]
    public async Task WorkstationLock_ImmediatelyWipesTicketsEvenWhenMasterPasswordIsDisabled()
    {
        var clock = new ManualTimeProvider();
        var lockProbe = new FakeSessionLockProbe { IsSupported = true, Locked = false };
        using var service = new SudoPromptDialogService(
            settingsService: null,
            masterPassword: null,
            clock: clock,
            sessionLockProbe: lockProbe);
        service.SyncPolicy(new VelaShell.Core.Models.SecurityOptions
        {
            SudoAutoAuthEnabled = true,
            SudoAutoAuthMinutes = 15,
        });

        var ctx = new SudoExecutionContext("velashell.ai", "ops@prod:22", "ssh:9999:ops@prod:22");
        using (var pwd = new SudoPassword("RootPass#88".AsSpan()))
        {
            service.Cache.StagePassword(ctx, pwd.Utf8.Span);
        }
        service.NotifyAuthenticationSucceeded(ctx);
        Assert.IsTrue(service.Cache.HasActiveTickets);

        // 用户按 Win+L 锁屏(即便未启用 VelaShell 主密码):后台轮询或下一次提权检查必须立即焚毁内存票据。
        lockProbe.Locked = true;
        clock.Advance(TimeSpan.FromSeconds(4));

        // 等待后台锁屏轮询或主动检查完成撤销。
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (service.Cache.HasActiveTickets && sw.Elapsed < TimeSpan.FromSeconds(2))
        {
            await Task.Delay(20);
        }
        if (service.Cache.HasActiveTickets)
        {
            Assert.IsTrue(service.RevokeIfWorkstationLocked());
        }
        Assert.IsFalse(service.Cache.HasActiveTickets);
        Assert.IsFalse(service.Cache.TryInspectSealedTicketForTest(ctx.ConnectionKey, out _, out _, out _));
    }

    [TestMethod]
    public void NativeSecretPage_DisposesIdempotentlyAndBlocksFurtherAccess()
    {
        var page = new NativeSecretPage(64);
        page.AsSpan().Fill(0xAA);
        page.Dispose();
        page.Dispose();
        Assert.IsTrue(page.IsDisposed);
        Assert.ThrowsExactly<ObjectDisposedException>(() => _ = page.AsSpan());
    }

    private sealed class FakeSessionLockProbe : ISystemSessionLockProbe
    {
        public bool IsSupported { get; set; }
        public volatile bool Locked;
        public bool TryRead(out bool locked)
        {
            locked = Locked;
            return IsSupported;
        }
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 31, 16, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }
}
