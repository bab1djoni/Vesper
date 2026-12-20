namespace Vesper;

/// <summary>In-memory player options. Lifetimes come from the Rust provider policy.</summary>
internal sealed class AnimeCache : SharedRequests<IReadOnlyList<StreamOption>>
{
    private const int Capacity = 64;
    private sealed record Entry(IReadOnlyList<StreamOption> Options, long Time, long Ttl)
    {
        public bool Fresh(long now) => now >= Time && now - Time < Ttl;
    }

    private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);

    protected override IReadOnlyList<StreamOption>? Find(string key) =>
        entries.TryGetValue(key, out var saved) && saved.Fresh(Environment.TickCount64) ? saved.Options : null;

    protected override void Store(string key, IReadOnlyList<StreamOption> options)
    {
        if (options.Count == 0) return;
        long now = Environment.TickCount64;
        if (entries.Count >= Capacity && !entries.ContainsKey(key))
        {
            foreach (var expired in entries.Where(p => !p.Value.Fresh(now)).Select(p => p.Key).ToArray())
                entries.Remove(expired);
            if (entries.Count >= Capacity) entries.Remove(entries.MinBy(p => p.Value.Time).Key);
        }
        long ttl = PlaybackCore.Call(new
        {
            op = "provider.policy", provider = options[0].AnimeProvider ?? "aniliberty"
        }).GetProperty("ttl").GetInt64() * 1000;
        entries[key] = new Entry(options, now, ttl);
    }

    protected override void Reset() => entries.Clear();
}
