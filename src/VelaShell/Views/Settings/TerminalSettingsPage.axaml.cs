using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using VelaShell.Core.Models;
using VelaShell.Core.Resources;
using VelaShell.ViewModels;
using FireAndForget = VelaShell.Services.FireAndForget;

namespace VelaShell.Views.Settings;

/// <summary>终端设置页:承载终端相关的外观与行为配置项。</summary>
public partial class TerminalSettingsPage : UserControl
{
    /// <summary>初始化终端设置页并加载 XAML 组件。</summary>
    public TerminalSettingsPage()
    {
        InitializeComponent();
        // 留空 = 用户主目录;占位符直接显示它当前指向哪,免得空输入框看着像没配置好。
        LocalShellStartupDirBox.PlaceholderText = UserPathResolver.Home;
    }

    private void BrowseLocalShellStartupDir_Click(object? sender, RoutedEventArgs e) => FireAndForget.Run(async () =>
    {
        if (DataContext is not SettingsViewModel viewModel || TopLevel.GetTopLevel(this) is not { } top)
        {
            return;
        }
        IReadOnlyList<IStorageFolder> folders = await top.StorageProvider.OpenFolderPickerAsync(new()
        {
            Title = Strings.Get("SetTerm_SelectStartupFolder"),
            AllowMultiple = false,
            SuggestedStartLocation = await StorageDefaults.FolderAsync(
                top,
                UserPathResolver.ResolveOrHome(Environment.ExpandEnvironmentVariables(LocalShellStartupDirBox.Text ?? string.Empty))
            ) ?? await StorageDefaults.HomeAsync(top)
        });
        if (folders.Count > 0 && folders[0].TryGetLocalPath() is { Length: > 0 } path)
        {
            // 直接写控件,由 TwoWay 绑定回写 POCO(同传输页下载目录的做法)。
            LocalShellStartupDirBox.Text = path;
            viewModel.RaisePropertyChangedForTerminalBehavior();
        }
    });
}
