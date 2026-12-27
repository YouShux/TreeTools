using System.Collections.Immutable;
using System.Runtime.InteropServices;

namespace TreeTools.Tooltips;

internal sealed class TooltipHandlerRegistry<THandler> where THandler : Delegate
{
    private readonly Lock          gate           = new();
    private readonly List<Entry>   entries        = [];
    private          long          nextSequence;
    private volatile THandler[]    cachedHandlers = [];

    public event Action<bool>? AvailabilityChanged;

    public bool HasHandlers => cachedHandlers.Length > 0;

    public void Register
    (
        THandler handler,
        int      priority = TooltipPriority.NORMAL
    )
    {
        ArgumentNullException.ThrowIfNull(handler);

        var becameNonEmpty = false;
        lock (gate)
        {
            var wasEmpty = entries.Count == 0;
            var existingIndex = -1;
            for (var i = 0; i < entries.Count; i++)
            {
                if (!entries[i].Handler.Equals(handler))
                    continue;

                existingIndex = i;
                break;
            }

            if (existingIndex >= 0)
            {
                if (entries[existingIndex].Priority == priority)
                    return;

                entries[existingIndex] = entries[existingIndex] with
                {
                    Priority = priority
                };
            }
            else
            {
                entries.Add(new(handler, priority, nextSequence++));
            }

            RebuildSnapshot();
            becameNonEmpty = wasEmpty && entries.Count > 0;
        }

        if (becameNonEmpty)
            AvailabilityChanged?.Invoke(true);
    }

    public void Unregister(THandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);

        var becameEmpty = false;
        lock (gate)
        {
            var removed = false;
            for (var i = entries.Count - 1; i >= 0; i--)
            {
                if (!entries[i].Handler.Equals(handler))
                    continue;

                entries.RemoveAt(i);
                removed = true;
            }

            if (!removed)
                return;

            RebuildSnapshot();
            becameEmpty = entries.Count == 0;
        }

        if (becameEmpty)
            AvailabilityChanged?.Invoke(false);
    }

    public ImmutableArray<THandler> Snapshot() =>
        ImmutableCollectionsMarshal.AsImmutableArray(cachedHandlers);

    public void Clear()
    {
        var becameEmpty = false;
        lock (gate)
        {
            becameEmpty = entries.Count > 0;
            entries.Clear();
            cachedHandlers = [];
        }

        if (becameEmpty)
            AvailabilityChanged?.Invoke(false);
    }

    private void RebuildSnapshot()
    {
        entries.Sort(static (left, right) =>
        {
            var priorityCompare = left.Priority.CompareTo(right.Priority);
            return priorityCompare != 0 ?
                priorityCompare :
                left.Sequence.CompareTo(right.Sequence);
        });

        var array = entries.Count == 0 ? [] : new THandler[entries.Count];
        for (var i = 0; i < entries.Count; i++)
            array[i] = entries[i].Handler;

        cachedHandlers = array;
    }

    private readonly record struct Entry
    (
        THandler Handler,
        int      Priority,
        long     Sequence
    );
}
