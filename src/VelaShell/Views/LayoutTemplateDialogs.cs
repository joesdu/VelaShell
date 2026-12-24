using VelaShell.Localization;
using VelaShell.ViewModels;
using WowUI.Desktop;
using WowUI.Platform.Abstractions;

namespace VelaShell.Views;

/// <summary>
/// 布局模板所需的全部交互对话框实现（命名、确认、多选、导入/导出文件选择），基于 WowUI 模态窗口与原生文件对话框。
/// </summary>
/// <param name="owner">可选属主窗口会话。</param>
internal sealed class LayoutTemplateDialogs(WowUIDesktopSession? owner = null) : ILayoutTemplateDialogs
{
    /// <inheritdoc />
    public Task<string?> PromptNameAsync(string title, string initialValue, string? message) =>
        MessageDialog.PromptAsync(title, initialValue, message, owner: owner);

    /// <inheritdoc />
    public Task<bool> ConfirmAsync(string title, string message, string confirmText, bool danger) =>
        MessageDialog.ConfirmAsync(
            title,
            message,
            confirmText,
            LocalizedStrings.Instance["Cancel"],
            danger ? MessageDialogKind.Warning : MessageDialogKind.Question,
            danger,
            owner: owner);

    /// <inheritdoc />
    public Task<int> ChooseAsync(string title, string message, IReadOnlyList<string> choices, int cancelResult) =>
        MessageDialog.ChooseAsync(title, message, choices, primaryIndex: 0, cancelResult: cancelResult, owner: owner);

    /// <inheritdoc />
    public async Task<string?> PickExportPathAsync(string suggestedFileName)
    {
        string? initialDir = await DialogFilePicker.GetDownloadsDirectoryAsync();
        FileDialogFilter[] filters = [new FileDialogFilter(LocalizedStrings.Instance["LayoutTemplate_FileType"], ["json"])];
        return await DialogFilePicker.PickSaveFileAsync(
            LocalizedStrings.Instance["LayoutTemplate_ExportDialogTitle"],
            suggestedFileName: suggestedFileName,
            defaultExtension: "json",
            initialDirectory: initialDir,
            filters: filters,
            owner: owner);
    }

    /// <inheritdoc />
    public async Task<string?> PickImportPathAsync()
    {
        string? initialDir = await DialogFilePicker.GetDownloadsDirectoryAsync();
        return await DialogFilePicker.PickOpenFileAsync(
            LocalizedStrings.Instance["LayoutTemplate_ImportDialogTitle"],
            initialDirectory: initialDir,
            owner: owner);
    }
}

/// <summary>标题栏「布局模板」下拉菜单的数据项描述。</summary>
internal sealed record LayoutTemplateMenuItem(string Label, bool IsEnabled, bool IsSeparator, Action? OnClick);

/// <summary>标题栏「布局模板」按钮的菜单条目构建器（每个模板一项，末尾是「存为模板」与「管理」）。</summary>
internal static class LayoutTemplatesMenu
{
    /// <summary>按当前模板列表生成菜单条目（供标题栏下拉菜单直接渲染）。</summary>
    public static IReadOnlyList<LayoutTemplateMenuItem> BuildItems(LayoutTemplatesViewModel templates, bool canSave)
    {
        ArgumentNullException.ThrowIfNull(templates);
        List<LayoutTemplateMenuItem> items = [];
        if (templates.Templates.Count == 0)
        {
            items.Add(new LayoutTemplateMenuItem(LocalizedStrings.Instance["LayoutTemplate_None"], IsEnabled: false, IsSeparator: false, OnClick: null));
        }
        foreach (LayoutTemplateItemViewModel template in templates.Templates.ToArray())
        {
            LayoutTemplateItemViewModel captured = template;
            items.Add(new LayoutTemplateMenuItem(
                $"{captured.Name}  ·  {captured.Summary}",
                IsEnabled: true,
                IsSeparator: false,
                OnClick: () => _ = templates.OpenAsync(captured)));
        }
        items.Add(new LayoutTemplateMenuItem(string.Empty, IsEnabled: false, IsSeparator: true, OnClick: null));
        items.Add(new LayoutTemplateMenuItem(
            LocalizedStrings.Instance["LayoutTemplate_SaveCurrent"],
            IsEnabled: canSave,
            IsSeparator: false,
            OnClick: () => _ = templates.SaveCurrentAsync()));
        items.Add(new LayoutTemplateMenuItem(
            LocalizedStrings.Instance["LayoutTemplate_Manage"],
            IsEnabled: true,
            IsSeparator: false,
            OnClick: templates.OpenManager));
        return items;
    }
}
