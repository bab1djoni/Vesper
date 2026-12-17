using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Vesper;

internal enum OnlineDownloadKind
{
    DirectMp4,
    DirectWebM,
    Hls,
}

/// <summary>Ошибка загрузки с уже безопасным для показа пользователю текстом (без URL и секретов).</summary>
internal sealed class DownloadException : Exception
{
    internal DownloadException(string message) : base(message) { }
    internal DownloadException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>Проверка ссылок, адресов, расширений и сигнатур файлов на границе загрузки.</summary>
internal static class DownloadSources
{
    private static readonly HashSet<string> AllowedTorrentExtensions = new(StringComparer.Ordinal)
    {
        ".mp4", ".mkv", ".webm", ".avi", ".mov", ".m4v", ".ts", ".m2ts", ".mpg", ".mpeg",
    };

    private const int TsPacketSize = 188;
    private const int M2tsPacketSize = 192;
    private const int TransportPacketsNeeded = 2;
    private const int TransportPacketsSampled = 3;
    private const int DefaultHeaderBytes = 16;
    private const int MpegMinimumHeaderBytes = 12;

    private static readonly string[] BlockedHostSuffixes =
    {
        "localhost", "local", "internal", "localdomain", "lan", "home", "home.arpa",
        "corp", "intranet", "private", "test", "invalid", "example", "onion",
    };

    private static readonly string[] BlockedHosts =
    {
        "localtest.me", "lvh.me", "localhost.localdomain", "nip.io", "sslip.io", "xip.io",
    };

    private static readonly string[] BlockedPathSegments =
    {
        "drm", "license", "licence", "encrypted", "widevine", "playready", "fairplay",
    };

    internal static bool TryNormalizeTorrentExtension(string? value, out string extension)
    {
        extension = string.Empty;
        if (string.IsNullOrEmpty(value)) return false;
        if (value.Length < 2 || value.Length > 6 || value[0] != '.') return false;
        for (int i = 1; i < value.Length; i++)
        {
            char c = value[i];
            if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9'))) return false;
        }
        string normalized = value.ToLowerInvariant();
        if (!AllowedTorrentExtensions.Contains(normalized)) return false;
        extension = normalized;
        return true;
    }

    internal static bool TryValidateOnlineUrl(string? raw, out OnlineDownloadKind kind, out Uri uri, out string error)
    {
        kind = OnlineDownloadKind.DirectMp4;
        uri = null!;
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
        {
            error = "Ссылка на видео не указана";
            return false;
        }
        string value = raw.Trim();
        if (value.Length > 4096)
        {
            error = "Ссылка на видео слишком длинная";
            return false;
        }
        foreach (char c in value)
        {
            if (c <= 0x20 || c == 0x7f || c == '\\')
            {
                error = "Некорректная ссылка на видео";
                return false;
            }
        }
        if (!Uri.TryCreate(value, UriKind.Absolute, out Uri? parsed) || parsed is null)
        {
            error = "Некорректная ссылка на видео";
            return false;
        }
        if (!string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            error = "Загрузка возможна только по защищённой ссылке HTTPS";
            return false;
        }
        if (parsed.UserInfo.Length != 0 || AuthorityHasUserInfo(value))
        {
            error = "Ссылки с логином и паролем не поддерживаются";
            return false;
        }
        if (!parsed.IsDefaultPort || parsed.Port != 443)
        {
            error = "Загрузка возможна только по стандартному защищённому порту";
            return false;
        }
        if (parsed.Fragment.Length != 0 || string.IsNullOrEmpty(parsed.Host))
        {
            error = "Некорректная ссылка на видео";
            return false;
        }
        if (!IsPublicHostSyntax(parsed))
        {
            error = "Адрес сайта недоступен для загрузки";
            return false;
        }

        string decodedPath;
        try
        {
            decodedPath = Uri.UnescapeDataString(parsed.AbsolutePath);
        }
        catch (Exception)
        {
            error = "Некорректная ссылка на видео";
            return false;
        }
        bool okVideo = IsOkVideoFile(parsed);
        if ((!okVideo && decodedPath.Length <= 1) || decodedPath.Contains("..", StringComparison.Ordinal) ||
            decodedPath.Contains('\\') || decodedPath.Contains('\0'))
        {
            error = "Некорректная ссылка на видео";
            return false;
        }

        string lowerPath = decodedPath.ToLowerInvariant();
        if (lowerPath.Contains(".mpd", StringComparison.Ordinal) || lowerPath.EndsWith(".m3u", StringComparison.Ordinal))
        {
            error = "Этот источник защищён или не поддерживается для загрузки";
            return false;
        }
        foreach (string segment in lowerPath.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (string blocked in BlockedPathSegments)
            {
                bool match = blocked.Length <= 6
                    ? segment == blocked || segment.StartsWith(blocked + ".", StringComparison.Ordinal) ||
                      segment.StartsWith(blocked + "-", StringComparison.Ordinal) || segment.StartsWith(blocked + "_", StringComparison.Ordinal)
                    : segment.Contains(blocked, StringComparison.Ordinal);
                if (match)
                {
                    error = "Этот источник защищён или не поддерживается для загрузки";
                    return false;
                }
            }
        }

        bool mp4Path = lowerPath.EndsWith(".mp4", StringComparison.Ordinal);
        bool hls = parsed.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase);
        if (hls)
        {
            kind = OnlineDownloadKind.Hls;
            uri = parsed;
            return true;
        }
        if (IsCommonsWebM(parsed))
        {
            kind = OnlineDownloadKind.DirectWebM;
            uri = parsed;
            return true;
        }
        if (!mp4Path && !okVideo)
        {
            error = "Скачать можно только прямой MP4, HLS или WebM из Wikimedia Commons";
            return false;
        }
        kind = OnlineDownloadKind.DirectMp4;
        uri = parsed;
        return true;
    }

    internal static bool IsCommonsWebM(Uri uri) => uri.Scheme == "https" && uri.IsDefaultPort
        && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0 && uri.IdnHost == "upload.wikimedia.org"
        && uri.AbsolutePath.StartsWith("/wikipedia/commons/", StringComparison.Ordinal)
        && uri.AbsolutePath.EndsWith(".webm", StringComparison.OrdinalIgnoreCase);

    // OK serves MP4 from the CDN root. The query identifies the file.
    // The transfer still verifies the response length, media type and MP4 signature.
    internal static bool IsOkVideoHost(Uri uri)
    {
        string host = uri.IdnHost;
        const string suffix = ".okcdn.ru";
        return uri.Scheme == "https" && uri.IsDefaultPort && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0
            && host.StartsWith("vd", StringComparison.OrdinalIgnoreCase)
            && host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
            && host.Length > suffix.Length + 2 && host[2..^suffix.Length].All(char.IsAsciiDigit);
    }

    internal static bool IsOkVideoFile(Uri uri)
    {
        if (uri.AbsolutePath != "/" || !IsOkVideoHost(uri) || uri.Query.Length < 2) return false;
        var args = System.Web.HttpUtility.ParseQueryString(uri.Query);
        return args["id"] is { Length: > 0 } id && id.All(char.IsAsciiDigit)
            && args["expires"] is { Length: > 0 } expires && expires.All(char.IsAsciiDigit)
            && !string.IsNullOrWhiteSpace(args["sig"]);
    }

    private static bool AuthorityHasUserInfo(string value)
    {
        int start = value.IndexOf("://", StringComparison.Ordinal);
        if (start < 0) return false;
        start += 3;
        int end = value.IndexOfAny(new[] { '/', '?', '#' }, start);
        string authority = end < 0 ? value[start..] : value[start..end];
        return authority.Contains('@');
    }

    private static bool IsPublicHostSyntax(Uri uri)
    {
        string host = uri.IdnHost;
        if (host.StartsWith('[') && host.EndsWith(']'))
            host = host[1..^1];
        if (string.IsNullOrEmpty(host)) return false;
        if (IPAddress.TryParse(host, out IPAddress? literal))
            return IsPublicAddress(literal);

        host = host.TrimEnd('.').ToLowerInvariant();
        if (host.Length == 0 || host.Length > 253 || !host.Contains('.', StringComparison.Ordinal))
            return false;
        foreach (char c in host)
        {
            if (char.IsWhiteSpace(c) || char.IsControl(c)) return false;
        }
        foreach (string blocked in BlockedHosts)
        {
            if (host == blocked) return false;
        }
        foreach (string suffix in BlockedHostSuffixes)
        {
            if (host == suffix || host.EndsWith("." + suffix, StringComparison.Ordinal)) return false;
        }
        string[] labels = host.Split('.');
        foreach (string label in labels)
        {
            if (label.Length == 0 || label.Length > 63) return false;
            if (label[0] == '-' || label[^1] == '-') return false;
        }
        return true;
    }

    internal static bool IsPublicAddress(IPAddress address)
    {
        if (address is null) return false;
        if (address.AddressFamily == AddressFamily.InterNetworkV6 && address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            byte[] b = address.GetAddressBytes();
            if (b.Length != 4) return false;
            if (b[0] == 0 || b[0] == 10 || b[0] == 127) return false;
            if (b[0] == 100 && (b[1] & 0xC0) == 64) return false;
            if (b[0] == 169 && b[1] == 254) return false;
            if (b[0] == 172 && (b[1] & 0xF0) == 16) return false;
            if (b[0] == 192 && b[1] == 0 && (b[2] == 0 || b[2] == 2)) return false;
            if (b[0] == 192 && b[1] == 88 && b[2] == 99) return false;
            if (b[0] == 192 && b[1] == 168) return false;
            if (b[0] == 198 && (b[1] & 0xFE) == 18) return false;
            if (b[0] == 198 && b[1] == 51 && b[2] == 100) return false;
            if (b[0] == 203 && b[1] == 0 && b[2] == 113) return false;
            if (b[0] >= 224) return false;
            return true;
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            byte[] b = address.GetAddressBytes();
            if (b.Length != 16) return false;
            bool zeroPrefix = true;
            for (int i = 0; i < 15; i++)
            {
                if (b[i] != 0)
                {
                    zeroPrefix = false;
                    break;
                }
            }
            if (zeroPrefix && (b[15] == 0 || b[15] == 1)) return false;
            if ((b[0] & 0xFE) == 0xFC) return false;
            if (b[0] == 0xFE && (b[1] & 0xC0) == 0x80) return false;
            if (b[0] == 0xFE && (b[1] & 0xC0) == 0xC0) return false;
            if (b[0] == 0xFF) return false;
            if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0D && b[3] == 0xB8) return false;
            if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x00 && b[3] == 0x00) return false;
            if (b[0] == 0x20 && b[1] == 0x02) return false;
            if (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xFF && b[3] == 0x9B) return false;
            bool zero12 = true;
            for (int i = 0; i < 12; i++)
            {
                if (b[i] != 0)
                {
                    zero12 = false;
                    break;
                }
            }
            if (zero12) return IsPublicAddress(new IPAddress(b.AsSpan(12, 4)));
            return true;
        }
        return false;
    }

    internal static bool TryValidateLoopbackUrl(string? raw, out Uri uri)
    {
        uri = null!;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string value = raw.Trim();
        if (value.Length > 2048) return false;
        foreach (char c in value)
        {
            if (c <= 0x20 || c == 0x7f) return false;
        }
        if (!Uri.TryCreate(value, UriKind.Absolute, out Uri? parsed) || parsed is null) return false;
        if (!string.Equals(parsed.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.Equals(parsed.Host, "127.0.0.1", StringComparison.Ordinal)) return false;
        if (parsed.UserInfo.Length != 0 || parsed.Port <= 0 || parsed.Port > 65535) return false;
        if (parsed.Query.Length != 0 || parsed.Fragment.Length != 0) return false;
        if (parsed.AbsolutePath.Length <= 1) return false;
        uri = parsed;
        return true;
    }

    internal static bool IsAcceptableMp4ContentType(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return true;
        string type = NormalizeMediaType(raw);
        if (type.Length == 0) return true;
        return type is "video/mp4" or "video/x-m4v" or "application/mp4" or "application/octet-stream"
            or "binary/octet-stream" or "application/x-download" or "application/download"
            or "application/force-download";
    }

    internal static bool IsAcceptableTorrentContentType(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return true;
        string type = NormalizeMediaType(raw);
        if (type.Length == 0) return true;
        if (type is "application/octet-stream" or "binary/octet-stream") return true;
        if (type.StartsWith("video/", StringComparison.Ordinal) && !type.Contains("mpegurl", StringComparison.Ordinal))
            return true;
        return false;
    }

    private static string NormalizeMediaType(string raw)
    {
        string type = raw.Trim().ToLowerInvariant();
        int semicolon = type.IndexOf(';');
        if (semicolon >= 0) type = type[..semicolon];
        return type.Trim();
    }

    /// <summary>Сколько начальных байт нужно накопить до проверки сигнатуры формата.</summary>
    internal static int HeaderBytesFor(string extension)
    {
        switch (extension)
        {
            case ".ts":
                return TsPacketSize * TransportPacketsSampled;
            case ".m2ts":
                return M2tsPacketSize * TransportPacketsSampled;
            default:
                return DefaultHeaderBytes;
        }
    }

    internal static bool HasVideoSignature(string extension, ReadOnlySpan<byte> header, long totalLength)
    {
        switch (extension)
        {
            case ".mp4":
            case ".m4v":
                return HasMp4Signature(header, totalLength);
            case ".mov":
                return HasMp4Signature(header, totalLength) || HasQuickTimeSignature(header, totalLength);
            case ".mkv":
            case ".webm":
                return header.Length >= 4 && header[0] == 0x1A && header[1] == 0x45 &&
                       header[2] == 0xDF && header[3] == 0xA3;
            case ".avi":
                return header.Length >= 12 &&
                       header[..4].SequenceEqual("RIFF"u8) &&
                       header.Slice(8, 4).SequenceEqual("AVI "u8);
            case ".ts":
                return HasTsSignature(header, totalLength);
            case ".m2ts":
                return HasM2tsSignature(header, totalLength);
            case ".mpg":
            case ".mpeg":
                return HasMpegSignature(header);
            default:
                return false;
        }
    }

    private static bool HasTsSignature(ReadOnlySpan<byte> header, long totalLength)
    {
        if (totalLength < TsPacketSize * TransportPacketsNeeded || totalLength % TsPacketSize != 0) return false;
        if (header.Length < TsPacketSize * TransportPacketsNeeded) return false;
        int packets = 0;
        for (int offset = 0; offset < header.Length; offset += TsPacketSize)
        {
            if (header[offset] != 0x47) return false;
            packets++;
        }
        return packets >= TransportPacketsNeeded;
    }

    private static bool HasM2tsSignature(ReadOnlySpan<byte> header, long totalLength)
    {
        if (totalLength < M2tsPacketSize * TransportPacketsNeeded || totalLength % M2tsPacketSize != 0) return false;
        if (header.Length < M2tsPacketSize * TransportPacketsNeeded) return false;
        int packets = 0;
        for (int offset = 4; offset < header.Length; offset += M2tsPacketSize)
        {
            if (header[offset] != 0x47) return false;
            packets++;
        }
        return packets >= TransportPacketsNeeded;
    }

    private static bool HasMpegSignature(ReadOnlySpan<byte> header)
    {
        if (header.Length < MpegMinimumHeaderBytes) return false;
        if (header[0] != 0x00 || header[1] != 0x00 || header[2] != 0x01) return false;
        return header[3] is 0xBA or 0xB3;
    }

    private static bool HasMp4Signature(ReadOnlySpan<byte> header, long totalLength)
    {
        if (header.Length < 12) return false;
        uint size = BinaryPrimitives.ReadUInt32BigEndian(header[..4]);
        bool ftyp = header[4] == (byte)'f' && header[5] == (byte)'t' && header[6] == (byte)'y' && header[7] == (byte)'p';
        bool styp = header[4] == (byte)'s' && header[5] == (byte)'t' && header[6] == (byte)'y' && header[7] == (byte)'p';
        if (!ftyp && !styp) return false;
        if (size == 1)
        {
            if (header.Length < 16) return false;
            ulong big = BinaryPrimitives.ReadUInt64BigEndian(header.Slice(8, 8));
            if (big < 16 || big > 1024UL * 1024) return false;
            if (totalLength > 0 && big > (ulong)totalLength) return false;
            return true;
        }
        if (size < 12 || size > 1024u * 1024u) return false;
        if (totalLength > 0 && size > (ulong)totalLength) return false;
        return true;
    }

    private static bool HasQuickTimeSignature(ReadOnlySpan<byte> header, long totalLength)
    {
        if (header.Length < 12) return false;
        uint size = BinaryPrimitives.ReadUInt32BigEndian(header[..4]);
        string type = Encoding.ASCII.GetString(header.Slice(4, 4));
        if (type is not ("moov" or "mdat" or "wide" or "free" or "skip" or "pnot")) return false;
        if (size < 8 || size > 1024u * 1024u) return false;
        if (totalLength > 0 && size > (ulong)totalLength) return false;
        return true;
    }

    /// <summary>Пропускает только короткие текст ошибок torrent-сервиса без ссылок, путей и секретов.</summary>
    internal static string SafeTorrentError(string? message)
    {
        const string fallback = "Не удалось открыть раздачу";
        if (string.IsNullOrWhiteSpace(message)) return fallback;
        string text = message.Trim();
        if (text.Length > 220) return fallback;
        foreach (char c in text)
        {
            if (char.IsControl(c)) return fallback;
        }
        string lower = text.ToLowerInvariant();
        string[] forbidden = { "://", "http", "magnet:", "localhost", "127.0.0.1", "\\", "/", "=", "?", "&", "#", "@", "secret", "token" };
        foreach (string bad in forbidden)
        {
            if (lower.Contains(bad, StringComparison.Ordinal)) return fallback;
        }
        return text;
    }

    internal static string HashForDedupe(string value)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(value ?? string.Empty));
        return Convert.ToHexString(hash);
    }
}
