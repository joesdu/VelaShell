using System.Globalization;
using System.Text;
using VelaShell.Core.Resources;
using VelaShell.Infrastructure.Plugins;
using VelaShell.Localization;
using VelaShell.Services;
using VelaShell.ViewModels;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Desktop;
using WowUI.Style;

namespace VelaShell.Views;

/// <summary>
/// 插件敏感能力的授权弹窗:展示插件、目标与内容预览。
/// 终端回写与开会话提供仅本次 / 本次运行 / 始终 / 拒绝四种选择；
/// 文件上传与下载仅允许批准当前任务或拒绝。
/// </summary>
public partial class PluginPermissionDialog
{
    /// <summary>终端回写授权弹窗。</summary>
    public static Task<PluginPermissionDecision> AskAsync(
        string pluginId,
        string sessionLabel,
        string inputPreview,
        WowUIDesktopSession? owner = null) =>
        ShowAsync(
            LocalizedStrings.Instance["PluginPerm_Title"],
            LocalizedStrings.Instance.Format("PluginPerm_Message", pluginId, sessionLabel),
            inputPreview,
            "Icon.terminal",
            owner: owner);

    /// <summary>按已保存配置开会话授权弹窗（预览框原样显示插件提供的理由）。</summary>
    public static Task<PluginPermissionDecision> AskSessionOpenAsync(
        string pluginId,
        string target,
        string reason,
        WowUIDesktopSession? owner = null) =>
        ShowAsync(
            LocalizedStrings.Instance["PluginPermSession_Title"],
            LocalizedStrings.Instance.Format("PluginPermSession_Message", pluginId, target),
            reason,
            "Icon.plug",
            owner: owner);

    /// <summary>下载可信确认只批准当前任务，不授予其它路径或后续下载的永久权限。</summary>
    public static Task<PluginPermissionDecision> AskFileDownloadAsync(
        string pluginId,
        string sessionLabel,
        string remotePath,
        string localPath,
        bool overwrite,
        long sizeBytes,
        CancellationToken cancellationToken = default,
        WowUIDesktopSession? owner = null) =>
        ShowAsync(
            LocalizedStrings.Instance["PluginPermDownload_Title"],
            LocalizedStrings.Instance.Format("PluginPermDownload_Message", EscapeUploadField(pluginId), EscapeUploadField(sessionLabel)),
            DownloadPreview(remotePath, localPath, overwrite, sizeBytes),
            "Icon.download",
            uploadOnly: true,
            downloadOnly: true,
            cancellationToken: cancellationToken,
            owner: owner);

    /// <summary>上传可信确认只批准当前任务，不授予其它路径或后续上传的永久权限。</summary>
    public static Task<PluginPermissionDecision> AskFileUploadAsync(
        string pluginId,
        string sessionLabel,
        string localPath,
        string remotePath,
        bool overwrite,
        long sizeBytes,
        CancellationToken cancellationToken = default,
        WowUIDesktopSession? owner = null) =>
        ShowAsync(
            LocalizedStrings.Instance["PluginPermUpload_Title"],
            LocalizedStrings.Instance.Format("PluginPermUpload_Message", EscapeUploadField(pluginId), EscapeUploadField(sessionLabel)),
            UploadPreview(localPath, remotePath, overwrite, sizeBytes),
            "Icon.upload",
            uploadOnly: true,
            downloadOnly: false,
            cancellationToken: cancellationToken,
            owner: owner);

    /// <summary>下载确认的预览文本。</summary>
    internal static string DownloadPreview(string remotePath, string localPath, bool overwrite, long sizeBytes) =>
        Strings.Format(
            "PluginPermDownload_Preview",
            EscapeUploadField(remotePath),
            EscapeUploadField(localPath),
            Strings.Get(overwrite ? "PluginPermUpload_Replace" : "PluginPermUpload_NoReplace"),
            FormatPreviewSize(sizeBytes));

    /// <summary>上传确认的预览文本。</summary>
    internal static string UploadPreview(string localPath, string remotePath, bool overwrite, long sizeBytes) =>
        Strings.Format(
            "PluginPermUpload_Preview",
            EscapeUploadField(localPath),
            EscapeUploadField(remotePath),
            Strings.Get(overwrite ? "PluginPermUpload_Replace" : "PluginPermUpload_NoReplace"),
            FormatPreviewSize(sizeBytes));

    private static string FormatPreviewSize(long sizeBytes)
    {
        string size = TransferItemViewModel.FormatBytes(sizeBytes);
        return sizeBytes >= 1024 ? size + " (" + sizeBytes.ToString("N0", CultureInfo.CurrentCulture) + " B)" : size;
    }

    /// <summary>通用模态展示入口。</summary>
    public static async Task<PluginPermissionDecision> ShowAsync(
        string title,
        string message,
        string preview,
        string iconKey,
        bool uploadOnly = false,
        bool downloadOnly = false,
        CancellationToken cancellationToken = default,
        WowUIDesktopSession? owner = null)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return PluginPermissionDecision.Deny;
        }
        var dialog = new PluginPermissionDialog
        {
            DialogTitle = title,
            Message = message,
            Preview = preview,
            IconKey = iconKey,
            UploadOnly = uploadOnly,
            DownloadOnly = downloadOnly
        };
        using CancellationTokenRegistration registration = cancellationToken.Register(() =>
            VelaUiDispatcher.Post(() => dialog.Close(PluginPermissionDecision.Deny)));

        PluginPermissionDecision? result = await VelaWindowHost.ShowModalAsync(
            dialog,
            title,
            width: 520,
            height: uploadOnly ? 360 : 320,
            minWidth: 440f,
            minHeight: 260f,
            owner: owner);
        return cancellationToken.IsCancellationRequested
            ? PluginPermissionDecision.Deny
            : result ?? PluginPermissionDecision.Deny;
    }

    // 仅转义可信确认的显示值，不改变宿主实际审批的源路径和目标路径。
    internal static string EscapeUploadField(string value)
    {
        var result = new StringBuilder(value.Length + 2);
        result.Append('"');
        foreach (char c in value)
        {
            if (c is '\\' or '"')
            {
                result.Append('\\').Append(c);
            }
            else if (char.GetUnicodeCategory(c) is UnicodeCategory.Control or UnicodeCategory.Format
                     or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
            {
                result.Append("\\u").Append(((int)c).ToString("X4", CultureInfo.InvariantCulture));
            }
            else
            {
                result.Append(c);
            }
        }
        return result.Append('"').ToString();
    }

    private string OnceButtonLabel =>
        DownloadOnly ? Loc("PluginPermDownload_AllowOnce")
        : UploadOnly ? Loc("PluginPermUpload_AllowOnce")
        : Loc("PluginPerm_AllowOnce");

    private static string Loc(string key) => LocalizedStrings.Instance[key];

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        AttachArena(ctx.Arena);
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        BindConfigThemeIfPresent(ctx.Arena, rootNode, ref disposables);
    }

    protected override void RegisterOwnStyleSheet(
        NodeArena arena,
        in ResolvedTheme theme,
        StyleSheetCache cache,
        ArcConfigProvider? config)
    {
        ArcGlobalToken token = ResolveArcToken(in theme, config, out uint patchHash);
        ActiveStyleSheet = RegisterGeneratedStyleSheet(arena, in theme, in token, cache, patchHash);
    }

    private void HandleAllowOnce() => Close(PluginPermissionDecision.AllowOnce);
    private void HandleAllowSession() => Close(PluginPermissionDecision.AllowSession);
    private void HandleAllowAlways() => Close(PluginPermissionDecision.AllowAlways);
    private void HandleDeny() => Close(PluginPermissionDecision.Deny);

    private void HandleKeyDown(RoutedEvent evt)
    {
        var key = (VirtualKey)evt.KeyCode;
        if (key == VirtualKey.Escape && evt.Modifiers == KeyModifiers.None)
        {
            evt.StopPropagation();
            HandleDeny();
            return;
        }
        if (key == VirtualKey.Enter && evt.Modifiers == KeyModifiers.None && !UploadOnly)
        {
            evt.StopPropagation();
            HandleAllowAlways();
        }
    }
}
