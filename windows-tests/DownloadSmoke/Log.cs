using System.IO;
using System.Text;

namespace Vesper.DownloadSmoke;

internal static class Log
{
    private static readonly object Gate = new();
    private static string? _path;

    public static void Open(string path)
    {
        _path = path;
        try { File.WriteAllText(path, ""); } catch { }
    }

    public static void Line(string message)
    {
        string line = $"[{DateTime.Now:HH:mm:ss.fff}] {message}";
        lock (Gate)
        {
            try { Console.WriteLine(line); } catch { }
            if (_path is null) return;
            try { File.AppendAllText(_path, line + Environment.NewLine, new UTF8Encoding(false)); } catch { }
        }
    }

    public static void Close()
    {
        lock (Gate) _path = null;
    }
}
