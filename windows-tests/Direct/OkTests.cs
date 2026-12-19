using System.IO;
using Vesper;

internal static class OkTests
{
    internal static void CheckUrls(Action<bool, string> check)
    {
        const string FileUrl = "https://vd12.okcdn.ru/?id=123&expires=1999999999&sig=fixture";
        check(!DownloadSources.TryValidateOnlineUrl(FileUrl.Replace("vd12.", "x."), out _, out _, out _)
            && !DownloadSources.TryValidateOnlineUrl(FileUrl.Replace(".ru/", ".ru.invalid/"), out _, out _, out _)
            && !DownloadSources.TryValidateOnlineUrl("https://vd12.okcdn.ru/?id=5", out _, out _, out _),
            "no generic extensionless downloads");
    }

    internal static async Task CheckDownloadAsync(Uri uri, string folder, Action<bool, string> check)
    {
        folder = Directory.CreateDirectory(Path.Combine(folder, "direct-download")).FullName;
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        long bytes = 0;
        try
        {
            await DownloadTransfer.DirectAsync(uri, folder, "direct-test", DownloadHttp.CreatePublicHandler(),
                (n, _) => { bytes = n; if (n >= 128 * 1024) cancel.Cancel(); }, cancel.Token);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        check(bytes >= 128 * 1024 && !Directory.EnumerateFiles(folder).Any(), "Real direct transfer and cancellation cleanup");
    }
}
