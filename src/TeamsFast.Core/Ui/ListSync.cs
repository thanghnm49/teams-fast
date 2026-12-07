namespace TeamsFast.Core.Ui;

/// <summary>Brings a bound list to a desired order with the fewest collection events a UI list has to process.</summary>
public static class ListSync
{
    /// <summary>
    /// Makes <paramref name="target"/> equal to <paramref name="desired"/> (reference equality): rows that are no longer wanted are removed
    /// first, so the remaining moves are short and no stale row is shifted around; then rows are moved or inserted into place.
    /// </summary>
    /// <param name="move">Moves the item at the first index to the second (<c>ObservableCollection.Move</c>).</param>
    public static void Apply<T>(IList<T> target, IReadOnlyList<T> desired, Action<int, int> move)
        where T : class
    {
        var wanted = new HashSet<T>(desired, ReferenceEqualityComparer<T>.Instance);
        for (var i = target.Count - 1; i >= 0; i--)
        {
            if (!wanted.Contains(target[i]))
            {
                target.RemoveAt(i);
            }
        }

        for (var i = 0; i < desired.Count; i++)
        {
            if (i < target.Count && ReferenceEquals(target[i], desired[i]))
            {
                continue;
            }

            var idx = -1;
            for (var j = i + 1; j < target.Count; j++)
            {
                if (ReferenceEquals(target[j], desired[i]))
                {
                    idx = j;
                    break;
                }
            }

            if (idx >= 0)
            {
                move(idx, i);
            }
            else
            {
                target.Insert(i, desired[i]);
            }
        }

        while (target.Count > desired.Count)
        {
            target.RemoveAt(target.Count - 1);
        }
    }

    private sealed class ReferenceEqualityComparer<T> : IEqualityComparer<T>
        where T : class
    {
        public static readonly ReferenceEqualityComparer<T> Instance = new();

        public bool Equals(T? x, T? y) => ReferenceEquals(x, y);

        public int GetHashCode(T obj) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj);
    }
}
