using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using AvaloniaEdit;
using Microsoft.Extensions.AI;

namespace VelaShell.Plugin.Ai.Ui;

/// <summary>
/// 本地附件:拖到面板上,或点工具条左边的 <c>+</c> 选。图片按视觉输入发给模型,
/// 文本文件把内容原样附在消息后面。
/// </summary>
/// <remarks>
/// 与 <c>@</c> 引用是两回事:那个读的是<b>远端服务器</b>上的文件(走 SFTP),
/// 这里是本机的。运维场景里"把这张监控截图/这份本地配置发给 AI 看"很常见,
/// 之前完全没有路径。
/// </remarks>
public partial class ChatPanelView
{
    /// <summary>一条消息最多带几个本地附件。</summary>
    private const int MaxLocalAttachments = 4;

    /// <summary>单个附件的字节上限。图片要 base64 进请求体,再大就是给自己找麻烦。</summary>
    private const int MaxAttachmentBytes = 5 * 1024 * 1024;

    /// <summary>一个待发送的本地附件。</summary>
    /// <param name="Name">文件名(给用户看,也写进消息)。</param>
    /// <param name="MediaType">MIME 类型;非图片则为空。</param>
    /// <param name="Bytes">图片的原始字节;文本附件为空。</param>
    /// <param name="Text">文本附件的内容;图片为空。</param>
    private sealed record LocalAttachment(string Name, string MediaType, byte[] Bytes, string Text)
    {
        public bool IsImage => MediaType.Length > 0;
    }

    private readonly List<LocalAttachment> _attachments = [];
    private bool _pasteTextFallback;

    /// <summary>接上拖放与 <c>+</c> 按钮。</summary>
    private void SetUpAttachments()
    {
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DropEvent, OnDrop);
        AttachButton.Click += (_, _) => _ = PickFilesAsync();
        InputBox.TextArea.CommandBindings.Insert(0, new RoutedCommandBinding(
            ApplicationCommands.Paste,
            (_, e) =>
            {
                if (_pasteTextFallback) return;
                e.Handled = true;
                _ = PasteClipboardAsync();
            },
            (_, e) =>
            {
                if (_pasteTextFallback) return;
                e.CanExecute = !InputBox.IsReadOnly;
                e.Handled = true;
            }));
    }

    private async Task PasteClipboardAsync()
    {
        try
        {
            if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
            using IAsyncDataTransfer? data = await clipboard.TryGetDataAsync();
            Bitmap? bitmap = data is null ? null : await data.TryGetBitmapAsync();
            if (_detached || InputBox.IsReadOnly) return;
            if (bitmap is not null)
            {
                AddClipboardImage(bitmap);
                return;
            }
            if (!_detached && !InputBox.IsReadOnly)
            {
                // Let AvaloniaEdit preserve its normal selection, undo and line-ending handling.
                _pasteTextFallback = true;
                try { ApplicationCommands.Paste.Execute(null, InputBox.TextArea); }
                finally { _pasteTextFallback = false; }
            }
        }
        catch (Exception ex)
        {
            _context.Log.Warn($"Pasting clipboard content failed: {ex.Message}");
            StatusText.Text = _loc["AttachFailed"];
        }
    }

    private void AddClipboardImage(Bitmap bitmap)
    {
        if (_attachments.Count >= MaxLocalAttachments)
        {
            StatusText.Text = _loc.F("AttachLimit", MaxLocalAttachments);
            return;
        }
        // Avoid encoding an unbounded clipboard bitmap before applying the attachment limit.
        if ((long)bitmap.PixelSize.Width * bitmap.PixelSize.Height > 25_000_000)
        {
            StatusText.Text = _loc.F("AttachTooBig", MaxAttachmentBytes / 1024 / 1024);
            return;
        }
        using var buffer = new MemoryStream();
        bitmap.Save(buffer, PngBitmapEncoderOptions.Default);
        if (buffer.Length > MaxAttachmentBytes)
        {
            StatusText.Text = _loc.F("AttachTooBig", MaxAttachmentBytes / 1024 / 1024);
            return;
        }
        _attachments.Add(new LocalAttachment(_loc["ClipboardImage"] + ".png", "image/png", buffer.ToArray(), ""));
        RenderAttachmentChips();
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = e.DataTransfer.TryGetFiles() is { Length: > 0 } ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        if (e.DataTransfer.TryGetFiles() is { Length: > 0 } items)
        {
            e.Handled = true;
            _ = AddFilesAsync([.. items.OfType<IStorageFile>()]);
        }
    }

    private async Task PickFilesAsync()
    {
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage)
        {
            return;
        }
        IReadOnlyList<IStorageFile> picked = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = _loc["AttachLocal"],
            AllowMultiple = true
        });
        await AddFilesAsync(picked);
    }

    private async Task AddFilesAsync(IReadOnlyList<IStorageFile> files)
    {
        foreach (IStorageFile file in files)
        {
            if (_attachments.Count >= MaxLocalAttachments)
            {
                StatusText.Text = _loc.F("AttachLimit", MaxLocalAttachments);
                break;
            }
            try
            {
                await AddOneAsync(file);
            }
            catch (Exception ex)
            {
                _context.Log.Warn($"Attaching '{file.Name}' failed: {ex.Message}");
                StatusText.Text = $"{file.Name}: {_loc["AttachFailed"]}";
            }
        }
        RenderAttachmentChips();
    }

    private async Task AddOneAsync(IStorageFile file)
    {
        await using Stream stream = await file.OpenReadAsync();
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer);
        if (buffer.Length > MaxAttachmentBytes)
        {
            StatusText.Text = $"{file.Name}: {_loc.F("AttachTooBig", MaxAttachmentBytes / 1024 / 1024)}";
            return;
        }
        byte[] bytes = buffer.ToArray();
        string mediaType = ImageMediaType(file.Name);
        if (mediaType.Length > 0)
        {
            _attachments.Add(new LocalAttachment(file.Name, mediaType, bytes, ""));
            return;
        }
        // 不是图片就当文本读;二进制会解出一堆乱码,那对模型毫无用处,直接挡掉
        string text = System.Text.Encoding.UTF8.GetString(bytes);
        if (text.Contains('\0'))
        {
            StatusText.Text = $"{file.Name}: {_loc["AttachBinary"]}";
            return;
        }
        _attachments.Add(new LocalAttachment(file.Name, "", [], text));
    }

    /// <summary>
    /// 把宿主交过来的终端命令块挂成一个文本附件,输入框空着时预填一句问题,然后把焦点交给输入框(任意线程可调)。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>不自动发送</b>,与 <see cref="SendExternal" /> 不同:那条是用户在命令面板里明说了「解释终端输出」;
    /// 这里交出去的是一整段输出,会到模型服务商那里,先让用户看见(芯片悬停可预览)、可以删、可以改问法。
    /// 也不塞进输入框正文:输出里碰巧出现的 <c>@/path</c> 会被当成远端文件引用去读,整段还会进 ↑↓ 历史。
    /// </para>
    /// <para>输入框里已经有草稿时不动草稿,只挂附件。附件已满时不挤掉别的,提示用户删一个再来。</para>
    /// </remarks>
    public void AttachCommandBlock(string name, string body, string question) => Dispatcher.UIThread.Post(() =>
    {
        if (_detached)
        {
            return;
        }
        if (_attachments.Count >= MaxLocalAttachments)
        {
            StatusText.Text = _loc.F("CommandBlockFull", MaxLocalAttachments);
            return;
        }
        _attachments.Add(new LocalAttachment(name, "", [], body));
        RenderAttachmentChips();
        if (string.IsNullOrWhiteSpace(InputBox.Text) && !InputBox.IsReadOnly)
        {
            InputBox.Text = question;
        }
        InputBox.TextArea.Focus();
        InputBox.CaretOffset = InputBox.Document.TextLength;
    });

    /// <summary>文本附件芯片的悬停预览:前几行,让用户发出去之前看得见附件里是什么。</summary>
    private string AttachmentTip(LocalAttachment attachment)
    {
        if (attachment.IsImage || attachment.Text.Length == 0)
        {
            return _loc["RemoveAttachment"];
        }
        const int previewLines = 12;
        string[] lines = attachment.Text.Split('\n', previewLines + 1);
        string preview = string.Join('\n', lines.Take(previewLines)).TrimEnd();
        if (lines.Length > previewLines)
        {
            preview += "\n…";
        }
        return $"{preview}\n\n{_loc["RemoveAttachment"]}";
    }

    /// <summary>按扩展名判断图片类型;不是图片返回空串。</summary>
    private static string ImageMediaType(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".bmp" => "image/bmp",
        _ => ""
    };

    /// <summary>把待发附件画成一排可删的芯片(输入框上方)。</summary>
    private void RenderAttachmentChips()
    {
        AttachmentBar.Children.Clear();
        foreach (LocalAttachment attachment in _attachments)
        {
            var row = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 4 };
            row.Children.Add(MakeIcon(attachment.IsImage ? "Icon.file-text" : "Icon.file", "VelaAccent", 10));
            row.Children.Add(new TextBlock
            {
                Classes = { "refChipText" },
                Text = attachment.Name,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
            });
            var chip = new Border { Classes = { "refChip" }, Child = row, Cursor = new Cursor(StandardCursorType.Hand) };
            ToolTip.SetTip(chip, AttachmentTip(attachment));
            chip.PointerPressed += (_, e) =>
            {
                e.Handled = true;
                _attachments.Remove(attachment);
                RenderAttachmentChips();
            };
            AttachmentBar.Children.Add(chip);
        }
        AttachmentBar.IsVisible = AttachmentBar.Children.Count > 0;
    }

    /// <summary>
    /// 把待发附件并进这一轮的用户消息:图片作为视觉输入,文本附在正文之后。
    /// 调用后清空待发列表。
    /// </summary>
    private List<AIContent> BuildUserContents(string modelText)
    {
        var contents = new List<AIContent>();
        var text = new System.Text.StringBuilder(modelText);
        foreach (LocalAttachment attachment in _attachments.Where(a => !a.IsImage))
        {
            text.AppendLine().AppendLine().AppendLine($"--- {attachment.Name} ---").Append(attachment.Text);
        }
        contents.Add(new TextContent(text.ToString()));
        foreach (LocalAttachment image in _attachments.Where(a => a.IsImage))
        {
            contents.Add(new DataContent(image.Bytes, image.MediaType));
        }
        return contents;
    }

    /// <summary>这一轮附件在历史里的留痕(图片进不了纯文本历史,至少留个名)。</summary>
    private string AttachmentTrace()
    {
        if (_attachments.Count == 0)
        {
            return "";
        }
        return "\n" + string.Join(" ", _attachments.Select(a => $"[{a.Name}]"));
    }

    private void ClearAttachments()
    {
        _attachments.Clear();
        RenderAttachmentChips();
    }
}
