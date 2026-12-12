using VelaShell.Services;

namespace VelaShell.Tests.Services;

/// <summary>
/// 认 <c>cd</c> 参数与目录名白名单。目录名来自文件系统、不受用户控制,却会被写进命令行(plan.md §396):
/// 只认不需要任何引号或转义的写法,其余一律退回命令历史、交给 shell 自己的 Tab 补全。
/// </summary>
[TestClass]
[TestCategory("CommandSuggestions")]
public sealed class DirectoryCompletionSyntaxTests
{
    private static readonly DirectoryCompletionContext Posix = new("/work", DirectoryCompletionStyle.Posix, WindowsPaths: false, IgnoreCase: false);
    private static readonly DirectoryCompletionContext PowerShell = new(@"C:\work", DirectoryCompletionStyle.PowerShell, WindowsPaths: true, IgnoreCase: true);
    private static readonly DirectoryCompletionContext Cmd = new(@"C:\work", DirectoryCompletionStyle.Cmd, WindowsPaths: true, IgnoreCase: true);

    [TestMethod]
    [DataRow("cd ", "/work/", "")]
    [DataRow("cd sr", "/work/", "sr")]
    [DataRow("cd src/ma", "/work/src/", "ma")]
    [DataRow("cd ../sib", "/work/../", "sib")]
    [DataRow("cd /etc/ng", "/etc/", "ng")]
    [DataRow("cd /", "/", "")]
    [DataRow("cd ~/pro", "~/", "pro")]
    [DataRow("pushd .co", "/work/", ".co")]
    [DataRow("cd -P sr", "/work/", "sr")]
    [DataRow("  cd x", "/work/", "x")]
    public void Posix_PlainArguments_AreParsed(string input, string parent, string name)
    {
        DirectoryQuery? query = DirectoryCompletionSyntax.Parse(input, Posix);

        Assert.IsNotNull(query);
        Assert.AreEqual(parent, query.Parent);
        Assert.AreEqual(name, query.Name);
    }

    [TestMethod]
    [DataRow("cd")]
    [DataRow("ls src")]
    [DataRow("CD src")]
    [DataRow("cd 'my")]
    [DataRow("cd \"my")]
    [DataRow(@"cd my\ dir")]
    [DataRow("cd $HOME/")]
    [DataRow("cd -")]
    [DataRow("cd -rf")]
    [DataRow("cd +1")]
    [DataRow("cd =ls")]
    [DataRow("cd %1")]
    [DataRow("cd ~")]
    [DataRow("cd ~root/")]
    [DataRow("cd a b")]
    [DataRow("cd a;ls")]
    [DataRow("cd a*")]
    [DataRow("cd `pwd`")]
    [DataRow("cd a/-x")]
    public void Posix_ShellSyntax_IsLeftToTheShell(string input)
    {
        Assert.IsNull(DirectoryCompletionSyntax.Parse(input, Posix));
    }

    [TestMethod]
    [DataRow(@"Set-Location src\ma", @"C:\work/src\", "ma")]
    [DataRow(@"sl C:\Us", @"C:\", "Us")]
    [DataRow("cd C:/Program", "C:/", "Program")]
    [DataRow(@"cd ~\Doc", "~/", "Doc")]
    public void PowerShell_DrivesAndHome(string input, string parent, string name)
    {
        DirectoryQuery? query = DirectoryCompletionSyntax.Parse(input, PowerShell);

        Assert.IsNotNull(query);
        Assert.AreEqual(parent, query.Parent);
        Assert.AreEqual(name, query.Name);
    }

    [TestMethod]
    [DataRow("cd D:")]
    [DataRow("cd D:x")]
    [DataRow(@"cd \Windows")]
    [DataRow("cd a,b")]
    [DataRow("cd a[1]")]
    [DataRow("cd @x")]
    [DataRow("cd $env:TEMP")]
    public void PowerShell_SyntaxItWouldReinterpret_IsLeftToTheShell(string input)
    {
        Assert.IsNull(DirectoryCompletionSyntax.Parse(input, PowerShell));
    }

    [TestMethod]
    public void Cmd_DriveSwitchAndNoHome()
    {
        DirectoryQuery? query = DirectoryCompletionSyntax.Parse(@"cd /d D:\x", Cmd);
        Assert.IsNotNull(query);
        Assert.AreEqual(@"D:\", query.Parent);
        Assert.AreEqual("x", query.Name);

        Assert.IsNotNull(DirectoryCompletionSyntax.Parse("CHDIR sub", Cmd));
        Assert.IsNull(DirectoryCompletionSyntax.Parse("cd ~/x", Cmd), "cmd 不展开 ~");
        Assert.IsNull(DirectoryCompletionSyntax.Parse("cd a%b", Cmd));
        Assert.IsNull(DirectoryCompletionSyntax.Parse("cd a=b", Cmd), "= 是 cmd 的参数分隔符");
    }

    [TestMethod]
    [DataRow("src", true)]
    [DataRow(".config", true)]
    [DataRow("v1.2_final-rc+1", true)]
    [DataRow("日本語", true)]
    [DataRow("naïve", true)]
    [DataRow("cafe\u0301", true)]
    [DataRow(".", false)]
    [DataRow("..", false)]
    [DataRow("my dir", false)]
    [DataRow("a$b", false)]
    [DataRow("-rf", false)]
    [DataRow("+1", false)]
    [DataRow("~x", false)]
    [DataRow("a[1]", false)]
    [DataRow("a*b", false)]
    [DataRow("a\\b", false)]
    [DataRow("a\u2019b", false)]
    [DataRow("a\u202Eb", false)]
    [DataRow("a\u2028b", false)]
    [DataRow("line\nbreak", false)]
    [DataRow("emoji\U0001F600", false)]
    public void Names_OnlyThoseWrittenLiterallyEverywhere_AreOffered(string name, bool offered)
    {
        Assert.AreEqual(offered, DirectoryCompletionSyntax.IsOfferable(name, DirectoryCompletionStyle.Posix));
        if (!offered)
        {
            Assert.IsFalse(DirectoryCompletionSyntax.IsOfferable(name, DirectoryCompletionStyle.PowerShell));
            Assert.IsFalse(DirectoryCompletionSyntax.IsOfferable(name, DirectoryCompletionStyle.Cmd));
        }
    }

    /// <summary>POSIX 系按字面理解、Windows 那几种 shell 另作解释的字符,只在 POSIX 下放行。</summary>
    [TestMethod]
    [DataRow("a,b")]
    [DataRow("a@b")]
    [DataRow("a=b")]
    [DataRow("a:b")]
    [DataRow("50%")]
    public void PosixOnlyCharacters_AreNotOfferedToWindowsShells(string name)
    {
        Assert.IsTrue(DirectoryCompletionSyntax.IsOfferable(name, DirectoryCompletionStyle.Posix));
        Assert.IsFalse(DirectoryCompletionSyntax.IsOfferable(name, DirectoryCompletionStyle.PowerShell));
        Assert.IsFalse(DirectoryCompletionSyntax.IsOfferable(name, DirectoryCompletionStyle.Cmd));
        Assert.IsFalse(DirectoryCompletionSyntax.IsOfferable(name, DirectoryCompletionStyle.WindowsRemote));
    }
}
