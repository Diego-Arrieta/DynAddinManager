namespace DynAddinManager.Core.Models;

/// <summary>
/// Tracks weak references to unloaded collectible <see cref="System.Runtime.Loader.AssemblyLoadContext"/> instances
/// so developers can detect memory leaks caused by static events or rooted host references.
/// </summary>
public sealed class AlcUnloadTracker
{
    private readonly object _gate = new();
    private readonly List<Entry> _entries = [];

    /// <summary>Records an unloaded ALC weak reference.</summary>
    public void Track(int revision, WeakReference alcWeakRef)
    {
        ArgumentNullException.ThrowIfNull(alcWeakRef);
        lock (_gate)
        {
            _entries.Add(new Entry(revision, DateTimeOffset.UtcNow, alcWeakRef));
        }
    }

    /// <summary>Returns the current count of tracked ALCs that have been collected vs still rooted without forcing GC.</summary>
    public (int CollectedCount, int RootedCount) GetCounts()
    {
        lock (_gate)
        {
            var collected = 0;
            var rooted = 0;
            foreach (var entry in _entries)
            {
                if (entry.WeakRef.IsAlive)
                {
                    rooted++;
                }
                else
                {
                    collected++;
                }
            }

            return (collected, rooted);
        }
    }

    /// <summary>Returns the revisions whose ALCs are still alive.</summary>
    public IReadOnlyList<int> GetRootedRevisions()
    {
        lock (_gate)
        {
            return _entries
                .Where(e => e.WeakRef.IsAlive)
                .Select(e => e.Revision)
                .ToList();
        }
    }

    /// <summary>
    /// Forces GC cycles (up to <paramref name="maxIterations"/>) to allow collectible ALCs to finalize,
    /// then returns the counts of collected vs still-rooted ALCs.
    /// </summary>
    public (int CollectedCount, int RootedCount) ForceGcAndCountRooted(int maxIterations = 10)
    {
        var iterations = Math.Max(1, maxIterations);
        for (var i = 0; i < iterations; i++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);

            var counts = GetCounts();
            if (counts.RootedCount == 0)
            {
                return counts;
            }
        }

        return GetCounts();
    }

    /// <summary>Clears all tracking entries.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _entries.Clear();
        }
    }

    private sealed record Entry(int Revision, DateTimeOffset UnloadedAt, WeakReference WeakRef);
}
