using System.Collections.Specialized;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using VelaShell.Services;
using VelaShell.ViewModels;

namespace VelaShell.Views;

/// <summary>
/// AI 助手与对外 MCP 远端命令实时执行与服务器性能态势监视窗口(非模态工具窗口,记忆尺寸与位置)。
/// </summary>
public partial class CommandMonitorWindow : Window
{
    private CommandMonitorViewModel? _boundViewModel;

    /// <summary>初始化 AI / MCP 实时命令与服务器监视窗口。</summary>
    public CommandMonitorWindow()
    {
        InitializeComponent();
        WindowChrome.Apply(this, WindowChromeKind.Tool, ResizeGrips);
        Opened += OnOpened;
        Closed += OnClosed;
        DataContextChanged += OnDataContextChanged;
    }

    private CommandMonitorViewModel? ViewModel => DataContext as CommandMonitorViewModel;

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_boundViewModel is not null)
        {
            _boundViewModel.OutputRows.CollectionChanged -= OnOutputRowsChanged;
        }
        _boundViewModel = ViewModel;
        if (_boundViewModel is not { } vm)
        {
            return;
        }
        vm.OutputRows.CollectionChanged += OnOutputRowsChanged;
        vm.CopyToClipboard = async text =>
        {
            if (Clipboard is { } clipboard)
            {
                await clipboard.SetTextAsync(text);
            }
        };
    }

    private void OnOutputRowsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action is NotifyCollectionChangedAction.Add or NotifyCollectionChangedAction.Reset)
        {
            Dispatcher.UIThread.Post(() => OutputScroller.ScrollToEnd(), DispatcherPriority.Background);
        }
    }

    private void OnOpened(object? sender, EventArgs e) => ViewModel?.RefreshNow();

    private void OnClosed(object? sender, EventArgs e)
    {
        if (_boundViewModel is not null)
        {
            _boundViewModel.OutputRows.CollectionChanged -= OnOutputRowsChanged;
            _boundViewModel = null;
        }
        ViewModel?.Dispose();
    }

    private void Header_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }
        if (e.ClickCount == 2)
        {
            ToggleMaximize();
            e.Handled = true;
            return;
        }
        this.BeginWindowMoveDrag(e);
    }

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

    private void Minimize_Click(object? sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Maximize_Click(object? sender, RoutedEventArgs e) => ToggleMaximize();

    private void ToggleMaximize() =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void Close_Click(object? sender, RoutedEventArgs e) => this.PostClose();

    /// <inheritdoc />
    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            this.PostClose();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.F5)
        {
            ViewModel?.RefreshNow();
            e.Handled = true;
            return;
        }
        base.OnKeyDown(e);
    }
}
