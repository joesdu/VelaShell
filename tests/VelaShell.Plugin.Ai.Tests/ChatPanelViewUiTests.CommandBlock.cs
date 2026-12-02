using System.Reflection;
using Avalonia.Controls;
using AvaloniaEdit;
using Microsoft.Extensions.AI;
using VelaShell.Plugin.Ai.Ui;
using VelaShell.PluginSdk.Testing;

namespace VelaShell.Plugin.Ai.Tests;

/// <summary>终端侧栏「交给 AI 分析」交过来的命令块:挂成附件、预填问题、不自动发送。</summary>
public sealed partial class ChatPanelViewUiTests
{
    [TestMethod]
    public void CommandBlock_IsAttached_AndTheQuestionPrefilled_WithoutSending()
    {
        OnUi(async () =>
        {
            using var context = new TestPluginContext();
            (Window window, ChatPanelView panel) = await ShowAsync(context);
            try
            {
                TextEditor editor = Find<TextEditor>(panel, "InputBox");
                editor.Text = "";

                panel.AttachCommandBlock("命令块 · make (2)", "command:\n```text\nmake\n```", "这条命令为什么失败?该怎么修?");

                Assert.IsTrue(await WaitForAsync(() => Find<WrapPanel>(panel, "AttachmentBar").Children.Count == 1));
                Assert.AreEqual("这条命令为什么失败?该怎么修?", editor.Text);
                Assert.AreEqual(editor.Document.TextLength, editor.CaretOffset, "光标停在问题末尾,接着改问法或直接回车。");
                var contents = (List<AIContent>)typeof(ChatPanelView).GetMethod("BuildUserContents",
                    BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(panel, [editor.Text])!;
                string sent = contents.OfType<TextContent>().Single().Text;
                StringAssert.Contains(sent, "--- 命令块 · make (2) ---");
                StringAssert.Contains(sent, "make");
            }
            finally { panel.Detach(); window.Close(); }
        });
    }

    [TestMethod]
    public void CommandBlock_KeepsADraft_AndRefusesWhenAttachmentsAreFull()
    {
        OnUi(async () =>
        {
            using var context = new TestPluginContext();
            (Window window, ChatPanelView panel) = await ShowAsync(context);
            try
            {
                TextEditor editor = Find<TextEditor>(panel, "InputBox");
                editor.Text = "我自己的草稿";

                panel.AttachCommandBlock("block 1", "body", "question");
                Assert.IsTrue(await WaitForAsync(() => Find<WrapPanel>(panel, "AttachmentBar").Children.Count == 1));
                Assert.AreEqual("我自己的草稿", editor.Text, "已有草稿时不动它,只挂附件。");

                for (int i = 2; i <= 4; i++)
                {
                    panel.AttachCommandBlock($"block {i}", "body", "question");
                }
                Assert.IsTrue(await WaitForAsync(() => Find<WrapPanel>(panel, "AttachmentBar").Children.Count == 4));

                panel.AttachCommandBlock("block 5", "body", "question");
                Assert.IsTrue(await WaitForAsync(() => Find<TextBlock>(panel, "StatusText").Text?.Length > 0));
                Assert.HasCount(4, Find<WrapPanel>(panel, "AttachmentBar").Children, "满了不挤掉别的附件。");
            }
            finally { panel.Detach(); window.Close(); }
        });
    }
}
