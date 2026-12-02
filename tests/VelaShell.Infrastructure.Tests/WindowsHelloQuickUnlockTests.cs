using VelaShell.Core.Data;
using VelaShell.Core.Resources;
using VelaShell.Infrastructure.Persistence;

namespace VelaShell.Infrastructure.Tests;

/// <summary>
/// Windows Hello 快速解锁里不弹框的那部分原生路径:TPM 2.0 检查(<c>Tbsi_GetDeviceInfo</c>)与可用性判断。
/// 只核对绑定调得通、结论自洽 —— CI 的机器有没有 TPM 不一定,所以不断言具体结论。登记与解锁要弹 Windows Hello,只能在真机上点。
/// </summary>
[TestClass]
public sealed class WindowsHelloQuickUnlockTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public void TpmCheck_AndAvailability_RunWithoutPrompting_AndAgree()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10))
        {
            TestContext.WriteLine("[SKIP] Windows only");
            return;
        }

        bool hasTpm = WindowsHelloQuickUnlock.HasTpm20();
        QuickUnlockAvailability availability = new WindowsHelloQuickUnlock().CheckAvailability();
        TestContext.WriteLine($"TPM 2.0: {hasTpm}; available: {availability.IsAvailable}; reason: {availability.Reason}");

        Assert.AreEqual(QuickUnlockKind.WindowsHello, availability.Kind);
        if (!hasTpm)
        {
            Assert.IsFalse(availability.IsAvailable, "没有 TPM 2.0 就不给开");
            Assert.AreEqual(Strings.Get("MasterPassword_QuickUnlockNoTpm"), availability.Reason);
        }
        else if (!availability.IsAvailable)
        {
            Assert.IsFalse(string.IsNullOrWhiteSpace(availability.Reason), "用不了要说原因");
        }
    }
}
