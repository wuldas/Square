namespace Square.Text.Glyph;

// Owners synchronize lookup, creation and admission so concurrent misses cannot allocate duplicate masks.
internal sealed class GlyphLruCache<TKey, TValue>(int maxEntries, int maxBytes) where TKey : notnull
{
    private readonly Dictionary<TKey, LinkedListNode<Entry>> _entries = [];
    private readonly LinkedList<Entry> _recent = [];
    private int _bytes;

    internal bool TryGet(TKey key, out TValue value)
    {
        if (!_entries.TryGetValue(key, out var node))
        {
            value = default!;
            return false;
        }
        if (node != _recent.First)
        {
            _recent.Remove(node);
            _recent.AddFirst(node);
        }
        value = node.Value.Value;
        return true;
    }

    internal void Add(TKey key, TValue value, int bytes)
    {
        if (bytes > maxBytes) return;
        while (_entries.Count >= maxEntries || _bytes > maxBytes - bytes)
        {
            var oldest = _recent.Last!.Value;
            _recent.RemoveLast();
            _entries.Remove(oldest.Key);
            _bytes -= oldest.Bytes;
        }
        _entries.Add(key, _recent.AddFirst(new Entry(key, value, bytes)));
        _bytes += bytes;
    }

    internal void Clear()
    {
        _entries.Clear();
        _recent.Clear();
        _bytes = 0;
    }

    private readonly record struct Entry(TKey Key, TValue Value, int Bytes);
}
