namespace KanbanShift.Infrastructure;

/// <summary>References include callers waiting to acquire the resource as well as its current holder.</summary>
internal sealed class KeyedResources<T>(Func<T> create, StringComparer? comparer = null) : IDisposable where T : IDisposable
{
    private readonly Dictionary<string, Entry> _entries = new(comparer ?? StringComparer.Ordinal);
    private bool _disposed;

    internal int Count
    {
        get
        {
            lock (_entries)
            {
                return _entries.Count;
            }
        }
    }

    internal sealed class Lease(T value, Action release) : IDisposable
    {
        private Action? _release = release;
        internal T Value { get; } = value;
        public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
    }

    private sealed class Entry(T value)
    {
        internal readonly T Value = value;
        internal int References;
    }

    internal Lease Rent(string key)
    {
        lock (_entries)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_entries.TryGetValue(key, out var entry))
            {
                entry = new Entry(create());
                _entries.Add(key, entry);
            }

            entry.References++;
            return new Lease(entry.Value, () => Return(key, entry));
        }
    }

    private void Return(string key, Entry entry)
    {
        lock (_entries)
        {
            if (--entry.References == 0)
            {
                _entries.Remove(key);
                entry.Value.Dispose();
            }
        }
    }

    public void Dispose()
    {
        lock (_entries)
        {
            _disposed = true;
        }
    }
}
