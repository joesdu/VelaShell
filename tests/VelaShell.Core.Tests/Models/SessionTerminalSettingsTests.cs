using VelaShell.Core.Models;

namespace VelaShell.Core.Tests.Models;

/// <summary>
/// 「全局设置 + 会话级覆盖」合成生效值的规则。
/// </summary>
/// <remarks>
/// 规则本身只有一条(覆盖项不为空就用它),但调用点有五六处 —— 建标签、握手、重连、
/// 插件终端、设置热更新。各写一遍 <c>profile.Terminal?.X ?? settings.Y</c> 的结果必然是
/// 某一处漏了,表现成"覆盖在新建标签时生效、重连之后又变回全局",而那种 bug 没人会往这里想。
/// </remarks>
[TestClass]
public sealed class SessionTerminalSettingsTests
{
    private static AppSettings Global() =>
        new() { TerminalType = "xterm-256color", TerminalEncoding = "UTF-8" };

    [TestMethod]
    public void WithoutOverridesEverythingFollowsTheGlobalSettings()
    {
        SessionProfile profile = new() { Name = "plain" };
        AppSettings settings = Global();

        Assert.AreEqual("xterm-256color", SessionTerminalSettings.TerminalType(profile, settings));
        Assert.AreEqual("UTF-8", SessionTerminalSettings.Encoding(profile, settings));
        Assert.AreEqual(settings.General.KeepAliveSeconds, SessionTerminalSettings.KeepAliveSeconds(profile, settings));
        Assert.AreEqual(0, SessionTerminalSettings.AntiIdleSeconds(profile, settings), "出厂全局防空闲默认为 0(关闭)。");
        Assert.IsNull(SessionTerminalSettings.TabColor(profile));
        Assert.IsNull(SessionTerminalSettings.StartupDirectory(profile));
    }

    [TestMethod]
    public void AnOverrideWins()
    {
        // 覆盖需求最强的一项:同一个人同时连 UTF-8 的容器和 GBK 的老服务器,
        // 全局只能配一个,另一边就是满屏乱码。
        SessionProfile profile = new()
        {
            Terminal = new() { Encoding = "GBK", TerminalType = "vt220", KeepAliveSeconds = 15 }
        };

        Assert.AreEqual("GBK", SessionTerminalSettings.Encoding(profile, Global()));
        Assert.AreEqual("vt220", SessionTerminalSettings.TerminalType(profile, Global()));
        Assert.AreEqual(15, SessionTerminalSettings.KeepAliveSeconds(profile, Global()));
    }

    [TestMethod]
    public void ANullProfileFallsBackToGlobal()
    {
        // 本地终端、插件借用的终端视图都没有会话配置,那时整套覆盖自然不适用 ——
        // 不能因此抛,那几条路径都在启动/连接的热路上。
        Assert.AreEqual("xterm-256color", SessionTerminalSettings.TerminalType(null, Global()));
        Assert.AreEqual("UTF-8", SessionTerminalSettings.Encoding(null, Global()));
    }

    [TestMethod]
    public void AnEmptyOverrideIsNotAnOverride()
    {
        // 界面把某一栏清空之后存下来的是空串,不是 null(下拉/输入框都可能这样)。
        // 空串当作"没覆盖",否则终端会拿一个空编码名去解析。
        SessionProfile profile = new()
        {
            Terminal = new() { Encoding = "   ", TerminalType = "", TabColor = "  " }
        };

        Assert.AreEqual("UTF-8", SessionTerminalSettings.Encoding(profile, Global()));
        Assert.AreEqual("xterm-256color", SessionTerminalSettings.TerminalType(profile, Global()));
        Assert.IsNull(SessionTerminalSettings.TabColor(profile));
    }

    [TestMethod]
    public void ABrokenGlobalEncodingStillYieldsSomethingUsable()
    {
        // 全局那一项本身也可能是空(旧配置、手改坏的文件)。兜到 UTF-8,
        // 而不是让下游的编码解析抛在连接路径上。
        AppSettings broken = new() { TerminalEncoding = "" };

        Assert.AreEqual("UTF-8", SessionTerminalSettings.Encoding(new SessionProfile(), broken));
    }

    [TestMethod]
    public void KeepAliveIsClampedAtTheSameCeilingAsTheGlobalOne()
    {
        // 配置文件是可以手改的,一个 99999 等于悄悄关掉了保活 —— 而用户完全无从知道。
        TerminalOverrides overrides = new() { KeepAliveSeconds = 99_999 };
        Assert.AreEqual(TerminalOverrides.MaxKeepAliveSeconds, overrides.KeepAliveSeconds);

        overrides.KeepAliveSeconds = -5;
        Assert.AreEqual(0, overrides.KeepAliveSeconds, "负数没有意义,归零(= 关闭)。");

        overrides.KeepAliveSeconds = null;
        Assert.IsNull(overrides.KeepAliveSeconds, "null 是「跟随全局」,不该被钳成 0。");
    }

    [TestMethod]
    public void AnAllEmptyOverrideObjectReportsItself()
    {
        // 界面把七项都清空之后应当存回 null 而不是一个全空对象:后者会让"有没有覆盖"
        // 这件事有了两种表示,也给每条老配置的落盘 JSON 平白多出一段。
        Assert.IsTrue(new TerminalOverrides().IsEmpty);
        Assert.IsTrue(new TerminalOverrides { Encoding = "  ", TabColor = "" }.IsEmpty);
        Assert.IsFalse(new TerminalOverrides { KeepAliveSeconds = 0 }.IsEmpty,
            "显式设成 0(关闭保活)是一次真实的覆盖,不是「没设」。");
        Assert.IsFalse(new TerminalOverrides { AntiIdleSeconds = 0 }.IsEmpty,
            "显式设成 0(关闭防空闲以覆盖全局)是一次真实的覆盖,不是「没设」。");
        Assert.IsFalse(new TerminalOverrides { AntiIdleSeconds = 90 }.IsEmpty);
    }

    /// <summary>
    /// 防空闲支持全局默认值(出厂 0 = 关闭)与单连接三态覆写(null 跟随全局 / 0 强制关闭 / 正值自定义,#935);
    /// 本地终端(无会话配置)恒为 0,且配置了保活不代表开启防空闲。
    /// </summary>
    [TestMethod]
    public void AntiIdleFollowsGlobalDefaultForRemoteSessionsAndRespectsPerSessionOverrides()
    {
        AppSettings globalOn = new() { General = new() { AntiIdleSeconds = 60 } };

        Assert.AreEqual(0, SessionTerminalSettings.AntiIdleSeconds(null, globalOn), "本地终端没有会话配置,即便全局开启也绝不注入。");
        Assert.AreEqual(60, SessionTerminalSettings.AntiIdleSeconds(new SessionProfile(), globalOn),
            "未单独覆写的远端会话(含临时会话)跟随全局防空闲。");

        SessionProfile explicitlyOff = new() { Terminal = new() { AntiIdleSeconds = 0 } };
        Assert.AreEqual(0, SessionTerminalSettings.AntiIdleSeconds(explicitlyOff, globalOn),
            "单连接显式设成 0 可覆盖全局,把对 NUL 敏感的主机排除在外。");

        SessionProfile configured = new() { Terminal = new() { AntiIdleSeconds = 90 } };
        Assert.AreEqual(90, SessionTerminalSettings.AntiIdleSeconds(configured, globalOn));

        SessionProfile keepAliveOnly = new() { Terminal = new() { KeepAliveSeconds = 30 } };
        Assert.AreEqual(0, SessionTerminalSettings.AntiIdleSeconds(keepAliveOnly, Global()),
            "配了保活不等于配了防空闲 —— 它俩防的不是同一件事,不能互相代劳。");
    }

    [TestMethod]
    public void GlobalAntiIdleIsClampedByAppSettingsNormalize()
    {
        AppSettings settings = new() { General = new() { AntiIdleSeconds = 99_999 } };
        settings.Normalize();
        Assert.AreEqual(TerminalOverrides.MaxAntiIdleSeconds, settings.General.AntiIdleSeconds);

        settings.General.AntiIdleSeconds = -10;
        settings.Normalize();
        Assert.AreEqual(0, settings.General.AntiIdleSeconds);
    }

    [TestMethod]
    public void AntiIdleIsClampedAtTheSameCeilingAsKeepAlive()
    {
        TerminalOverrides overrides = new() { AntiIdleSeconds = 99_999 };
        Assert.AreEqual(TerminalOverrides.MaxAntiIdleSeconds, overrides.AntiIdleSeconds);

        overrides.AntiIdleSeconds = -5;
        Assert.AreEqual(0, overrides.AntiIdleSeconds, "负数没有意义,归零(= 关闭)。");

        overrides.AntiIdleSeconds = null;
        Assert.IsNull(overrides.AntiIdleSeconds, "null 是「没设」,不该被钳成 0 而在 JSON 里留下痕迹。");
    }
}
