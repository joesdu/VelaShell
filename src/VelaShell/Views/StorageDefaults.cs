using Microsoft.Extensions.DependencyInjection;
using VelaShell.Core.Data;
using VelaShell.Core.Models;
using VelaShell.Services;

namespace VelaShell.Views;

/// <summary>
/// 文件/文件夹对话框(<see cref="WowUI.Platform.Abstractions.IFileDialogService" />)的默认起始目录解析器。
/// 保证每个对话框都显式给出合理起点,绝不落回系统进程工作目录(如 System32)。
/// 取不到目录时返回 <see langword="null" />,由平台回退到默认目录。
/// </summary>
internal static class StorageDefaults
{
    /// <summary>校验绝对目录路径存在且可访问;否则返回 <see langword="null" />。</summary>
    public static string? ExistingDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }
        try
        {
            return Directory.Exists(path) ? path : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>用户主目录。</summary>
    public static string? HomeDirectory() => ExistingDirectory(UserPathResolver.Home);

    /// <summary>
    /// 设置 → 文件传输里配置的下载目录;未配置时跟随系统"下载"文件夹,两者都不可用时退回用户主目录。
    /// </summary>
    public static async Task<string?> DownloadsDirectoryAsync()
    {
        string? configured = await ConfiguredDownloadDirectoryAsync();
        string resolved = UserPathResolver.ResolveOrDownloads(configured);
        return ExistingDirectory(resolved) ?? HomeDirectory();
    }

    /// <summary>密钥目录 <c>~/.ssh</c>;不存在时退回用户主目录。</summary>
    public static string? SshDirectory() =>
        ExistingDirectory(Path.Combine(UserPathResolver.Home, ".ssh")) ?? HomeDirectory();

    /// <summary>系统图片库;不存在时退回用户主目录。</summary>
    public static string? PicturesDirectory() =>
        ExistingDirectory(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures))
        ?? HomeDirectory();

    /// <summary>从设置服务读下载目录的原始配置值;读不出来返回 <see langword="null" />。</summary>
    private static async Task<string?> ConfiguredDownloadDirectoryAsync()
    {
        try
        {
            if (VelaUiHost.Services?.GetService<ISettingsService>() is { } settingsService)
            {
                AppSettings settings = await settingsService.GetSettingsAsync();
                return settings.Transfer.LocalDownloadDirectory;
            }
        }
        catch
        {
            // 设置读不出来就退回主目录:起始目录不值得让对话框弹不出来。
        }
        return null;
    }
}
