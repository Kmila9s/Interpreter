namespace Interpreter.Services;

/// <summary>
/// What is due at each future instant (fs), earliest first: a list per instant and the earliest instant without
/// walking the queue (<see cref="SortedSet{T}.Min"/> does not allocate; a <see cref="SortedDictionary{TKey,TValue}"/>
/// enumerator did, at every step of the run: v3.2.7 S8). The transactions of the drivers and the timed process wakes
/// are both one.
/// </summary>
internal sealed class TimeQueue<T>
{
    private readonly Dictionary<ulong, List<T>> _due = [];
    private readonly SortedSet<ulong> _instants = [];

    /// <summary>How many instants have something due.</summary>
    public int Count => _due.Count;

    /// <summary>The earliest instant with something due, or null when nothing is.</summary>
    public ulong? Earliest => _instants.Count > 0 ? _instants.Min : null;

    /// <summary>Queues <paramref name="item"/> at <paramref name="atFs"/>.</summary>
    public void Add(ulong atFs, T item)
    {
        if (!_due.TryGetValue(atFs, out var list))
        {
            _due[atFs] = list = [];
            _instants.Add(atFs);
        }
        list.Add(item);
    }

    /// <summary>Removes <paramref name="item"/> from <paramref name="atFs"/> (and the instant, when nothing is left there).</summary>
    public void Remove(ulong atFs, T item)
    {
        if (!_due.TryGetValue(atFs, out var list)) return;
        list.Remove(item);
        if (list.Count == 0) Take(atFs);
    }

    /// <summary>Takes out what is due at the earliest instant when it is not after <paramref name="nowFs"/>.</summary>
    public bool TryTakeDue(ulong nowFs, [System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out List<T> due)
    {
        if (Earliest is { } first && first <= nowFs) { due = Take(first); return true; }
        due = null;
        return false;
    }

    private List<T> Take(ulong atFs)
    {
        _due.Remove(atFs, out var list);
        _instants.Remove(atFs);
        return list!;
    }
}
