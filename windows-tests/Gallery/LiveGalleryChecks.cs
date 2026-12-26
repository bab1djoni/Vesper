using System.Net;
using System.Net.Http;
using System.Windows.Media.Imaging;
using Vesper;

namespace GalleryTests;

internal static class LiveGalleryChecks
{
    private const long MaxImageBytes = 14L * 1024 * 1024;
    private static readonly HttpClient Images = CreateClient();

    private static HttpClient CreateClient()
    {
        SocketsHttpHandler handler = new()
        {
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 8,
            UseCookies = false,
            ConnectTimeout = TimeSpan.FromSeconds(10)
        };
        HttpClient client = new(handler) { Timeout = TimeSpan.FromSeconds(25) };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Vesper/2.5.10 Windows");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "image/*,*/*;q=0.5");
        return client;
    }

    internal static async Task<int> RunAsync()
    {
        int failures = 0;

        async Task Check(string name, Func<Task> test)
        {
            try
            {
                await test();
                Console.WriteLine("PASS " + name);
            }
            catch (Exception ex)
            {
                failures++;
                Console.WriteLine("FAIL " + name + ": " + ex);
            }
        }

        void Assert(bool condition, string message)
        {
            if (!condition) throw new Exception(message);
        }

        async Task VerifyImagesAsync(IReadOnlyList<string> urls, string label)
        {
            int[] decoded = { 0 };
            using SemaphoreSlim gate = new(4, 4);
            List<Task> tasks = new(urls.Count);
            foreach (string url in urls) tasks.Add(Work(url));
            await Task.WhenAll(tasks).ConfigureAwait(false);
            Console.WriteLine("  " + label + ": decoded " + decoded[0] + "/" + urls.Count + " images");

            async Task Work(string url)
            {
                await gate.WaitAsync().ConfigureAwait(false);
                try
                {
                    Assert(url.StartsWith("https://", StringComparison.Ordinal) && url.Length <= 400,
                        "bad url " + url);
                    using HttpResponseMessage response = await Images
                        .GetAsync(url, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
                    Assert((int)response.StatusCode == 200, "HTTP " + (int)response.StatusCode + " for " + url);
                    if (response.Content.Headers.ContentLength is long length)
                        Assert(length > 200 && length <= MaxImageBytes, "size " + length + " for " + url);
                    byte[] bytes = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                    Assert(bytes.Length > 200 && bytes.Length <= MaxImageBytes, "bytes " + bytes.Length + " for " + url);
                    bool jpeg = bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF;
                    bool png = bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 0x50 &&
                               bytes[2] == 0x4E && bytes[3] == 0x47 && bytes[4] == 0x0D && bytes[5] == 0x0A &&
                               bytes[6] == 0x1A && bytes[7] == 0x0A;
                    Assert(jpeg || png, "no JPEG/PNG signature for " + url);

                    int width = 0;
                    int height = 0;
                    using (MemoryStream stream = new(bytes, writable: false))
                    {
                        BitmapImage bitmap = new();
                        bitmap.BeginInit();
                        bitmap.CacheOption = BitmapCacheOption.OnLoad;
                        bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                        bitmap.StreamSource = stream;
                        bitmap.EndInit();
                        bitmap.Freeze();
                        width = bitmap.PixelWidth;
                        height = bitmap.PixelHeight;
                    }
                    Assert(width >= 640 && height >= 360, "decoded " + width + "x" + height + " for " + url);

                    using (MemoryStream stream = new(bytes, writable: false))
                    {
                        BitmapImage bitmap = new();
                        bitmap.BeginInit();
                        bitmap.CacheOption = BitmapCacheOption.OnLoad;
                        bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                        bitmap.StreamSource = stream;
                        bitmap.DecodePixelWidth = 480;
                        bitmap.EndInit();
                        bitmap.Freeze();
                        Assert(bitmap.PixelWidth > 0 && bitmap.PixelHeight > 0, "decode width failed for " + url);
                    }
                    Interlocked.Increment(ref decoded[0]);
                }
                finally
                {
                    gate.Release();
                }
            }
        }

        await Check("live zona film: Гарри Поттер и Принц-полукровка", async () =>
        {
            Film film = new(
                "zona/movies/garri-potter-i-prints-polukrovka",
                "Гарри Поттер и Принц-полукровка",
                "Harry Potter and the Half-Blood Prince",
                2009, false, false,
                "https://img4.zonapic.com/images/film_240/89/89515.jpg",
                "https://img2.zonapic.com/images/backdrop_1280/83/83927.jpg",
                "", 7.9);
            IReadOnlyList<string> urls = await GalleryService.LoadAsync(film, CancellationToken.None);
            Console.WriteLine("  Harry Potter frames=" + urls.Count);
            Assert(urls.Count is >= 4 and <= 12, "Harry Potter frame count " + urls.Count);
            Assert(urls.All(url => url.StartsWith("https://img-vibio.imgzona.video/2790/2790709/frame", StringComparison.Ordinal)),
                "Harry Potter frame host: " + string.Join(",", urls));
            Assert(!urls.Contains(film.Poster) && !urls.Contains(film.Backdrop), "poster/backdrop repeated");
            await VerifyImagesAsync(urls, "Harry Potter").ConfigureAwait(false);
        });

        await Check("live zona series: Гангстерленд", async () =>
        {
            Film film = new(
                "zona/tvseries/gangsterlend",
                "Гангстерленд", "MobLand", 2025, true, false,
                "https://img1.zonapic.com/images/film_240/5512/5512084.jpg",
                "https://img-vibio.imgzona.video/3096/3096150/frame00002.jpg",
                "", 8.3, 10);
            IReadOnlyList<string> urls = await GalleryService.LoadAsync(film, CancellationToken.None);
            Console.WriteLine("  Gangsterland images=" + urls.Count);
            Assert(urls.Count is >= 6 and <= 12, "Gangsterland count " + urls.Count);
            Assert(urls.All(url => url.StartsWith("https://", StringComparison.Ordinal)), "non-https url");
            Assert(urls.Any(url => url.StartsWith("https://img-vibio.imgzona.video/3096/3096150/frame", StringComparison.Ordinal)),
                "Gangsterland frames missing");
            Assert(urls.Any(url => url.StartsWith("https://img1.zonapic.com/3096/", StringComparison.Ordinal) &&
                                   url.EndsWith("/bigthumb0.jpg", StringComparison.Ordinal)),
                "Gangsterland episode previews missing");
            Assert(!urls.Contains(film.Backdrop) && !urls.Contains(film.Poster), "backdrop/poster repeated");
            Assert(urls.Distinct(StringComparer.Ordinal).Count() == urls.Count, "duplicate urls");
            await VerifyImagesAsync(urls, "Gangsterland").ConfigureAwait(false);
        });

        await Check("live aniliberty anime: Тетрадь дружбы Нацумэ 7", async () =>
        {
            Film film = new(
                "anime-lib-9827",
                "Тетрадь дружбы Нацумэ 7", "Natsume Yuujinchou Shichi", 2024, true, true,
                "https://api.anilibria.app/storage/releases/posters/9827/WERGSytmErjvzwrkago9ZI8lzN2b2oFb.jpg",
                "https://api.anilibria.app/storage/releases/episodes/previews/9827/12/EaVYzwgdzbxrfdrV.jpg",
                "", 8.0, 12, 7, 0, 9827);
            IReadOnlyList<string> urls = await GalleryService.LoadAsync(film, CancellationToken.None);
            Console.WriteLine("  AniLiberty previews=" + urls.Count);
            Assert(urls.Count is >= 6 and <= 12, "AniLiberty count " + urls.Count);
            Assert(urls.All(url => url.StartsWith("https://api.anilibria.app/storage/releases/episodes/previews/9827/", StringComparison.Ordinal)),
                "AniLiberty preview host: " + string.Join(",", urls));
            Assert(!urls.Contains(film.Backdrop), "AniLiberty backdrop preview repeated");
            await VerifyImagesAsync(urls, "AniLiberty").ConfigureAwait(false);
        });

        await Check("live shikimori-only anime: Тетрадь смерти", async () =>
        {
            Film film = new(
                "anime-1535",
                "Тетрадь смерти", "Death Note", 2006, true, true,
                "https://shikimori.io/system/animes/original/1535.jpg", "", "", 8.6, 37, 1, 1535, 0);
            IReadOnlyList<string> urls = await GalleryService.LoadAsync(film, CancellationToken.None);
            Console.WriteLine("  Shikimori screenshots=" + urls.Count);
            Assert(urls.Count is >= 6 and <= 12, "Shikimori count " + urls.Count);
            Assert(urls.All(url => url.StartsWith("https://shikimori.io/system/screenshots/original/", StringComparison.Ordinal)),
                "Shikimori host: " + string.Join(",", urls));
            Assert(!urls.Contains(film.Poster), "Shikimori poster repeated");
            await VerifyImagesAsync(urls, "Shikimori").ConfigureAwait(false);
        });

        return failures;
    }
}
