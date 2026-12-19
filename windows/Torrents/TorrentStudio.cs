namespace Vesper;

internal static class TorrentStudio
{
    public static string Key(string label) =>
        PlaybackCore.Call(new { op = "selection.studio", label }).GetProperty("key").GetString()!;

    public static string Display(string label) =>
        PlaybackCore.Call(new { op = "selection.studio", label }).GetProperty("display").GetString()!;
}
