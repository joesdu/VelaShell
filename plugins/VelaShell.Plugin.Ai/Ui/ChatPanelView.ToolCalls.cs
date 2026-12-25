namespace VelaShell.Plugin.Ai.Ui;

public partial class ChatPanelView
{
    /// <summary>Persists the tool card expansion choice across reactive and streaming renders.</summary>
    internal void SetToolExpanded(ToolCallItem tool, bool expanded)
    {
        if (tool.Expanded == expanded) return;
        tool.Expanded = expanded;
        NotifyUiChanged();
    }
}
