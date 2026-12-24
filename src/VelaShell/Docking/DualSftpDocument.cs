using VelaShell.Core.Net;
using VelaShell.Services;
using VelaShell.ViewModels;
using VelaShell.Views;
using WowUI.Core;
using WowUI.Style;

namespace VelaShell.Docking;

/// <summary>「远程 + 远程」双栏文件标签的停靠文档。</summary>
public sealed class DualSftpDocument : SftpDocumentBase
{
    /// <summary>从给定的视图模型初始化双栏远程文档。</summary>
    public DualSftpDocument(DualSftpDocumentViewModel viewModel)
    {
        ViewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        Id = $"{viewModel.SessionIds[0]:N}-{viewModel.SessionIds[1]:N}";
        Title = viewModel.Title;
        IsSessionDocument = true;
    }

    /// <summary>后台视图模型。</summary>
    public DualSftpDocumentViewModel ViewModel { get; }

    /// <inheritdoc />
    public override ISftpDocumentContent Content => ViewModel;

    /// <summary>标签页色条取左栏那台机器的标识色。</summary>
    public override ColorRgba ConnectionAccentBrush => ConnectionAccent.ColorForProfile(ViewModel.LeftProfile);

    /// <summary>协议图标同样取左栏。</summary>
    public override TabIcon? TabIcon => ConnectionIcon.ForSession(ViewModel.LeftProfile, ViewModel.LeftPluginIcon);

    /// <inheritdoc />
    public override string ConnectionTooltip =>
        $"{Describe(ViewModel.LeftProfile)}  ⇄  {Describe(ViewModel.RightProfile)}";

    /// <inheritdoc />
    public override WowComponent CreateView() => new DualSftpDocumentView { DataContext = ViewModel };

    private static string Describe(Core.Models.SessionProfile profile) =>
        HostAddress.FormatTarget(profile.Username, profile.Host, profile.Port);
}
