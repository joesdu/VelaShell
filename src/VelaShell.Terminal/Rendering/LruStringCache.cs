using System.Collections.Generic;

namespace VelaShell.Terminal.Rendering;

/// <summary>
/// 有界字符串键缓存。命中按最近使用顺序提升,超过容量时只淘汰最久未使用的一项,
/// 避免渲染热路径上的整表清空与突发重算。
/// </summary>
internal sealed class LruStringCache<T>
{
    private sealed class Entry(string key, T value)
    {
        public string Key { get; } = key;
        public T Value { get; set; } = value;
        public LinkedListNode<Entry>? Node { get; set; }
    }

    private readonly int _capacity;
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly LinkedList<Entry> _recent = [];
    private readonly Dictionary<string, Entry>.AlternateLookup<ReadOnlySpan<char>> _bySpan;

    public LruStringCache(int capacity)
    {
        if (capacity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity));
        }
        _capacity = capacity;
        _bySpan = _entries.GetAlternateLookup<ReadOnlySpan<char>>();
    }

    public int Count => _entries.Count;

    public void Clear()
    {
        _entries.Clear();
        _recent.Clear();
    }

    public bool TryGet(ReadOnlySpan<char> key, out T value)
    {
        if (_bySpan.TryGetValue(key, out Entry? entry))
        {
            Touch(entry);
            value = entry.Value;
            return true;
        }
        value = default!;
        return false;
    }

    public void Set(string key, T value)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (_entries.TryGetValue(key, out Entry? existing))
        {
            existing.Value = value;
            Touch(existing);
            return;
        }

        var entry = new Entry(key, value);
        entry.Node = _recent.AddFirst(entry);
        _entries.Add(key, entry);
        if (_entries.Count > _capacity)
        {
            LinkedListNode<Entry> last = _recent.Last!;
            _recent.RemoveLast();
            _entries.Remove(last.Value.Key);
            last.Value.Node = null;
        }
    }

    private void Touch(Entry entry)
    {
        if (entry.Node == _recent.First)
        {
            return;
        }
        if (entry.Node is not null)
        {
            _recent.Remove(entry.Node);
        }
        entry.Node = _recent.AddFirst(entry);
    }
}
