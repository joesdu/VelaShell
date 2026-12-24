using VelaShell.Behaviors;
using VelaShell.Services;
using VelaShell.Tests.TestSupport;
using WowUI.Core;

namespace VelaShell.Tests.Behaviors;

[TestClass]
[TestCategory("EnglishInputLocaleUi")]
public sealed class EnglishInputLocaleUiTests
{
    [TestMethod]
    public void Focus_then_blur_restores_once_even_when_dispose_follows()
    {
        Func<IInputLocaleSwitcher> originalFactory = EnglishInputLocale.InputLocaleSwitcherFactory;
        var fake = new FakeInputLocaleSwitcher();
        EnglishInputLocale.InputLocaleSwitcherFactory = () => fake;

        try
        {
            HeadlessUi.RunOnUi(ui =>
            {
                NodeArena arena = ui.Arena;
                NodeId root = ui.Session.Context.Root;
                NodeId focused = arena.CreateNode(ElementTag.Input, "PasswordInput");
                NodeId other = arena.CreateNode(ElementTag.Input, "OtherInput");
                arena.SetTabIndex(focused, 0);
                arena.SetTabIndex(other, 0);
                arena.AppendChild(root, focused);
                arena.AppendChild(root, other);

                IDisposable attachment = EnglishInputLocale.Attach(arena, focused);
                Assert.AreEqual(0, fake.SelectCalls);
                Assert.AreEqual(0, fake.RestoreCalls);

                Assert.IsTrue(ui.Session.Context.Focus.Focus(focused, FocusOrigin.Programmatic));
                Assert.AreEqual(1, fake.SelectCalls);
                Assert.AreEqual(0, fake.RestoreCalls);

                Assert.IsTrue(ui.Session.Context.Focus.Focus(other, FocusOrigin.Programmatic));
                Assert.AreEqual(1, fake.RestoreCalls);
                Assert.AreEqual(0x0411, fake.RestoredLayout);

                attachment.Dispose();
                Assert.AreEqual(1, fake.RestoreCalls, "卸载前已失焦恢复过，不再重复恢复。");

                // 卸载后再次聚焦不应再切换输入法
                Assert.IsTrue(ui.Session.Context.Focus.Focus(focused, FocusOrigin.Programmatic));
                Assert.AreEqual(1, fake.SelectCalls);
            });
        }
        finally
        {
            EnglishInputLocale.InputLocaleSwitcherFactory = originalFactory;
        }
    }

    [TestMethod]
    public void Attaching_to_an_already_focused_node_activates_immediately_and_restores_on_dispose()
    {
        Func<IInputLocaleSwitcher> originalFactory = EnglishInputLocale.InputLocaleSwitcherFactory;
        var fake = new FakeInputLocaleSwitcher();
        EnglishInputLocale.InputLocaleSwitcherFactory = () => fake;

        try
        {
            HeadlessUi.RunOnUi(ui =>
            {
                NodeArena arena = ui.Arena;
                NodeId root = ui.Session.Context.Root;
                NodeId input = arena.CreateNode(ElementTag.Input, "AlreadyFocused");
                arena.SetTabIndex(input, 0);
                arena.AppendChild(root, input);

                Assert.IsTrue(ui.Session.Context.Focus.Focus(input, FocusOrigin.Programmatic));

                using (EnglishInputLocale.Attach(arena, input))
                {
                    Assert.AreEqual(1, fake.SelectCalls, "已处于焦点态的节点挂接后应立即切换英文布局。");
                    Assert.AreEqual(0, fake.RestoreCalls);
                }

                Assert.AreEqual(1, fake.RestoreCalls, "释放挂接时应自动恢复先前布局。");
                Assert.AreEqual(0x0411, fake.RestoredLayout);
            });
        }
        finally
        {
            EnglishInputLocale.InputLocaleSwitcherFactory = originalFactory;
        }
    }

    private sealed class FakeInputLocaleSwitcher : IInputLocaleSwitcher
    {
        public int SelectCalls { get; private set; }
        public int RestoreCalls { get; private set; }
        public nint RestoredLayout { get; private set; }

        public bool TrySelectEnglish(out nint priorLayout)
        {
            SelectCalls++;
            priorLayout = 0x0411;
            return true;
        }

        public void Restore(nint priorLayout)
        {
            RestoreCalls++;
            RestoredLayout = priorLayout;
        }
    }
}
