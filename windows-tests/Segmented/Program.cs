using System.Diagnostics;
using System.Net;
using System.Text;

namespace Vesper.SegmentedTests;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        string root = Path.Combine(Path.GetTempPath(), "vesper-segmented-tests-" + Guid.NewGuid().ToString("N"));
        string scratchRoot = Path.Combine(Path.GetTempPath(), "Vesper", "Segmented");
        Directory.CreateDirectory(root);

        List<(string Name, Func<TestContext, Task> Body)> tests = BuildTests();
        if (args.Length > 0)
            tests = tests.Where(t => args.Any(a => t.Name.Contains(a, StringComparison.OrdinalIgnoreCase))).ToList();
        int passed = 0;
        int failed = 0;
        int total = 0;
        foreach ((string name, Func<TestContext, Task> body) in tests)
        {
            total++;
            string caseDir = Path.Combine(root, total.ToString("D3"));
            Directory.CreateDirectory(caseDir);
            HashSet<string> scratchBefore = SnapshotDirectories(scratchRoot);
            Stopwatch watch = Stopwatch.StartNew();
            using TestContext ctx = new(caseDir);
            try
            {
                await body(ctx).ConfigureAwait(false);
                HashSet<string> scratchAfter = SnapshotDirectories(scratchRoot);
                string[] leaked = scratchAfter.Except(scratchBefore).ToArray();
                if (leaked.Length > 0) throw new Exception("Scratch directory leaked: " + string.Join(", ", leaked));
                passed++;
                Console.WriteLine($"PASS {name} ({watch.ElapsedMilliseconds} ms)");
            }
            catch (Exception ex)
            {
                failed++;
                Console.WriteLine($"FAIL {name} ({watch.ElapsedMilliseconds} ms): {ex.GetType().Name}: {ex.Message}");
                if (ex.StackTrace != null)
                {
                    string[] frames = ex.StackTrace.Split('\n', StringSplitOptions.RemoveEmptyEntries);
                    foreach (string frame in frames.Take(4)) Console.WriteLine("  " + frame.Trim());
                }
            }
        }
        try { Directory.Delete(root, true); } catch (Exception) { }
        Console.WriteLine($"{passed}/{total} passed, {failed} failed");
        return failed == 0 ? 0 : 1;
    }

    private static HashSet<string> SnapshotDirectories(string root)
    {
        HashSet<string> result = new(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!Directory.Exists(root)) return result;
            foreach (string dir in Directory.GetDirectories(root)) result.Add(dir);
        }
        catch (Exception) { }
        return result;
    }

    private static List<(string Name, Func<TestContext, Task> Body)> BuildTests()
    {
        return new List<(string, Func<TestContext, Task>)>
        {
            ("rejects low free space before the first playlist fetch", TestLowDiskSpace),
            ("fMP4 master picks highest compatible muxed variant, resolves relative URLs, assembles MP4, reports bytes", TestFmp4Master),
            ("master selects exact requested height and rejects unavailable quality", TestMasterQualitySelection),
            ("MPEG-TS playlist remuxes through LibVLC to real MP4 and reports bytes", TestTsRemux),
            ("master falls back to next compatible variant and tolerates null progress", TestMasterFallback),
            ("safe HTTPS redirects are followed for playlists and media", TestSafeRedirects),
            ("unsafe and invalid redirects are rejected without fetching targets", TestUnsafeRedirects),
            ("rejects non-HTTPS, unsafe URL shapes and local/private destinations", TestUnsafeDestinations),
            ("rejects unsafe segment or variant destinations before fetching media", TestUnsafeMediaDestinations),
            ("rejects encrypted HLS playlists and encrypted MP4 init", TestEncryption),
            ("rejects live, event, low-latency and delta playlists", TestLiveAndLowLatency),
            ("rejects unsupported HLS tags, formats and master layouts", TestUnsupportedFeatures),
            ("bounds playlists by size, segment count and variant count", TestBounds),
            ("rejects missing segment HTTP errors and removes partial files", TestMissingSegments),
            ("rejects truncated playlist, segment body and declared-length mismatches", TestTruncated),
            ("rejects malformed and unsupported MPEG-TS segments", TestMalformedTs),
            ("rejects malformed, truncated, out-of-sequence and unsupported-codec fMP4", TestInvalidFmp4),
            ("cancels before start and during downloads, cleaning owned partial files", TestCancellation),
            ("validates destination paths and never clobbers an existing file", TestDestinations),
            ("rejects malformed playlist syntax and invalid UTF-8", TestMalformedPlaylists),
            ("HTTP failures and unexpected responses fail cleanly with no stdout URL leak", TestHttpFailuresAndOutput)
        };
    }

    // ---------- 1. fMP4 master ----------
    private static async Task TestLowDiskSpace(TestContext ctx)
    {
        string temp = ctx.NextTempPath();
        try
        {
            DownloadSpace.FreeOverride = _ => 1024;
            await ExpectIoAsync(() => SegmentedVideo.SaveAsync(new Uri("https://media.example/vod/master.m3u8"),
                temp, ctx.ProgressReporter, CancellationToken.None), "full disk", "Недостаточно места");
            Check.True(!ctx.Net.Requests.Any(), "no network on full disk");
            Check.FileAbsent(temp, "no partial output on full disk");
        }
        finally { DownloadSpace.FreeOverride = null; }
    }

    private static async Task TestFmp4Master(TestContext ctx)
    {
        const string masterUrl = "https://media.example/vod/master.m3u8";
        const string playlistUrl = "https://media.example/vod/1080-high/playlist.m3u8";
        string master =
            "#EXTM3U\n" +
            "#EXT-X-VERSION:7\n" +
            "#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID=\"aud\",NAME=\"Main\",DEFAULT=YES,URI=\"audio.m3u8\"\n" +
            "#EXT-X-STREAM-INF:BANDWIDTH=9000000,RESOLUTION=3840x2160,CODECS=\"avc1.640033,mp4a.40.2\",AUDIO=\"aud\"\n" +
            "4k/index.m3u8\n" +
            "#EXT-X-STREAM-INF:BANDWIDTH=6000000,RESOLUTION=1920x1080,CODECS=\"avc1.640028,mp4a.40.2\"\n" +
            "1080/playlist.m3u8\n" +
            "#EXT-X-STREAM-INF:BANDWIDTH=8000000,RESOLUTION=1920x1080,CODECS=\"avc1.640028,mp4a.40.2\"\n" +
            "1080-high/playlist.m3u8\n" +
            "#EXT-X-STREAM-INF:BANDWIDTH=12000000,RESOLUTION=3840x2160,CODECS=\"av01.0.12M.08,mp4a.40.2\"\n" +
            "4k-av1/playlist.m3u8\n" +
            "#EXT-X-STREAM-INF:BANDWIDTH=7000000,RESOLUTION=1280x720,CODECS=\"avc1.64001f,mp4a.40.2\"\n" +
            "720/playlist.m3u8\n";
        string media =
            "#EXTM3U\n" +
            "#EXT-X-VERSION:7\n" +
            "#EXT-X-TARGETDURATION:1\n" +
            "#EXT-X-PLAYLIST-TYPE:VOD\n" +
            "#EXT-X-MEDIA-SEQUENCE:0\n" +
            "#EXT-X-MAP:URI=\"../init/init.mp4\"\n" +
            "#EXTINF:1.000000,\n" +
            "../frags/seg0.m4s?x=1\n" +
            "#EXTINF:1.000000,\n" +
            "../frags/seg1.m4s?x=2\n" +
            "#EXT-X-ENDLIST\n";
        ctx.Net.MapText(masterUrl, master);
        ctx.Net.MapText(playlistUrl, media);
        ctx.Net.MapBytes("https://media.example/vod/init/init.mp4", Fixtures.Init);
        ctx.Net.MapBytes("https://media.example/vod/frags/seg0.m4s?x=1", Fixtures.Seg0M4s);
        ctx.Net.MapBytes("https://media.example/vod/frags/seg1.m4s?x=2", Fixtures.Seg1M4s);
        foreach (string skipped in new[]
                 {
                     "https://media.example/vod/4k/index.m3u8",
                     "https://media.example/vod/1080/playlist.m3u8",
                     "https://media.example/vod/4k-av1/playlist.m3u8",
                     "https://media.example/vod/720/playlist.m3u8"
                 })
            ctx.Net.MapStatus(skipped, 500);

        string temp = ctx.NextTempPath();
        await SegmentedVideo.SaveAsync(new Uri(masterUrl), temp, ctx.ProgressReporter, CancellationToken.None);

        byte[] expected = Concat(Fixtures.Init, Fixtures.Seg0M4s, Fixtures.Seg1M4s);
        Check.BytesEqual(expected, File.ReadAllBytes(temp), "assembled MP4 bytes");
        Check.SequenceEqual(new[]
        {
            masterUrl,
            playlistUrl,
            "https://media.example/vod/init/init.mp4",
            "https://media.example/vod/frags/seg0.m4s?x=1",
            "https://media.example/vod/frags/seg1.m4s?x=2"
        }, ctx.Net.Requests, "request order (only compatible muxed variant fetched)");
        Check.True(ctx.Net.RequestHeaders.All(h => h.TryGetValue("User-Agent", out string? ua) && ua.Contains("Vesper", StringComparison.Ordinal)),
            "User-Agent header");
        Check.True(ctx.Net.RequestHeaders.All(h => h.TryGetValue("Accept-Encoding", out string? ae) && ae == "identity"),
            "Accept-Encoding identity");
        Check.True(ctx.Progress.Count > 0, "progress reported");
        Check.True(IsStrictlyIncreasing(ctx.Progress), "progress is monotonic");
        Check.Equal((long)expected.Length, ctx.Progress[^1], "final progress equals downloaded media bytes");
    }

    // ---------- 2. requested master quality ----------
    private static async Task TestMasterQualitySelection(TestContext ctx)
    {
        const string masterUrl = "https://media.example/q/master.m3u8";
        const string highUrl = "https://media.example/q/1080/playlist.m3u8";
        const string lowUrl = "https://media.example/q/720/playlist.m3u8";
        ctx.Net.MapText(masterUrl,
            "#EXTM3U\n" +
            "#EXT-X-STREAM-INF:BANDWIDTH=5000000,RESOLUTION=1920x1080,CODECS=\"avc1.640028,mp4a.40.2\"\n" +
            "1080/playlist.m3u8\n" +
            "#EXT-X-STREAM-INF:BANDWIDTH=2500000,RESOLUTION=1280x720,CODECS=\"avc1.64001f,mp4a.40.2\"\n" +
            "720/playlist.m3u8\n");
        ctx.Net.MapText(highUrl,
            "#EXTM3U\n#EXT-X-VERSION:7\n#EXT-X-TARGETDURATION:1\n#EXT-X-MAP:URI=\"init.mp4\"\n" +
            "#EXTINF:1,\nseg0.m4s\n#EXTINF:1,\nseg1.m4s\n#EXT-X-ENDLIST\n");
        ctx.Net.MapText(lowUrl,
            "#EXTM3U\n#EXT-X-VERSION:7\n#EXT-X-TARGETDURATION:1\n#EXT-X-MAP:URI=\"init.mp4\"\n" +
            "#EXTINF:1,\nseg0.m4s\n#EXT-X-ENDLIST\n");
        ctx.Net.MapBytes("https://media.example/q/1080/init.mp4", Fixtures.Init);
        ctx.Net.MapBytes("https://media.example/q/1080/seg0.m4s", Fixtures.Seg0M4s);
        ctx.Net.MapBytes("https://media.example/q/1080/seg1.m4s", Fixtures.Seg1M4s);
        ctx.Net.MapBytes("https://media.example/q/720/init.mp4", Fixtures.Init);
        ctx.Net.MapBytes("https://media.example/q/720/seg0.m4s", Fixtures.Seg0M4s);

        string temp = ctx.NextTempPath();
        await SegmentedVideo.SaveAsync(new Uri(masterUrl), temp, ctx.ProgressReporter, CancellationToken.None, 720);
        Check.BytesEqual(Concat(Fixtures.Init, Fixtures.Seg0M4s), File.ReadAllBytes(temp), "requested 720p output");
        Check.SequenceEqual(new[]
        {
            masterUrl, lowUrl,
            "https://media.example/q/720/init.mp4",
            "https://media.example/q/720/seg0.m4s"
        }, ctx.Net.Requests, "requested 720p fetches only 720p variant");

        ctx.Net.ClearRequests();
        string missingTemp = ctx.NextTempPath();
        await ExpectIoAsync(() => SegmentedVideo.SaveAsync(new Uri(masterUrl), missingTemp,
            ctx.ProgressReporter, CancellationToken.None, 1440), "unavailable requested quality", "quality");
        Check.FileAbsent(missingTemp, "no output when requested quality is unavailable");
        Check.SequenceEqual(new[] { masterUrl }, ctx.Net.Requests,
            "unavailable requested quality fetches no variant");

        ctx.Net.ClearRequests();
        string autoTemp = ctx.NextTempPath();
        await SegmentedVideo.SaveAsync(new Uri(masterUrl), autoTemp, ctx.ProgressReporter, CancellationToken.None);
        Check.BytesEqual(Concat(Fixtures.Init, Fixtures.Seg0M4s, Fixtures.Seg1M4s), File.ReadAllBytes(autoTemp),
            "auto highest compatible output");
        Check.SequenceEqual(new[]
        {
            masterUrl, highUrl,
            "https://media.example/q/1080/init.mp4",
            "https://media.example/q/1080/seg0.m4s",
            "https://media.example/q/1080/seg1.m4s"
        }, ctx.Net.Requests, "no requested height keeps auto highest compatible");
    }

    // ---------- 3. MPEG-TS remux ----------
    private static async Task TestTsRemux(TestContext ctx)
    {
        const string playlistUrl = "https://cdn.example/show/ep1/index.m3u8?token=abc";
        string media =
            "#EXTM3U\n" +
            "#EXT-X-VERSION:3\n" +
            "#EXT-X-TARGETDURATION:2\n" +
            "#EXT-X-PLAYLIST-TYPE:VOD\n" +
            "#EXT-X-MEDIA-SEQUENCE:0\n" +
            "#EXTINF:1.0,\n" +
            "seg0.ts\n" +
            "#EXTINF:1.0,\n" +
            "seg1.ts\n" +
            "#EXT-X-ENDLIST\n";
        ctx.Net.MapText(playlistUrl, media);
        ctx.Net.MapBytes("https://cdn.example/show/ep1/seg0.ts", Fixtures.Ts0);
        ctx.Net.MapBytes("https://cdn.example/show/ep1/seg1.ts", Fixtures.Ts1);

        string temp = ctx.NextTempPath();
        await SegmentedVideo.SaveAsync(new Uri(playlistUrl), temp, ctx.ProgressReporter, CancellationToken.None);

        byte[] output = File.ReadAllBytes(temp);
        Check.True(output.Length > 2000, "MP4 output is non-trivial");
        Check.Equal("ftyp", Encoding.ASCII.GetString(output, 4, 4), "output starts with ftyp");
        Check.True(ContainsAscii(output, "moov"), "output has moov");
        Check.True(ContainsAscii(output, "mdat"), "output has mdat");
        Check.True(ContainsAscii(output, "avc1"), "output retains H.264 sample entry");
        Check.True(ContainsAscii(output, "mp4a"), "output retains AAC sample entry");
        Check.SequenceEqual(new[]
        {
            playlistUrl,
            "https://cdn.example/show/ep1/seg0.ts",
            "https://cdn.example/show/ep1/seg1.ts"
        }, ctx.Net.Requests, "requests derive segments from playlist path");
        Check.True(IsStrictlyIncreasing(ctx.Progress), "progress is monotonic");
        Check.Equal((long)(Fixtures.Ts0.Length + Fixtures.Ts1.Length), ctx.Progress[^1],
            "final progress equals downloaded TS bytes");

        (int trackCount, bool hasVideo, bool hasAudio, long duration) = await VlcProbe.InspectAsync(temp);
        Check.True(trackCount >= 2, "probe sees at least two tracks");
        Check.True(hasVideo, "probe sees video track");
        Check.True(hasAudio, "probe sees audio track");
        Check.True(duration > 0, "probe sees positive duration");
    }

    // ---------- 3. master fallback ----------
    private static async Task TestMasterFallback(TestContext ctx)
    {
        const string masterUrl = "https://media.example/fb/master.m3u8";
        const string highUrl = "https://media.example/fb/enc/1080.m3u8";
        const string lowUrl = "https://media.example/fb/clear/720.m3u8";
        ctx.Net.MapText(masterUrl,
            "#EXTM3U\n" +
            "#EXT-X-STREAM-INF:BANDWIDTH=5000000,RESOLUTION=1920x1080,CODECS=\"avc1.640028,mp4a.40.2\"\n" +
            "enc/1080.m3u8\n" +
            "#EXT-X-STREAM-INF:BANDWIDTH=2500000,RESOLUTION=1280x720,CODECS=\"avc1.64001f,mp4a.40.2\"\n" +
            "clear/720.m3u8\n");
        ctx.Net.MapText(highUrl,
            "#EXTM3U\n" +
            "#EXT-X-VERSION:7\n" +
            "#EXT-X-TARGETDURATION:1\n" +
            "#EXT-X-KEY:METHOD=AES-128,URI=\"key.bin\"\n" +
            "#EXT-X-MAP:URI=\"init.mp4\"\n" +
            "#EXTINF:1,\nseg0.m4s\n#EXT-X-ENDLIST\n");
        ctx.Net.MapText(lowUrl,
            "#EXTM3U\n" +
            "#EXT-X-VERSION:7\n" +
            "#EXT-X-TARGETDURATION:1\n" +
            "#EXT-X-MAP:URI=\"init.mp4\"\n" +
            "#EXTINF:1,\nseg0.m4s\n" +
            "#EXTINF:1,\nseg1.m4s\n" +
            "#EXT-X-ENDLIST\n");
        ctx.Net.MapBytes("https://media.example/fb/clear/init.mp4", Fixtures.Init);
        ctx.Net.MapBytes("https://media.example/fb/clear/seg0.m4s", Fixtures.Seg0M4s);
        ctx.Net.MapBytes("https://media.example/fb/clear/seg1.m4s", Fixtures.Seg1M4s);
        ctx.Net.MapBytes("https://media.example/fb/enc/key.bin", new byte[] { 1, 2, 3 });

        string temp = ctx.NextTempPath();
        await SegmentedVideo.SaveAsync(new Uri(masterUrl), temp, null, CancellationToken.None);
        byte[] expected = Concat(Fixtures.Init, Fixtures.Seg0M4s, Fixtures.Seg1M4s);
        Check.BytesEqual(expected, File.ReadAllBytes(temp), "fallback output");
        Check.SequenceEqual(new[]
        {
            masterUrl, highUrl, lowUrl,
            "https://media.example/fb/clear/init.mp4",
            "https://media.example/fb/clear/seg0.m4s",
            "https://media.example/fb/clear/seg1.m4s"
        }, ctx.Net.Requests, "fallback request order");
        Check.True(!ctx.Net.Requests.Contains("https://media.example/fb/enc/key.bin", StringComparer.Ordinal),
            "encryption key was not requested");
    }

    // ---------- 4. safe redirects ----------
    private static async Task TestSafeRedirects(TestContext ctx)
    {
        const string sourceUrl = "https://cdn.example/redir/a.m3u8";
        const string finalUrl = "https://cdn.example/final/b.m3u8";
        ctx.Net.MapRedirect(sourceUrl, 302, "/final/b.m3u8");
        ctx.Net.MapText(finalUrl,
            "#EXTM3U\n" +
            "#EXT-X-VERSION:7\n" +
            "#EXT-X-TARGETDURATION:1\n" +
            "#EXT-X-MAP:URI=\"init.mp4\"\n" +
            "#EXTINF:1,\nseg0.m4s\n" +
            "#EXTINF:1,\nseg1.m4s\n" +
            "#EXT-X-ENDLIST\n");
        ctx.Net.MapRedirect("https://cdn.example/final/init.mp4", 301, "https://other.example/cdn/init.mp4");
        ctx.Net.MapBytes("https://other.example/cdn/init.mp4", Fixtures.Init);
        ctx.Net.MapBytes("https://cdn.example/final/seg0.m4s", Fixtures.Seg0M4s);
        ctx.Net.MapRedirect("https://cdn.example/final/seg1.m4s", 307, "https://other.example/cdn/seg1.m4s");
        ctx.Net.MapBytes("https://other.example/cdn/seg1.m4s", Fixtures.Seg1M4s);

        string temp = ctx.NextTempPath();
        await SegmentedVideo.SaveAsync(new Uri(sourceUrl), temp, ctx.ProgressReporter, CancellationToken.None);
        byte[] expected = Concat(Fixtures.Init, Fixtures.Seg0M4s, Fixtures.Seg1M4s);
        Check.BytesEqual(expected, File.ReadAllBytes(temp), "redirected assembly");
        Check.SequenceEqual(new[]
        {
            sourceUrl, finalUrl,
            "https://cdn.example/final/init.mp4",
            "https://other.example/cdn/init.mp4",
            "https://cdn.example/final/seg0.m4s",
            "https://cdn.example/final/seg1.m4s",
            "https://other.example/cdn/seg1.m4s"
        }, ctx.Net.Requests, "redirect request order");
    }

    // ---------- 5. unsafe redirects ----------
    private static async Task TestUnsafeRedirects(TestContext ctx)
    {
        ctx.Dns["private.example"] = new[] { IPAddress.Parse("10.9.8.7") };

        ctx.Net.MapRedirect("https://cdn.example/r1.m3u8", 302, "http://cdn.example/x.m3u8");
        await ExpectIoAsync(() => SegmentedVideo.SaveAsync(new Uri("https://cdn.example/r1.m3u8"),
            ctx.NextTempPath(), ctx.ProgressReporter, CancellationToken.None), "downgrade redirect", "HTTPS");
        Check.True(!ctx.Net.Requests.Contains("http://cdn.example/x.m3u8"), "downgrade target not requested");

        ctx.Net.MapRedirect("https://cdn.example/r2.m3u8", 302, "https://10.0.0.1/x.m3u8");
        await ExpectIoAsync(() => SegmentedVideo.SaveAsync(new Uri("https://cdn.example/r2.m3u8"),
            ctx.NextTempPath(), ctx.ProgressReporter, CancellationToken.None), "private IP redirect", "not public");
        Check.True(!ctx.Net.Requests.Contains("https://10.0.0.1/x.m3u8"), "private IP target not requested");

        ctx.Net.MapRedirect("https://cdn.example/r3.m3u8", 302, "https://private.example/x.m3u8");
        await ExpectIoAsync(() => SegmentedVideo.SaveAsync(new Uri("https://cdn.example/r3.m3u8"),
            ctx.NextTempPath(), ctx.ProgressReporter, CancellationToken.None), "private DNS redirect", "not public");
        Check.True(!ctx.Net.Requests.Contains("https://private.example/x.m3u8"), "private DNS target not requested");

        ctx.Net.MapRedirect("https://cdn.example/r4.m3u8", 302, "https://cdn.example/r4.m3u8");
        int before = ctx.Net.Requests.Count;
        await ExpectIoAsync(() => SegmentedVideo.SaveAsync(new Uri("https://cdn.example/r4.m3u8"),
            ctx.NextTempPath(), ctx.ProgressReporter, CancellationToken.None), "redirect loop", "redirect limit");
        Check.Equal(6, ctx.Net.Requests.Count - before, "redirect hop limit");

        ctx.Net.MapRedirect("https://cdn.example/r5.m3u8", 302, null);
        await ExpectIoAsync(() => SegmentedVideo.SaveAsync(new Uri("https://cdn.example/r5.m3u8"),
            ctx.NextTempPath(), ctx.ProgressReporter, CancellationToken.None), "missing location", "missing a location");

        ctx.Net.MapRedirect("https://cdn.example/r6.m3u8", 302, "https://cdn.example:8443/x.m3u8");
        await ExpectIoAsync(() => SegmentedVideo.SaveAsync(new Uri("https://cdn.example/r6.m3u8"),
            ctx.NextTempPath(), ctx.ProgressReporter, CancellationToken.None), "non-standard port location", "port");

        ctx.Net.MapRedirect("https://cdn.example/r7.m3u8", 302,
            "https://user:pass@cdn.example/x.m3u8");
        await ExpectIoAsync(() => SegmentedVideo.SaveAsync(new Uri("https://cdn.example/r7.m3u8"),
            ctx.NextTempPath(), ctx.ProgressReporter, CancellationToken.None), "userinfo redirect", "credentials");
    }

    // ---------- 6. unsafe destinations ----------
    private static async Task TestUnsafeDestinations(TestContext ctx)
    {
        (string Url, string Expected)[] cases =
        {
            ("http://cdn.example/v.m3u8", "HTTPS"),
            ("https://user:pass@cdn.example/v.m3u8", "credentials"),
            ("https://cdn.example:8443/v.m3u8", "port"),
            ("https://127.0.0.1/v.m3u8", "not public"),
            ("https://10.1.2.3/v.m3u8", "not public"),
            ("https://172.16.0.1/v.m3u8", "not public"),
            ("https://192.168.1.5/v.m3u8", "not public"),
            ("https://169.254.169.254/v.m3u8", "not public"),
            ("https://100.64.0.1/v.m3u8", "not public"),
            ("https://198.18.0.1/v.m3u8", "not public"),
            ("https://203.0.113.5/v.m3u8", "not public"),
            ("https://224.0.0.1/v.m3u8", "not public"),
            ("https://[::1]/v.m3u8", "not public"),
            ("https://[fc00::1]/v.m3u8", "not public"),
            ("https://[fe80::1]/v.m3u8", "not public"),
            ("https://[::ffff:10.0.0.1]/v.m3u8", "not public"),
            ("https://localhost/v.m3u8", "not public"),
            ("https://foo.local/v.m3u8", "not public"),
            ("https://service.internal/v.m3u8", "not public"),
            ("https://cdn.example/v.m3u8#frag", "fragments"),
            ("https://cdn.example/video.mp4", "Unsupported source format")
        };
        foreach ((string url, string expected) in cases)
        {
            string temp = ctx.NextTempPath();
            await ExpectIoAsync(() => SegmentedVideo.SaveAsync(new Uri(url), temp, ctx.ProgressReporter,
                CancellationToken.None), "unsafe source " + url, expected);
            Check.FileAbsent(temp, "no output for " + url);
        }
        Check.Equal(0, ctx.Net.Requests.Count, "no network requests for unsafe sources");

        ctx.Dns["private.example"] = new[] { IPAddress.Parse("10.0.0.5") };
        await ExpectIoAsync(() => SegmentedVideo.SaveAsync(new Uri("https://private.example/v.m3u8"),
            ctx.NextTempPath(), ctx.ProgressReporter, CancellationToken.None), "private DNS", "not public");
        ctx.Dns["mixed.example"] = new[] { IPAddress.Parse("93.184.216.34"), IPAddress.Parse("192.168.1.20") };
        await ExpectIoAsync(() => SegmentedVideo.SaveAsync(new Uri("https://mixed.example/v.m3u8"),
            ctx.NextTempPath(), ctx.ProgressReporter, CancellationToken.None), "mixed DNS", "not public");
        Check.Equal(0, ctx.Net.Requests.Count, "no requests after DNS rejection");

        ctx.Dns["unresolvable.example"] = Array.Empty<IPAddress>();
        await ExpectIoAsync(() => SegmentedVideo.SaveAsync(new Uri("https://unresolvable.example/v.m3u8"),
            ctx.NextTempPath(), ctx.ProgressReporter, CancellationToken.None), "empty DNS", "could not be resolved");
    }

    // ---------- 7. unsafe media destinations ----------
    private static async Task TestUnsafeMediaDestinations(TestContext ctx)
    {
        const string playlistUrl = "https://cdn.example/safe/index.m3u8";
        ctx.Net.MapText(playlistUrl,
            "#EXTM3U\n#EXT-X-TARGETDURATION:1\n#EXTINF:1,\nseg0.m4s\n#EXTINF:1,\nhttps://10.0.0.9/seg1.m4s\n#EXT-X-ENDLIST\n");
        await ExpectIoAsync(() => SegmentedVideo.SaveAsync(new Uri(playlistUrl), ctx.NextTempPath(),
            ctx.ProgressReporter, CancellationToken.None), "private segment URL", "not public");
        Check.SequenceEqual(new[] { playlistUrl }, ctx.Net.Requests, "no segment fetched");

        ctx.Net.ClearRequests();
        const string playlistUrl2 = "https://cdn.example/safe2/index.m3u8";
        ctx.Net.MapText(playlistUrl2,
            "#EXTM3U\n#EXT-X-TARGETDURATION:1\n#EXTINF:1,\n//localhost/seg.ts\n#EXT-X-ENDLIST\n");
        await ExpectIoAsync(() => SegmentedVideo.SaveAsync(new Uri(playlistUrl2), ctx.NextTempPath(),
            ctx.ProgressReporter, CancellationToken.None), "protocol-relative localhost", "not public");
        Check.SequenceEqual(new[] { playlistUrl2 }, ctx.Net.Requests, "no localhost segment fetched");

        ctx.Net.ClearRequests();
        const string masterUrl = "https://cdn.example/m/master.m3u8";
        ctx.Net.MapText(masterUrl,
            "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1000000,RESOLUTION=1280x720,CODECS=\"avc1.64001f,mp4a.40.2\"\n" +
            "https://192.168.0.10/v.m3u8\n");
        await ExpectIoAsync(() => SegmentedVideo.SaveAsync(new Uri(masterUrl), ctx.NextTempPath(),
            ctx.ProgressReporter, CancellationToken.None), "private master variant", "not public");
        Check.SequenceEqual(new[] { masterUrl }, ctx.Net.Requests, "no private variant fetched");

        ctx.Net.ClearRequests();
        const string playlistUrl3 = "https://cdn.example/safe3/index.m3u8";
        ctx.Net.MapText(playlistUrl3,
            "#EXTM3U\n#EXT-X-TARGETDURATION:1\n#EXTINF:1,\nseg0.ts\n#EXT-X-ENDLIST\n");
        ctx.Net.MapRedirect("https://cdn.example/safe3/seg0.ts", 302, "https://10.0.0.9/seg0.ts");
        await ExpectIoAsync(() => SegmentedVideo.SaveAsync(new Uri(playlistUrl3), ctx.NextTempPath(),
            ctx.ProgressReporter, CancellationToken.None), "segment redirect to private", "not public");
        Check.SequenceEqual(new[] { playlistUrl3, "https://cdn.example/safe3/seg0.ts" }, ctx.Net.Requests,
            "private redirect target not fetched");
    }

    // ---------- 8. encryption ----------
    private static async Task TestEncryption(TestContext ctx)
    {
        const string keyPlaylistUrl = "https://cdn.example/enc/key.m3u8";
        ctx.Net.MapText(keyPlaylistUrl,
            "#EXTM3U\n#EXT-X-TARGETDURATION:1\n#EXT-X-KEY:METHOD=AES-128,URI=\"key.bin\",IV=0x0123\n#EXTINF:1,\nseg.ts\n#EXT-X-ENDLIST\n");
        await ExpectIoAsync(() => SegmentedVideo.SaveAsync(new Uri(keyPlaylistUrl), ctx.NextTempPath(),
            ctx.ProgressReporter, CancellationToken.None), "AES-128 HLS", "Encrypted HLS");
        Check.SequenceEqual(new[] { keyPlaylistUrl }, ctx.Net.Requests, "key and segments not fetched");

        ctx.Net.ClearRequests();
        const string sampleAesUrl = "https://cdn.example/enc/sample.m3u8";
        ctx.Net.MapText(sampleAesUrl,
            "#EXTM3U\n#EXT-X-TARGETDURATION:1\n#EXT-X-KEY:METHOD=SAMPLE-AES,URI=\"skd://key\"\n#EXTINF:1,\nseg.ts\n#EXT-X-ENDLIST\n");
        await ExpectIoAsync(() => SegmentedVideo.SaveAsync(new Uri(sampleAesUrl), ctx.NextTempPath(),
            ctx.ProgressReporter, CancellationToken.None), "SAMPLE-AES HLS", "Encrypted HLS");
        Check.SequenceEqual(new[] { sampleAesUrl }, ctx.Net.Requests, "sample-aes segments not fetched");

        ctx.Net.ClearRequests();
        const string sessionKeyUrl = "https://cdn.example/enc/master.m3u8";
        ctx.Net.MapText(sessionKeyUrl,
            "#EXTM3U\n#EXT-X-SESSION-KEY:METHOD=AES-128,URI=\"https://cdn.example/enc/key.bin\"\n" +
            "#EXT-X-STREAM-INF:BANDWIDTH=1000000,RESOLUTION=1280x720,CODECS=\"avc1.64001f,mp4a.40.2\"\nv.m3u8\n");
        await ExpectIoAsync(() => SegmentedVideo.SaveAsync(new Uri(sessionKeyUrl), ctx.NextTempPath(),
            ctx.ProgressReporter, CancellationToken.None), "session key", "Encrypted HLS");
        Check.SequenceEqual(new[] { sessionKeyUrl }, ctx.Net.Requests, "session key variant not fetched");

        ctx.Net.ClearRequests();
        const string initEncUrl = "https://cdn.example/enc/init.m3u8";
        ctx.Net.MapText(initEncUrl,
            "#EXTM3U\n#EXT-X-VERSION:7\n#EXT-X-TARGETDURATION:1\n#EXT-X-MAP:URI=\"init.mp4\"\n#EXTINF:1,\nseg0.m4s\n#EXT-X-ENDLIST\n");
        ctx.Net.MapBytes("https://cdn.example/enc/init.mp4", ReplaceAscii(Fixtures.Init, "avc1", "encv"));
        ctx.Net.MapBytes("https://cdn.example/enc/seg0.m4s", Fixtures.Seg0M4s);
        string temp = ctx.NextTempPath();
        await ExpectIoAsync(() => SegmentedVideo.SaveAsync(new Uri(initEncUrl), temp,
            ctx.ProgressReporter, CancellationToken.None), "encrypted MP4 init", "Encrypted MP4");
        Check.SequenceEqual(new[] { initEncUrl, "https://cdn.example/enc/init.mp4" }, ctx.Net.Requests,
            "segment not fetched after encrypted init");
        Check.FileAbsent(temp, "no output after encrypted init");
    }

    // ---------- 9. live / low latency ----------
    private static async Task TestLiveAndLowLatency(TestContext ctx)
    {
        (string Name, string Playlist, string Expected)[] cases =
        {
            ("no ENDLIST", "#EXTM3U\n#EXT-X-TARGETDURATION:2\n#EXTINF:2,\nseg.ts\n", "Live HLS"),
            ("EVENT type", "#EXTM3U\n#EXT-X-TARGETDURATION:2\n#EXT-X-PLAYLIST-TYPE:EVENT\n#EXTINF:2,\nseg.ts\n#EXT-X-ENDLIST\n", "Live or event"),
            ("PART-INF", "#EXTM3U\n#EXT-X-TARGETDURATION:2\n#EXT-X-PART-INF:PART-TARGET=0.5\n#EXTINF:2,\nseg.ts\n#EXT-X-ENDLIST\n", "Low-latency"),
            ("PART tag", "#EXTM3U\n#EXT-X-TARGETDURATION:2\n#EXT-X-PART:DURATION=0.5,URI=\"p.ts\"\n#EXTINF:2,\nseg.ts\n#EXT-X-ENDLIST\n", "Low-latency"),
            ("PRELOAD-HINT", "#EXTM3U\n#EXT-X-TARGETDURATION:2\n#EXT-X-PRELOAD-HINT:TYPE=PART,URI=\"p.ts\"\n#EXTINF:2,\nseg.ts\n#EXT-X-ENDLIST\n", "Low-latency"),
            ("RENDITION-REPORT", "#EXTM3U\n#EXT-X-TARGETDURATION:2\n#EXT-X-RENDITION-REPORT:URI=\"other.m3u8\"\n#EXTINF:2,\nseg.ts\n#EXT-X-ENDLIST\n", "Low-latency"),
            ("SKIP", "#EXTM3U\n#EXT-X-TARGETDURATION:2\n#EXT-X-SKIP:SKIPPED-SEGMENTS=1\n#EXTINF:2,\nseg.ts\n#EXT-X-ENDLIST\n", "Low-latency"),
            ("fMP4 live", "#EXTM3U\n#EXT-X-VERSION:7\n#EXT-X-TARGETDURATION:1\n#EXT-X-MAP:URI=\"init.mp4\"\n#EXTINF:1,\nseg0.m4s\n", "Live HLS")
        };
        int index = 0;
        foreach ((string name, string playlist, string expected) in cases)
        {
            string url = $"https://live{index++}.example/v.m3u8";
            ctx.Net.MapText(url, playlist);
            string temp = ctx.NextTempPath();
            await ExpectIoAsync(() => SegmentedVideo.SaveAsync(new Uri(url), temp, ctx.ProgressReporter,
                CancellationToken.None), name, expected);
            Check.FileAbsent(temp, "no output for " + name);
            Check.True(ctx.Net.Requests.Count == index, "only playlist fetched for " + name);
        }
    }

    // ---------- 10. unsupported features ----------
    private static async Task TestUnsupportedFeatures(TestContext ctx)
    {
        (string Name, string Playlist, string Expected)[] mediaCases =
        {
            ("BYTERANGE after EXTINF", "#EXTM3U\n#EXT-X-TARGETDURATION:1\n#EXTINF:1,\n#EXT-X-BYTERANGE:100@0\nseg.ts\n#EXT-X-ENDLIST\n", "Byte-range"),
            ("BYTERANGE before EXTINF", "#EXTM3U\n#EXT-X-TARGETDURATION:1\n#EXT-X-BYTERANGE:100@0\n#EXTINF:1,\nseg.ts\n#EXT-X-ENDLIST\n", "Byte-range"),
            ("MAP BYTERANGE", "#EXTM3U\n#EXT-X-VERSION:7\n#EXT-X-TARGETDURATION:1\n#EXT-X-MAP:URI=\"init.mp4\",BYTERANGE=\"100@0\"\n#EXTINF:1,\nseg.m4s\n#EXT-X-ENDLIST\n", "Byte-range"),
            ("I-FRAMES-ONLY", "#EXTM3U\n#EXT-X-TARGETDURATION:1\n#EXT-X-I-FRAMES-ONLY\n#EXTINF:1,\nseg.ts\n#EXT-X-ENDLIST\n", "I-frame"),
            ("unknown tag", "#EXTM3U\n#EXT-X-TARGETDURATION:1\n#EXT-X-FOOBAR:1\n#EXTINF:1,\nseg.ts\n#EXT-X-ENDLIST\n", "Unsupported HLS tag"),
            ("DEFINE", "#EXTM3U\n#EXT-X-TARGETDURATION:1\n#EXT-X-DEFINE:NAME=\"a\",VALUE=\"b\"\n#EXTINF:1,\nseg.ts\n#EXT-X-ENDLIST\n", "variable"),
            ("GAP", "#EXTM3U\n#EXT-X-TARGETDURATION:1\n#EXT-X-GAP\n#EXTINF:1,\nseg.ts\n#EXT-X-ENDLIST\n", "gap"),
            ("segment URI backslash", "#EXTM3U\n#EXT-X-TARGETDURATION:1\n#EXTINF:1,\n..\\seg.ts\n#EXT-X-ENDLIST\n", "unsupported characters")
        };
        int index = 0;
        foreach ((string name, string playlist, string expected) in mediaCases)
        {
            string url = $"https://u{index++}.example/v.m3u8";
            ctx.Net.MapText(url, playlist);
            int before = ctx.Net.Requests.Count;
            string temp = ctx.NextTempPath();
            await ExpectIoAsync(() => SegmentedVideo.SaveAsync(new Uri(url), temp, ctx.ProgressReporter,
                CancellationToken.None), name, expected);
            Check.FileAbsent(temp, "no output for " + name);
            Check.Equal(before + 1, ctx.Net.Requests.Count, "only playlist fetched for " + name);
        }

        const string masterUrl = "https://u-master.example/master.m3u8";
        ctx.Net.MapText(masterUrl,
            "#EXTM3U\n" +
            "#EXT-X-STREAM-INF:BANDWIDTH=5000000,RESOLUTION=1920x1080,CODECS=\"avc1.640028,mp4a.40.2\",AUDIO=\"aud\"\na.m3u8\n" +
            "#EXT-X-STREAM-INF:BANDWIDTH=4000000,RESOLUTION=1280x720,CODECS=\"avc1.64001f,ec-3\"\nb.m3u8\n" +
            "#EXT-X-STREAM-INF:BANDWIDTH=3000000,RESOLUTION=1280x720,CODECS=\"mp4a.40.2\"\nc.m3u8\n");
        int masterBefore = ctx.Net.Requests.Count;
        await ExpectIoAsync(() => SegmentedVideo.SaveAsync(new Uri(masterUrl), ctx.NextTempPath(),
            ctx.ProgressReporter, CancellationToken.None), "no compatible muxed variant", "No compatible muxed");
        Check.Equal(masterBefore + 1, ctx.Net.Requests.Count, "no incompatible variant fetched");

        const string nestedMasterUrl = "https://u-nested.example/master.m3u8";
        ctx.Net.MapText(nestedMasterUrl,
            "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1000000,RESOLUTION=1280x720,CODECS=\"avc1.64001f,mp4a.40.2\"\ninner.m3u8\n");
        ctx.Net.MapText("https://u-nested.example/inner.m3u8",
            "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1000000,RESOLUTION=1280x720,CODECS=\"avc1.64001f,mp4a.40.2\"\nleaf.m3u8\n");
        await ExpectIoAsync(() => SegmentedVideo.SaveAsync(new Uri(nestedMasterUrl), ctx.NextTempPath(),
            ctx.ProgressReporter, CancellationToken.None), "nested master", "Nested master");
    }

    // ---------- 11. bounds ----------
    private static async Task TestBounds(TestContext ctx)
    {
        const string bigStreamUrl = "https://bounds.example/big.m3u8";
        StringBuilder big = new("#EXTM3U\n");
        string line = "#EXT-X-VERSION:3\n";
        while (big.Length <= SegmentedVideo.MaxPlaylistBytes + line.Length)
            big.Append(line);
        ctx.Net.Map(bigStreamUrl, new FakeResponse
        {
            Body = Encoding.UTF8.GetBytes(big.ToString()),
            OmitContentLength = true,
            ChunkSize = 8192
        });
        await ExpectIoAsync(() => SegmentedVideo.SaveAsync(new Uri(bigStreamUrl), ctx.NextTempPath(),
            ctx.ProgressReporter, CancellationToken.None), "oversized streamed playlist", "exceeds size limit");

        const string bigLengthUrl = "https://bounds.example/big2.m3u8";
        ctx.Net.Map(bigLengthUrl, new FakeResponse
        {
            Body = Encoding.UTF8.GetBytes("#EXTM3U\n"),
            DeclaredLength = SegmentedVideo.MaxPlaylistBytes + 1L
        });
        await ExpectIoAsync(() => SegmentedVideo.SaveAsync(new Uri(bigLengthUrl), ctx.NextTempPath(),
            ctx.ProgressReporter, CancellationToken.None), "oversized declared playlist", "exceeds size limit");

        const string manySegmentsUrl = "https://bounds.example/many.m3u8";
        StringBuilder segments = new("#EXTM3U\n#EXT-X-TARGETDURATION:1\n");
        for (int i = 0; i <= 4096; i++)
            segments.Append("#EXTINF:1,\nseg").Append(i).Append(".ts\n");
        segments.Append("#EXT-X-ENDLIST\n");
        ctx.Net.MapText(manySegmentsUrl, segments.ToString());
        int before = ctx.Net.Requests.Count;
        await ExpectIoAsync(() => SegmentedVideo.SaveAsync(new Uri(manySegmentsUrl), ctx.NextTempPath(),
            ctx.ProgressReporter, CancellationToken.None), "too many segments", "too many segments");
        Check.Equal(before + 1, ctx.Net.Requests.Count, "no segments fetched after playlist bound failure");

        const string manyVariantsUrl = "https://bounds.example/variants.m3u8";
        StringBuilder variants = new("#EXTM3U\n");
        for (int i = 0; i <= 64; i++)
        {
            variants.Append("#EXT-X-STREAM-INF:BANDWIDTH=").Append(1000 + i)
                .Append(",RESOLUTION=640x360,CODECS=\"avc1.64001f,mp4a.40.2\"\nv").Append(i).Append(".m3u8\n");
        }
        ctx.Net.MapText(manyVariantsUrl, variants.ToString());
        before = ctx.Net.Requests.Count;
        await ExpectIoAsync(() => SegmentedVideo.SaveAsync(new Uri(manyVariantsUrl), ctx.NextTempPath(),
            ctx.ProgressReporter, CancellationToken.None), "too many variants", "too many variants");
        Check.Equal(before + 1, ctx.Net.Requests.Count, "no variants fetched after master bound failure");
    }

    // ---------- 12. missing segments ----------
    private static async Task TestMissingSegments(TestContext ctx)
    {
        const string url = "https://err.example/a/index.m3u8";
        ctx.Net.MapText(url,
            "#EXTM3U\n#EXT-X-TARGETDURATION:2\n#EXTINF:1,\nseg0.ts\n#EXTINF:1,\nseg1.ts\n#EXT-X-ENDLIST\n");
        ctx.Net.MapBytes("https://err.example/a/seg0.ts", Fixtures.Ts0);
        string temp = ctx.NextTempPath();
        await ExpectIoAsync(() => SegmentedVideo.SaveAsync(new Uri(url), temp, ctx.ProgressReporter,
            CancellationToken.None), "missing second segment", "HTTP 404");
        Check.FileAbsent(temp, "partial output removed");
        Check.True(ctx.Progress.Count > 0, "progress for downloaded first segment");
        Check.Equal((long)Fixtures.Ts0.Length, ctx.Progress[^1], "progress stops at missing segment");

        const string url500 = "https://err.example/b/index.m3u8";
        ctx.Net.MapText(url500,
            "#EXTM3U\n#EXT-X-TARGETDURATION:2\n#EXTINF:1,\nseg0.ts\n#EXTINF:1,\nseg1.ts\n#EXT-X-ENDLIST\n");
        ctx.Net.MapBytes("https://err.example/b/seg0.ts", Fixtures.Ts0);
        ctx.Net.MapStatus("https://err.example/b/seg1.ts", 500);
        string temp500 = ctx.NextTempPath();
        await ExpectIoAsync(() => SegmentedVideo.SaveAsync(new Uri(url500), temp500, ctx.ProgressReporter,
            CancellationToken.None), "segment 500", "HTTP 500");
        Check.FileAbsent(temp500, "partial output removed after 500");

        const string fmp4Url = "https://err.example/c/index.m3u8";
        ctx.Net.MapText(fmp4Url,
            "#EXTM3U\n#EXT-X-VERSION:7\n#EXT-X-TARGETDURATION:1\n#EXT-X-MAP:URI=\"init.mp4\"\n" +
            "#EXTINF:1,\nseg0.m4s\n#EXTINF:1,\nseg1.m4s\n#EXT-X-ENDLIST\n");
        ctx.Net.MapBytes("https://err.example/c/init.mp4", Fixtures.Init);
        ctx.Net.MapBytes("https://err.example/c/seg0.m4s", Fixtures.Seg0M4s);
        string tempFmp4 = ctx.NextTempPath();
        await ExpectIoAsync(() => SegmentedVideo.SaveAsync(new Uri(fmp4Url), tempFmp4, ctx.ProgressReporter,
            CancellationToken.None), "missing fMP4 fragment", "HTTP 404");
        Check.FileAbsent(tempFmp4, "owned partial MP4 removed after missing fragment");
    }

    // ---------- 13. truncation ----------
    private static async Task TestTruncated(TestContext ctx)
    {
        const string playlistTruncUrl = "https://trunc.example/a/index.m3u8";
        byte[] body = Encoding.UTF8.GetBytes(
            "#EXTM3U\n#EXT-X-TARGETDURATION:1\n#EXTINF:1,\nseg.ts\n#EXT-X-ENDLIST\n");
        ctx.Net.Map(playlistTruncUrl, new FakeResponse { Body = body, DeclaredLength = body.Length + 50 });
        await ExpectIoAsync(() => SegmentedVideo.SaveAsync(new Uri(playlistTruncUrl), ctx.NextTempPath(),
            ctx.ProgressReporter, CancellationToken.None), "truncated playlist", "truncated");

        const string segmentTruncUrl = "https://trunc.example/b/index.m3u8";
        ctx.Net.MapText(segmentTruncUrl,
            "#EXTM3U\n#EXT-X-TARGETDURATION:2\n#EXTINF:1,\nseg0.ts\n#EXTINF:1,\nseg1.ts\n#EXT-X-ENDLIST\n");
        ctx.Net.MapBytes("https://trunc.example/b/seg0.ts", Fixtures.Ts0);
        ctx.Net.Map("https://trunc.example/b/seg1.ts",
            new FakeResponse { Body = Fixtures.Ts1, DeclaredLength = Fixtures.Ts1.Length + 188 });
        string temp = ctx.NextTempPath();
        await ExpectIoAsync(() => SegmentedVideo.SaveAsync(new Uri(segmentTruncUrl), temp, ctx.ProgressReporter,
            CancellationToken.None), "declared segment length mismatch", "truncated");
        Check.FileAbsent(temp, "no output after declared length mismatch");

        const string cutTsUrl = "https://trunc.example/c/index.m3u8";
        ctx.Net.MapText(cutTsUrl,
            "#EXTM3U\n#EXT-X-TARGETDURATION:2\n#EXTINF:1,\nseg0.ts\n#EXTINF:1,\nseg1.ts\n#EXT-X-ENDLIST\n");
        ctx.Net.MapBytes("https://trunc.example/c/seg0.ts", Fixtures.Ts0);
        ctx.Net.MapBytes("https://trunc.example/c/seg1.ts", Fixtures.Ts1[..^100]);
        string tempCut = ctx.NextTempPath();
        await ExpectIoAsync(() => SegmentedVideo.SaveAsync(new Uri(cutTsUrl), tempCut, ctx.ProgressReporter,
            CancellationToken.None), "TS cut mid-packet", "Truncated MPEG-TS");
        Check.FileAbsent(tempCut, "no output after truncated TS");

        const string streamFailUrl = "https://trunc.example/d/index.m3u8";
        ctx.Net.Map(streamFailUrl, new FakeResponse
        {
            Body = body,
            OmitContentLength = true,
            ChunkSize = 8,
            ThrowAfterBytes = 8
        });
        string tempStream = ctx.NextTempPath();
        await ExpectIoAsync(() => SegmentedVideo.SaveAsync(new Uri(streamFailUrl), tempStream, ctx.ProgressReporter,
            CancellationToken.None), "stream error mid playlist", "HLS download failed");
        Check.FileAbsent(tempStream, "no output after stream failure");

        const string fmp4CutUrl = "https://trunc.example/e/index.m3u8";
        ctx.Net.MapText(fmp4CutUrl,
            "#EXTM3U\n#EXT-X-VERSION:7\n#EXT-X-TARGETDURATION:1\n#EXT-X-MAP:URI=\"init.mp4\"\n" +
            "#EXTINF:1,\nseg0.m4s\n#EXTINF:1,\nseg1.m4s\n#EXT-X-ENDLIST\n");
        ctx.Net.MapBytes("https://trunc.example/e/init.mp4", Fixtures.Init);
        ctx.Net.MapBytes("https://trunc.example/e/seg0.m4s", Fixtures.Seg0M4s);
        ctx.Net.MapBytes("https://trunc.example/e/seg1.m4s", Fixtures.Seg1M4s[..^30]);
        string tempFmp4 = ctx.NextTempPath();
        await ExpectIoAsync(() => SegmentedVideo.SaveAsync(new Uri(fmp4CutUrl), tempFmp4, ctx.ProgressReporter,
            CancellationToken.None), "truncated fMP4 fragment", "Malformed MP4");
        Check.FileAbsent(tempFmp4, "owned partial MP4 removed after truncated fragment");
    }

    // ---------- 14. malformed TS ----------
    private static async Task TestMalformedTs(TestContext ctx)
    {
        byte[] nullPackets = new byte[188 * 4];
        for (int packet = 0; packet < 4; packet++)
        {
            int p = packet * 188;
            nullPackets[p] = 0x47;
            nullPackets[p + 1] = 0x1F;
            nullPackets[p + 2] = 0xFF;
            nullPackets[p + 3] = 0x10;
            for (int i = 4; i < 188; i++) nullPackets[p + i] = 0xFF;
        }
        await ExpectTsFailure(ctx, "https://ts.example/a/index.m3u8", nullPackets, "Missing MPEG-TS program tables");

        byte[] unsupportedType = MutateTsStreamType(Fixtures.Ts0, 0x02);
        await ExpectTsFailure(ctx, "https://ts.example/b/index.m3u8", unsupportedType, "Unsupported MPEG-TS track type");

        // A metadata PID may accompany the actual video, but cannot replace it.
        var metadata = new SegmentedTsValidator(1);
        metadata.BeginSegment(0);
        metadata.Feed(MutateTsStreamType(Fixtures.Ts0, 0x15, append: true));
        metadata.EndSegment();
        metadata.EndStream();
        await ExpectTsFailure(ctx, "https://ts.example/metadata/index.m3u8",
            MutateTsStreamType(Fixtures.Ts0, 0x15), "Unsupported MPEG-TS track layout");

        byte[] scrambled = (byte[])Fixtures.Ts0.Clone();
        scrambled[3] |= 0xC0;
        await ExpectTsFailure(ctx, "https://ts.example/c/index.m3u8", scrambled, "Scrambled MPEG-TS");

        byte[] badSync = (byte[])Fixtures.Ts0.Clone();
        badSync[0] = 0x00;
        await ExpectTsFailure(ctx, "https://ts.example/d/index.m3u8", badSync, "Malformed MPEG-TS");

        byte[] misaligned = Concat(Fixtures.Ts0, new byte[] { 1, 2, 3, 4, 5 });
        await ExpectTsFailure(ctx, "https://ts.example/e/index.m3u8", misaligned, "Truncated MPEG-TS");

        const string emptyUrl = "https://ts.example/f/index.m3u8";
        ctx.Net.MapText(emptyUrl, "#EXTM3U\n#EXT-X-TARGETDURATION:1\n#EXTINF:1,\nseg.ts\n#EXT-X-ENDLIST\n");
        ctx.Net.MapBytes("https://ts.example/f/seg.ts", Array.Empty<byte>());
        string tempEmpty = ctx.NextTempPath();
        await ExpectIoAsync(() => SegmentedVideo.SaveAsync(new Uri(emptyUrl), tempEmpty, ctx.ProgressReporter,
            CancellationToken.None), "empty TS segment", "empty");
        Check.FileAbsent(tempEmpty, "no output after empty segment");
    }

    private static async Task ExpectTsFailure(TestContext ctx, string url, byte[] segment, string expected)
    {
        ctx.Net.MapText(url, "#EXTM3U\n#EXT-X-TARGETDURATION:1\n#EXTINF:1,\nseg.ts\n#EXT-X-ENDLIST\n");
        string segmentUrl = url[..url.LastIndexOf('/')] + "/seg.ts";
        ctx.Net.MapBytes(segmentUrl, segment);
        string temp = ctx.NextTempPath();
        await ExpectIoAsync(() => SegmentedVideo.SaveAsync(new Uri(url), temp, ctx.ProgressReporter,
            CancellationToken.None), expected, expected);
        Check.FileAbsent(temp, "no output after " + expected);
    }

    // ---------- 15. invalid fMP4 ----------
    private static async Task TestInvalidFmp4(TestContext ctx)
    {
        await ExpectFmp4Failure(ctx, "https://fmp4.example/a/index.m3u8",
            ReplaceAscii(Fixtures.Init, "avc1", "av01"), Fixtures.Seg0M4s, "Unsupported MP4 video codec", false);
        await ExpectFmp4Failure(ctx, "https://fmp4.example/b/index.m3u8",
            ReplaceAscii(Fixtures.Init, "mp4a", "ac-3"), Fixtures.Seg0M4s, "Unsupported MP4 audio codec", false);
        await ExpectFmp4Failure(ctx, "https://fmp4.example/c/index.m3u8",
            ReplaceAscii(Fixtures.Init, "mvex", "free"), Fixtures.Seg0M4s, "missing movie extends", false);

        byte[] badSequence = (byte[])Fixtures.Seg1M4s.Clone();
        int mfhd = badSequence.AsSpan().IndexOf("mfhd"u8);
        Check.True(mfhd > 0, "fixture has mfhd");
        badSequence[mfhd + 11] = 3; // was 2
        await ExpectFmp4Failure(ctx, "https://fmp4.example/d/index.m3u8", Fixtures.Init, badSequence,
            "out of sequence", true);

        int mdat = Fixtures.Seg1M4s.AsSpan().IndexOf("mdat"u8);
        Check.True(mdat > 8, "fixture has mdat");
        byte[] noMdat = Fixtures.Seg1M4s[..(mdat - 4)];
        await ExpectFmp4Failure(ctx, "https://fmp4.example/e/index.m3u8", Fixtures.Init, noMdat,
            "Malformed MP4 fragment", true);

        await ExpectFmp4Failure(ctx, "https://fmp4.example/f/index.m3u8", Fixtures.Init,
            Fixtures.Seg1M4s[..^30], "Malformed MP4", true);
    }

    private static async Task ExpectFmp4Failure(TestContext ctx, string url, byte[] init, byte[] secondSegment,
        string expected, bool twoSegments)
    {
        string dir = url[..url.LastIndexOf('/')];
        ctx.Net.MapText(url,
            "#EXTM3U\n#EXT-X-VERSION:7\n#EXT-X-TARGETDURATION:1\n#EXT-X-MAP:URI=\"init.mp4\"\n" +
            "#EXTINF:1,\nseg0.m4s\n" + (twoSegments ? "#EXTINF:1,\nseg1.m4s\n" : string.Empty) + "#EXT-X-ENDLIST\n");
        ctx.Net.MapBytes(dir + "/init.mp4", init);
        ctx.Net.MapBytes(dir + "/seg0.m4s", Fixtures.Seg0M4s);
        if (twoSegments) ctx.Net.MapBytes(dir + "/seg1.m4s", secondSegment);
        string temp = ctx.NextTempPath();
        await ExpectIoAsync(() => SegmentedVideo.SaveAsync(new Uri(url), temp, ctx.ProgressReporter,
            CancellationToken.None), expected, expected);
        Check.FileAbsent(temp, "owned partial output removed after " + expected);
    }

    // ---------- 16. cancellation ----------
    private static async Task TestCancellation(TestContext ctx)
    {
        const string url = "https://cancel.example/a/index.m3u8";
        ctx.Net.MapText(url, "#EXTM3U\n#EXT-X-TARGETDURATION:1\n#EXTINF:1,\nseg.ts\n#EXT-X-ENDLIST\n");
        using CancellationTokenSource pre = new();
        pre.Cancel();
        string tempPre = ctx.NextTempPath();
        await ExpectCanceledAsync(() => SegmentedVideo.SaveAsync(new Uri(url), tempPre, ctx.ProgressReporter, pre.Token),
            "pre-cancelled");
        Check.FileAbsent(tempPre, "no output for pre-cancelled");
        Check.Equal(0, ctx.Net.Requests.Count, "pre-cancelled made no requests");

        const string tsUrl = "https://cancel.example/b/index.m3u8";
        ctx.Net.MapText(tsUrl,
            "#EXTM3U\n#EXT-X-TARGETDURATION:2\n#EXTINF:1,\nseg0.ts\n#EXTINF:1,\nseg1.ts\n#EXT-X-ENDLIST\n");
        ctx.Net.Map("https://cancel.example/b/seg0.ts",
            new FakeResponse { Body = Fixtures.Ts0, ChunkSize = 512 });
        ctx.Net.Map("https://cancel.example/b/seg1.ts",
            new FakeResponse { Body = Fixtures.Ts1, ChunkSize = 512 });
        using CancellationTokenSource mid = new();
        ctx.OnProgress = _ => mid.Cancel();
        string tempTs = ctx.NextTempPath();
        await ExpectCanceledAsync(() => SegmentedVideo.SaveAsync(new Uri(tsUrl), tempTs, ctx.ProgressReporter, mid.Token),
            "mid TS download");
        Check.FileAbsent(tempTs, "no output after cancelled TS download");
        Check.True(ctx.Progress.Count > 0, "progress before cancellation");

        ctx.OnProgress = null;
        ctx.Net.ClearRequests();
        const string fmp4Url = "https://cancel.example/c/index.m3u8";
        ctx.Net.MapText(fmp4Url,
            "#EXTM3U\n#EXT-X-VERSION:7\n#EXT-X-TARGETDURATION:1\n#EXT-X-MAP:URI=\"init.mp4\"\n" +
            "#EXTINF:1,\nseg0.m4s\n#EXTINF:1,\nseg1.m4s\n#EXT-X-ENDLIST\n");
        ctx.Net.Map("https://cancel.example/c/init.mp4", new FakeResponse { Body = Fixtures.Init, ChunkSize = 256 });
        ctx.Net.Map("https://cancel.example/c/seg0.m4s", new FakeResponse { Body = Fixtures.Seg0M4s, ChunkSize = 256 });
        ctx.Net.Map("https://cancel.example/c/seg1.m4s", new FakeResponse { Body = Fixtures.Seg1M4s, ChunkSize = 256 });
        using CancellationTokenSource midFmp4 = new();
        ctx.OnProgress = value => { if (value > Fixtures.Init.Length) midFmp4.Cancel(); };
        string tempFmp4 = ctx.NextTempPath();
        await ExpectCanceledAsync(() => SegmentedVideo.SaveAsync(new Uri(fmp4Url), tempFmp4, ctx.ProgressReporter, midFmp4.Token),
            "mid fMP4 download after output created");
        Check.FileAbsent(tempFmp4, "owned partial MP4 removed after cancellation");
    }

    // ---------- 17. destinations ----------
    private static async Task TestDestinations(TestContext ctx)
    {
        const string sourceUrl = "https://dest.example/v.m3u8";
        ctx.Net.MapText(sourceUrl, "#EXTM3U\n#EXT-X-TARGETDURATION:1\n#EXTINF:1,\nseg.ts\n#EXT-X-ENDLIST\n");
        Uri source = new(sourceUrl);

        string existing = ctx.NextTempPath();
        File.WriteAllText(existing, "keep");
        await ExpectIoAsync(() => SegmentedVideo.SaveAsync(source, existing, ctx.ProgressReporter,
            CancellationToken.None), "existing destination", "already exists");
        Check.Equal("keep", File.ReadAllText(existing), "existing file preserved");

        string wrongExt = Path.Combine(ctx.Dir, "out.mp4");
        await ExpectIoAsync(() => SegmentedVideo.SaveAsync(source, wrongExt, ctx.ProgressReporter,
            CancellationToken.None), "wrong extension", ".part");
        Check.FileAbsent(wrongExt, "no wrong-extension file");

        await ExpectIoAsync(() => SegmentedVideo.SaveAsync(source, "relative.part", ctx.ProgressReporter,
            CancellationToken.None), "relative destination", "absolute");

        string dirPath = Path.Combine(ctx.Dir, "folder.part");
        Directory.CreateDirectory(dirPath);
        await ExpectIoAsync(() => SegmentedVideo.SaveAsync(source, dirPath, ctx.ProgressReporter,
            CancellationToken.None), "directory destination", "directory");

        string missingParent = Path.Combine(ctx.Dir, "missing", "out.part");
        await ExpectIoAsync(() => SegmentedVideo.SaveAsync(source, missingParent, ctx.ProgressReporter,
            CancellationToken.None), "missing parent", "does not exist");

        string badName = Path.Combine(ctx.Dir, "bad:name.part");
        await ExpectIoAsync(() => SegmentedVideo.SaveAsync(source, badName, ctx.ProgressReporter,
            CancellationToken.None), "alternate data stream", "invalid");

        string reserved = Path.Combine(ctx.Dir, "CON.part");
        await ExpectIoAsync(() => SegmentedVideo.SaveAsync(source, reserved, ctx.ProgressReporter,
            CancellationToken.None), "reserved name", "invalid");

        Check.Equal(0, ctx.Net.Requests.Count, "invalid destinations made no network requests");
    }

    // ---------- 18. malformed playlists ----------
    private static async Task TestMalformedPlaylists(TestContext ctx)
    {
        (string Name, string Playlist, string Expected)[] cases =
        {
            ("missing target duration", "#EXTM3U\n#EXTINF:1,\nseg.ts\n#EXT-X-ENDLIST\n", "missing target duration"),
            ("missing URI after EXTINF", "#EXTM3U\n#EXT-X-TARGETDURATION:1\n#EXTINF:1,\n#EXT-X-ENDLIST\n", "missing segment URI"),
            ("missing EXTINF", "#EXTM3U\n#EXT-X-TARGETDURATION:1\nseg.ts\n#EXT-X-ENDLIST\n", "segment without duration"),
            ("zero duration", "#EXTM3U\n#EXT-X-TARGETDURATION:1\n#EXTINF:0,\nseg.ts\n#EXT-X-ENDLIST\n", "invalid segment duration"),
            ("NaN duration", "#EXTM3U\n#EXT-X-TARGETDURATION:1\n#EXTINF:NaN,\nseg.ts\n#EXT-X-ENDLIST\n", "invalid segment duration"),
            ("zero target duration", "#EXTM3U\n#EXT-X-TARGETDURATION:0\n#EXTINF:1,\nseg.ts\n#EXT-X-ENDLIST\n", "invalid target duration"),
            ("unclosed attribute quote", "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1000,CODECS=\"avc1.4d401f\nv.m3u8\n", "attribute list"),
            ("duplicate attribute", "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1000,BANDWIDTH=2000,CODECS=\"avc1.4d401f\"\nv.m3u8\n", "attribute list"),
            ("invalid resolution", "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1000,RESOLUTION=1920,CODECS=\"avc1.4d401f\"\nv.m3u8\n", "invalid resolution"),
            ("missing bandwidth", "#EXTM3U\n#EXT-X-STREAM-INF:RESOLUTION=1280x720,CODECS=\"avc1.4d401f\"\nv.m3u8\n", "missing bandwidth"),
            ("master missing variant URI", "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1000,CODECS=\"avc1.4d401f\"\n", "missing variant URI"),
            ("master unexpected URI", "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1000,CODECS=\"avc1.4d401f\"\nv.m3u8\nextra.m3u8\n", "unexpected URI"),
            ("non-playlist body", "<html>not a playlist</html>\n", "Not an HLS playlist"),
            ("overlong line", "#EXTM3U\n#EXT-X-TARGETDURATION:1\n#" + new string('a', 5000) + "\n", "line is too long"),
            ("invalid playlist type", "#EXTM3U\n#EXT-X-PLAYLIST-TYPE:LIVE\n#EXT-X-TARGETDURATION:1\n#EXTINF:1,\nseg.ts\n#EXT-X-ENDLIST\n", "invalid playlist type"),
            ("invalid media sequence", "#EXTM3U\n#EXT-X-MEDIA-SEQUENCE:-1\n#EXT-X-TARGETDURATION:1\n#EXTINF:1,\nseg.ts\n#EXT-X-ENDLIST\n", "invalid media sequence")
        };
        int index = 0;
        foreach ((string name, string playlist, string expected) in cases)
        {
            string url = $"https://mal{index++}.example/v.m3u8";
            ctx.Net.MapText(url, playlist);
            int before = ctx.Net.Requests.Count;
            string temp = ctx.NextTempPath();
            await ExpectIoAsync(() => SegmentedVideo.SaveAsync(new Uri(url), temp, ctx.ProgressReporter,
                CancellationToken.None), name, expected);
            Check.FileAbsent(temp, "no output for malformed " + name);
            Check.Equal(before + 1, ctx.Net.Requests.Count, "only playlist requested for " + name);
        }

        const string invalidUtfUrl = "https://mal-utf.example/v.m3u8";
        ctx.Net.MapBytes(invalidUtfUrl, new byte[] { 0x23, 0x45, 0x58, 0x54, 0x4D, 0x33, 0x55, 0x0A, 0xFF, 0xFE });
        await ExpectIoAsync(() => SegmentedVideo.SaveAsync(new Uri(invalidUtfUrl), ctx.NextTempPath(),
            ctx.ProgressReporter, CancellationToken.None), "invalid UTF-8 playlist", "not valid UTF-8");

        const string emptyPlaylistUrl = "https://mal-empty.example/v.m3u8";
        ctx.Net.MapBytes(emptyPlaylistUrl, Array.Empty<byte>());
        await ExpectIoAsync(() => SegmentedVideo.SaveAsync(new Uri(emptyPlaylistUrl), ctx.NextTempPath(),
            ctx.ProgressReporter, CancellationToken.None), "empty playlist", "empty");
    }

    // ---------- 19. HTTP failures / stdout / chunked success ----------
    private static async Task TestHttpFailuresAndOutput(TestContext ctx)
    {
        const string url404 = "https://http.example/404.m3u8";
        ctx.Net.MapStatus(url404, 404);
        string temp = ctx.NextTempPath();
        TextWriter oldOut = Console.Out;
        StringWriter captured = new();
        Console.SetOut(captured);
        try
        {
            IOException error = await ExpectIoWithResultAsync(() => SegmentedVideo.SaveAsync(new Uri(url404), temp,
                ctx.ProgressReporter, CancellationToken.None), "playlist 404", "HTTP 404");
            Check.True(!error.Message.Contains("://", StringComparison.Ordinal) &&
                       !error.Message.Contains("http.example", StringComparison.OrdinalIgnoreCase),
                "error message contains no URL");
        }
        finally
        {
            Console.SetOut(oldOut);
        }
        Check.Equal(string.Empty, captured.ToString(), "no stdout output");
        Check.FileAbsent(temp, "no output after playlist 404");

        const string url500 = "https://http.example/500.m3u8";
        ctx.Net.MapStatus(url500, 500);
        await ExpectIoAsync(() => SegmentedVideo.SaveAsync(new Uri(url500), ctx.NextTempPath(), ctx.ProgressReporter,
            CancellationToken.None), "playlist 500", "HTTP 500");

        const string url204 = "https://http.example/204.m3u8";
        ctx.Net.MapStatus(url204, 204);
        await ExpectIoAsync(() => SegmentedVideo.SaveAsync(new Uri(url204), ctx.NextTempPath(), ctx.ProgressReporter,
            CancellationToken.None), "playlist 204", "HTTP 204");

        const string segmentStreamFailUrl = "https://http.example/stream.m3u8";
        ctx.Net.MapText(segmentStreamFailUrl, "#EXTM3U\n#EXT-X-TARGETDURATION:1\n#EXTINF:1,\nseg0.ts\n#EXT-X-ENDLIST\n");
        ctx.Net.Map("https://http.example/seg0.ts", new FakeResponse
        {
            Body = Fixtures.Ts0,
            OmitContentLength = true,
            ChunkSize = 1024,
            ThrowAfterBytes = 1024
        });
        string tempStream = ctx.NextTempPath();
        await ExpectIoAsync(() => SegmentedVideo.SaveAsync(new Uri(segmentStreamFailUrl), tempStream,
            ctx.ProgressReporter, CancellationToken.None), "segment stream failure", "HLS download failed");
        Check.FileAbsent(tempStream, "no output after segment stream failure");

        const string chunkedUrl = "https://http.example/chunked.m3u8";
        string playlist =
            "#EXTM3U\n#EXT-X-VERSION:7\n#EXT-X-TARGETDURATION:1\n#EXT-X-MAP:URI=\"init.mp4\"\n" +
            "#EXTINF:1,\nseg0.m4s\n#EXTINF:1,\nseg1.m4s\n#EXT-X-ENDLIST\n";
        ctx.Net.Map(chunkedUrl, new FakeResponse
        {
            Body = Encoding.UTF8.GetBytes(playlist),
            OmitContentLength = true,
            ChunkSize = 7
        });
        ctx.Net.Map("https://http.example/init.mp4", new FakeResponse
        {
            Body = Fixtures.Init, OmitContentLength = true, ChunkSize = 11
        });
        ctx.Net.Map("https://http.example/seg0.m4s", new FakeResponse
        {
            Body = Fixtures.Seg0M4s, OmitContentLength = true, ChunkSize = 4096
        });
        ctx.Net.Map("https://http.example/seg1.m4s", new FakeResponse
        {
            Body = Fixtures.Seg1M4s, OmitContentLength = true, ChunkSize = 4096
        });
        string tempChunked = ctx.NextTempPath();
        ctx.Progress.Clear();
        await SegmentedVideo.SaveAsync(new Uri(chunkedUrl), tempChunked, ctx.ProgressReporter, CancellationToken.None);
        byte[] expected = Concat(Fixtures.Init, Fixtures.Seg0M4s, Fixtures.Seg1M4s);
        Check.BytesEqual(expected, File.ReadAllBytes(tempChunked), "chunked responses assemble correctly");
        Check.Equal((long)expected.Length, ctx.Progress[^1], "chunked progress bytes");
    }

    // ---------- shared assertion helpers ----------
    private static bool IsStrictlyIncreasing(List<long> values)
    {
        for (int i = 1; i < values.Count; i++)
            if (values[i] <= values[i - 1]) return false;
        return true;
    }

    private static byte[] Concat(params byte[][] parts)
    {
        int total = parts.Sum(p => p.Length);
        byte[] result = new byte[total];
        int offset = 0;
        foreach (byte[] part in parts)
        {
            Buffer.BlockCopy(part, 0, result, offset, part.Length);
            offset += part.Length;
        }
        return result;
    }

    private static bool ContainsAscii(byte[] data, string text)
    {
        return data.AsSpan().IndexOf(Encoding.ASCII.GetBytes(text)) >= 0;
    }

    private static byte[] ReplaceAscii(byte[] data, string from, string to)
    {
        byte[] source = Encoding.ASCII.GetBytes(from);
        byte[] target = Encoding.ASCII.GetBytes(to);
        if (source.Length != target.Length) throw new ArgumentException("Replacement must keep length");
        byte[] copy = (byte[])data.Clone();
        int replaced = 0;
        int pos = 0;
        while (pos <= copy.Length - source.Length)
        {
            int index = copy.AsSpan(pos).IndexOf(source);
            if (index < 0) break;
            target.CopyTo(copy.AsSpan(pos + index));
            replaced++;
            pos += index + source.Length;
        }
        if (replaced == 0) throw new Exception("Expected pattern not found: " + from);
        return copy;
    }

    private static int FindPatPmtPid(byte[] ts)
    {
        for (int p = 0; p + 188 <= ts.Length; p += 188)
        {
            if (ts[p] != 0x47) continue;
            bool pusi = (ts[p + 1] & 0x40) != 0;
            int pid = ((ts[p + 1] & 0x1F) << 8) | ts[p + 2];
            if (pid != 0 || !pusi) continue;
            int offset = 4;
            int adaptation = (ts[p + 3] >> 4) & 3;
            if (adaptation == 3) offset = 5 + ts[p + 4];
            else if (adaptation == 2) continue;
            int payloadStart = p + offset;
            int length = 188 - offset;
            if (length < 12) continue;
            int pointer = ts[payloadStart];
            int pos = payloadStart + 1 + pointer;
            if (pos + 12 > p + 188 || ts[pos] != 0x00) continue;
            int sectionLength = ((ts[pos + 1] & 0x0F) << 8) | ts[pos + 2];
            int tableEnd = pos + 3 + sectionLength - 4;
            int entry = pos + 8;
            while (entry + 4 <= tableEnd)
            {
                int program = (ts[entry] << 8) | ts[entry + 1];
                int mapPid = ((ts[entry + 2] & 0x1F) << 8) | ts[entry + 3];
                entry += 4;
                if (program != 0) return mapPid;
            }
        }
        throw new Exception("PAT not found in fixture");
    }

    private static byte[] MutateTsStreamType(byte[] ts, byte newType, bool append = false)
    {
        int pmtPid = FindPatPmtPid(ts);
        byte[] copy = (byte[])ts.Clone();
        for (int p = 0; p + 188 <= copy.Length; p += 188)
        {
            if (copy[p] != 0x47) continue;
            bool pusi = (copy[p + 1] & 0x40) != 0;
            int pid = ((copy[p + 1] & 0x1F) << 8) | copy[p + 2];
            if (pid != pmtPid || !pusi) continue;
            int offset = 4;
            int adaptation = (copy[p + 3] >> 4) & 3;
            if (adaptation == 3) offset = 5 + copy[p + 4];
            else if (adaptation == 2) continue;
            int payloadStart = p + offset;
            if (188 - offset < 16) continue;
            int pointer = copy[payloadStart];
            int pos = payloadStart + 1 + pointer;
            if (pos + 16 > p + 188 || copy[pos] != 0x02) continue;
            int sectionLength = ((copy[pos + 1] & 0x0F) << 8) | copy[pos + 2];
            int tableEnd = pos + 3 + sectionLength - 4;
            int programInfoLength = ((copy[pos + 10] & 0x0F) << 8) | copy[pos + 11];
            int streamPos = pos + 12 + programInfoLength;
            if (streamPos + 5 <= tableEnd)
            {
                if (append)
                {
                    if (tableEnd + 9 > p + 188 || sectionLength > 250) throw new Exception("No room in PMT");
                    new byte[] { newType, 0xE1, 0xF0, 0xF0, 0 }.CopyTo(copy, tableEnd);
                    copy[pos + 2] += 5;
                    uint crc = uint.MaxValue;
                    for (int i = pos; i < tableEnd + 5; i++)
                    {
                        crc ^= (uint)copy[i] << 24;
                        for (int bit = 0; bit < 8; bit++)
                            crc = (crc << 1) ^ ((crc & 0x80000000) != 0 ? 0x04C11DB7u : 0u);
                    }
                    System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(copy.AsSpan(tableEnd + 5), crc);
                    return copy;
                }
                copy[streamPos] = newType;
                return copy;
            }
        }
        throw new Exception("PMT stream entry not found in fixture");
    }

    private static async Task ExpectIoAsync(Func<Task> action, string what, string? contains = null)
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            if (contains != null && !ex.Message.Contains(contains, StringComparison.OrdinalIgnoreCase))
                throw new Exception($"Assertion failed: {what}: message '{ex.Message}' does not contain '{contains}'");
            Check.True(!ex.Message.Contains("://", StringComparison.Ordinal),
                $"{what}: exception message must not contain a URL: {ex.Message}");
            return;
        }
        catch (Exception ex)
        {
            throw new Exception($"Assertion failed: {what}: expected IOException, got {ex.GetType().Name}: {ex.Message}");
        }
        throw new Exception($"Assertion failed: {what}: expected IOException, no exception thrown");
    }

    private static async Task<IOException> ExpectIoWithResultAsync(Func<Task> action, string what, string? contains = null)
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            if (contains != null && !ex.Message.Contains(contains, StringComparison.OrdinalIgnoreCase))
                throw new Exception($"Assertion failed: {what}: message '{ex.Message}' does not contain '{contains}'");
            return ex;
        }
        catch (Exception ex)
        {
            throw new Exception($"Assertion failed: {what}: expected IOException, got {ex.GetType().Name}: {ex.Message}");
        }
        throw new Exception($"Assertion failed: {what}: expected IOException, no exception thrown");
    }

    private static async Task ExpectCanceledAsync(Func<Task> action, string what)
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            throw new Exception($"Assertion failed: {what}: expected cancellation, got {ex.GetType().Name}: {ex.Message}");
        }
        throw new Exception($"Assertion failed: {what}: expected cancellation, no exception thrown");
    }
}

internal static class Fixtures
{
    internal static byte[] Init { get; } = Read("fmp4/init.mp4");
    internal static byte[] Seg0M4s { get; } = Read("fmp4/seg0.m4s");
    internal static byte[] Seg1M4s { get; } = Read("fmp4/seg1.m4s");
    internal static byte[] Ts0 { get; } = Read("ts/seg0.ts");
    internal static byte[] Ts1 { get; } = Read("ts/seg1.ts");

    private static byte[] Read(string relative)
    {
        return File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures",
            relative.Replace('/', Path.DirectorySeparatorChar)));
    }
}

internal static class VlcProbe
{
    internal static async Task<(int Count, bool Video, bool Audio, long DurationMs)> InspectAsync(string path)
    {
        string probePath = path + ".probe.mp4";
        try
        {
            await SegmentedRemuxer.RemuxTsToMp4Async(path, probePath, CancellationToken.None).ConfigureAwait(false);
            byte[] data = File.ReadAllBytes(probePath);
            if (data.Length < 16 || Encoding.ASCII.GetString(data, 4, 4) != "ftyp")
                throw new Exception("LibVLC could not read the MP4 output");
            int tracks = CountOccurrences(data, "trak");
            bool video = data.AsSpan().IndexOf("avc1"u8) >= 0;
            bool audio = data.AsSpan().IndexOf("mp4a"u8) >= 0;
            long duration = ReadMvhdDurationMs(data);
            return (tracks, video, audio, duration);
        }
        finally
        {
            try { if (File.Exists(probePath)) File.Delete(probePath); } catch (Exception) { }
        }
    }

    private static int CountOccurrences(byte[] data, string text)
    {
        byte[] pattern = Encoding.ASCII.GetBytes(text);
        int count = 0;
        int pos = 0;
        while (pos <= data.Length - pattern.Length)
        {
            int index = data.AsSpan(pos).IndexOf(pattern);
            if (index < 0) break;
            count++;
            pos += index + pattern.Length;
        }
        return count;
    }

    private static long ReadMvhdDurationMs(byte[] data)
    {
        int index = data.AsSpan().IndexOf("mvhd"u8);
        if (index < 0 || index + 24 > data.Length) return -1;
        int payload = index + 4;
        int version = data[payload];
        if (version == 0)
        {
            uint timescale = ReadU32(data, payload + 12);
            uint duration = ReadU32(data, payload + 16);
            if (timescale == 0) return -1;
            return (long)((ulong)duration * 1000 / timescale);
        }
        if (version == 1 && payload + 32 <= data.Length)
        {
            uint timescale = ReadU32(data, payload + 20);
            ulong duration = ((ulong)ReadU32(data, payload + 24) << 32) | ReadU32(data, payload + 28);
            if (timescale == 0) return -1;
            return (long)(duration * 1000 / timescale);
        }
        return -1;
    }

    private static uint ReadU32(byte[] data, int offset)
        => (uint)(data[offset] << 24 | data[offset + 1] << 16 | data[offset + 2] << 8 | data[offset + 3]);
}

internal sealed class InlineProgress : IProgress<long>
{
    private readonly Action<long> _action;
    internal InlineProgress(Action<long> action) => _action = action;
    public void Report(long value) => _action(value);
}

internal sealed class TestContext : IDisposable
{
    internal string Dir { get; }
    internal FakeNetwork Net { get; } = new();
    internal Dictionary<string, IPAddress[]> Dns { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal List<long> Progress { get; } = new();
    internal IProgress<long> ProgressReporter { get; }
    internal Action<long>? OnProgress;
    private int _tempCounter;

    internal TestContext(string caseDir)
    {
        Dir = Path.Combine(caseDir, "work");
        Directory.CreateDirectory(Dir);
        ProgressReporter = new InlineProgress(value =>
        {
            lock (Progress) Progress.Add(value);
            OnProgress?.Invoke(value);
        });
        SegmentedVideo.DnsOverride = ResolveAsync;
        SegmentedVideo.HttpOverride = Net.SendAsync;
    }

    internal string NextTempPath(string? name = null)
    {
        string fileName = (name ?? ("out" + (++_tempCounter))) + ".part";
        return Path.Combine(Dir, fileName);
    }

    private Task<IPAddress[]> ResolveAsync(Uri uri, CancellationToken ct)
    {
        string host = SegmentedUrl.NormalizedHost(uri);
        if (Dns.TryGetValue(host, out IPAddress[]? addresses)) return Task.FromResult(addresses);
        return Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") });
    }

    public void Dispose()
    {
        SegmentedVideo.DnsOverride = null;
        SegmentedVideo.HttpOverride = null;
    }
}

internal sealed class FakeResponse
{
    internal int Status = 200;
    internal byte[] Body = Array.Empty<byte>();
    internal long? DeclaredLength;
    internal bool OmitContentLength;
    internal int ChunkSize = int.MaxValue;
    internal long? ThrowAfterBytes;
    internal string? Location;
}

internal sealed class FakeNetwork
{
    private readonly Dictionary<string, FakeResponse> _routes = new(StringComparer.Ordinal);
    internal List<string> Requests { get; } = new();
    internal List<Dictionary<string, string>> RequestHeaders { get; } = new();

    internal FakeNetwork Map(string url, FakeResponse response)
    {
        lock (_routes) _routes[url] = response;
        return this;
    }

    internal FakeNetwork MapText(string url, string text)
        => Map(url, new FakeResponse { Body = Encoding.UTF8.GetBytes(text) });

    internal FakeNetwork MapBytes(string url, byte[] body)
        => Map(url, new FakeResponse { Body = body });

    internal FakeNetwork MapStatus(string url, int status)
        => Map(url, new FakeResponse { Status = status });

    internal FakeNetwork MapRedirect(string url, int status, string? location)
        => Map(url, new FakeResponse { Status = status, Location = location });

    internal void ClearRequests()
    {
        lock (Requests)
        {
            Requests.Clear();
            RequestHeaders.Clear();
        }
    }

    internal Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        string url = request.RequestUri!.AbsoluteUri;
        Dictionary<string, string> headers = new(StringComparer.OrdinalIgnoreCase);
        foreach (var header in request.Headers) headers[header.Key] = string.Join(",", header.Value);
        lock (Requests)
        {
            Requests.Add(url);
            RequestHeaders.Add(headers);
        }
        FakeResponse? spec;
        lock (_routes) _routes.TryGetValue(url, out spec);
        if (spec == null)
            return Task.FromResult(SimpleResponse(404, Encoding.UTF8.GetBytes("not found"), null, int.MaxValue, null));
        if (spec.Status is >= 300 and < 400)
        {
            HttpResponseMessage redirect = new((HttpStatusCode)spec.Status);
            if (spec.Location != null) redirect.Headers.TryAddWithoutValidation("Location", spec.Location);
            redirect.Content = new StreamContent(new MemoryStream(Array.Empty<byte>()));
            return Task.FromResult(redirect);
        }
        long? declared = spec.OmitContentLength ? null : (spec.DeclaredLength ?? spec.Body.Length);
        return Task.FromResult(SimpleResponse(spec.Status, spec.Body, declared, spec.ChunkSize, spec.ThrowAfterBytes));
    }

    private static HttpResponseMessage SimpleResponse(int status, byte[] body, long? declaredLength, int chunkSize,
        long? throwAfterBytes)
    {
        HttpResponseMessage message = new((HttpStatusCode)status);
        StreamContent content = new(new FakeReadStream(body, chunkSize, throwAfterBytes));
        if (declaredLength.HasValue) content.Headers.ContentLength = declaredLength.Value;
        message.Content = content;
        return message;
    }
}

internal sealed class FakeReadStream : Stream
{
    private readonly byte[] _data;
    private readonly int _chunkSize;
    private readonly long? _throwAfter;
    private int _position;

    internal FakeReadStream(byte[] data, int chunkSize, long? throwAfter)
    {
        _data = data;
        _chunkSize = chunkSize <= 0 ? int.MaxValue : chunkSize;
        _throwAfter = throwAfter;
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (_throwAfter.HasValue && _position >= _throwAfter.Value) throw new IOException("simulated network failure");
        if (_position >= _data.Length) return 0;
        int max = Math.Min(_chunkSize, count);
        if (_throwAfter.HasValue) max = (int)Math.Min(max, _throwAfter.Value - _position);
        if (max <= 0) return 0;
        int take = Math.Min(max, _data.Length - _position);
        Buffer.BlockCopy(_data, _position, buffer, offset, take);
        _position += take;
        return take;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
            return ValueTask.FromCanceled<int>(cancellationToken);
        if (_throwAfter.HasValue && _position >= _throwAfter.Value)
            return ValueTask.FromException<int>(new IOException("simulated network failure"));
        if (_position >= _data.Length) return ValueTask.FromResult(0);
        int max = Math.Min(_chunkSize, buffer.Length);
        if (_throwAfter.HasValue) max = (int)Math.Min(max, _throwAfter.Value - _position);
        if (max <= 0) return ValueTask.FromResult(0);
        int take = Math.Min(max, _data.Length - _position);
        _data.AsSpan(_position, take).CopyTo(buffer.Span);
        _position += take;
        return ValueTask.FromResult(take);
    }
}

internal static class Check
{
    internal static void True(bool condition, string what)
    {
        if (!condition) throw new Exception("Assertion failed: " + what);
    }

    internal static void Equal<T>(T expected, T actual, string what)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new Exception($"Assertion failed: {what}: expected '{expected}', got '{actual}'");
    }

    internal static void BytesEqual(byte[] expected, byte[] actual, string what)
    {
        if (expected.Length != actual.Length)
            throw new Exception($"Assertion failed: {what}: length expected {expected.Length}, got {actual.Length}");
        if (!expected.AsSpan().SequenceEqual(actual))
            throw new Exception($"Assertion failed: {what}: byte content differs");
    }

    internal static void SequenceEqual<T>(IEnumerable<T> expected, IEnumerable<T> actual, string what)
    {
        T[] e = expected.ToArray();
        T[] a = actual.ToArray();
        if (!e.SequenceEqual(a))
            throw new Exception($"Assertion failed: {what}: expected [{string.Join(", ", e)}], got [{string.Join(", ", a)}]");
    }

    internal static void FileAbsent(string path, string what)
    {
        if (File.Exists(path)) throw new Exception($"Assertion failed: {what}: file exists at {path}");
    }
}
