namespace Vesper;

/// <summary>Поиск возвращает ключи публикаций. Извлечение работает с одной публикацией без нового поиска.</summary>
internal interface IVideoProvider
{
    string Name { get; }
    TimeSpan Timeout { get; }
    bool Supports(VideoRequest request) => true;
    Task<IReadOnlyList<VideoSource>> FindAsync(VideoRequest request, CancellationToken ct);
    Task<IReadOnlyList<StreamOption>> ExtractAsync(VideoSource source, CancellationToken ct);
}

internal sealed class VideoSourceCatalog(params IVideoProvider[] providers)
{
    private sealed record Entry(VideoSource[] Sources, long ExpiresAt);
    private readonly Dictionary<(VideoRequest Request, string Provider), Entry> _index = new();
    private readonly Dictionary<string, IVideoProvider> _providers = providers.ToDictionary(p => p.Name, StringComparer.Ordinal);
    internal IEnumerable<IVideoProvider> Providers => _providers.Values;
    internal IVideoProvider ProviderFor(VideoSource source) => _providers[source.Provider];

    internal async Task<VideoSource[]> GetVideoSourcesAsync(VideoRequest request, IVideoProvider provider, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var key = (request, provider.Name);
        lock (_index)
        {
            if (_index.TryGetValue(key, out var entry) && entry.ExpiresAt > Environment.TickCount64)
                return entry.Sources;
        }

        var found = await provider.FindAsync(request, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var sources = found.Where(s => s.Request == request && s.Provider == provider.Name
                && !string.IsNullOrWhiteSpace(s.Key) && s.Key.Length <= 128 && !s.Key.Contains("://"))
            .DistinctBy(s => s.Key).ToArray();
        // Never cache a transient empty page, a failure, or a signed URL.
        if (sources.Length == 0) return sources;
        lock (_index)
        {
            if (_index.Count >= 128 && !_index.ContainsKey(key))
                _index.Remove(_index.MinBy(p => p.Value.ExpiresAt).Key);
            _index[key] = new(sources, Environment.TickCount64 + (long)TimeSpan.FromMinutes(10).TotalMilliseconds);
        }
        return sources;
    }

    internal void Forget(VideoRequest request, IVideoProvider provider, VideoSource[] sources)
    {
        lock (_index)
        {
            var key = (request, provider.Name);
            if (_index.TryGetValue(key, out var entry) && ReferenceEquals(entry.Sources, sources))
                _index.Remove(key);
        }
    }
}
