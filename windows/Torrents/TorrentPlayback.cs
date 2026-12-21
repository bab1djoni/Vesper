using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace Vesper;

/// <summary>
/// Долгоживущий процесс play: один запрос = один кадр (offset, length) → (count, bytes).
/// Кадр всегда дочитывается до конца, чтобы перемотка не рассинхронизировала pipe.
/// </summary>
internal sealed class TorrentPlayback : IAsyncDisposable
{
    internal static TimeSpan ReadTimeout = TimeSpan.FromSeconds(30);
    internal const int MaxBlock = 128 * 1024;

    private readonly TorrentEngineProcess engine;
    private readonly RewindStore rewind = new(64 << 20);
    internal long DurationMs;
    private long sentDuration;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly CancellationTokenSource lifetime = new();
    private string? fault;
    private int disposed;

    public long Length { get; }

    public TorrentPlayback(TorrentEngineProcess engine, long length)
    {
        this.engine = engine;
        Length = length;
    }

    public async Task<int> ReadAsync(long offset, Memory<byte> destination, CancellationToken connectionToken)
    {
        if (offset < 0 || offset >= Length) throw new IOException("Поток прерван");
        if (destination.Length == 0) return 0;
        int within = (int)(offset % MaxBlock);
        int want = (int)Math.Min(Math.Min(destination.Length, MaxBlock - within), Length - offset);
        if (want <= 0) return 0;
        ThrowIfFaulted();
        if (lifetime.IsCancellationRequested) throw new OperationCanceledException();
        connectionToken.ThrowIfCancellationRequested();
        int cached = rewind.ReadSlice(offset - within, within, destination.Span[..want]);
        if (cached > 0) return cached;
        await gate.WaitAsync(connectionToken).ConfigureAwait(false);
        try
        {
            if (lifetime.IsCancellationRequested) throw new OperationCanceledException();
            ThrowIfFaulted();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            timeout.CancelAfter(ReadTimeout);
            using var kill = timeout.Token.Register(() => Abort("Встроенный движок не отвечает"));
            try
            {
                long duration = Interlocked.Read(ref DurationMs);
                if (duration > 0 && duration != sentDuration)
                {
                    await engine.Input.WriteAsync(Encoding.ASCII.GetBytes(FormattableString.Invariant($"@{duration}\n")), timeout.Token).ConfigureAwait(false);
                    sentDuration = duration;
                }
                byte[] command = Encoding.ASCII.GetBytes(
                    offset.ToString(CultureInfo.InvariantCulture) + " " + want.ToString(CultureInfo.InvariantCulture) + "\n");
                await engine.Input.WriteAsync(command, timeout.Token).ConfigureAwait(false);
                await engine.Input.FlushAsync(timeout.Token).ConfigureAwait(false);
                byte[] header = new byte[4];
                await engine.Reader.ReadExactAsync(header, timeout.Token).ConfigureAwait(false);
                uint count = BinaryPrimitives.ReadUInt32BigEndian(header);
                if (count == uint.MaxValue)
                {
                    if (lifetime.IsCancellationRequested) throw new OperationCanceledException();
                    throw new IOException("Раздача не отвечает");
                }
                if (count == 0) throw new IOException("Поток прерван");
                if (count > (uint)want)
                {
                    Abort("Встроенный движок вернул неверный ответ");
                    throw new IOException("Встроенный движок вернул неверный ответ");
                }
                await engine.Reader.ReadExactAsync(destination[..(int)count], timeout.Token).ConfigureAwait(false);
                if (within == 0 && (count == MaxBlock || offset + count == Length))
                    rewind.Write(offset, destination.Span[..(int)count]);
                return (int)count;
            }
            catch (TorrentProtocolException ex)
            {
                Abort("Встроенный движок вернул неверный ответ");
                throw new IOException("Встроенный движок вернул неверный ответ", ex);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
                throw new OperationCanceledException();
            }
            catch (OperationCanceledException ex)
            {
                Abort("Встроенный движок не отвечает");
                throw new IOException(Volatile.Read(ref fault) ?? "Встроенный движок не отвечает", ex);
            }
            catch (Exception ex) when (ex is IOException or EndOfStreamException or ObjectDisposedException)
            {
                if (lifetime.IsCancellationRequested) throw new OperationCanceledException();
                string? message = Volatile.Read(ref fault);
                if (message is not null) throw new IOException(message, ex);
                if (ex is IOException io && (io.Message == "Раздача не отвечает" || io.Message == "Поток прерван"))
                    throw;
                Abort("Связь со встроенным движком прервана");
                throw new IOException("Связь со встроенным движком прервана", ex);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private void ThrowIfFaulted()
    {
        string? message = Volatile.Read(ref fault);
        if (message is not null) throw new IOException(message);
    }

    private void Abort(string message)
    {
        Interlocked.CompareExchange(ref fault, message, null);
        engine.Kill();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        lifetime.Cancel();
        engine.Kill();
        rewind.Dispose();
        await engine.DisposeAsync().ConfigureAwait(false);
    }
}
