using System.Text.RegularExpressions;
using VelaShell.Core.Ssh;
using VelaShell.Localization;
using VelaShell.ViewModels;
using VelaShell.Views.Settings;
using WowUI.ArcDesign;

namespace VelaShell.Tests.ViewModels;

/// <summary>
/// 「生成密钥」下拉的档位表与 <c>KeyManagementPage.wowui</c> / <see cref="KeyManagementPage" /> 必须逐项对齐。
/// </summary>
/// <remarks>
/// 两边靠 <c>SelectedAlgorithmIndex</c> 这个整数对齐:下拉选项必须按 <see cref="SshKeyManagerViewModel.AlgorithmChoices" />
/// 的顺序一一生成,避免用户选「Ed25519」却落到另一算法。
/// </remarks>
[TestClass]
public partial class SshKeyChoiceCatalogTests
{
    /// <summary>匹配算法下拉绑定的 <c>SettingsIndexSelect</c> 节点。</summary>
    [GeneratedRegex(@"<SettingsIndexSelect\b[^>]*Options=\{AlgorithmOptions\}[^>]*Value=\{SelectedAlgorithmIndex\}[^>]*/>", RegexOptions.Singleline)]
    private static partial Regex AlgorithmSelect { get; }

    [TestMethod]
    public void WowuiSelectOptions_MatchAlgorithmChoices_InOrder()
    {
        string wowui = File.ReadAllText(KeyManagementPagePath());
        Assert.IsTrue(AlgorithmSelect.IsMatch(wowui),
                      "在 KeyManagementPage.wowui 里找不到绑定 Options={AlgorithmOptions} 与 Value={SelectedAlgorithmIndex} 的 SettingsIndexSelect —— " +
                      "要么下拉被挪走了,要么绑定改名了,这条测试已经失去对象。");

        IReadOnlyList<ArcSelectOption<int>> options = KeyManagementPage.AlgorithmOptions;
        IReadOnlyList<SshKeyChoice> choices = SshKeyManagerViewModel.AlgorithmChoices;

        Assert.AreSequenceEqual(
            [.. Enumerable.Range(0, choices.Count)],
            [.. options.Select(o => o.Value)],
            "下拉选项的索引必须与 AlgorithmChoices 逐项对齐。");
        Assert.AreSequenceEqual(
            [.. choices.Select(c => LocalizedStrings.Instance[c.LocalizationKey])],
            [.. options.Select(o => o.Label)],
            "下拉选项的文案与顺序必须严格来自 SshKeyManagerViewModel.AlgorithmChoices。");
    }

    /// <summary>第 0 项是默认值,必须是 Ed25519 —— 用户不动下拉直接按「生成」时拿到的就是它。</summary>
    [TestMethod]
    public void FirstChoice_IsEd25519()
    {
        SshKeyChoice first = SshKeyManagerViewModel.AlgorithmChoices[0];
        Assert.AreEqual(SshKeyAlgorithm.Ed25519, first.Algorithm);
        Assert.AreEqual(0, new SshKeyManagerViewModel().SelectedAlgorithmIndex, "下拉默认选中第 0 项");
    }

    /// <summary>建议文件名不许重复 —— 重了的话两档会去抢同一个名字,第二档永远带 _2 后缀。</summary>
    [TestMethod]
    public void BaseNames_AreDistinct()
    {
        string[] names = [.. SshKeyManagerViewModel.AlgorithmChoices.Select(c => c.BaseName)];
        Assert.HasCount(names.Length, names.Distinct(StringComparer.Ordinal),
                        $"建议文件名有重复:{string.Join(", ", names)}");
    }

    private static string KeyManagementPagePath()
    {
        for (string? dir = AppContext.BaseDirectory; dir is not null; dir = Directory.GetParent(dir)?.FullName)
        {
            string candidate = Path.Combine(dir, "src", "VelaShell", "Views", "Settings", "KeyManagementPage.wowui");
            if (File.Exists(Path.Combine(dir, "VelaShell.slnx")) && File.Exists(candidate))
            {
                return candidate;
            }
        }
        throw new InvalidOperationException("未能从测试输出目录向上定位到 KeyManagementPage.wowui。");
    }
}
