using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using VelaShell.Controls;

namespace VelaShell.Views;

/// <summary>两种文件栏共用的慢速点击判定与原位编辑生命周期。</summary>
internal sealed class FilePaneRename<TEntry> where TEntry : class
{
    private readonly Control _host;
    private readonly ListBox _list;
    private readonly Func<TEntry, bool> _canRename;
    private readonly Func<TEntry, string, CancellationToken, Task<bool>> _commit;
    private InlineFileNameEditor? _active;
    private InlineFileNameEditor? _pressed;
    private Point _pressPosition;
    private IDisposable? _pending;
    private int _generation;

    internal FilePaneRename(Control host, ListBox list, Func<TEntry, bool> canRename,
        Func<TEntry, string, CancellationToken, Task<bool>> commit)
    {
        _host = host;
        _list = list;
        _canRename = canRename;
        _commit = commit;
        host.AddHandler(InputElement.PointerPressedEvent, (_, _) => CancelPending(), RoutingStrategies.Tunnel, true);
        list.AddHandler(InputElement.PointerPressedEvent, OnPressed, RoutingStrategies.Tunnel, true);
        list.AddHandler(InputElement.PointerMovedEvent, OnMoved, RoutingStrategies.Tunnel, true);
        list.AddHandler(InputElement.PointerReleasedEvent, OnReleased, RoutingStrategies.Bubble, true);
        host.DetachedFromVisualTree += (_, _) => Cancel();
        host.DataContextChanged += (_, _) => Cancel();
    }

    internal void Cancel()
    {
        CancelPending();
        _pressed = null;
        _active?.CancelEdit();
        _active = null;
    }

    private void CancelPending()
    {
        ++_generation;
        _pressed = null;
        _pending?.Dispose();
        _pending = null;
    }

    private bool IsSingleSelection(TEntry item) => _list.SelectedItems is { Count: 1 } items
        && ReferenceEquals(items[0], item);

    private void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        _pressed = null;
        var source = e.Source as Visual;
        PointerPointProperties properties = e.GetCurrentPoint(_list).Properties;
        if (_active is { IsEditing: true } && e.Pointer.Type == PointerType.Mouse
            && (properties.IsLeftButtonPressed || properties.IsRightButtonPressed)
            && source is not null && source.FindAncestorOfType<ListBoxItem>(includeSelf: true) is null
            && source.FindAncestorOfType<ScrollBar>(includeSelf: true) is null)
        {
            // 在空白点击转移焦点前取消,也让已经排队的失焦提交因编辑代次变化而作废。
            Cancel();
            return;
        }
        if (e.Pointer.Type != PointerType.Mouse || e.ClickCount != 1 || e.KeyModifiers != KeyModifiers.None
            || !properties.IsLeftButtonPressed || InlineFileNameEditor.IsInput(e.Source)) return;
        var editor = source?.FindAncestorOfType<InlineFileNameEditor>(includeSelf: true);
        if (editor is { IsEditing: false, DataContext: TEntry item } && IsSingleSelection(item) && _canRename(item))
        {
            _pressed = editor;
            _pressPosition = e.GetPosition(_list);
        }
    }

    private void OnMoved(object? sender, PointerEventArgs e)
    {
        if (_pressed is null) return;
        Point position = e.GetPosition(_list);
        if (!e.GetCurrentPoint(_list).Properties.IsLeftButtonPressed
            || Math.Abs(position.X - _pressPosition.X) >= 5 || Math.Abs(position.Y - _pressPosition.Y) >= 5)
        {
            _pressed = null;
            CancelPending();
        }
    }

    private void OnReleased(object? sender, PointerReleasedEventArgs e)
    {
        InlineFileNameEditor? editor = _pressed;
        _pressed = null;
        if (e.InitialPressMouseButton != MouseButton.Left || editor?.DataContext is not TEntry item
            || !IsSingleSelection(item) || !_canRename(item)) return;
        int generation = _generation;
        TimeSpan delay = Application.Current?.PlatformSettings?.GetDoubleTapTime(PointerType.Mouse)
            ?? TimeSpan.FromMilliseconds(500);
        _pending = DispatcherTimer.RunOnce(() =>
        {
            _pending = null;
            if (generation == _generation && TopLevel.GetTopLevel(editor) is not null && IsSingleSelection(item)) Request(item);
        }, delay);
    }

    internal void Request(TEntry item)
    {
        CancelPending();
        if (!_canRename(item) || !IsSingleSelection(item) || TopLevel.GetTopLevel(_host) is null) return;
        _active?.CancelEdit();
        _active = null;
        _list.ScrollIntoView(item);
        _list.UpdateLayout();
        int generation = _generation;
        object? owner = _host.DataContext;
        // 等右键菜单关闭、虚拟行布局完成后再取焦点。
        Dispatcher.UIThread.Post(Start, DispatcherPriority.Loaded);

        void Start()
        {
            if (generation != _generation || !ReferenceEquals(owner, _host.DataContext) || !_canRename(item)) return;
            var editor = _list.GetVisualDescendants().OfType<InlineFileNameEditor>()
                .FirstOrDefault(candidate => ReferenceEquals(candidate.DataContext, item));
            if (editor is null) return;
            _active = editor;
            editor.EditingEnded -= OnEditingEnded;
            editor.EditingEnded += OnEditingEnded;
            editor.BeginEdit((name, token) => _commit(item, name, token));
        }
    }

    private void OnEditingEnded(bool hadFocus)
    {
        if (hadFocus && TopLevel.GetTopLevel(_host) is not null) _list.FocusSelectedOrFirstRow();
    }
}
