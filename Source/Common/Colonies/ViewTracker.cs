using System.Collections.Generic;

namespace Multiplayer.Common;

/// <summary>
/// Finds out what changed between passes over all things of a map. A pass can be spread over several frames: things not
/// seen by the end of it are gone.
/// </summary>
/// <typeparam name="T">State which can be updated on its own</typeparam>
public class ViewTracker<T> where T : struct
{
    public enum Change
    {
        None,

        /// The watchers don't have this thing or an outdated version of it
        Replace,
        Update
    }

    private struct Entry
    {
        public T state;
        public int signature;
        public int pass;
    }

    private readonly Dictionary<int, Entry> known = new();
    private int pass;

    public int Count => known.Count;

    public void Clear() => known.Clear();

    /// <param name="signature">Changes when the thing has to be sent again as a whole</param>
    public Change See(int id, T state, int signature)
    {
        var exists = known.TryGetValue(id, out var entry);
        var change =
            !exists || entry.signature != signature ? Change.Replace :
            !EqualityComparer<T>.Default.Equals(entry.state, state) ? Change.Update :
            Change.None;

        known[id] = new Entry { state = state, signature = signature, pass = pass };
        return change;
    }

    /// Keeps the last sent version of a thing which can't be sent right now
    public void Keep(int id)
    {
        if (!known.TryGetValue(id, out var entry)) return;
        entry.pass = pass;
        known[id] = entry;
    }

    public bool Knows(int id) => known.ContainsKey(id);

    /// <returns>The things which weren't seen during the pass</returns>
    public List<int> FinishPass()
    {
        var gone = new List<int>();
        foreach (var (id, entry) in known)
            if (entry.pass != pass)
                gone.Add(id);

        foreach (var id in gone)
            known.Remove(id);

        pass++;
        return gone;
    }
}
