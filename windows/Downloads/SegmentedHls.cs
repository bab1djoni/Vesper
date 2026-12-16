using System.Globalization;

namespace Vesper;

internal sealed class SegmentedUnsupportedException : IOException
{
    internal SegmentedUnsupportedException(string message) : base(message) { }
}

internal sealed class SegmentedHlsSegment
{
    internal Uri Url { get; }
    internal double Duration { get; }

    internal SegmentedHlsSegment(Uri url, double duration)
    {
        Url = url;
        Duration = duration;
    }
}

internal sealed class SegmentedHlsVariant
{
    internal Uri Url { get; }
    internal long Bandwidth { get; }
    internal int Width { get; }
    internal int Height { get; }
    internal int Index { get; }
    internal bool Muxed { get; }
    internal bool CodecsCompatible { get; }

    internal SegmentedHlsVariant(Uri url, long bandwidth, int width, int height, int index, bool muxed,
        bool codecsCompatible)
    {
        Url = url;
        Bandwidth = bandwidth;
        Width = width;
        Height = height;
        Index = index;
        Muxed = muxed;
        CodecsCompatible = codecsCompatible;
    }

    internal long PixelCount => (long)Width * Height;
}

internal sealed class SegmentedHlsMaster
{
    internal List<SegmentedHlsVariant> Variants { get; } = new();

    internal List<SegmentedHlsVariant> CompatibleMuxed()
    {
        return Variants
            .Where(v => v.Muxed && v.CodecsCompatible)
            .OrderByDescending(v => v.PixelCount)
            .ThenByDescending(v => v.Bandwidth)
            .ThenBy(v => v.Index)
            .ToList();
    }
}

internal sealed class SegmentedHlsMedia
{
    internal bool IsFragmentedMp4 { get; set; }
    internal Uri? MapUri { get; set; }
    internal List<SegmentedHlsSegment> Segments { get; } = new();
    internal double Duration { get; set; }
}

internal sealed class SegmentedHlsPlaylist
{
    internal bool IsMaster { get; init; }
    internal SegmentedHlsMaster? Master { get; init; }
    internal SegmentedHlsMedia? Media { get; init; }
}

internal static class SegmentedHlsParser
{
    private const int MaxLineLength = 4096;
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    internal static SegmentedHlsPlaylist Parse(string text, Uri playlistUri)
    {
        List<string> lines = SplitLines(text);
        bool master = false;
        for (int i = 1; i < lines.Count; i++)
        {
            if (IsTag(lines[i], "#EXT-X-STREAM-INF")) { master = true; break; }
        }
        if (master)
            return new SegmentedHlsPlaylist { IsMaster = true, Master = ParseMaster(lines, playlistUri) };
        return new SegmentedHlsPlaylist { IsMaster = false, Media = ParseMedia(lines, playlistUri) };
    }

    private static List<string> SplitLines(string text)
    {
        if (string.IsNullOrEmpty(text)) throw new IOException("HLS playlist is empty");
        if (text.Length > 0 && text[0] == '\uFEFF') text = text[1..];
        List<string> lines = new();
        int start = 0;
        for (int i = 0; i <= text.Length; i++)
        {
            if (i != text.Length && text[i] != '\n') continue;
            int end = i;
            if (end > start && text[end - 1] == '\r') end--;
            string raw = text.Substring(start, end - start);
            if (raw.Length > MaxLineLength) throw new IOException("HLS playlist line is too long");
            foreach (char c in raw)
            {
                if (c == '\0' || (c < 0x20 && c != '\t') || c == 0x7F)
                    throw new IOException("HLS playlist contains control characters");
            }
            string line = raw.Trim();
            if (line.Length > 0) lines.Add(line);
            start = i + 1;
        }
        if (lines.Count == 0 || lines[0] != "#EXTM3U") throw new IOException("Not an HLS playlist");
        return lines;
    }

    private static bool IsTag(string line, string tag)
    {
        if (!line.StartsWith(tag, StringComparison.Ordinal)) return false;
        return line.Length == tag.Length || line[tag.Length] == ':';
    }

    private static string TagPayload(string line, string tag)
    {
        if (line.Length == tag.Length) return string.Empty;
        if (line.Length < tag.Length || line[tag.Length] != ':') throw new IOException("Malformed HLS tag");
        return line[(tag.Length + 1)..];
    }

    private static string TagName(string line)
    {
        int colon = line.IndexOf(':');
        return colon < 0 ? line : line[..colon];
    }

    private static SegmentedHlsMaster ParseMaster(List<string> lines, Uri playlistUri)
    {
        SegmentedHlsMaster master = new();
        bool pending = false;
        Dictionary<string, string>? pendingAttributes = null;
        for (int li = 1; li < lines.Count; li++)
        {
            string line = lines[li];
            if (line.StartsWith("#", StringComparison.Ordinal))
            {
                if (pending) throw new IOException("Malformed HLS master playlist: missing variant URI");
                if (IsTag(line, "#EXT-X-STREAM-INF"))
                {
                    pendingAttributes = ParseAttributeList(TagPayload(line, "#EXT-X-STREAM-INF"));
                    pending = true;
                    continue;
                }
                if (IsTag(line, "#EXT-X-MEDIA"))
                {
                    ParseAttributeList(TagPayload(line, "#EXT-X-MEDIA"));
                    continue;
                }
                if (IsTag(line, "#EXT-X-I-FRAME-STREAM-INF"))
                {
                    ParseAttributeList(TagPayload(line, "#EXT-X-I-FRAME-STREAM-INF"));
                    continue;
                }
                if (IsTag(line, "#EXT-X-SESSION-DATA"))
                {
                    ParseAttributeList(TagPayload(line, "#EXT-X-SESSION-DATA"));
                    continue;
                }
                if (IsTag(line, "#EXT-X-SESSION-KEY") || IsTag(line, "#EXT-X-KEY"))
                {
                    Dictionary<string, string> key = ParseAttributeList(TagPayload(line, TagName(line)));
                    CheckKey(key);
                    continue;
                }
                if (IsTag(line, "#EXT-X-VERSION"))
                {
                    ParsePositiveInt(TagPayload(line, "#EXT-X-VERSION"), "version");
                    continue;
                }
                if (line == "#EXT-X-INDEPENDENT-SEGMENTS") continue;
                if (IsTag(line, "#EXT-X-START"))
                {
                    ParseAttributeList(TagPayload(line, "#EXT-X-START"));
                    continue;
                }
                if (line.StartsWith("#EXT-X-", StringComparison.Ordinal))
                {
                    string tag = TagName(line);
                    if (tag is "#EXT-X-DEFINE" or "#EXT-X-CONTENT-STEERING")
                        throw new SegmentedUnsupportedException("Unsupported HLS master playlist feature");
                    throw new SegmentedUnsupportedException("Unsupported HLS tag in master playlist");
                }
                continue;
            }

            if (!pending || pendingAttributes == null)
                throw new IOException("Malformed HLS master playlist: unexpected URI");
            pending = false;
            Dictionary<string, string> attrs = pendingAttributes;
            pendingAttributes = null;
            if (master.Variants.Count >= SegmentedVideo.MaxVariants)
                throw new IOException("HLS master playlist has too many variants");

            Uri variantUri = SegmentedUrl.ResolveReference(playlistUri, line);
            if (!attrs.TryGetValue("BANDWIDTH", out string? bandwidthText) || string.IsNullOrWhiteSpace(bandwidthText))
                throw new IOException("Malformed HLS master playlist: missing bandwidth");
            if (!long.TryParse(bandwidthText.Trim(), NumberStyles.None, Invariant, out long bandwidth) || bandwidth <= 0)
                throw new IOException("Malformed HLS master playlist: invalid bandwidth");

            int width = 0, height = 0;
            if (attrs.TryGetValue("RESOLUTION", out string? resolution) && !string.IsNullOrWhiteSpace(resolution))
            {
                string[] parts = resolution.Trim().Split('x', 'X');
                if (parts.Length != 2 || !int.TryParse(parts[0], NumberStyles.None, Invariant, out width) ||
                    !int.TryParse(parts[1], NumberStyles.None, Invariant, out height) ||
                    width <= 0 || height <= 0 || width > 32768 || height > 32768)
                    throw new IOException("Malformed HLS master playlist: invalid resolution");
            }

            string codecs = attrs.TryGetValue("CODECS", out string? codecValue) ? codecValue : string.Empty;
            bool muxed = IsMuxed(attrs);
            bool compatible = CodecsCompatible(codecs);
            master.Variants.Add(new SegmentedHlsVariant(variantUri, bandwidth, width, height,
                master.Variants.Count, muxed, compatible));
        }
        if (pending) throw new IOException("Malformed HLS master playlist: missing variant URI");
        if (master.Variants.Count == 0) throw new IOException("HLS master playlist has no variants");
        return master;
    }

    private static bool IsMuxed(Dictionary<string, string> attrs)
    {
        foreach (string name in new[] { "AUDIO", "VIDEO", "SUBTITLES", "CLOSED-CAPTIONS" })
        {
            if (!attrs.TryGetValue(name, out string? value)) continue;
            string trimmed = value.Trim();
            if (trimmed.Length == 0 || string.Equals(trimmed, "NONE", StringComparison.OrdinalIgnoreCase)) continue;
            return false;
        }
        return true;
    }

    private static bool CodecsCompatible(string codecs)
    {
        if (string.IsNullOrWhiteSpace(codecs)) return true;
        bool hasVideo = false;
        foreach (string raw in codecs.Split(','))
        {
            string token = raw.Trim().ToLowerInvariant();
            if (token.Length == 0) return false;
            if (token is "avc1" or "avc3" or "hvc1" or "hev1" ||
                token.StartsWith("avc1.", StringComparison.Ordinal) ||
                token.StartsWith("avc3.", StringComparison.Ordinal) ||
                token.StartsWith("hvc1.", StringComparison.Ordinal) ||
                token.StartsWith("hev1.", StringComparison.Ordinal))
            {
                hasVideo = true;
                continue;
            }
            if (token.StartsWith("mp4a.40.", StringComparison.Ordinal))
            {
                string suffix = token[8..];
                if (suffix.Length == 0) return false;
                bool digits = true;
                foreach (char c in suffix) if (c < '0' || c > '9') { digits = false; break; }
                if (!digits) return false;
                continue;
            }
            return false;
        }
        return hasVideo;
    }

    private static SegmentedHlsMedia ParseMedia(List<string> lines, Uri playlistUri)
    {
        SegmentedHlsMedia media = new();
        bool endList = false;
        bool targetSeen = false;
        bool mapSeen = false;
        Uri? mapUri = null;
        double? pendingDuration = null;

        for (int li = 1; li < lines.Count; li++)
        {
            string line = lines[li];

            if (IsTag(line, "#EXTINF"))
            {
                if (pendingDuration.HasValue) throw new IOException("Malformed HLS playlist: repeated duration");
                string payload = TagPayload(line, "#EXTINF");
                int comma = payload.IndexOf(',');
                string number = (comma >= 0 ? payload[..comma] : payload).Trim();
                if (!double.TryParse(number, NumberStyles.Float, Invariant, out double duration) ||
                    !double.IsFinite(duration) || duration <= 0 || duration > 86400 * 7)
                    throw new IOException("Malformed HLS playlist: invalid segment duration");
                pendingDuration = duration;
                continue;
            }

            if (line.StartsWith("#", StringComparison.Ordinal))
            {
                if (IsTag(line, "#EXT-X-TARGETDURATION"))
                {
                    string payload = TagPayload(line, "#EXT-X-TARGETDURATION");
                    if (!long.TryParse(payload.Trim(), NumberStyles.None, Invariant, out long target) || target <= 0)
                        throw new IOException("Malformed HLS playlist: invalid target duration");
                    targetSeen = true;
                    continue;
                }
                if (IsTag(line, "#EXT-X-MEDIA-SEQUENCE"))
                {
                    string payload = TagPayload(line, "#EXT-X-MEDIA-SEQUENCE");
                    if (!long.TryParse(payload.Trim(), NumberStyles.None, Invariant, out long seq) || seq < 0)
                        throw new IOException("Malformed HLS playlist: invalid media sequence");
                    continue;
                }
                if (IsTag(line, "#EXT-X-PLAYLIST-TYPE"))
                {
                    string payload = TagPayload(line, "#EXT-X-PLAYLIST-TYPE").Trim();
                    if (payload == "VOD") continue;
                    if (payload == "EVENT")
                        throw new SegmentedUnsupportedException("Live or event HLS playlists are not supported");
                    throw new IOException("Malformed HLS playlist: invalid playlist type");
                }
                if (line == "#EXT-X-ENDLIST")
                {
                    endList = true;
                    continue;
                }
                if (IsTag(line, "#EXT-X-KEY") || IsTag(line, "#EXT-X-SESSION-KEY"))
                {
                    CheckKey(ParseAttributeList(TagPayload(line, TagName(line))));
                    continue;
                }
                if (IsTag(line, "#EXT-X-MAP"))
                {
                    if (media.Segments.Count > 0)
                        throw new SegmentedUnsupportedException("Multiple or late HLS maps are not supported");
                    Dictionary<string, string> attrs = ParseAttributeList(TagPayload(line, "#EXT-X-MAP"));
                    if (attrs.ContainsKey("BYTERANGE") && !string.IsNullOrEmpty(attrs["BYTERANGE"]))
                        throw new SegmentedUnsupportedException("Byte-range HLS is not supported");
                    if (!attrs.TryGetValue("URI", out string? uriText) || string.IsNullOrWhiteSpace(uriText))
                        throw new IOException("Malformed HLS playlist: map without URI");
                    Uri resolved = SegmentedUrl.ResolveReference(playlistUri, uriText);
                    if (mapSeen && mapUri != resolved)
                        throw new SegmentedUnsupportedException("Multiple HLS maps are not supported");
                    mapSeen = true;
                    mapUri = resolved;
                    continue;
                }
                if (IsTag(line, "#EXT-X-BYTERANGE"))
                    throw new SegmentedUnsupportedException("Byte-range HLS is not supported");
                if (IsTag(line, "#EXT-X-GAP"))
                    throw new IOException("HLS playlist contains a segment gap");
                if (IsTag(line, "#EXT-X-I-FRAMES-ONLY"))
                    throw new SegmentedUnsupportedException("I-frame-only HLS playlists are not supported");
                if (IsTag(line, "#EXT-X-PART") || IsTag(line, "#EXT-X-PART-INF") ||
                    IsTag(line, "#EXT-X-PRELOAD-HINT") || IsTag(line, "#EXT-X-RENDITION-REPORT") ||
                    IsTag(line, "#EXT-X-SKIP") || IsTag(line, "#EXT-X-SERVER-CONTROL"))
                    throw new SegmentedUnsupportedException("Low-latency or delta HLS playlists are not supported");
                if (IsTag(line, "#EXT-X-DEFINE"))
                    throw new SegmentedUnsupportedException("HLS variable substitution is not supported");
                if (IsTag(line, "#EXT-X-STREAM-INF") || IsTag(line, "#EXT-X-MEDIA"))
                    throw new SegmentedUnsupportedException("Nested master playlists are not supported");

                string tag = TagName(line);
                if (tag is "#EXT-X-VERSION")
                {
                    ParsePositiveInt(TagPayload(line, "#EXT-X-VERSION"), "version");
                    continue;
                }
                if (tag is "#EXT-X-DISCONTINUITY" or "#EXT-X-DISCONTINUITY-SEQUENCE" or
                    "#EXT-X-PROGRAM-DATE-TIME" or "#EXT-X-DATERANGE" or "#EXT-X-BITRATE" or
                    "#EXT-X-ALLOW-CACHE" or "#EXT-X-INDEPENDENT-SEGMENTS" or "#EXT-X-START" or
                    "#EXT-X-SESSION-DATA")
                    continue;
                if (line.StartsWith("#EXT-X-", StringComparison.Ordinal))
                    throw new SegmentedUnsupportedException("Unsupported HLS tag");
                if (line.StartsWith("#EXT", StringComparison.Ordinal))
                    throw new IOException("Malformed HLS playlist");
                continue;
            }

            if (!pendingDuration.HasValue)
                throw new IOException("Malformed HLS playlist: segment without duration");
            if (media.Segments.Count >= SegmentedVideo.MaxSegments)
                throw new IOException("HLS playlist has too many segments");
            Uri segmentUri = SegmentedUrl.ResolveReference(playlistUri, line);
            media.Segments.Add(new SegmentedHlsSegment(segmentUri, pendingDuration.Value));
            media.Duration += pendingDuration.Value;
            pendingDuration = null;
        }

        if (pendingDuration.HasValue) throw new IOException("Malformed HLS playlist: missing segment URI after duration");
        if (!targetSeen) throw new IOException("Malformed HLS playlist: missing target duration");
        if (!endList) throw new SegmentedUnsupportedException("Live HLS playlists are not supported");
        if (media.Segments.Count == 0) throw new IOException("HLS playlist has no segments");
        if (!double.IsFinite(media.Duration)) throw new IOException("Malformed HLS playlist: invalid total duration");

        media.IsFragmentedMp4 = mapUri != null;
        media.MapUri = mapUri;
        return media;
    }

    private static void CheckKey(Dictionary<string, string> attrs)
    {
        if (!attrs.TryGetValue("METHOD", out string? method) || string.IsNullOrWhiteSpace(method))
            throw new IOException("Malformed HLS playlist: key without method");
        if (!string.Equals(method.Trim(), "NONE", StringComparison.Ordinal))
            throw new SegmentedUnsupportedException("Encrypted HLS is not supported");
    }

    private static int ParsePositiveInt(string text, string name)
    {
        if (!int.TryParse(text.Trim(), NumberStyles.None, Invariant, out int value) || value <= 0)
            throw new IOException("Malformed HLS playlist: invalid " + name);
        return value;
    }

    internal static Dictionary<string, string> ParseAttributeList(string input)
    {
        Dictionary<string, string> result = new(StringComparer.Ordinal);
        int i = 0;
        int n = input.Length;
        while (i < n)
        {
            while (i < n && (input[i] == ' ' || input[i] == '\t')) i++;
            if (i >= n) break;
            int nameStart = i;
            while (i < n && input[i] != '=' && input[i] != ',') i++;
            if (i >= n || input[i] != '=') throw new IOException("Malformed HLS attribute list");
            string name = input[nameStart..i].Trim();
            if (name.Length == 0) throw new IOException("Malformed HLS attribute list");
            foreach (char c in name)
            {
                if (!(char.IsAsciiLetterUpper(c) || char.IsAsciiDigit(c) || c == '-' || c == '_'))
                    throw new IOException("Malformed HLS attribute list");
            }
            i++;
            while (i < n && (input[i] == ' ' || input[i] == '\t')) i++;
            string value;
            if (i < n && input[i] == '"')
            {
                i++;
                int valueStart = i;
                while (i < n && input[i] != '"') i++;
                if (i >= n) throw new IOException("Malformed HLS attribute list");
                value = input[valueStart..i];
                i++;
                while (i < n && (input[i] == ' ' || input[i] == '\t')) i++;
                if (i < n && input[i] != ',') throw new IOException("Malformed HLS attribute list");
            }
            else
            {
                int valueStart = i;
                while (i < n && input[i] != ',') i++;
                value = input[valueStart..i].Trim();
            }
            if (result.ContainsKey(name)) throw new IOException("Malformed HLS attribute list");
            result[name] = value;
            if (i < n)
            {
                if (input[i] != ',') throw new IOException("Malformed HLS attribute list");
                i++;
            }
        }
        return result;
    }
}
