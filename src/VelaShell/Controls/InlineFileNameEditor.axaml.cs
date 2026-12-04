using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FireAndForget = VelaShell.Services.FireAndForget;

namespace VelaShell.Controls;

/// <summary>文件名的显示与原位编辑;提交入口共用,Enter 与失焦不会重复写入。</summary>
public partial class InlineFileNameEditor : UserControl
{
    /// <summary>真实文件名,编辑时不丢失扩展名。</summary>
    public static readonly StyledProperty<string> FileNameProperty =
        AvaloniaProperty.Register<InlineFileNameEditor, string>(nameof(FileName), "");

    /// <summary>目录选中全名,普通文件只预选主名。</summary>
    public static readonly StyledProperty<bool> IsDirectoryProperty =
        AvaloniaProperty.Register<InlineFileNameEditor, bool>(nameof(IsDirectory));

    private Func<string, CancellationToken, Task<bool>>? _commit;
    private CancellationTokenSource? _cancellation;
    private int _generation;
    private bool _committing;

    /// <summary>真实文件名。</summary>
    public string FileName { get => GetValue(FileNameProperty); set => SetValue(FileNameProperty, value); }
    /// <summary>是否为目录。</summary>
    public bool IsDirectory { get => GetValue(IsDirectoryProperty); set => SetValue(IsDirectoryProperty, value); }

    internal bool IsEditing => _commit is not null;
    internal TextBox Input => NameInput;
    internal event Action<bool>? EditingEnded;

    /// <summary>初始化名称输入与取消、失焦提交行为。</summary>
    public InlineFileNameEditor()
    {
        InitializeComponent();
        NameInput.AddHandler(KeyDownEvent, OnInputKeyDown, RoutingStrategies.Tunnel);
        NameInput.LostFocus += (_, _) =>
        {
            int generation = _generation;
            Dispatcher.UIThread.Post(() =>
            {
                if (generation == _generation && IsEditing && !NameInput.IsFocused)
                    FireAndForget.Run(CommitAsync);
            });
        };
        DataContextChanged += (_, _) => CancelEdit();
        DetachedFromVisualTree += (_, _) => CancelEdit();
    }

    internal void BeginEdit(Func<string, CancellationToken, Task<bool>> commit)
    {
        CancelEdit();
        _commit = commit;
        _cancellation = new();
        NameInput.Text = FileName;
        NameLabel.IsVisible = false;
        NameInput.IsEnabled = true;
        NameInput.IsReadOnly = false;
        NameInput.IsVisible = true;
        NameInput.Focus();
        int extension = FileName.LastIndexOf('.');
        NameInput.SelectionStart = 0;
        NameInput.SelectionEnd = !IsDirectory && extension > 0 ? extension : FileName.Length;
    }

    internal void CancelEdit()
    {
        bool wasEditing = IsEditing;
        bool hadFocus = NameInput.IsFocused;
        ++_generation;
        _commit = null;
        _committing = false;
        CancellationTokenSource? cancellation = _cancellation;
        _cancellation = null;
        NameInput.IsVisible = false;
        NameInput.IsReadOnly = false;
        NameLabel.IsVisible = true;
        cancellation?.Cancel();
        cancellation?.Dispose();
        if (wasEditing) EditingEnded?.Invoke(hadFocus);
    }

    private bool IsComposing => NameInput.GetVisualDescendants().OfType<TextPresenter>()
        .Any(presenter => !string.IsNullOrEmpty(presenter.PreeditText));

    private void OnInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (IsComposing || e.KeyModifiers != KeyModifiers.None) return;
        if (_committing)
        {
            if (e.Key is Key.Enter or Key.Escape) e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape)
        {
            CancelEdit();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            FireAndForget.Run(CommitAsync);
            e.Handled = true;
        }
    }

    internal async Task CommitAsync()
    {
        if (_committing || _commit is not { } commit || _cancellation is not { } cancellation || IsComposing) return;
        int generation = _generation;
        _committing = true;
        NameInput.IsReadOnly = true;
        try
        {
            bool success = await commit(NameInput.Text ?? "", cancellation.Token);
            if (generation == _generation && success) CancelEdit();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // 目录切换或视图拆除已结束此次编辑。
        }
        finally
        {
            if (generation == _generation)
            {
                _committing = false;
                NameInput.IsReadOnly = false;
            }
        }
    }

    internal static bool IsInput(object? source) => source is Visual visual
        && visual.FindAncestorOfType<TextBox>(includeSelf: true) is { } input
        && input.FindAncestorOfType<InlineFileNameEditor>() is not null;
}
