using System.Text.Json;

namespace Vesper;

internal sealed class SegmentedUnsupportedException(string message) : IOException(message);

internal sealed record SegmentedHlsSegment(Uri Url, double Duration);
internal sealed record SegmentedHlsMedia(Uri? MapUri, List<SegmentedHlsSegment> Segments)
{
    internal bool IsFragmentedMp4 => MapUri != null;
}

internal sealed record SegmentedHlsPlaylist(List<Uri>? Master, SegmentedHlsMedia? Media)
{
    internal bool IsMaster => Master != null;
}

internal static class SegmentedHlsParser
{
    internal static SegmentedHlsPlaylist Parse(string text, Uri playlistUri, int preferredHeight = 0)
    {
        var result = PlaybackCore.Call(new { op = "downloads.manifest", text, height = preferredHeight });
        if (result.TryGetProperty("error", out var error))
        {
            string reason = error.GetString() ?? "Malformed HLS playlist";
            if (result.GetProperty("unsupported").GetBoolean()) throw new SegmentedUnsupportedException(reason);
            throw new IOException(reason);
        }

        // Keep URL validation on the same side as HTTP redirects and DNS checks.
        var urls = result.GetProperty("urls").EnumerateArray()
            .Select(v => SegmentedUrl.ResolveReference(playlistUri, v.GetString()!)).ToArray();
        var order = result.GetProperty("order");
        if (order.ValueKind == JsonValueKind.Array)
            return new(order.EnumerateArray().Select(i => urls[i.GetInt32()]).ToList(), null);

        var map = result.GetProperty("init").GetString();
        var durations = result.GetProperty("durations");
        if (durations.GetArrayLength() != urls.Length) throw new IOException("Malformed HLS playlist");
        var segments = urls.Select((url, i) => new SegmentedHlsSegment(url, durations[i].GetDouble())).ToList();
        return new(null, new(map == null ? null : SegmentedUrl.ResolveReference(playlistUri, map), segments));
    }
}
