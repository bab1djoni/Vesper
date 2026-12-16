using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using Vesper;

internal static class DirectWindowTest
{
    internal static Task<IReadOnlyList<StreamOption>> LoadRowsAsync(Film film)
    {
        var done = new TaskCompletionSource<IReadOnlyList<StreamOption>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var app = new Vesper.App();
                app.InitializeComponent();
                app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                var window = new MainWindow
                {
                    WindowStartupLocation = WindowStartupLocation.Manual, Top = -32000, Left = -32000,
                    ShowInTaskbar = false, ShowActivated = false
                };
                app.Dispatcher.InvokeAsync(async () =>
                {
                    try
                    {
                        typeof(MainWindow).GetMethod("OpenDetailForFilm", BindingFlags.NonPublic | BindingFlags.Instance)!
                            .Invoke(window, new object?[] { film, null });
                        var button = (Button)window.FindName("QualityVoiceButton");
                        for (int i = 0; i < 40 && (!button.IsVisible || !button.IsEnabled); i++) await Task.Delay(50);
                        if (!button.IsVisible || !button.IsEnabled)
                        {
                            var parts = new List<string>();
                            for (DependencyObject? p = button; p != null; p = System.Windows.Media.VisualTreeHelper.GetParent(p))
                                if (p is FrameworkElement e && e.Name != "") parts.Add($"{e.Name}={e.Visibility}/{e.IsEnabled}");
                            throw new Exception("Unavailable quality button " + string.Join(" ", parts));
                        }
                        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        var list = (ItemsControl)window.FindName("OnlineOptionsList");
                        for (int i = 0; i < 220 && list.Items.Count == 0; i++) await Task.Delay(100);
                        var rows = list.Items.Cast<OnlineOptionRow>().Select(r => r.Option).ToArray();
                        if (!list.IsVisible || rows.Length == 0) throw new Exception("Empty quality list");
                        done.TrySetResult(rows);
                    }
                    catch (Exception e) { done.TrySetException(e); }
                    finally
                    {
                        window.Close();
                        app.Shutdown();
                    }
                }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                window.Show();
                System.Windows.Threading.Dispatcher.Run();
            }
            catch (Exception e) { done.TrySetException(e); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task.WaitAsync(TimeSpan.FromSeconds(35));
    }
}
