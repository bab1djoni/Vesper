using System.ComponentModel;
using System.Diagnostics;

namespace Vesper;

/// <summary>Нарушение кадрирования в бинарном протоколе встроенного движка.</summary>
internal sealed class TorrentProtocolException : Exception
{
    public TorrentProtocolException() : base("Некорректный ответ встроенного движка") { }
}

/// <summary>Построчное чтение ответа движка с сохранением остатка для бинарных кадров.</summary>
internal sealed class TorrentLineReader
{
    private readonly Stream stream;
    private readonly byte[] buffer = new byte[8192];
    private int position;
    private int length;

    public TorrentLineReader(Stream stream) => this.stream = stream;

    public async Task<byte[]?> ReadLineAsync(int maxBytes, CancellationToken ct)
    {
        using var line = new MemoryStream();
        while (true)
        {
            if (position < length)
            {
                int newline = Array.IndexOf(buffer, (byte)'\n', position, length - position);
                if (newline >= 0)
                {
                    int take = newline - position;
                    if (line.Length + take > maxBytes) throw new TorrentProtocolException();
                    line.Write(buffer, position, take);
                    position = newline + 1;
                    byte[] result = line.ToArray();
                    if (result.Length > 0 && result[^1] == (byte)'\r') Array.Resize(ref result, result.Length - 1);
                    return result;
                }
                int rest = length - position;
                if (line.Length + rest > maxBytes) throw new TorrentProtocolException();
                line.Write(buffer, position, rest);
                position = length;
            }
            int read = await stream.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
            if (read == 0)
            {
                if (line.Length == 0) return null;
                throw new EndOfStreamException();
            }
            position = 0;
            length = read;
        }
    }

    public async Task ReadExactAsync(Memory<byte> destination, CancellationToken ct)
    {
        int copied = Math.Min(destination.Length, length - position);
        if (copied > 0)
        {
            buffer.AsSpan(position, copied).CopyTo(destination.Span);
            position += copied;
            destination = destination[copied..];
        }
        while (destination.Length > 0)
        {
            int read = await stream.ReadAsync(destination, ct).ConfigureAwait(false);
            if (read == 0) throw new EndOfStreamException();
            destination = destination[read..];
        }
    }
}

/// <summary>
/// Один скрытый дочерний процесс vesper-engine.exe: обмен только через stdin/stdout,
/// отдельный временный рабочий каталог и гарантированная очистка.
/// </summary>
internal sealed class TorrentEngineProcess : IAsyncDisposable
{
    internal const int MaxReplyLine = 256 * 1024;
    private const int GracefulExitMs = 250;
    private const int KillWaitMs = 4000;

    private readonly Process process;
    private readonly string directory;
    private int killRequested;
    private int disposed;

    public Stream Input { get; }
    public TorrentLineReader Reader { get; }

    private TorrentEngineProcess(Process process, string directory, Action<string,double>? progress)
    {
        this.process = process;
        this.directory = directory;
        Input = process.StandardInput.BaseStream;
        Reader = new TorrentLineReader(process.StandardOutput.BaseStream);
        _ = Task.Run(() => DrainErrorsAsync(progress));
    }

    public static string EnginePath => Path.Combine(AppContext.BaseDirectory, "vesper-engine.exe");

    public static TorrentEngineProcess Start(Action<string,double>? progress = null)
    {
        string engine = EnginePath;
        if (!File.Exists(engine)) throw new IOException("Не удалось запустить встроенный движок");
        string directory = Path.Combine(Path.GetTempPath(), "Vesper", "torrent-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(directory);
            var info = new ProcessStartInfo
            {
                FileName = engine,
                WorkingDirectory = directory,
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            var data = Environment.GetEnvironmentVariable("VESPER_DATA_DIR");
            if (string.IsNullOrWhiteSpace(data))
                data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Vesper");
            info.Environment["VESPER_PEER_CACHE"] = Path.Combine(data, "cache", "peers-v1");
            if (progress != null)
            {
                info.Environment["VESPER_PROGRESS"] = "1";
                info.StandardErrorEncoding = System.Text.Encoding.UTF8;
            }
            var process = new Process { StartInfo = info, EnableRaisingEvents = true };
            if (!process.Start()) throw new IOException("Не удалось запустить встроенный движок");
            return new TorrentEngineProcess(process, directory, progress);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            TryDeleteDirectory(directory);
            throw new IOException("Не удалось запустить встроенный движок", ex);
        }
    }

    private async Task DrainErrorsAsync(Action<string,double>? progress)
    {
        try
        {
            if (progress == null)
            {
                await process.StandardError.BaseStream.CopyToAsync(Stream.Null).ConfigureAwait(false);
                return;
            }
            while (await process.StandardError.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                if (!line.StartsWith('{')) continue;
                try
                {
                    using var doc = System.Text.Json.JsonDocument.Parse(line);
                    var row = doc.RootElement;
                    if (row.TryGetProperty("torrent", out var message) && message.GetString() is { } status
                        && row.TryGetProperty("end", out var end) && end.TryGetDouble(out var bytes)
                        && row.TryGetProperty("length", out var length) && length.TryGetDouble(out var total))
                        progress(status, total > 0 ? Math.Clamp(bytes / total, 0, 1) : 0);
                }
                catch (System.Text.Json.JsonException) { }
            }
        }
        catch (Exception)
        {
            // stderr движка не участвует в протоколе и не должен блокировать работу.
        }
    }

    public async Task<byte[]> SendAndReceiveLineAsync(byte[] request, TimeSpan timeout, CancellationToken ct)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(timeout);
        using var kill = wait.Token.Register(Kill);
        byte[]? line;
        try
        {
            await Input.WriteAsync(request, wait.Token).ConfigureAwait(false);
            await Input.FlushAsync(wait.Token).ConfigureAwait(false);
            line = await Reader.ReadLineAsync(MaxReplyLine, wait.Token).ConfigureAwait(false);
        }
        catch (TorrentProtocolException ex)
        {
            throw new IOException("Встроенный движок вернул неверный ответ", ex);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
        {
            if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
            if (wait.IsCancellationRequested) throw new IOException("Встроенный движок не отвечает", ex);
            throw new IOException("Связь со встроенным движком прервана", ex);
        }
        if (line is null) throw new IOException("Связь со встроенным движком прервана");
        return line;
    }

    public void Kill()
    {
        Interlocked.Exchange(ref killRequested, 1);
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (Exception)
        {
            // Процесс уже завершился или недоступен.
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        try { Input.Close(); } catch (Exception) { }
        if (Volatile.Read(ref killRequested) == 0 && await WaitExitAsync(GracefulExitMs).ConfigureAwait(false))
        {
            try { process.Dispose(); } catch (Exception) { }
            TryDeleteDirectory(directory);
            return;
        }
        Kill();
        await WaitExitAsync(KillWaitMs).ConfigureAwait(false);
        try { process.Dispose(); } catch (Exception) { }
        TryDeleteDirectory(directory);
    }

    private async Task<bool> WaitExitAsync(int milliseconds)
    {
        try
        {
            if (process.HasExited) return true;
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMilliseconds(milliseconds)).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            return true;
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        for (int attempt = 0; attempt < 8; attempt++)
        {
            try
            {
                if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt == 7) return;
                Thread.Sleep(40);
            }
        }
    }
}
