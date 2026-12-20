namespace Vesper;

/// <summary>Bounded in-memory cache. Each provider supplies its own link lifetime.</summary>
internal sealed class AnimeCache
{
    private const int Capacity = 64;

    private sealed record Entry(IReadOnlyList<StreamOption> Options, long Time, long Ttl);

    private readonly object sync = new();
    private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);

    internal bool TryGet(string key, out IReadOnlyList<StreamOption> options)
    {
        lock (sync)
        {
            if (entries.TryGetValue(key, out Entry? entry))
            {
                long now = Environment.TickCount64;
                long age = now - entry.Time;
                if (age >= 0 && age < entry.Ttl)
                {
                    options = entry.Options;
                    return true;
                }
                entries.Remove(key);
            }
        }
        options = Array.Empty<StreamOption>();
        return false;
    }

    internal void Set(string key, IReadOnlyList<StreamOption> options)
    {
        if (string.IsNullOrEmpty(key) || options == null || options.Count == 0) return;
        lock (sync)
        {
            long now = Environment.TickCount64;
            List<string>? expired = null;
            foreach (KeyValuePair<string, Entry> pair in entries)
            {
                long age = now - pair.Value.Time;
                if (age < 0 || age >= pair.Value.Ttl)
                    (expired ??= new List<string>()).Add(pair.Key);
            }
            if (expired != null)
                foreach (string keyToRemove in expired)
                    entries.Remove(keyToRemove);
            if (!entries.ContainsKey(key) && entries.Count >= Capacity)
            {
                string? oldestKey = null;
                long oldest = long.MaxValue;
                foreach (KeyValuePair<string, Entry> pair in entries)
                {
                    if (pair.Value.Time < oldest)
                    {
                        oldest = pair.Value.Time;
                        oldestKey = pair.Key;
                    }
                }
                if (oldestKey != null) entries.Remove(oldestKey);
            }
            entries[key] = new Entry(options, now, PlaybackCore.Call(new
            {
                op = "provider.policy", provider = options[0].AnimeProvider ?? "aniliberty"
            }).GetProperty("ttl").GetInt64() * 1000);
        }
    }

    internal void Clear()
    {
        lock (sync) entries.Clear();
    }
}
