namespace VelaShell.Presentation.ViewModels;

/// <summary>资源管理器发起的一次导出(#571):导出哪些连接、是不是整个分组。</summary>
/// <param name="ProfileIds">用户选中的连接(跳板机由导出服务自动带上)。</param>
/// <param name="GroupName">拼进建议文件名里的范围名:从分组菜单导出时是分组名,从连接行导出单条时是连接名;导出全部 / 多选时为 null。</param>
/// <param name="GroupId">The selected group, including descendants.</param>
/// <param name="ExportAll">Include all sessions and groups.</param>
public sealed record SessionExportRequest(IReadOnlyList<Guid> ProfileIds, string? GroupName, Guid? GroupId = null, bool ExportAll = false);
