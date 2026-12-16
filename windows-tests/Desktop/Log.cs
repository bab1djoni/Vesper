using System.IO;
using System.Text;

namespace Vesper.DesktopSmoke;

internal static class Log
{
    private static readonly object Gate = new();
    private static StreamWriter? _writer;

    public static void Open(string path)
    {
        lock (Gate)
        {
            _writer?.Dispose();
            var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
            _writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
        }
    }

    public static void Line(string message)
    {
        lock (Gate)
        {
            try { Console.WriteLine(message); } catch { }
            try
            {
                _writer?.WriteLine("[" + DateTime.Now.ToString("HH:mm:ss.fff") + "] " + message);
            }
            catch
            {
                // logging must never break the smoke test
            }
        }
    }

    public static void Close()
    {
        lock (Gate)
        {
            try { _writer?.Flush(); } catch { }
            try { _writer?.Dispose(); } catch { }
            _writer = null;
        }
    }
}
