using System.Globalization;
using System.IO;
using System.Text;

namespace Vesper.DownloadSmoke;

internal static class Program
{
    private static int _finished;

    [STAThread]
    private static int Main(string[] args)
    {
        try { Console.OutputEncoding = new UTF8Encoding(false); } catch { }

        string outputDir = Path.Combine(Path.GetTempPath(), "opencode", "vesper-download-smoke");
        int timeoutSeconds = 120;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--out":
                    if (i + 1 >= args.Length) return 2;
                    outputDir = Path.GetFullPath(args[++i]);
                    break;
                case "--timeout":
                    if (i + 1 >= args.Length) return 2;
                    timeoutSeconds = Math.Max(10, int.Parse(args[++i], CultureInfo.InvariantCulture));
                    break;
                case "--help":
                case "-h":
                case "/?":
                    Console.WriteLine("DownloadSmoke [-out <dir>] [-timeout <sec>]");
                    Console.WriteLine("Isolated WPF integration smoke test for Vesper DownloadManager (windows-tests/DownloadSmoke).");
                    return 0;
                default:
                    Console.Error.WriteLine("Unknown argument: " + args[i]);
                    return 2;
            }
        }

        Directory.CreateDirectory(outputDir);
        Log.Open(Path.Combine(outputDir, "download-smoke.log"));

        var watchdog = new Thread(() => Watchdog(outputDir, timeoutSeconds))
        {
            IsBackground = true,
            Name = "vesper-download-smoke-watchdog",
        };
        watchdog.Start();

        int exitCode = 1;
        DownloadSmokeRunner? runner = null;
        try
        {
            runner = new DownloadSmokeRunner();
            exitCode = runner.Run();
        }
        catch (Exception ex)
        {
            Log.Line("FATAL " + ex);
            exitCode = 1;
        }
        finally
        {
            try { runner?.Dispose(); } catch (Exception ex) { Log.Line("dispose warning: " + ex.Message); }
            Interlocked.Exchange(ref _finished, 1);
            Log.Line("EXIT " + exitCode);
            Log.Close();
        }

        // WPF/HTTP/process background threads must not keep the smoke test alive.
        Environment.Exit(exitCode);
        return exitCode;
    }

    private static void Watchdog(string outputDir, int timeoutSeconds)
    {
        Thread.Sleep(timeoutSeconds * 1000);
        if (Volatile.Read(ref _finished) != 0) return;
        try { Console.Error.WriteLine($"FATAL watchdog timeout after {timeoutSeconds}s"); } catch { }
        try
        {
            File.AppendAllText(Path.Combine(outputDir, "download-smoke.log"),
                $"[watchdog] FATAL timeout after {timeoutSeconds}s{Environment.NewLine}", new UTF8Encoding(false));
        }
        catch { }
        Environment.Exit(124);
    }
}
