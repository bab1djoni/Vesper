using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using Vesper;

internal static class RewindTests
{
    private sealed class Origin : HttpMessageHandler
    {
        internal readonly byte[] Movie = new byte[5 << 20];
        internal int Calls;
        internal bool Offline;
        internal bool NoRange;
        internal string? Tag;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            if (Offline) throw new HttpRequestException("unexpected upstream read");
            if (request.RequestUri!.AbsolutePath.EndsWith(".m3u8"))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("#EXTM3U\n#EXT-X-TARGETDURATION:5\n#EXTINF:5,\npart.ts\n#EXT-X-ENDLIST\n")
                });
            if (request.Headers.Range == null || NoRange)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Movie) });
            var range = request.Headers.Range.Ranges.Single();
            int first = (int)range.From!.Value;
            int last = Math.Min((int)range.To!.Value, Movie.Length - 1);
            var content = new ByteArrayContent(Movie, first, last - first + 1);
            content.Headers.ContentRange = new ContentRangeHeaderValue(first, last, Movie.Length);
            var reply = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = content };
            if (Tag != null) reply.Headers.ETag = new EntityTagHeaderValue(Tag);
            return Task.FromResult(reply);
        }
    }

    internal static async Task RunAsync(Action<bool,string> check)
    {
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        var file = PlayerMedia.Resolve("https://media.example.org/fixture.mp4");
        var origin = new Origin();
        new Random(111).NextBytes(origin.Movie);
        await using var session = await RewindSession.TryOpenAsync(file, default, origin);
        check(session != null, "rewind MP4 range session");
        async Task<byte[]> Read(int start, int count)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, session!.Url);
            request.Headers.Range = new RangeHeaderValue(start, start + count - 1);
            using var response = await client.SendAsync(request);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadAsByteArrayAsync();
        }
        byte[] full = await Read(0, origin.Movie.Length);
        check(full.SequenceEqual(origin.Movie), "rewind MP4 across block boundaries and final partial block");
        int calls = origin.Calls;
        origin.Offline = true;
        byte[] rewind = await Read(200000, 320000);
        check(rewind.SequenceEqual(origin.Movie[200000..520000]) && origin.Calls == calls, "rewind MP4 without network");
        var changing = new Origin { Tag = "\"v1\"" };
        await using var unstable = await RewindSession.TryOpenAsync(file, default, changing);
        changing.Tag = "\"v2\"";
        using (var request = new HttpRequestMessage(HttpMethod.Get, unstable!.Url))
        {
            request.Headers.Range = new RangeHeaderValue(300000, 300100);
            try
            {
                using var response = await client.SendAsync(request);
                response.EnsureSuccessStatusCode();
            }
            catch (HttpRequestException) { }
            check(unstable.ReadFailed, "rewind rejects changed ETag");
        }
        var hls = new Origin();
        new Random(222).NextBytes(hls.Movie);
        await using var vod = await RewindSession.TryOpenAsync(PlayerMedia.Resolve("https://media.example.org/v.m3u8"), default, hls);
        string manifest = await client.GetStringAsync(vod!.Url);
        var segment = new Uri(new Uri(vod.Url), manifest.Split('\n').Single(s => s.EndsWith(".ts")));
        var pair = await Task.WhenAll(client.GetByteArrayAsync(segment), client.GetByteArrayAsync(segment));
        byte[] first = pair[0];
        check(pair[1].SequenceEqual(first) && hls.Calls == 2, "concurrent rewind requests share one segment fetch");
        hls.Offline = true;
        byte[] second = await client.GetByteArrayAsync(segment);
        check(first.SequenceEqual(hls.Movie) && second.SequenceEqual(first) && hls.Calls == 2, "rewind HLS segment without network");
        await using var plain = await RewindSession.TryOpenAsync(file, default, new Origin { NoRange = true });
        check(plain == null, "rewind unsupported range falls back to native playback");
        using var store = new RewindStore(10);
        store.Write(0, [1,2,3,4,5]);
        store.Write(1, [6,7,8,9]);
        store.Write(2, [10,11,12]);
        check(store.Read(0) == null && store.Read(1)![0] == 6 && store.Read(2)![2] == 12, "rewind disk wrap and eviction");
    }
}
