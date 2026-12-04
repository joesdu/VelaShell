using System.Globalization;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using VelaShell.Core.Archives;
using VelaShell.Core.Resources;
using VelaShell.ViewModels;

namespace VelaShell.Views;

/// <summary>
/// 压缩 / 解压的两个弹窗:「压缩为」(名字或路径 + 可选的密码)与解压时问密码。两个文件栏共用。
/// 密码框遮罩输入、不留撤销记录,弹窗关闭后清空;VelaShell 不保存这些密码。
/// </summary>
internal static class ArchiveDialogs
{
    /// <summary>
    /// 解压时目标已有同名文件:替换 / 全部替换 / 跳过 / 全部跳过 / 取消(与传输冲突同一套按钮文案,多一个取消整次解压)。
    /// 正文点名是哪个文件(相对目标文件夹的路径),下面列两边的大小与修改时间。Esc / 关闭 = 取消整次解压:
    /// 什么都还没动,这时停下最不会出错。
    /// </summary>
    public static async Task<ArchiveConflictChoice> PromptConflictAsync(Window owner, ArchiveConflict conflict)
    {
        var details = new Grid
        {
            ColumnDefinitions = [with("Auto,*")],
            RowDefinitions = [with("Auto,Auto")],
            ColumnSpacing = 12,
            RowSpacing = 4,
        };
        AddFactsRow(details, 0, "Archive_ConflictExisting", "ArchiveConflictExisting", conflict.Existing);
        AddFactsRow(details, 1, "Archive_ConflictIncoming", "ArchiveConflictIncoming", conflict.Incoming);

        var body = new StackPanel { Spacing = 10 };
        body.Children.Add(new TextBlock
        {
            Name = "ArchiveConflictPath",
            Text = conflict.RelativePath,
            TextWrapping = TextWrapping.Wrap,
            Classes = { "mono" },
            MaxWidth = 412,
        });
        body.Children.Add(details);

        int choice = await MessageDialog.ChooseAsync(
            owner,
            Strings.Get("Sftp_FileExistsTitle"),
            Strings.Get("Archive_ConflictBody"),
            [
                Strings.Get("Sftp_ConflictOverwrite"),
                Strings.Get("Sftp_ConflictOverwriteAll"),
                Strings.Get("Sftp_ConflictSkip"),
                Strings.Get("Sftp_ConflictSkipAll"),
                Strings.Cancel,
            ],
            primaryIndex: 2, // 回车 = 跳过:顺手一个回车不该覆盖用户改过的文件。
            cancelResult: 4,
            kind: MessageDialogKind.Warning,
            body: body);
        return choice switch
        {
            0 => ArchiveConflictChoice.Replace,
            1 => ArchiveConflictChoice.ReplaceAll,
            2 => ArchiveConflictChoice.Skip,
            3 => ArchiveConflictChoice.SkipAll,
            _ => ArchiveConflictChoice.Cancel,
        };
    }

    private static void AddFactsRow(Grid grid, int row, string labelKey, string name, ArchiveFileFacts? facts)
    {
        var label = new TextBlock { Text = Strings.Get(labelKey), Classes = { "dim" } };
        var value = new TextBlock
        {
            Name = name,
            Text = facts is null
                ? Strings.Get("Archive_ConflictUnknown")
                : Strings.Format("Archive_ConflictFacts", LocalFileEntry.FormatSize(facts.Size), facts.Modified.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.CurrentCulture)),
            TextWrapping = TextWrapping.Wrap,
        };
        Grid.SetRow(label, row);
        Grid.SetRow(value, row);
        Grid.SetColumn(value, 1);
        grid.Children.Add(label);
        grid.Children.Add(value);
    }

    /// <summary>弹出「压缩为」;取消时为 null。</summary>
    public static async Task<ArchiveCompressAnswer?> PromptCompressAsync(Window owner, ArchiveCompressPrompt prompt)
    {
        var path = new TextBox { Name = "ArchivePathInput", Text = prompt.SuggestedPath };
        AutomationProperties.SetName(path, prompt.Title);
        // 不设 MinWidth:弹窗宽度固定(内容区 378),比它宽的表单会被居中挤出去、左右各裁掉一列像素(复选框的左边线因此看不见)。
        var form = new StackPanel { Spacing = 8 };
        form.Children.Add(path);

        CheckBox? encrypt = null;
        CheckBox? legacy = null;
        TextBox? password = null;
        TextBox? confirm = null;
        TextBlock? hint = null;
        TextBlock? error = null;
        StackPanel? details = null;
        Button? confirmButton = null;

        if (prompt.Password != ArchivePasswordSupport.None)
        {
            encrypt = new CheckBox { Name = "ArchiveEncryptToggle", Content = Strings.Get("Archive_SetPassword") };
            form.Children.Add(encrypt);
            details = new StackPanel { Spacing = 6, IsVisible = false };
            password = PasswordBox("ArchivePasswordInput", "Archive_Password");
            confirm = PasswordBox("ArchivePasswordConfirm", "Archive_ConfirmPassword");
            details.Children.Add(new TextBlock { Text = Strings.Get("Archive_Password"), Classes = { "dim" } });
            details.Children.Add(password);
            details.Children.Add(new TextBlock { Text = Strings.Get("Archive_ConfirmPassword"), Classes = { "dim" } });
            details.Children.Add(confirm);
            if (prompt.Password == ArchivePasswordSupport.Zip)
            {
                legacy = new CheckBox { Name = "ArchiveLegacyToggle", Content = Strings.Get("Archive_LegacyEncryption") };
                details.Children.Add(legacy);
            }
            hint = new TextBlock { TextWrapping = TextWrapping.Wrap, Classes = { "dim" }, MaxWidth = 420 };
            details.Children.Add(hint);
            if (prompt.Remote)
            {
                details.Children.Add(new TextBlock
                {
                    Text = Strings.Get("Archive_RemoteProcessWarning"),
                    TextWrapping = TextWrapping.Wrap,
                    Classes = { "dim" },
                    MaxWidth = 420,
                });
            }
            error = new TextBlock { Name = "ArchivePasswordError", TextWrapping = TextWrapping.Wrap, Classes = { "error" }, IsVisible = false, MaxWidth = 420 };
            details.Children.Add(error);
            form.Children.Add(details);
        }

        void Update()
        {
            bool valid = !string.IsNullOrWhiteSpace(path.Text);
            if (encrypt is not null)
            {
                bool on = encrypt.IsChecked == true;
                details!.IsVisible = on;
                hint!.Text = Strings.Get(prompt.Password == ArchivePasswordSupport.Rar ? "Archive_RarHint"
                    : legacy?.IsChecked == true ? "Archive_LegacyHint" : "Archive_AesHint");
                string? problem = on ? PasswordProblem(password!.Text, confirm!.Text, prompt.Remote) : null;
                error!.Text = problem;
                error.IsVisible = problem is not null && problem.Length > 0;
                valid &= problem is null;
            }
            confirmButton?.IsEnabled = valid;
        }

        path.TextChanged += (_, _) => Update();
        if (encrypt is not null)
        {
            encrypt.IsCheckedChanged += (_, _) =>
            {
                Update();
                if (encrypt.IsChecked == true)
                {
                    password!.Focus();
                }
            };
            password!.TextChanged += (_, _) => Update();
            confirm!.TextChanged += (_, _) => Update();
        }
        legacy?.IsCheckedChanged += (_, _) => Update();
        form.Loaded += (_, _) =>
        {
            path.SelectAll();
            path.Focus();
        };

        try
        {
            bool accepted = await MessageDialog.ShowCustomAsync(
                owner,
                prompt.Title,
                form,
                Strings.OK,
                Strings.Cancel,
                kind: MessageDialogKind.Question,
                configureConfirm: button =>
                {
                    confirmButton = button;
                    Update();
                });
            if (!accepted || string.IsNullOrWhiteSpace(path.Text))
            {
                return null;
            }
            ArchiveEncryption? encryption = encrypt?.IsChecked == true
                ? new ArchiveEncryption(
                    password!.Text ?? string.Empty,
                    legacy?.IsChecked == true ? ArchiveEncryptionMethod.ZipCrypto : ArchiveEncryptionMethod.Aes256)
                : null;
            return new ArchiveCompressAnswer(path.Text, encryption);
        }
        finally
        {
            Clear(password);
            Clear(confirm);
        }
    }

    /// <summary>问压缩包的密码;用户取消为 null(跳过这个包)。</summary>
    public static async Task<string?> PromptPasswordAsync(Window owner, ArchivePasswordPrompt prompt)
    {
        var content = new StackPanel { Spacing = 8 };
        content.Children.Add(new TextBlock
        {
            Text = Strings.Format("Archive_PasswordPrompt", prompt.ArchiveName),
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 420,
        });
        if (prompt.Retry)
        {
            content.Children.Add(new TextBlock
            {
                Name = "ArchivePasswordRetry",
                Text = Strings.Get("Archive_PasswordRetry"),
                TextWrapping = TextWrapping.Wrap,
                Classes = { "error" },
                MaxWidth = 420,
            });
        }
        TextBox password = PasswordBox("ArchivePasswordInput", "Archive_Password");
        content.Children.Add(password);
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap, Classes = { "error" }, IsVisible = false, MaxWidth = 420 };
        content.Children.Add(error);
        if (prompt.Remote)
        {
            content.Children.Add(new TextBlock
            {
                Text = Strings.Get("Archive_RemoteProcessWarning"),
                TextWrapping = TextWrapping.Wrap,
                Classes = { "dim" },
                MaxWidth = 420,
            });
        }
        content.Children.Add(new TextBlock { Text = Strings.Get("Archive_PasswordNotStored"), TextWrapping = TextWrapping.Wrap, Classes = { "dim" }, MaxWidth = 420 });

        Button? confirmButton = null;
        void Update()
        {
            string text = password.Text ?? string.Empty;
            bool asciiProblem = prompt.Remote && text.Length > 0 && !ArchiveEncryption.IsRemotePassable(text);
            error.Text = asciiProblem ? Strings.Get("Archive_RemoteAsciiOnly") : null;
            error.IsVisible = asciiProblem;
            confirmButton?.IsEnabled = text.Length > 0 && !asciiProblem;
        }
        password.TextChanged += (_, _) => Update();
        content.Loaded += (_, _) => password.Focus();

        try
        {
            bool accepted = await MessageDialog.ShowCustomAsync(
                owner,
                Strings.Get("Archive_PasswordTitle"),
                content,
                Strings.OK,
                Strings.Cancel,
                kind: MessageDialogKind.Question,
                configureConfirm: button =>
                {
                    confirmButton = button;
                    Update();
                });
            return accepted && !string.IsNullOrEmpty(password.Text) ? password.Text : null;
        }
        finally
        {
            Clear(password);
        }
    }

    /// <summary>
    /// 密码有什么问题:null = 没问题;空串 = 还没填完(按钮灰着但不报错);其余是要显示的提示。
    /// </summary>
    internal static string? PasswordProblem(string? password, string? confirm, bool remote)
    {
        string first = password ?? string.Empty;
        string second = confirm ?? string.Empty;
        if (first.Length == 0)
        {
            return string.Empty;
        }
        if (remote && !ArchiveEncryption.IsRemotePassable(first))
        {
            return Strings.Get("Archive_RemoteAsciiOnly");
        }
        if (second.Length == 0)
        {
            return string.Empty;
        }
        return string.Equals(first, second, StringComparison.Ordinal) ? null : Strings.Get("Archive_PasswordMismatch");
    }

    private static TextBox PasswordBox(string name, string labelKey)
    {
        var box = new TextBox { Name = name, PasswordChar = '●', AcceptsReturn = false, IsUndoEnabled = false, MaxLength = 1024 };
        AutomationProperties.SetName(box, Strings.Get(labelKey));
        return box;
    }

    private static void Clear(TextBox? box)
    {
        box?.Text = string.Empty;
    }
}
