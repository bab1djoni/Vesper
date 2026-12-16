using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace Vesper.DesktopSmoke;

internal static class Program
{
    private static int _finished;

    [STAThread]
    private static int Main(string[] args)
    {
        try { Console.OutputEncoding = new UTF8Encoding(false); } catch { }

        SmokeOptions options;
        try
        {
            options = SmokeOptions.Parse(args);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("Argument error: " + ex.Message);
            Console.Error.WriteLine(SmokeOptions.Usage);
            return 2;
        }

        if (options.ShowHelp)
        {
            Console.WriteLine(SmokeOptions.Usage);
            return 0;
        }

        Directory.CreateDirectory(options.OutputDir);
        Log.Open(Path.Combine(options.OutputDir, "smoke.log"));

        var watchdog = new Thread(() => Watchdog(options))
        {
            IsBackground = true,
            Name = "vesper-smoke-watchdog",
        };
        watchdog.Start();

        int exitCode = 1;
        try
        {
            using var runner = new SmokeRunner(options);
            exitCode = runner.Run();
        }
        catch (Exception ex)
        {
            Log.Line("FATAL " + ex);
            exitCode = 1;
        }
        finally
        {
            Interlocked.Exchange(ref _finished, 1);
            Log.Line("EXIT " + exitCode);
            Log.Close();
        }

        // Background threads owned by Vesper/LibVLC may still be alive; hard-exit so the smoke test never hangs.
        Environment.Exit(exitCode);
        return exitCode;
    }

    private static void Watchdog(SmokeOptions options)
    {
        Thread.Sleep(options.GlobalTimeoutSec * 1000);
        if (Volatile.Read(ref _finished) != 0)
            return;

        try
        {
            Console.Error.WriteLine($"FATAL watchdog timeout after {options.GlobalTimeoutSec}s");
            Console.Error.Flush();
        }
        catch
        {
            // ignored
        }

        try
        {
            File.AppendAllText(
                Path.Combine(options.OutputDir, "smoke.log"),
                $"[watchdog] FATAL timeout after {options.GlobalTimeoutSec}s{Environment.NewLine}",
                new UTF8Encoding(false));
        }
        catch
        {
            // ignored
        }

        Environment.Exit(124);
    }
}

internal sealed class SmokeOptions
{
    public string OutputDir { get; private set; } =
        Path.Combine(Path.GetTempPath(), "opencode", "vesper-desktop-smoke");

    public int GlobalTimeoutSec { get; private set; } = 120;
    public int LoadWaitMs { get; private set; } = 12000;
    public int PlayerTimeoutMs { get; private set; } = 25000;
    public bool SkipWindow { get; private set; }
    public bool SkipPlayer { get; private set; }
    public bool Strict { get; private set; }
    public bool KeepData { get; private set; }
    public bool ShowHelp { get; private set; }
    public bool VariantMedia { get; private set; }
    public bool VariantMediaLive { get; private set; }

    public const string Usage = """
        DesktopSmoke - in-process WPF smoke test for Vesper (windows/Vesper.csproj)

        Usage (from repository root):
          ..\tools\dotnet-win8\dotnet.exe run --project windows-tests\Desktop\DesktopSmoke.csproj -c Release -p:Platform=x64 -- [options]
          ..\tools\dotnet-win8\dotnet.exe windows-tests\Desktop\bin\Release\net8.0-windows\win-x64\DesktopSmoke.exe [options]

        Options:
          --out <dir>              Output folder for PNG/logs (default: %TEMP%\opencode\vesper-desktop-smoke)
          --timeout <sec>          Hard watchdog for the whole process (default: 120)
          --load-wait <ms>         Max wait for MainWindow loading overlay to disappear (default: 12000)
          --player-timeout <ms>    Max wait for loopback synthetic playback/progress (default: 25000)
          --skip-window            Do not instantiate/render MainWindow
          --skip-player            Do not instantiate/play PlayerWindow
          --strict                 Treat WPF binding/markup trace warnings as failures
          --keep-data              Keep the isolated temporary VESPER_DATA_DIR
          --variant-media          Opt-in deterministic non-default online variant check:
                                   real MainWindow rows, loopback HTTP Range native playback,
                                   test-only fake HTTPS transport for actual DownloadManager
          --variant-media-live     Opt-in live non-default online variant check through the real
                                   production player and download backend against the MDN CC0
                                   flower.mp4 URL; saves only inside the isolated temporary dir
          --help                   Show this help
        """;

    public static SmokeOptions Parse(string[] args)
    {
        var o = new SmokeOptions();
        bool timeoutSpecified = false;
        for (int i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            string Next(string name)
            {
                if (i + 1 >= args.Length) throw new ArgumentException(name + " requires a value");
                return args[++i];
            }

            switch (arg)
            {
                case "--help":
                case "-h":
                case "/?":
                    o.ShowHelp = true;
                    break;
                case "--out":
                    o.OutputDir = Path.GetFullPath(Next(arg));
                    break;
                case "--timeout":
                    timeoutSpecified = true;
                    o.GlobalTimeoutSec = Math.Max(5, int.Parse(Next(arg), CultureInfo.InvariantCulture));
                    break;
                case "--load-wait":
                    o.LoadWaitMs = Math.Max(0, int.Parse(Next(arg), CultureInfo.InvariantCulture));
                    break;
                case "--player-timeout":
                    o.PlayerTimeoutMs = Math.Max(1000, int.Parse(Next(arg), CultureInfo.InvariantCulture));
                    break;
                case "--skip-window":
                    o.SkipWindow = true;
                    break;
                case "--skip-player":
                    o.SkipPlayer = true;
                    break;
                case "--strict":
                    o.Strict = true;
                    break;
                case "--keep-data":
                    o.KeepData = true;
                    break;
                case "--variant-media":
                    o.VariantMedia = true;
                    break;
                case "--variant-media-live":
                    o.VariantMediaLive = true;
                    break;
                default:
                    throw new ArgumentException("unknown argument: " + arg);
            }
        }

        if (o.VariantMediaLive && !timeoutSpecified)
            o.GlobalTimeoutSec = Math.Max(o.GlobalTimeoutSec, 240);
        return o;
    }
}
