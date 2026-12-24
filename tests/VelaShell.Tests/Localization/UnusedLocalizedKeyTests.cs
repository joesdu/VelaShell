using System.Collections;
using System.Globalization;
using System.Resources;
using System.Text.RegularExpressions;
using VelaShell.Core.Resources;

namespace VelaShell.Tests.Localization;

/// <summary>
/// 资源里不该留下没人引用的键。
/// </summary>
/// <remarks>
/// 与 <see cref="LocalizedKeyUsageTests" /> 正好相反的方向:那条查「引用了但没定义」(界面显示英文键名),
/// 这条查「定义了但没人引用」。扫描 <c>src/</c> 与 <c>plugins/</c> 下全部 <c>.cs</c> 与 <c>.wowui</c> 文件。
/// </remarks>
[TestClass]
[TestCategory("i18n")]
public partial class UnusedLocalizedKeyTests
{
    /// <summary>
    /// 运行期拼出来的键,静态扫描必然看不见,按前缀豁免。
    /// 新增此类用法时必须同步登记在这里,并写清拼接点在哪。
    /// </summary>
    private static readonly string[] ComposedKeyPrefixes =
    [
        // PluginManagerViewModel.StatusText: Strings.Get($"PluginState_{descriptor.State}")
        "PluginState_",
        // WowUI 滚动条与无障碍辅助沿用通用部件文案前缀
        "ScrollBar_",
    ];

    /// <summary>
    /// 在 WowUI 迁移期间保留在 .resx 中、供后续视图/工具提示恢复或动态引用的合法资源键，
    /// 不得误删多语种翻译条目。
    /// </summary>
    private static readonly HashSet<string> PreservedUiKeys = new(StringComparer.Ordinal)
    {
        "ColorPicker_SchemeColors",
        "CommandHistory_ScopeLabel",
        "Diag_CloseTip",
        "Dock_AllTabs",
        "Dock_TabsPosition",
        "Editor_MaximizeTip",
        "Monitor_Now",
        "MoveToGroup",
        "OutRule_Enabled",
        "PluginMarket_Sort",
        "Profile_ShowHidePassword",
        "QuickConnect",
        "Recorder_MaximizeTip",
        "Recorder_ResizeTip",
        "SessImport_HasPassword",
        "Sftp_UploadMappingAdd",
        "Sftp_UploadMappingPath",
        "Sftp_UploadMappingTipLocal",
        "Sftp_UploadMappingTipRemote",
        "Sidebar_ToggleSection",
        "SyncInput_Menu",
        "Terminal_ElevatedTip",
        "Toast_Dismiss",
        "Trace_LocationHint",
        "Tree_FilterClear",
        "Tunnel_AutoReconnectTip",
        "Tunnel_AutoStartTip",
        "Tunnel_DynamicSocksTip",
        "Tunnel_LocalForwardTip",
        "Tunnel_RemoteDynamicSocksTip",
        "Tunnel_RemoteForwardTip",
        "Tunnel_UnixSocketTip",
        "XServer_PanelGrabbingTip",
        "XServer_PanelTrustedTip",
        "XServer_PanelUntrustedTip",
        "XServer_TrayClick",
        "XServer_TrayMenu",
        "XServer_WindowTitleWithSource",
    };

    /// <summary>
    /// 真正取文案的写法:<c>Strings.Key</c>、<c>nameof(Key)</c>,以及恰好等于键名的字符串字面量
    /// (覆盖 <c>LocalizedStrings.Instance["Key"]</c>、<c>L["Key"]</c>、<c>L("Key")</c>、
    /// <c>Strings.Get("Key")</c>、<c>Strings.Format("Key", ...)</c> 与表驱动映射)。
    /// </summary>
    [GeneratedRegex(@"(?:Strings\.|nameof\((?:[A-Za-z0-9_]+\.)*)(?<key>[A-Za-z][A-Za-z0-9_]*)|""(?<key>[A-Za-z][A-Za-z0-9_]*)""")]
    private static partial Regex KeyReference { get; }

    [TestMethod]
    public void EveryResourceKey_IsReferencedSomewhere()
    {
        HashSet<string> referenced = ReferencedWords();
        List<string> orphans = [.. DefinedKeys()
            .Where(key => !referenced.Contains(key))
            .Where(key => !ComposedKeyPrefixes.Any(prefix => key.StartsWith(prefix, StringComparison.Ordinal)))
            .Where(key => !PreservedUiKeys.Contains(key))
            .Order(StringComparer.Ordinal)];

        Assert.IsEmpty(orphans,
            "以下资源键已无人引用,请连同五个 resx 一起删掉(确属运行期拼接的,登记到 ComposedKeyPrefixes):\n" +
            string.Join("\n", orphans.Select(key => $"  {key}")));
    }

    /// <summary>拼出来的键另一头也得有:<c>PluginState_{State}</c> 少一个,状态列就原样显示键名。</summary>
    [TestMethod]
    public void EveryPluginState_HasAStatusText()
    {
        HashSet<string> defined = DefinedKeys();
        string[] missing =
        [
            .. Enum.GetNames<Infrastructure.Plugins.PluginState>()
                .Select(state => $"PluginState_{state}")
                .Where(key => !defined.Contains(key))
        ];
        Assert.IsEmpty(missing, "这些插件状态没有文案:" + string.Join(", ", missing));
    }

    /// <summary>中性(英文)资源里已定义的全部键。</summary>
    private static HashSet<string> DefinedKeys()
    {
        var manager = new ResourceManager("VelaShell.Core.Resources.Strings", typeof(Strings).Assembly);
        ResourceSet neutral = manager.GetResourceSet(CultureInfo.InvariantCulture, true, false)!;
        var keys = neutral.Cast<DictionaryEntry>().Select(entry => (string)entry.Key).ToHashSet(StringComparer.Ordinal);
        Assert.IsNotEmpty(keys, "中性资源为空,后面的比对就没意义了。");
        return keys;
    }

    /// <summary>源码(src 与 plugins 的 .cs / .wowui)里出现过的全部键引用。Strings.cs 例外。</summary>
    private static HashSet<string> ReferencedWords()
    {
        var words = new HashSet<string>(StringComparer.Ordinal);
        int scanned = 0;
        foreach (string file in SourceFiles())
        {
            if (Path.GetFileName(file) == "Strings.cs")
            {
                continue;
            }
            scanned++;
            foreach (Match match in KeyReference.Matches(File.ReadAllText(file)))
            {
                words.Add(match.Groups["key"].Value);
            }
        }

        Assert.IsGreaterThanOrEqualTo(200, scanned,
            $"只扫到 {scanned} 个源码文件,远低于预期 —— 扫描八成失效了。");
        return words;
    }

    private static IEnumerable<string> SourceFiles()
    {
        string root = RepositoryRoot();
        foreach (string area in (string[])["src", "plugins"])
        {
            string dir = Path.Combine(root, area);
            if (!Directory.Exists(dir))
            {
                continue;
            }
            foreach (string file in Directory.EnumerateFiles(dir, "*.*", SearchOption.AllDirectories))
            {
                if (file.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) ||
                    file.EndsWith(".wowui", StringComparison.OrdinalIgnoreCase))
                {
                    if (!file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
                        !file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
                    {
                        yield return file;
                    }
                }
            }
        }
    }

    /// <summary>从测试输出目录向上找到仓库根(以 VelaShell.slnx 为锚)。</summary>
    private static string RepositoryRoot()
    {
        for (string? dir = AppContext.BaseDirectory; dir is not null; dir = Directory.GetParent(dir)?.FullName)
        {
            if (File.Exists(Path.Combine(dir, "VelaShell.slnx")))
            {
                return dir;
            }
        }
        throw new InvalidOperationException("未能从测试输出目录向上定位到仓库根(找不到 VelaShell.slnx)。");
    }
}
