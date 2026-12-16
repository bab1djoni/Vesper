using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;

namespace Vesper.Tests;

internal sealed class FakeHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder;
    private int disposed;

    internal FakeHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) =>
        this.responder = responder;

    internal List<(string Method, Uri Uri, Dictionary<string, string> Headers)> Requests { get; } = new();
    internal int Disposed => Volatile.Read(ref disposed);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, IEnumerable<string>> header in request.Headers)
            headers[header.Key] = string.Join(",", header.Value);
        lock (Requests) Requests.Add((request.Method.Method, request.RequestUri!, headers));
        return responder(request, ct);
    }

    protected override void Dispose(bool disposing)
    {
        Interlocked.Increment(ref disposed);
        base.Dispose(disposing);
    }
}

/// <summary>Контент, который отдаёт поток напрямую, без буферизации HttpClient.</summary>
internal sealed class FakeStreamContent : HttpContent
{
    private readonly Func<CancellationToken, Task<Stream>> factory;

    internal FakeStreamContent(Func<CancellationToken, Task<Stream>> factory, long? contentLength, string? contentType)
    {
        this.factory = factory;
        if (contentLength.HasValue) Headers.ContentLength = contentLength.Value;
        if (contentType is not null) Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
    }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        throw new NotSupportedException("stream-only test content");

    protected override bool TryComputeLength(out long length)
    {
        length = Headers.ContentLength ?? 0;
        return Headers.ContentLength.HasValue;
    }

    protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken) => factory(cancellationToken);
}

/// <summary>Отдаёт префикс, затем ждёт отмены переданного токена.</summary>
internal sealed class GatedStream : Stream
{
    private readonly byte[] prefix;
    private readonly int chunkSize;
    private int position;
    private Task? release;

    internal GatedStream(byte[] prefix, Task? release = null, int chunkSize = 64 * 1024)
    {
        this.prefix = prefix;
        this.release = release;
        this.chunkSize = Math.Max(1, chunkSize);
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).GetAwaiter().GetResult();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (position < prefix.Length)
        {
            int take = Math.Min(Math.Min(buffer.Length, chunkSize), prefix.Length - position);
            prefix.AsMemory(position, take).CopyTo(buffer);
            position += take;
            return take;
        }
        cancellationToken.ThrowIfCancellationRequested();
        Task pending = release ?? Task.Delay(Timeout.Infinite, cancellationToken);
        await pending.WaitAsync(cancellationToken).ConfigureAwait(false);
        return 0;
    }
}

/// <summary>Отдаёт заданные данные маленькими порциями, чтобы проверить набор начального заголовка.</summary>
internal sealed class ChunkedStream : Stream
{
    private readonly byte[] data;
    private readonly int chunkSize;
    private int position;

    internal ChunkedStream(byte[] data, int chunkSize)
    {
        this.data = data;
        this.chunkSize = Math.Max(1, chunkSize);
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => data.Length;
    public override long Position { get => position; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (position >= data.Length) return ValueTask.FromResult(0);
        int take = Math.Min(Math.Min(buffer.Length, chunkSize), data.Length - position);
        data.AsMemory(position, take).CopyTo(buffer);
        position += take;
        return ValueTask.FromResult(take);
    }
}

internal static class Fixtures
{
    internal static byte[] Mp4(int payloadSize = 4096, byte fill = 0x5A)
    {
        using var ms = new MemoryStream();
        // ftyp: размер 24, бренды isom/mp41.
        ms.Write(new byte[] { 0, 0, 0, 24 });
        ms.Write(Encoding.ASCII.GetBytes("ftyp"));
        ms.Write(Encoding.ASCII.GetBytes("isom"));
        ms.Write(new byte[] { 0, 0, 0, 0 });
        ms.Write(Encoding.ASCII.GetBytes("isom"));
        ms.Write(Encoding.ASCII.GetBytes("mp41"));
        // mdat с полезной нагрузкой.
        int size = 8 + payloadSize;
        ms.Write(new byte[] { (byte)(size >> 24), (byte)(size >> 16), (byte)(size >> 8), (byte)size });
        ms.Write(Encoding.ASCII.GetBytes("mdat"));
        byte[] payload = new byte[payloadSize];
        Array.Fill(payload, fill);
        ms.Write(payload);
        return ms.ToArray();
    }

    internal static byte[] Mkv(int payloadSize = 4096, byte fill = 0x5A)
    {
        byte[] data = new byte[Math.Max(16, payloadSize)];
        Array.Fill(data, fill);
        data[0] = 0x1A; data[1] = 0x45; data[2] = 0xDF; data[3] = 0xA3;
        return data;
    }

    internal static byte[] Avi(int payloadSize = 4096, byte fill = 0x5A)
    {
        byte[] data = new byte[Math.Max(16, payloadSize)];
        Array.Fill(data, fill);
        Encoding.ASCII.GetBytes("RIFF").CopyTo(data, 0);
        Encoding.ASCII.GetBytes("AVI ").CopyTo(data, 8);
        return data;
    }

    internal static byte[] Ts(int packets = 4, byte fill = 0x11)
    {
        byte[] data = new byte[188 * packets];
        Array.Fill(data, fill);
        for (int i = 0; i < packets; i++) data[i * 188] = 0x47;
        return data;
    }

    internal static byte[] M2ts(int packets = 4, byte fill = 0x22)
    {
        byte[] data = new byte[192 * packets];
        Array.Fill(data, fill);
        for (int i = 0; i < packets; i++) data[i * 192 + 4] = 0x47;
        return data;
    }

    internal static byte[] MpegPs(int payloadSize = 4096, byte fill = 0x33)
    {
        byte[] data = new byte[Math.Max(16, payloadSize)];
        Array.Fill(data, fill);
        data[0] = 0x00; data[1] = 0x00; data[2] = 0x01; data[3] = 0xBA;
        return data;
    }

    internal static byte[] MpegVideo(int payloadSize = 4096, byte fill = 0x44)
    {
        byte[] data = new byte[Math.Max(16, payloadSize)];
        Array.Fill(data, fill);
        data[0] = 0x00; data[1] = 0x00; data[2] = 0x01; data[3] = 0xB3;
        return data;
    }

    internal static byte[] Slice(byte[] source, int count)
    {
        byte[] result = new byte[count];
        Array.Copy(source, result, count);
        return result;
    }
}
