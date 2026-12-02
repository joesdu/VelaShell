using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using VelaShell.Core.Resources;
using VelaShell.ViewModels;
using FireAndForget = VelaShell.Services.FireAndForget;

namespace VelaShell.Views;

/// <summary>
/// 命令历史窗口:搜索、筛选全局命令历史,复制一条或插入到当前终端(不回车),清空全部(先确认)。
/// </summary>
/// <remarks>弹框以本窗口为属主:本窗口是非模态的,借主窗口弹的话弹框会被它挡在后面。</remarks>
public partial class CommandHistoryWindow : Window
{
    /// <summary>初始化窗口,按平台装外框;打开时焦点给搜索框。</summary>
    public CommandHistoryWindow()
    {
        InitializeComponent();
        WindowChrome.Apply(this, WindowChromeKind.Tool, ResizeGrips);
        Opened += (_, _) => SearchBox.Focus();
    }

    private CommandHistoryViewModel? ViewModel => DataContext as CommandHistoryViewModel;

    private void OnInsertClick(object? sender, RoutedEventArgs e) => ViewModel?.InsertSelected();

    private void OnCopyClick(object? sender, RoutedEventArgs e) => FireAndForget.Run(CopySelectedAsync);

    private async Task CopySelectedAsync()
    {
        if (ViewModel is not { SelectedRow: { } row } viewModel)
        {
            return;
        }
        IClipboard? clipboard = Clipboard;
        if (clipboard is null)
        {
            return;
        }
        await clipboard.SetTextAsync(row.Command);
        viewModel.NoteCopied();
    }

    private void OnClearClick(object? sender, RoutedEventArgs e) => FireAndForget.Run(async () =>
    {
        if (ViewModel is not { } viewModel)
        {
            return;
        }
        bool confirmed = await MessageDialog.ConfirmAsync(
            this,
            Strings.Get("CommandHistory_ClearTitle"),
            Strings.Get("CommandHistory_ClearMessage"),
            confirmText: Strings.Get("CommandHistory_ClearAll"),
            cancelText: Strings.Get("Cancel"),
            kind: MessageDialogKind.Warning,
            danger: true);
        if (confirmed)
        {
            await viewModel.ClearAllAsync();
        }
    });

    private void OnRowDoubleTapped(object? sender, TappedEventArgs e) => ViewModel?.InsertSelected();

    private void OnListKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && ViewModel is { HasSelection: true } viewModel)
        {
            viewModel.InsertSelected();
            e.Handled = true;
        }
    }

    /// <summary>搜索框里按 ↓ 进列表(选中第一行),按回车插入选中的那一行(没选中时插第一行)。</summary>
    private void OnSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (ViewModel is not { } viewModel)
        {
            return;
        }
        switch (e.Key)
        {
            case Key.Down when viewModel.Rows.Count > 0:
                viewModel.SelectedRow ??= viewModel.Rows[0];
                HistoryList.ContainerFromItem(viewModel.SelectedRow)?.Focus();
                e.Handled = true;
                break;
            case Key.Enter when viewModel.Rows.Count > 0:
                viewModel.SelectedRow ??= viewModel.Rows[0];
                viewModel.InsertSelected();
                e.Handled = true;
                break;
        }
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => this.PostClose();

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }
        if (e.ClickCount == 2)
        {
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            e.Handled = true;
            return;
        }
        this.BeginWindowMoveDrag(e);
    }

    /// <summary>缩放抓取区。只认左键:系统 sizing 模态循环只在左键弹起时退出(#116)。</summary>
    private void ResizeEdge_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }
        if (WindowState == WindowState.Normal
            && sender is Border { Tag: string tag }
            && Enum.TryParse(tag, out WindowEdge edge))
        {
            BeginResizeDrag(edge, e);
        }
    }

    /// <inheritdoc />
    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            this.PostClose();
            e.Handled = true;
            return;
        }
        base.OnKeyDown(e);
    }

    /// <inheritdoc />
    protected override void OnClosed(EventArgs e)
    {
        ViewModel?.Dispose();
        base.OnClosed(e);
    }
}
