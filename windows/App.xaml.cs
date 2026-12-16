using System.IO;
using System.Text;
using System.Windows;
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

        var window = new MainWindow();
        MainWindow = window;
        window.Show();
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
