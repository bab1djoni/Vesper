namespace Vesper;

// One transport request per key. A waiting caller can cancel independently.
// Cache hooks run under the same lock as registration and invalidation.
internal class SharedRequests<T> where T : class
{
    private sealed record Request(CancellationToken Owner, Lazy<Task<T>> Work);
    private readonly Dictionary<string, Request> pending = new(StringComparer.Ordinal);

    protected virtual T? Find(string key) => null;
    protected virtual void Store(string key, T value) { }
    protected virtual void Reset() { }

    internal void Clear()
    {
        lock (pending)
        {
            pending.Clear();
            Reset();
        }
    }

    internal async Task<T> ResolveAsync(string key, CancellationToken ct, Func<Task<T>> load)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            Request? request = null;
            lock (pending)
            {
                if (Find(key) is { } hit) return hit;
                if (!pending.TryGetValue(key, out request))
                    pending[key] = request = new Request(ct, new Lazy<Task<T>>(RunAsync));
            }

            try { return await request.Work.Value.WaitAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && request.Owner.IsCancellationRequested)
            {
                // The original caller left. Retry with this caller's token.
            }

            async Task<T> RunAsync()
            {
                try
                {
                    T result = await load().ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    lock (pending)
                    {
                        if (pending.GetValueOrDefault(key) == request) Store(key, result);
                    }
                    return result;
                }
                finally
                {
                    lock (pending)
                    {
                        if (pending.GetValueOrDefault(key) == request) pending.Remove(key);
                    }
                }
            }
        }
    }
}
