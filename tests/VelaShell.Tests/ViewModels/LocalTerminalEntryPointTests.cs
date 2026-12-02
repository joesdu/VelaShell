using ReactiveUI.Primitives;
using VelaShell.Core.Models;
using VelaShell.Core.Resources;
using VelaShell.Services;
using VelaShell.ViewModels;

namespace VelaShell.Tests.ViewModels;

/// <summary>
/// 本地终端的三个入口(标签栏「+ ▾」、空工作区按钮、本地文件栏右键)背后的视图模型。
/// </summary>
[TestClass]
[TestCategory("LocalShell")]
public sealed class LocalTerminalEntryPointTests
{
    private static readonly LocalShellInfo Pwsh = new("pwsh", "PowerShell 7", "pwsh.exe -NoLogo");
    private static readonly LocalShellInfo Cmd = new("cmd", "Command Prompt", "cmd.exe");
    private static readonly LocalShellInfo Wsl = new("wsl", "WSL", "wsl.exe");

    // ---- 「+」的动作 ----

    [TestMethod]
    [DataRow(null, TabPlusActions.Connection)]
    [DataRow("", TabPlusActions.Connection)]
    [DataRow("bogus", TabPlusActions.Connection)]
    [DataRow("connection", TabPlusActions.Connection)]
    [DataRow("localShell", TabPlusActions.LocalShell)]
    [DataRow("LOCALSHELL", TabPlusActions.LocalShell)]
    public void TabPlusAction_NormalizesUnknownValuesToNewConnection(string? stored, string expected) =>
        Assert.AreEqual(expected, TabPlusActions.Normalize(stored));

    [TestMethod]
    public void TabPlusAction_DefaultsToNewConnection_SoExistingUsersSeeNoChange() =>
        Assert.AreEqual(TabPlusActions.Connection, new TerminalBehaviorOptions().TabPlusAction);

    // ---- 空工作区(方案 B) ----

    [TestMethod]
    public void EmptyWorkspace_PrimaryButtonNamesTheDefaultShell_AndTheRestBecomePills()
    {
        var vm = new EmptyWorkspaceViewModel([Pwsh, Cmd, Wsl], () => { }, _ => { });

        vm.ApplyDefaultShell("cmd");

        Assert.AreSame(Cmd, vm.DefaultShell);
        Assert.AreEqual(Strings.Format("Empty_OpenLocalTerminal", Cmd.Name), vm.OpenDefaultShellLabel);
        CollectionAssert.AreEqual(new[] { Pwsh.Name, Wsl.Name }, vm.OtherShells.Select(s => s.Name).ToArray());
        Assert.AreEqual(Strings.Get("Dock_NoSessionOpenHintLocal"), vm.Hint);
    }

    [TestMethod]
    public void EmptyWorkspace_FallsBackToTheFirstShell_WhenTheConfiguredOneIsGone()
    {
        var vm = new EmptyWorkspaceViewModel([Pwsh, Cmd], () => { }, _ => { });

        vm.ApplyDefaultShell("gitbash");

        Assert.AreSame(Pwsh, vm.DefaultShell);
    }

    [TestMethod]
    public void EmptyWorkspace_WithoutLocalShells_OffersOnlyTheRemoteConnection()
    {
        var vm = new EmptyWorkspaceViewModel([], () => { }, _ => { });

        Assert.IsFalse(vm.HasLocalShells);
        Assert.IsNull(vm.DefaultShell);
        Assert.AreEqual(string.Empty, vm.OpenDefaultShellLabel);
        Assert.IsEmpty(vm.OtherShells);
        Assert.AreEqual(Strings.Get("Dock_NoSessionOpenHint"), vm.Hint);
    }

    [TestMethod]
    public async Task EmptyWorkspace_ButtonsRunTheHostActions()
    {
        int connections = 0;
        List<LocalShellInfo> opened = [];
        var vm = new EmptyWorkspaceViewModel([Pwsh, Cmd], () => connections++, opened.Add);

        await vm.NewConnectionCommand.Execute().FirstAsync();
        await vm.OpenDefaultShellCommand.Execute().FirstAsync();
        await vm.OtherShells.Single().OpenCommand.Execute().FirstAsync();

        Assert.AreEqual(1, connections);
        CollectionAssert.AreEqual(new[] { Pwsh, Cmd }, opened);
    }

    // ---- 菜单里的「默认」标记 ----

    [TestMethod]
    public void MenuItem_ShowsTheDefaultTagOnlyOnTheDefaultShell()
    {
        var item = new LocalShellMenuItem(Pwsh);
        List<string?> changed = [];
        item.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        Assert.AreEqual(string.Empty, item.DefaultTag);
        item.IsDefault = true;

        Assert.AreEqual(Strings.Get("LocalShell_DefaultTag"), item.DefaultTag);
        CollectionAssert.Contains(changed, nameof(LocalShellMenuItem.DefaultTag));
    }
}
