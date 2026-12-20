using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace Vesper;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

        LoadFonts();
        StateStore.EnsureLoaded();
        AppTheme.Apply(StateStore.Theme);

        var window = new MainWindow();
        MainWindow = window;
        if (e.Args.Contains("--trace-session", StringComparer.Ordinal))
            TraceSession(window);
        window.Show();
    }

    // Opt-in diagnostic run. Record window lifetime without media titles or URLs.
    private void TraceSession(MainWindow window)
    {
        static void Record(string action)
        {
            try
            {
                var path = Path.Combine(StateStore.DataDirectory, "session.log");
                Directory.CreateDirectory(StateStore.DataDirectory);
                File.AppendAllText(path, $"{DateTimeOffset.Now:O} pid={Environment.ProcessId} {action}\n");
            }
            catch (Exception) { /* Diagnostics must never interrupt window teardown. */ }
        }

        Record("start");
        window.AnimeProbeFailed += Record;
        window.SourceInitialized += (_, _) =>
        {
            if (PresentationSource.FromVisual(window) is HwndSource source)
                source.AddHook(ObserveMessage);
        };
        window.DetailOverlay.IsVisibleChanged += (_, e) => Record($"details visible={e.NewValue}");
        window.DetailPlayerSlot.IsVisibleChanged += (_, e) => Record($"player visible={e.NewValue}");
        window.CatalogGrid.IsVisibleChanged += (_, e) => Record($"catalog visible={e.NewValue}");
        window.StateChanged += (_, _) => Record($"window state={window.WindowState}");
        window.Closing += (_, e) => Record($"closing canceled={e.Cancel}");
        window.Closed += (_, _) => Record("closed");
        SessionEnding += (_, e) => Record($"session ending reason={e.ReasonSessionEnding}");
        DispatcherUnhandledException += (_, e) => Record($"dispatcher error={e.Exception.GetType().Name}");
        Exit += (_, e) => Record($"application exit={e.ApplicationExitCode}");

        static IntPtr ObserveMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            const int WM_CLOSE = 0x0010;
            if (message == WM_CLOSE)
                Record("WM_CLOSE");
            if (message == PlayerNative.WM_SYSCOMMAND && ((long)wParam & 0xFFF0) == PlayerNative.SC_CLOSE)
                Record("SC_CLOSE");
            return IntPtr.Zero;
        }
    }

    private void LoadFonts()
    {
        var directory = AppContext.BaseDirectory;
        if (!directory.EndsWith(Path.DirectorySeparatorChar))
            directory += Path.DirectorySeparatorChar;

        var onest = ResolveFont(directory, "Onest", "Onest.ttf", "OnestFont");
        if (onest is not null)
            Resources["OnestFont"] = onest;

        var unbounded = ResolveFont(directory, "Unbounded", "Unbounded.ttf", "UnboundedFont");
        if (unbounded is not null)
            Resources["UnboundedFont"] = unbounded;
    }

    private static FontFamily? ResolveFont(string directory, string familyName, string fileName, string fallbackKey)
    {
        try
        {
            var path = Path.Combine(directory, fileName);
            if (!File.Exists(path))
                return null;

            var baseUri = new Uri(directory, UriKind.Absolute);
            var candidate = new FontFamily(baseUri, "./#" + familyName);
            foreach (var typeface in candidate.GetTypefaces())
            {
                if (typeface.TryGetGlyphTypeface(out _))
                    return candidate;
            }

            // Запасной способ для переменных шрифтов: ищем семейство по имени файла.
            foreach (var family in Fonts.GetFontFamilies(baseUri, "./" + fileName))
            {
                if (family.Source.Contains(familyName, StringComparison.OrdinalIgnoreCase))
                    return family;
            }
        }
        catch (Exception ex)
        {
            // Если шрифт не загрузился, WPF использует системный запасной шрифт.
            WriteLog("fonts:" + fallbackKey, ex);
        }
        return null;
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        WriteLog("ui", e.Exception);
        e.Handled = true;
        try
        {
            MessageBox.Show(
                "Произошла непредвиденная ошибка. Попробуйте повторить действие.\n\n" + e.Exception.Message,
                "Vesper",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        catch
        {
            // Окно сообщения не должно само приводить к падению.
        }
    }

    private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
            WriteLog("domain", ex);
    }

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        WriteLog("task", e.Exception);
        e.SetObserved();
    }

    private static void WriteLog(string category, Exception ex)
    {
        try
        {
            Directory.CreateDirectory(StateStore.DataDirectory);
            var path = Path.Combine(StateStore.DataDirectory, "vesper.log");
            var builder = new StringBuilder();
            builder.Append('[').Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")).Append("] ")
                .Append(category).Append(": ").AppendLine(ex.ToString());
            File.AppendAllText(path, builder.ToString(), Encoding.UTF8);
        }
        catch
        {
            // Журнал — вспомогательный механизм.
        }
    }
}
