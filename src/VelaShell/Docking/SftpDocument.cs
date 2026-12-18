using Avalonia.Controls;
using Avalonia.Media;
using VelaShell.Core.Net;
using VelaShell.Services;
using VelaShell.ViewModels;
using VelaShell.Views;

namespace VelaShell.Docking;

/// <summary>独立的、与会话绑定的双栏 SFTP 文件浏览器的停靠文档。</summary>
public sealed class SftpDocument : SftpDocumentBase
{
    /// <summary>从给定的视图模型初始化 SFTP 停靠文档。</summary>
    public SftpDocument(SftpDocumentViewModel viewModel)
    {
        ViewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        Id = viewModel.SessionId.ToString("N");
        Title = viewModel.Title;
        IsSessionDocument = true;
    }

    /// <summary>SFTP 文档的后台视图模型。</summary>
    public SftpDocumentViewModel ViewModel { get; }

    /// <inheritdoc />
    public override ISftpDocumentContent Content => ViewModel;

    /// <summary>从连接配置派生的强调色画刷,用于视觉标识。</summary>
    public override IBrush ConnectionAccentBrush => ConnectionAccent.BrushForProfile(ViewModel.Profile);

    /// <summary>
    /// 插件文件协议(S3 …)由插件自报的标签页图标;宿主内建的 SFTP / FTP 为 null。
    /// </summary>
    public PluginSdk.PluginIcon? PluginTabIcon { get; set; }

    /// <summary>标签页上的协议图标。SFTP / FTP 的标签里是双栏文件浏览器,不是终端。</summary>
    public override TabIcon? TabIcon => ConnectionIcon.ForSession(ViewModel.Profile, PluginTabIcon);

    /// <summary>显示连接详情与配置信息的提示文本。</summary>
    public override string ConnectionTooltip =>
        $"{Title} · SFTP · {HostAddress.FormatTarget(ViewModel.Profile.Username, ViewModel.Profile.Host, ViewModel.Profile.Port)}";

    /// <inheritdoc />
    protected override void OnTitleChanged() => OnPropertyChanged(nameof(ConnectionTooltip));

    /// <summary>创建用于停靠的 SFTP 文档视图。</summary>
    public override Control CreateView() => new SftpDocumentView { DataContext = ViewModel };
}
