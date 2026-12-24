using VelaShell.Docking.Controls;
using VelaShell.Docking.Model;
using WowUI.Core;

namespace VelaShell.Docking;

/// <summary>
/// 插件面板的停靠文档：内容是宿主或插件渲染出的 <see cref="WowComponent" />，
/// 与其它文档一样可拖拽到任意分栏位置。
/// </summary>
public sealed class PluginDocument : DockDocument, IDockViewProvider
{
    private readonly WowComponent _view;

    /// <summary>用已渲染好的内容组件初始化插件停靠文档。</summary>
    /// <param name="id">文档 id。</param>
    /// <param name="title">标签标题。</param>
    /// <param name="pluginId">所属插件 id。</param>
    /// <param name="content">插件交出的内容组件。</param>
    /// <param name="icon">插件在 <c>PanelOptions.Icon</c> 里自报的图标；未给则使用通用插头。</param>
    public PluginDocument(
        string id,
        string title,
        string pluginId,
        WowComponent content,
        PluginSdk.PluginIcon? icon = null)
    {
        Id = id;
        Title = title;
        PluginId = pluginId;
        TabIcon = Services.ConnectionIcon.ForPanel(icon);
        _view = content ?? throw new ArgumentNullException(nameof(content));
    }

    /// <summary>所属插件 id（标签提示用）。</summary>
    public string PluginId { get; }

    /// <summary>标签页上的图标：插件自报或通用插头。</summary>
    public Services.TabIcon? TabIcon { get; }

    /// <summary>标签的悬停提示。</summary>
    public string Tooltip => $"{Title} · {PluginId}";

    /// <summary>返回缓存的内容组件（面板内容更新走组件内部，不重建实例）。</summary>
    public WowComponent CreateView() => _view;
}
