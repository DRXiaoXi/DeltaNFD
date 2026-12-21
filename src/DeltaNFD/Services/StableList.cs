using System.Collections.ObjectModel;

namespace DeltaNFD.Services;

/// <summary>Preserve surviving row instances; only membership/order changes notify the collection.</summary>
internal static class StableList
{
    internal static void Apply<T, TKey>(ObservableCollection<T> rows, IReadOnlyList<T> snapshots,
        Func<T, TKey> key, Action<T, T> update) where TKey : notnull
        => Apply(rows, snapshots, key, key, static s => s, update);

    internal static void Apply<T, TSource, TKey>(ObservableCollection<T> rows, IReadOnlyList<TSource> snapshots,
        Func<T, TKey> rowKey, Func<TSource, TKey> sourceKey, Func<TSource, T> create, Action<T, TSource> update,
        IEqualityComparer<TKey>? comparer = null) where TKey : notnull
    {
        var incoming = new HashSet<TKey>(snapshots.Count, comparer);
        for (var i = 0; i < snapshots.Count; i++)
        {
            if (!incoming.Add(sourceKey(snapshots[i])))
                throw new ArgumentException("Duplicate snapshot key.", nameof(snapshots));
        }
        var existing = new Dictionary<TKey, T>(rows.Count, comparer);
        for (var i = rows.Count - 1; i >= 0; i--)
        {
            var key = rowKey(rows[i]);
            if (!incoming.Contains(key) || !existing.TryAdd(key, rows[i]))
                rows.RemoveAt(i);
        }
        for (var i = 0; i < snapshots.Count; i++)
        {
            var snapshot = snapshots[i];
            if (!existing.TryGetValue(sourceKey(snapshot), out var row)) { rows.Insert(i, create(snapshot)); continue; }
            update(row, snapshot);
            if (ReferenceEquals(rows[i], row)) continue;
            rows.Move(rows.IndexOf(row), i);
        }
    }
}
