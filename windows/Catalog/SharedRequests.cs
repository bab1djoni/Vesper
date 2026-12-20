using System.Text.Json;

namespace Vesper;

// Rust owns request keys, generations, waiters and eviction. Only the OS
// cancellation source and typed task are retained by ticket.
internal sealed class SharedRequests<T>(string kind, Func<T, bool>? cacheable = null)
{
    private sealed class Request
    {
        internal readonly CancellationTokenSource Stop = new();
        internal readonly TaskCompletionSource<T> Reply = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly Dictionary<long, Request> tasks = [];
    private readonly long scope = PlaybackCore.Call(new { op = "request.open" }).GetProperty("scope").GetInt64();

    internal void Clear()
    {
        lock (tasks)
        {
            PlaybackCore.Call(new { op = "request.clear", scope });
            tasks.Clear();
        }
    }

    internal T? Cached(string key)
    {
        lock (tasks)
        {
            var result = PlaybackCore.Call(new { op = "request.get", scope, key });
            Retire(result);
            return result.TryGetProperty("ticket", out var id) ? tasks[id.GetInt64()].Reply.Task.Result : default;
        }
    }

    private void Retire(JsonElement reply)
    {
        if (reply.TryGetProperty("retired", out var ids))
            foreach (var id in ids.EnumerateArray()) tasks.Remove(id.GetInt64());
    }

    internal async Task<T> ResolveAsync(string key, CancellationToken ct, Func<CancellationToken, Task<T>> load,
        string? provider = null, long? ttl = null, int? capacity = null, Action? onReuse = null)
    {
        ct.ThrowIfCancellationRequested();
        long ticket;
        Request request;
        bool start;
        lock (tasks)
        {
            var decision = PlaybackCore.Call(new { op = "request.begin", scope, key });
            ticket = decision.GetProperty("ticket").GetInt64();
            Retire(decision);
            start = decision.GetProperty("status").ValueEquals("start");
            if (start) tasks[ticket] = new Request();
            request = tasks[ticket];
        }

        // WaitAsync(ct) can run before the leave callback and unregister it.
        // Signal a detached waiter only after Rust has counted its departure.
        using var detached = new CancellationTokenSource();
        using var registration = ct.Register(() =>
        {
            bool last;
            lock (tasks)
            {
                var reply = PlaybackCore.Call(new { op = "request.leave", scope, key, ticket });
                last = reply.GetProperty("cancel").GetBoolean();
                if (last) tasks.Remove(ticket);
            }
            if (last)
            {
                // Wait for the process to exit before releasing the last caller.
                try { request.Stop.Cancel(); } catch (ObjectDisposedException) { }
            }
            else detached.Cancel();
        });
        if (start) _ = RunAsync();
        else onReuse?.Invoke();
        try
        {
            var result = await request.Reply.Task.WaitAsync(detached.Token).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return result;
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }

        async Task RunAsync()
        {
            try
            {
                request.Stop.Token.ThrowIfCancellationRequested();
                T result = await load(request.Stop.Token).ConfigureAwait(false);
                request.Stop.Token.ThrowIfCancellationRequested();
                lock (tasks)
                {
                    bool keep = cacheable?.Invoke(result) == true;
                    bool? payload = result is bool ok ? ok : null;
                    var reply = PlaybackCore.Call(new
                    {
                        op = "request.finish", scope, key, ticket, keep, kind, provider, payload, ttl, capacity
                    });
                    Retire(reply);
                    if (!reply.GetProperty("stored").GetBoolean()) tasks.Remove(ticket);
                    request.Reply.TrySetResult(result);
                }
            }
            catch (Exception error)
            {
                lock (tasks)
                {
                    PlaybackCore.Call(new { op = "request.finish", scope, key, ticket, keep = false });
                    tasks.Remove(ticket);
                }
                if (error is OperationCanceledException) request.Reply.TrySetCanceled();
                else request.Reply.TrySetException(error);
            }
            finally { request.Stop.Dispose(); }
        }
    }
}
