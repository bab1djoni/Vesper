using System.Globalization;
using System.Net;

namespace Vesper;

/// <summary>Передача файла: строгая проверка ответа, запись в .part, проверка сигнатуры и длины.</summary>
internal static class DownloadTransfer
{
    internal static readonly long MaxDownloadBytes = PlaybackCore.Call(new { op = "downloads.limits" }).GetProperty("direct").GetInt64();
    internal static TimeSpan HeaderTimeout = TimeSpan.FromSeconds(20);
    internal static TimeSpan DirectReadIdleTimeout = TimeSpan.FromSeconds(30);
    internal static TimeSpan TorrentReadIdleTimeout = TimeSpan.FromSeconds(45);

    private const int BufferSize = 128 * 1024;
    private const int HeaderNeed = 16;

    internal static async Task<string> DirectAsync(Uri uri, string directory, string baseName, HttpMessageHandler handler,
        Action<long, long> onProgress, CancellationToken ct)
    {
        bool webm = DownloadSources.IsCommonsWebM(uri);
        string extension = webm ? ".webm" : ".mp4";
        string partPath = DownloadFiles.CreateUniquePartPath(directory, baseName);
        bool created = false;
        bool committed = false;
        try
        {
            using (handler)
            using (var client = new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan })
            {
                client.DefaultRequestHeaders.UserAgent.ParseAdd(DownloadHttp.UserAgent);
                FileStream file = DownloadFiles.CreateExclusiveFile(partPath);
                created = true;
                long expected;
                await using (file)
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                    request.Headers.Accept.ParseAdd(webm ? "video/webm" : "video/mp4");
                    request.Headers.Accept.ParseAdd("application/octet-stream;q=0.9");
                    request.Headers.Accept.ParseAdd("*/*;q=0.5");
                    using HttpResponseMessage response = await SendAsync(client, request, HeaderTimeout, ct,
                        "Сервер не отвечает", "Не удалось подключиться к серверу").ConfigureAwait(false);
                    expected = ValidateDirectResponse(response, webm);
                    RequireSpace(partPath, expected);
                    Stream body = await ReadBodyAsync(response, ct, "Соединение прервано").ConfigureAwait(false);
                    await using (body)
                    {
                        await CopyAsync(body, file, expected, extension, onProgress, DirectReadIdleTimeout, ct).ConfigureAwait(false);
                    }
                    await FlushAsync(file, ct).ConfigureAwait(false);
                }
                ct.ThrowIfCancellationRequested();
                long actual;
                try
                {
                    actual = new FileInfo(partPath).Length;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    throw new DownloadException("Не удалось сохранить файл", ex);
                }
                if (actual != expected)
                    throw new DownloadException("Загрузка прервалась: файл неполный");
                string finalPath = DownloadFiles.CommitPart(partPath, directory, baseName, extension);
                committed = true;
                return finalPath;
            }
        }
        finally
        {
            if (created && !committed) DownloadFiles.TryDeletePartial(partPath);
        }
    }

    internal static async Task<string> TorrentAsync(string url, long expectedLength, string extension, string directory,
        string baseName, HttpMessageHandler handler, Action<long, long> onProgress, CancellationToken ct)
    {
        if (!DownloadSources.TryValidateLoopbackUrl(url, out Uri uri))
            throw new DownloadException("Локальный поток раздачи недоступен");
        if (expectedLength <= 0)
            throw new DownloadException("Размер видео в раздаче некорректен");
        if (!DownloadSources.TryNormalizeTorrentExtension(extension, out string normalized))
            throw new DownloadException("Формат видео не поддерживается");

        string partPath = DownloadFiles.CreateUniquePartPath(directory, baseName);
        bool created = false;
        bool committed = false;
        try
        {
            using (handler)
            using (var client = new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan })
            {
                client.DefaultRequestHeaders.UserAgent.ParseAdd(DownloadHttp.UserAgent);
                RequireSpace(partPath, expectedLength);
                FileStream file = DownloadFiles.CreateExclusiveFile(partPath);
                created = true;
                await using (file)
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                    using HttpResponseMessage response = await SendAsync(client, request, HeaderTimeout, ct,
                        "Поток раздачи не отвечает", "Не удалось подключиться к потоку раздачи").ConfigureAwait(false);
                    ValidateTorrentResponse(response, expectedLength);
                    Stream body = await ReadBodyAsync(response, ct, "Поток раздачи прерван").ConfigureAwait(false);
                    await using (body)
                    {
                        await CopyAsync(body, file, expectedLength, normalized, onProgress, TorrentReadIdleTimeout, ct).ConfigureAwait(false);
                    }
                    await FlushAsync(file, ct).ConfigureAwait(false);
                }
                ct.ThrowIfCancellationRequested();
                long actual;
                try
                {
                    actual = new FileInfo(partPath).Length;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    throw new DownloadException("Не удалось сохранить файл", ex);
                }
                if (actual != expectedLength)
                    throw new DownloadException("Загрузка прервалась: файл неполный");
                string finalPath = DownloadFiles.CommitPart(partPath, directory, baseName, normalized);
                committed = true;
                return finalPath;
            }
        }
        finally
        {
            if (created && !committed) DownloadFiles.TryDeletePartial(partPath);
        }
    }

    internal static async Task<string> SegmentedAsync(Uri source, string directory, string baseName, DownloadBackend backend,
        Action<long, long> onProgress, CancellationToken ct, int preferredHeight = 0, Action? finalizing = null)
    {
        // SegmentedVideo создаёт новый файл строго по этому пути; путь уникален и ещё не существует.
        string partPath = DownloadFiles.CreateUniquePartPath(directory, baseName);
        bool succeeded = false;
        try
        {
            var progress = new DelegateProgress(bytes => onProgress(Math.Max(0, bytes), 0));
            try
            {
                await backend.SaveSegmentedAsync(source, partPath, progress, ct, preferredHeight, finalizing).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw new OperationCanceledException(ct);
            }
            catch (OperationCanceledException ex)
            {
                throw new DownloadException("Сервер не отвечает", ex);
            }
            catch (InsufficientSpaceException ex) { throw new DownloadException(ex.Message, ex); }
            catch (DownloadException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new DownloadException("Не удалось загрузить HLS-видео", ex);
            }
            ct.ThrowIfCancellationRequested();

            if (!File.Exists(partPath))
                throw new DownloadException("Не удалось получить видеофайл");
            long length;
            try
            {
                length = new FileInfo(partPath).Length;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new DownloadException("Не удалось сохранить файл", ex);
            }
            if (length <= 0) throw new DownloadException("Сервер вернул пустой файл");
            if (length > MaxDownloadBytes) throw new DownloadException("Файл слишком большой для загрузки");

            byte[] header = new byte[HeaderNeed];
            int headerLength = 0;
            try
            {
                await using var read = new FileStream(partPath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                while (headerLength < header.Length)
                {
                    int n = await read.ReadAsync(header.AsMemory(headerLength, header.Length - headerLength), ct).ConfigureAwait(false);
                    if (n == 0) break;
                    headerLength += n;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw new OperationCanceledException(ct);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new DownloadException("Не удалось проверить видеофайл", ex);
            }
            if (!DownloadSources.HasVideoSignature(".mp4", header.AsSpan(0, headerLength), length))
                throw new DownloadException("Полученный файл повреждён или не является MP4");

            onProgress(length, length);
            string finalPath = DownloadFiles.CommitPart(partPath, directory, baseName, ".mp4");
            succeeded = true;
            return finalPath;
        }
        finally
        {
            if (!succeeded) DownloadFiles.TryDeletePartial(partPath);
        }
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpRequestMessage request, TimeSpan timeout,
        CancellationToken ct, string timeoutMessage, string connectMessage)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(timeout);
        try
        {
            return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        catch (OperationCanceledException ex)
        {
            throw new DownloadException(timeoutMessage, ex);
        }
        catch (HttpRequestException ex)
        {
            throw new DownloadException(connectMessage, ex);
        }
        catch (IOException ex)
        {
            throw new DownloadException(connectMessage, ex);
        }
    }

    private static async Task<Stream> ReadBodyAsync(HttpResponseMessage response, CancellationToken ct, string errorMessage)
    {
        try
        {
            return await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException)
        {
            throw new DownloadException(errorMessage, ex);
        }
    }

    private static long ValidateDirectResponse(HttpResponseMessage response, bool webm)
    {
        int status = (int)response.StatusCode;
        if (status is >= 300 and < 400)
            throw new DownloadException("Сервер перенаправил загрузку. Прямая ссылка недоступна");
        if (status is 401 or 403)
            throw new DownloadException("Доступ к видео ограничен");
        if (status == 451)
            throw new DownloadException("Видео недоступно в вашем регионе");
        if (status is 404 or 410)
            throw new DownloadException("Видео не найдено на сервере");
        if (status == 416)
            throw new DownloadException("Сервер вернул неполный файл");
        if (status == 429)
            throw new DownloadException("Сервер временно ограничил загрузки. Попробуйте позже");
        if (status == 206)
            throw new DownloadException("Сервер вернул только часть файла");
        if (status != 200)
            throw new DownloadException("Сервер не отдал видео (код " + status.ToString(CultureInfo.InvariantCulture) + ")");

        if (response.Content.Headers.ContentRange is not null)
            throw new DownloadException("Сервер вернул только часть файла");
        if (HasUnsupportedEncoding(response))
            throw new DownloadException("Сервер сжал видео; загрузка невозможна");
        if (HasDrmHeader(response))
            throw new DownloadException("Видео защищено от загрузки");
        string? type = response.Content.Headers.ContentType?.MediaType;
        if (webm ? type != "video/webm" : !DownloadSources.IsAcceptableMp4ContentType(type))
            throw new DownloadException(webm ? "Сервер вернул не видеофайл WebM" : "Сервер вернул не видеофайл MP4");
        long? length = response.Content.Headers.ContentLength;
        if (!length.HasValue)
            throw new DownloadException("Сервер не сообщил размер файла");
        long expected = length.Value;
        if (expected < 12)
            throw new DownloadException("Сервер вернул пустой или неполный файл");
        if (expected > MaxDownloadBytes)
            throw new DownloadException("Файл слишком большой для загрузки");
        return expected;
    }

    private static void ValidateTorrentResponse(HttpResponseMessage response, long expectedLength)
    {
        if (response.StatusCode == HttpStatusCode.PartialContent)
            throw new DownloadException("Локальный поток вернул только часть файла");
        if (response.StatusCode != HttpStatusCode.OK)
            throw new DownloadException("Не удалось получить видеопоток из раздачи");
        if (response.Content.Headers.ContentRange is not null)
            throw new DownloadException("Локальный поток вернул только часть файла");
        if (HasUnsupportedEncoding(response))
            throw new DownloadException("Локальный поток вернул сжатые данные");
        if (HasDrmHeader(response))
            throw new DownloadException("Видео защищено от загрузки");
        if (!DownloadSources.IsAcceptableTorrentContentType(response.Content.Headers.ContentType?.MediaType))
            throw new DownloadException("Локальный поток вернул не видео");
        long? length = response.Content.Headers.ContentLength;
        if (!length.HasValue)
            throw new DownloadException("Локальный поток не сообщил размер видео");
        if (length.Value != expectedLength)
            throw new DownloadException("Локальный поток вернул неполный файл");
    }

    private static bool HasUnsupportedEncoding(HttpResponseMessage response)
    {
        var encodings = response.Content.Headers.ContentEncoding;
        if (encodings.Count == 0) return false;
        string? only = null;
        int count = 0;
        foreach (string value in encodings)
        {
            only = value;
            count++;
        }
        if (count == 1 && string.Equals(only?.Trim(), "identity", StringComparison.OrdinalIgnoreCase))
            return false;
        return true;
    }

    private static bool HasDrmHeader(HttpResponseMessage response)
    {
        foreach (KeyValuePair<string, IEnumerable<string>> header in response.Headers)
        {
            if (IsDrmName(header.Key)) return true;
        }
        foreach (KeyValuePair<string, IEnumerable<string>> header in response.Content.Headers)
        {
            if (IsDrmName(header.Key)) return true;
        }
        return false;
    }

    private static bool IsDrmName(string name)
    {
        string lower = name.ToLowerInvariant();
        return lower.Contains("drm", StringComparison.Ordinal) ||
               lower.Contains("widevine", StringComparison.Ordinal) ||
               lower.Contains("playready", StringComparison.Ordinal) ||
               lower.Contains("fairplay", StringComparison.Ordinal);
    }

    private static void RequireSpace(string path, long bytes)
    {
        try { DownloadSpace.Require(path, bytes); }
        catch (InsufficientSpaceException ex) { throw new DownloadException(ex.Message, ex); }
    }

    private static async Task CopyAsync(Stream source, FileStream destination, long expected, string extension,
        Action<long, long> onProgress, TimeSpan idleTimeout, CancellationToken ct)
    {
        byte[] buffer = new byte[BufferSize];
        int headerNeed = DownloadSources.HeaderBytesFor(extension);
        int headerFill = 0;
        while (headerFill < headerNeed)
        {
            ct.ThrowIfCancellationRequested();
            int want = headerNeed == HeaderNeed
                ? buffer.Length - headerFill
                : Math.Min(buffer.Length - headerFill, headerNeed - headerFill);
            int n = await ReadAsync(source, buffer.AsMemory(headerFill, want), idleTimeout, ct).ConfigureAwait(false);
            if (n == 0) break;
            headerFill += n;
        }
        if (headerFill == 0)
            throw new DownloadException("Сервер вернул пустой файл");
        if (headerFill > expected)
            throw new DownloadException("Сервер прислал лишние данные");
        if (!DownloadSources.HasVideoSignature(extension, buffer.AsSpan(0, headerFill), expected))
            throw new DownloadException("Файл повреждён или не является поддерживаемым видео");

        long total = headerFill;
        await WriteAsync(destination, buffer.AsMemory(0, headerFill), ct).ConfigureAwait(false);
        onProgress(total, expected);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            int n = await ReadAsync(source, buffer.AsMemory(0, buffer.Length), idleTimeout, ct).ConfigureAwait(false);
            if (n == 0) break;
            total += n;
            if (total > expected)
                throw new DownloadException("Сервер прислал лишние данные");
            await WriteAsync(destination, buffer.AsMemory(0, n), ct).ConfigureAwait(false);
            onProgress(total, expected);
        }
        if (total != expected)
            throw new DownloadException("Загрузка прервалась: файл неполный");
    }

    private static async ValueTask<int> ReadAsync(Stream source, Memory<byte> buffer, TimeSpan idleTimeout, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(idleTimeout);
        try
        {
            return await source.ReadAsync(buffer, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        catch (OperationCanceledException ex)
        {
            throw new DownloadException("Загрузка остановилась: данные не поступают", ex);
        }
        catch (IOException ex)
        {
            throw new DownloadException("Соединение прервано", ex);
        }
        catch (HttpRequestException ex)
        {
            throw new DownloadException("Соединение прервано", ex);
        }
        catch (ObjectDisposedException ex)
        {
            throw new DownloadException("Соединение прервано", ex);
        }
    }

    private static async ValueTask WriteAsync(FileStream destination, ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        try
        {
            await destination.WriteAsync(data, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        catch (IOException ex)
        {
            throw new DownloadException("Не удалось сохранить файл. Проверьте свободное место на диске", ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new DownloadException("Нет доступа к папке загрузок", ex);
        }
    }

    private static async ValueTask FlushAsync(FileStream file, CancellationToken ct)
    {
        try
        {
            await file.FlushAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        catch (IOException ex)
        {
            throw new DownloadException("Не удалось сохранить файл. Проверьте свободное место на диске", ex);
        }
    }

    private sealed class DelegateProgress : IProgress<long>
    {
        private readonly Action<long> report;

        internal DelegateProgress(Action<long> report) => this.report = report;

        public void Report(long value)
        {
            try
            {
                report(value);
            }
            catch (Exception)
            {
                // Прогресс не должен ломать загрузку.
            }
        }
    }
}
