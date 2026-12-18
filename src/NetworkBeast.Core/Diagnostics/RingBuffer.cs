namespace NetworkBeast.Core.Diagnostics;

/// <summary>Fixed-capacity, thread-safe ring buffer. Oldest items are dropped when full.</summary>
public sealed class RingBuffer<T>
{
    private readonly T[] _items;
    private readonly object _gate = new();
    private int _start;
    private int _count;

    public RingBuffer(int capacity)
    {
        if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity));
        _items = new T[capacity];
    }

    public int Capacity => _items.Length;

    public int Count { get { lock (_gate) return _count; } }

    public void Add(T item)
    {
        lock (_gate)
        {
            int idx = (_start + _count) % _items.Length;
            _items[idx] = item;
            if (_count < _items.Length) _count++;
            else _start = (_start + 1) % _items.Length;
        }
    }

    public T[] Snapshot()
    {
        lock (_gate)
        {
            var result = new T[_count];
            for (int i = 0; i < _count; i++) result[i] = _items[(_start + i) % _items.Length];
            return result;
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            Array.Clear(_items);
            _start = 0;
            _count = 0;
        }
    }
}
