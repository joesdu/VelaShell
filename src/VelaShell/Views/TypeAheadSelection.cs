using WowUI.Core;

namespace VelaShell.Views;

/// <summary>
/// 给 WowUI 文件列表加上资源管理器式的键入定位:直接敲名字开头的几个字母就选中并滚到匹配项;
/// 连按同一个字母则在同字母开头的项之间轮转。匹配规则委托给 <see cref="TypeAheadSearch" />。
/// </summary>
internal sealed class TypeAheadSelection : IDisposable
{
    /// <summary>计时来源;测试里可替换为手动时钟。</summary>
    internal static TimeProvider Clock { get; set; } = TimeProvider.System;

    private readonly NodeArena _arena;
    private readonly NodeId _scopeNode;
    private readonly Func<IReadOnlyList<string?>> _namesProvider;
    private readonly Func<int> _currentIndexProvider;
    private readonly Action<int> _revealIndex;
    private readonly TypeAheadSearch _search;
    private bool _disposed;

    private TypeAheadSelection(
        NodeArena arena,
        NodeId scopeNode,
        Func<IReadOnlyList<string?>> namesProvider,
        Func<int> currentIndexProvider,
        Action<int> revealIndex,
        TypeAheadSearch search)
    {
        _arena = arena;
        _scopeNode = scopeNode;
        _namesProvider = namesProvider;
        _currentIndexProvider = currentIndexProvider;
        _revealIndex = revealIndex;
        _search = search;
    }

    /// <summary>将键入定位挂接到 <paramref name="scopeNode" /> 的 <see cref="EventKind.TextInput" /> 事件。</summary>
    public static TypeAheadSelection Attach(
        NodeArena arena,
        NodeId scopeNode,
        Func<IReadOnlyList<string?>> namesProvider,
        Func<int> currentIndexProvider,
        Action<int> revealIndex)
    {
        ArgumentNullException.ThrowIfNull(arena);
        ArgumentNullException.ThrowIfNull(namesProvider);
        ArgumentNullException.ThrowIfNull(currentIndexProvider);
        ArgumentNullException.ThrowIfNull(revealIndex);

        var instance = new TypeAheadSelection(
            arena,
            scopeNode,
            namesProvider,
            currentIndexProvider,
            revealIndex,
            new TypeAheadSearch(Clock));
        arena.AddEventListener(scopeNode, EventKind.TextInput, instance.OnTextInput);
        return instance;
    }

    /// <summary>换目录或刷新列表后清空当前累积的前缀。</summary>
    public void Reset() => _search.Reset();

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        if (_arena.IsAlive(_scopeNode))
        {
            _arena.RemoveEventListener(_scopeNode, EventKind.TextInput, OnTextInput);
        }
    }

    private void OnTextInput(RoutedEvent e)
    {
        if (e.IsDefaultPrevented || FilePaneKeys.IsInTextInput(_arena, e.Target))
        {
            return;
        }
        if (_search.Append(e.Text) is not { } term)
        {
            return;
        }
        e.PreventDefault();
        IReadOnlyList<string?> names = _namesProvider();
        int match = TypeAheadSearch.FindMatch(names, _currentIndexProvider(), term);
        if (match >= 0)
        {
            _revealIndex(match);
        }
    }
}
