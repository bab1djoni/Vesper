using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Reflection.Emit;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LibVLCSharp.Shared;
using LibVLCSharp.WPF;
using VlcMediaPlayer = LibVLCSharp.Shared.MediaPlayer;

namespace System.Runtime.CompilerServices
{
    [AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
    internal sealed class IgnoresAccessChecksToAttribute : Attribute
    {
        public IgnoresAccessChecksToAttribute(string assemblyName) { AssemblyName = assemblyName; }
        public string AssemblyName { get; }
    }
}

namespace Vesper.DesktopSmoke
{
    /// <summary>Public bridge called from the test-only dynamic DownloadBackend subclass.</summary>
    public static class VariantMediaFakeTransport
    {
        private static readonly object Gate = new();
        private static FakeHttpsTransport? _active;

        internal static void Install(FakeHttpsTransport transport)
        {
            lock (Gate) _active = transport;
        }

        internal static void Uninstall()
        {
            lock (Gate) _active = null;
        }

        public static HttpMessageHandler CreatePublicHandler()
        {
            FakeHttpsTransport? active;
            lock (Gate) active = _active;
            if (active is null)
                throw new InvalidOperationException("Deterministic fake HTTPS transport is not installed.");
            return new FakeHttpsHandler(active);
        }
    }

    internal sealed record VariantHttpRequest(string Method, string Url, string Accept, string Range, string UserAgent);

    internal sealed class FakeHttpsTransport
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, byte[]> _routes = new(StringComparer.Ordinal);
        private readonly List<VariantHttpRequest> _requests = new();

        public void AddRoute(string url, byte[] body)
        {
            lock (_gate) _routes[url] = body;
        }

        public VariantHttpRequest[] RequestsSnapshot()
        {
            lock (_gate) return _requests.ToArray();
        }

        public HttpResponseMessage Handle(HttpRequestMessage request)
        {
            string url = request.RequestUri?.AbsoluteUri ?? string.Empty;
            string method = request.Method?.Method ?? string.Empty;
            string accept = request.Headers.Accept.Count == 0
                ? string.Empty
                : string.Join(",", request.Headers.Accept.Select(a => a.ToString()));
            string range = request.Headers.Range?.ToString() ?? string.Empty;
            string ua = request.Headers.UserAgent.Count == 0
                ? string.Empty
                : string.Join(",", request.Headers.UserAgent.Select(a => a.ToString()));

            byte[]? body;
            lock (_gate)
            {
                _requests.Add(new VariantHttpRequest(method, url, accept, range, ua));
                _routes.TryGetValue(url, out body);
            }

            if (body is null)
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound)
                {
                    Content = new StringContent("not found"),
                    RequestMessage = request,
                };
            }

            var content = new ByteArrayContent(body);
            content.Headers.ContentType = new MediaTypeHeaderValue("video/mp4");
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = content,
                RequestMessage = request,
            };
        }
    }

    internal sealed class FakeHttpsHandler : HttpMessageHandler
    {
        private readonly FakeHttpsTransport _transport;

        public FakeHttpsHandler(FakeHttpsTransport transport) => _transport = transport;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(_transport.Handle(request));
        }
    }

    internal sealed record VariantRowUi(
        object Row,
        string Label,
        string Secondary,
        string AutomationName,
        string DownloadAutomationName,
        string OptionUrl,
        Button PlayButton,
        Button DownloadButton,
        Rect PlayBounds,
        Rect DownloadBounds);

    internal sealed record VariantRowsUi(IList Rows, List<VariantRowUi> Items);

    internal sealed record VariantPlayResult(
        bool Attached,
        bool Closed,
        bool Muted,
        bool Playing,
        bool HasVideoOutput,
        bool SnapshotOk,
        bool ErrorVisible,
        bool SourceMatches,
        long MaxTimeMs,
        long DurationMs,
        long PlayerPositionMs,
        PngStats? Snapshot,
        string SourceUrl,
        string ExpectedUrl,
        string Title,
        string Meta,
        string ErrorTitle,
        string ErrorText,
        string Toast,
        string Detail);

    internal sealed record VariantDownloadResult(
        bool Added,
        bool Terminal,
        bool Completed,
        bool Failed,
        string Title,
        string Subtitle,
        string StatusText,
        string State,
        string FilePath,
        long BytesReceived,
        long TotalBytes,
        string Detail);

    internal sealed record VariantReference(int Status, long Length, string Sha256, string ContentType, byte[] Bytes);

    internal sealed partial class SmokeRunner
    {
        private const string VariantLabelA = "Дубляж";
        private const string VariantStudioA = "Кириллица";
        private const string VariantLabelB = "Оригинал";
        private const string VariantStudioB = "Original";
        private const string VariantFirstHttps = "https://media.example.org/variant-first-not-played.mp4?token=qa-first-secret";
        private const string VariantChosenHttps = "https://media.example.org/variant-chosen-b.mp4?token=qa-chosen-secret";
        private const string VariantLiveUrl = "https://interactive-examples.mdn.mozilla.net/media/cc0-videos/flower.mp4";

        private static Task<string> VariantCatalogBlocked<TKind>(string _, TKind __, CancellationToken ___)
            => Task.FromException<string>(new IOException("catalog network disabled by variant-media smoke"));

        private static Task<bool> VariantImageBlocked(string _, CancellationToken __)
            => Task.FromResult(false);

        private void RunVariantMedia(Assembly vesper, bool live)
        {
            string mode = live ? "live" : "deterministic";
            Log.Line($"--- variant media ({mode}) ---");
            Log.Line("variant_mode=" + mode + "; deterministic=loopback HTTP Range native + fake HTTPS DownloadManager; live=real MDN CC0 HTTPS through real player/backend");
            CheckIsolation(vesper, "variant-isolation-data-dir");

            string fixtureDir = Path.Combine(_isolatedDir, "variant-fixtures");
            Directory.CreateDirectory(fixtureDir);
            string downloadsDir = Path.Combine(_isolatedDir, live ? "variant-live-downloads" : "variant-downloads");
            string catalogCache = Path.Combine(_isolatedDir, "catalog");
            Directory.CreateDirectory(catalogCache);
            Environment.SetEnvironmentVariable("VESPER_CATALOG_CACHE", catalogCache);

            string snapshotName = live ? "variant-media-live-play.png" : "variant-media-play.png";
            string snapshotPath = Path.Combine(_opt.OutputDir, snapshotName);
            if (File.Exists(snapshotPath)) { try { File.Delete(snapshotPath); } catch { } }

            var catalogType = vesper.GetType("Vesper.CatalogHttp", true)!;
            var networkProp = catalogType.GetProperty("NetworkOverride", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            var imageProp = catalogType.GetProperty("ImageCheckOverride", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            Delegate? blockNetwork = null, blockImage = null;
            PropertyInfo? pageProp = null, probeProp = null, discoveryProp = null;
            MethodInfo? resetCache = null;
            Window? window = null;
            bool closed = false;
            FakeHttpsTransport? fake = null;
            LoopbackRangeServer? serverA = null, serverB = null;
            string defaultDownloadsDir = string.Empty;
            string defaultDownloadsBefore = string.Empty;

            try
            {
                defaultDownloadsDir = (string?)vesper.GetType("Vesper.DownloadFiles", true)!
                    .GetProperty("DefaultDirectory", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!
                    .GetValue(null) ?? string.Empty;
                defaultDownloadsBefore = SnapshotVariantDirectory(defaultDownloadsDir);

                // Isolate the main catalog and artwork checks; live mode leaves only player/download real.
                if (networkProp != null && imageProp != null)
                {
                    var catalogKindType = networkProp.PropertyType.GetGenericArguments()[1];
                    var blockedMethod = typeof(SmokeRunner)
                        .GetMethod(nameof(VariantCatalogBlocked), BindingFlags.Static | BindingFlags.NonPublic)!
                        .MakeGenericMethod(catalogKindType);
                    blockNetwork = Delegate.CreateDelegate(networkProp.PropertyType, blockedMethod);
                    blockImage = Delegate.CreateDelegate(imageProp.PropertyType,
                        typeof(SmokeRunner).GetMethod(nameof(VariantImageBlocked), BindingFlags.Static | BindingFlags.NonPublic)!);
                    networkProp.SetValue(null, blockNetwork);
                    imageProp.SetValue(null, blockImage);
                    catalogType.GetMethod("ClearMemory", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)?.Invoke(null, null);
                    Log.Line("variant_catalog_network=blocked(test seam); catalog_cache=" + catalogCache);
                }
                else
                {
                    Warn("variant-catalog-hooks", "CatalogHttp.NetworkOverride/ImageCheckOverride not found");
                }

                byte[]? bytesA = null, bytesB = null;
                if (!live)
                {
                    (bytesA, bytesB) = PrepareVariantFixtures(vesper, fixtureDir);
                    fake = new FakeHttpsTransport();
                    fake.AddRoute(VariantFirstHttps, bytesA);
                    fake.AddRoute(VariantChosenHttps, bytesB);
                    VariantMediaFakeTransport.Install(fake);
                }

                var cinemaType = vesper.GetType("Vesper.CinemaPlayback", true)!;
                pageProp = cinemaType.GetProperty("PageFetchOverride", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!;
                probeProp = cinemaType.GetProperty("MediaProbeOverride", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!;
                discoveryProp = cinemaType.GetProperty("OptionsDiscoveryOverride", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!;
                resetCache = cinemaType.GetMethod("ResetPrepareCacheForTests", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!;

                var pageResponseType = pageProp.PropertyType.GetGenericArguments()[2].GetGenericArguments()[0];
                var probeStatusType = probeProp.PropertyType.GetGenericArguments()[2].GetGenericArguments()[0];
                var discoveryTaskType = discoveryProp.PropertyType.GetGenericArguments()[2];
                var discoveryResultType = discoveryTaskType.GetGenericArguments()[0];
                var preparationType = discoveryProp.PropertyType.GetGenericArguments()[0];
                var pageDelegate = CreateOverrideDelegate(pageProp, nameof(OverrideStringValue), pageResponseType);
                var probeDelegate = CreateOverrideDelegate(probeProp, nameof(OverrideUriValue), probeStatusType);
                var discoveryDelegate = CreateOverrideDelegate(discoveryProp, nameof(OverrideDiscoveryValue), discoveryResultType, preparationType);

                const string pageHtml = "{\"is_trailer\":false,\"kp_id\":424242,\"slug\":\"qa-variant-film\",\"duration_ms\":2700000}";
                _pageOverrideValue = CreateVesper(vesper, "CinemaPlayback+CinemaPageResponse", 200, pageHtml);
                _probeOverrideValue = Enum.Parse(probeStatusType, "Ok");
                _discoveryOverrideValue = null;
                pageProp.SetValue(null, pageDelegate);
                probeProp.SetValue(null, probeDelegate);
                discoveryProp.SetValue(null, discoveryDelegate);
                resetCache.Invoke(null, null);
                Log.Line("variant_hooks=page/probe/discovery active (no discovery network)");

                window = CreateVariantWindow(vesper, out closed);
                if (window == null)
                    return;

                object backend = live
                    ? CreateVariantLiveBackend(vesper, window)
                    : CreateVariantDeterministicBackend(vesper);
                object manager = InstallVariantDownloadManager(vesper, window, backend, downloadsDir);
                Check("variant-download-manager-injected",
                    ReferenceEquals(FindField(window.GetType(), "_downloadManager")?.GetValue(window), manager)
                    && string.Equals(ReadPropString(manager, "DownloadDirectory"), downloadsDir, StringComparison.OrdinalIgnoreCase),
                    $"backend={(live ? "LiveDownloadBackend" : "test-only DownloadBackend subclass")}; manager_dir=\"{ReadPropString(manager, "DownloadDirectory")}\"; expected=\"{downloadsDir}\"");

                SetupVariantDetail(vesper, window);

                string initialBUrl = live ? VariantLiveUrl : VariantChosenHttps;
                Array initialOptions = MakeVariantOptions(vesper, VariantFirstHttps, initialBUrl);
                var rows1 = LoadVariantRows(window, vesper, initialOptions, resetCache, "initial");
                CheckVariantRows(rows1, "initial", initialBUrl);

                if (live)
                {
                    // Real MDN URL in the second row: real WPF play button -> real native LibVLC over HTTPS.
                    var play = RunVariantPlayback(window, vesper, rows1.Items[1].PlayButton, VariantLiveUrl, snapshotPath, live: true);
                    CheckVariantPlayback(play, "live");
                    Check("variant-live-first-not-played",
                        play.SourceMatches && string.Equals(rows1.Items[0].OptionUrl, VariantFirstHttps, StringComparison.Ordinal)
                        && !string.Equals(rows1.Items[1].OptionUrl, VariantFirstHttps, StringComparison.Ordinal),
                        $"first_row_url=\"{rows1.Items[0].OptionUrl}\"; selected_row_url=\"{rows1.Items[1].OptionUrl}\"; player_source=\"{play.SourceUrl}\"");

                    // Real WPF download button -> real DownloadManager/LiveDownloadBackend/DownloadHttp.
                    var dl = RunVariantDownload(window, vesper, rows1.Items[1].DownloadButton, downloadsDir, 150000);
                    CheckVariantDownloadBasic(dl, "live");
                    VerifyLiveDownload(dl, downloadsDir, VariantLiveUrl);
                    try { CloseDownloadsWindowsForShutdown(); } catch { }

                    // Reload rows (hooks only; no network) and prove old row buttons are stale.
                    Array reloadOptions = MakeVariantOptions(vesper, VariantFirstHttps, VariantLiveUrl);
                    var rows2 = LoadVariantRows(window, vesper, reloadOptions, resetCache, "reload");
                    CheckVariantRows(rows2, "reload", VariantLiveUrl);
                    Check("variant-reload-created-new-rows-live",
                        !ReferenceEquals(rows1.Items[1].Row, rows2.Items[1].Row)
                        && !rows2.Rows.Contains(rows1.Items[1].Row)
                        && !ReferenceEquals(rows1.Items[0].Row, rows2.Items[0].Row),
                        $"old_row={rows1.Items[1].Row.GetHashCode()}; new_row={rows2.Items[1].Row.GetHashCode()}; old_in_new_list={rows2.Rows.Contains(rows1.Items[1].Row)}");
                    CheckVariantStaleRow(window, vesper, rows1.Items[1], manager, fake, serverB: null, "live");

                    CheckVariantPersistence(new[]
                    {
                        VariantLiveUrl,
                        "interactive-examples.mdn.mozilla.net",
                        "flower.mp4",
                        "interactive-examples",
                    }, "live");
                }
                else
                {
                    // Bind the two already displayed rows to loopback HTTP Range transports (keeps row
                    // selection metadata and object identity; both were verified as HTTPS options first).
                    using var loopbackA = new LoopbackRangeServer(bytesA!, "video/mp4", "variant-default-a.mp4");
                    using var loopbackB = new LoopbackRangeServer(bytesB!, "video/mp4", "variant-chosen-b.mp4");
                    serverA = loopbackA;
                    serverB = loopbackB;
                    Log.Line($"variant_loopback_a url={loopbackA.Url} bytes={bytesA!.Length}");
                    Log.Line($"variant_loopback_b url={loopbackB.Url} bytes={bytesB!.Length}");
                    Check("variant-loopback-fixtures-are-http-loopback",
                        loopbackA.Url.StartsWith("http://127.0.0.1:", StringComparison.Ordinal)
                        && loopbackB.Url.StartsWith("http://127.0.0.1:", StringComparison.Ordinal)
                        && !string.Equals(loopbackA.Url, loopbackB.Url, StringComparison.Ordinal),
                        $"a={loopbackA.Url}; b={loopbackB.Url}");

                    BindVariantRowTransport(vesper, window, rows1.Rows, 0, VariantLabelA, loopbackA.Url, 1080, VariantStudioA);
                    BindVariantRowTransport(vesper, window, rows1.Rows, 1, VariantLabelB, loopbackB.Url, 720, VariantStudioB);
                    Check("variant-selected-row-bound-loopback",
                        string.Equals(rows1.Items[1].OptionUrl, VariantChosenHttps, StringComparison.Ordinal)
                        && string.Equals(ReadOptionUrl(rows1.Items[1].Row), loopbackB.Url, StringComparison.Ordinal)
                        && string.Equals(ReadOptionUrl(rows1.Items[0].Row), loopbackA.Url, StringComparison.Ordinal),
                        $"selected_row_verified_url=\"{rows1.Items[1].OptionUrl}\"; bound_selected=\"{ReadOptionUrl(rows1.Items[1].Row)}\"; bound_default=\"{ReadOptionUrl(rows1.Items[0].Row)}\"");

                    var play = RunVariantPlayback(window, vesper, rows1.Items[1].PlayButton, loopbackB.Url, snapshotPath, live: false);
                    CheckVariantPlayback(play, "deterministic");
                    Check("variant-play-selected-source-loopback",
                        play.SourceMatches
                        && loopbackB.RequestCount > 0
                        && loopbackB.RangeRequestCount > 0
                        && loopbackA.RequestCount == 0,
                        $"player_source=\"{play.SourceUrl}\"; expected=\"{loopbackB.Url}\"; requests_a={loopbackA.RequestCount}; requests_b={loopbackB.RequestCount}; range_b={loopbackB.RangeRequestCount}");

                    // Reload options via the real quality/voice button using HTTPS options; rows become stale.
                    Array reloadOptions = MakeVariantOptions(vesper, VariantFirstHttps, VariantChosenHttps);
                    var rows2 = LoadVariantRows(window, vesper, reloadOptions, resetCache, "reload");
                    CheckVariantRows(rows2, "reload", VariantChosenHttps);
                    Check("variant-reload-created-new-rows",
                        !ReferenceEquals(rows1.Items[1].Row, rows2.Items[1].Row)
                        && !rows2.Rows.Contains(rows1.Items[1].Row)
                        && !ReferenceEquals(rows1.Items[0].Row, rows2.Items[0].Row),
                        $"old_row={rows1.Items[1].Row.GetHashCode()}; new_row={rows2.Items[1].Row.GetHashCode()}; old_in_new_list={rows2.Rows.Contains(rows1.Items[1].Row)}");

                    CheckVariantStaleRow(window, vesper, rows1.Items[1], manager, fake, loopbackB, "deterministic");

                    // Real WPF download button on the second row -> actual DownloadManager with fake HTTPS transport.
                    long reqBefore = fake!.RequestsSnapshot().Length;
                    var dl = RunVariantDownload(window, vesper, rows2.Items[1].DownloadButton, downloadsDir, 20000);
                    CheckVariantDownloadBasic(dl, "deterministic");
                    VerifyDeterministicDownload(dl, downloadsDir, fake, reqBefore, bytesA, bytesB);

                    CheckVariantPersistence(new[]
                    {
                        VariantChosenHttps,
                        "qa-chosen-secret",
                        "media.example.org",
                        "variant-chosen-b",
                        loopbackB.Url,
                        "127.0.0.1",
                    }, "deterministic");
                }

                string defaultDownloadsAfter = SnapshotVariantDirectory(defaultDownloadsDir);
                Check("variant-default-downloads-untouched",
                    string.Equals(defaultDownloadsBefore, defaultDownloadsAfter, StringComparison.Ordinal),
                    $"default_dir=\"{defaultDownloadsDir}\"; before={ShortVariantSnapshot(defaultDownloadsBefore)}; after={ShortVariantSnapshot(defaultDownloadsAfter)}");

                int dispNow = DispatcherExceptionCount();
                Check("variant-dispatcher-clean", dispNow == 0, $"{dispNow} unhandled dispatcher exception(s)");
            }
            catch (Exception ex)
            {
                Fail("variant-media-" + mode, Describe(ex));
            }
            finally
            {
                if (window != null)
                {
                    try
                    {
                        if (IsVariantPlaybackActive(vesper, window))
                            StopVariantPlayback(vesper, window);
                    }
                    catch { }
                    try { CloseDownloadsWindowsForShutdown(); } catch { }
                    try
                    {
                        if (!closed && window.IsVisible)
                        {
                            window.Close();
                            PumpUntil(() => closed || !window.IsVisible, TimeSpan.FromMilliseconds(8000));
                            PumpFor(TimeSpan.FromMilliseconds(250));
                        }
                    }
                    catch { }
                }
                try { serverA?.Dispose(); } catch { }
                try { serverB?.Dispose(); } catch { }
                try { VariantMediaFakeTransport.Uninstall(); } catch { }
                _pageOverrideValue = null;
                _probeOverrideValue = null;
                _discoveryOverrideValue = null;
                _pageOverrideTask = null;
                _discoveryOverrideTask = null;
                try { pageProp?.SetValue(null, null); } catch { }
                try { probeProp?.SetValue(null, null); } catch { }
                try { discoveryProp?.SetValue(null, null); } catch { }
                try { networkProp?.SetValue(null, null); } catch { }
                try { imageProp?.SetValue(null, null); } catch { }
                try { resetCache?.Invoke(null, null); } catch { }
            }
        }

        // -----------------------------------------------------------------
        // Fixtures
        // -----------------------------------------------------------------

        private (byte[] A, byte[] B) PrepareVariantFixtures(Assembly vesper, string fixtureDir)
        {
            string sourceDir = Path.Combine(AppContext.BaseDirectory, "fixtures");
            byte[] init = File.ReadAllBytes(Path.Combine(sourceDir, "fmp4", "init.mp4"));
            byte[] seg0 = File.ReadAllBytes(Path.Combine(sourceDir, "fmp4", "seg0.m4s"));
            byte[] seg1 = File.ReadAllBytes(Path.Combine(sourceDir, "fmp4", "seg1.m4s"));
            byte[] ts0 = File.ReadAllBytes(Path.Combine(sourceDir, "ts", "seg0.ts"));
            byte[] ts1 = File.ReadAllBytes(Path.Combine(sourceDir, "ts", "seg1.ts"));

            byte[] a = ConcatVariantBytes(init, seg0, seg1);
            string aPath = Path.Combine(fixtureDir, "variant-a-fragmented.mp4");
            File.WriteAllBytes(aPath, a);
            bool aSignature = a.Length > 12 && a[4] == (byte)'f' && a[5] == (byte)'t' && a[6] == (byte)'y' && a[7] == (byte)'p';
            Check("variant-fixture-a-mp4", aSignature && a.AsSpan().IndexOf("moov"u8) >= 0 && a.AsSpan().IndexOf("mdat"u8) >= 0,
                $"bytes={a.Length}; sha256={VariantSha256(a)}; ftyp={aSignature}");

            string tsPath = Path.Combine(fixtureDir, "variant-b-input.ts");
            File.WriteAllBytes(tsPath, ConcatVariantBytes(ts0, ts1));
            string bPath = Path.Combine(fixtureDir, "variant-b-remuxed.mp4");
            if (File.Exists(bPath)) File.Delete(bPath);
            var remuxer = vesper.GetType("Vesper.SegmentedRemuxer", true)!;
            var remux = remuxer.GetMethod("RemuxTsToMp4Async", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!;
            try
            {
                Task task = (Task)remux.Invoke(null, new object[] { tsPath, bPath, CancellationToken.None })!;
                task.GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException("Bundled VLC remux of TS fixture failed: " + Describe(ex));
            }
            byte[] b = File.ReadAllBytes(bPath);
            bool bSignature = b.Length > 12 && b[4] == (byte)'f' && b[5] == (byte)'t' && b[6] == (byte)'y' && b[7] == (byte)'p';
            Check("variant-fixture-b-mp4", bSignature && b.AsSpan().IndexOf("moov"u8) >= 0 && b.AsSpan().IndexOf("mdat"u8) >= 0,
                $"bytes={b.Length}; sha256={VariantSha256(b)}; ftyp={bSignature}");
            Check("variant-fixtures-distinct", a.Length != b.Length || !a.AsSpan().SequenceEqual(b),
                $"a={a.Length}/{VariantSha256(a)[..16]}; b={b.Length}/{VariantSha256(b)[..16]}");
            Log.Line($"variant_fixture_a path={aPath} bytes={a.Length} sha256={VariantSha256(a)}");
            Log.Line($"variant_fixture_b path={bPath} bytes={b.Length} sha256={VariantSha256(b)}");
            return (a, b);
        }

        private static byte[] ConcatVariantBytes(params byte[][] parts)
        {
            byte[] all = new byte[parts.Sum(p => p.Length)];
            int offset = 0;
            foreach (byte[] part in parts)
            {
                Buffer.BlockCopy(part, 0, all, offset, part.Length);
                offset += part.Length;
            }
            return all;
        }

        private static string VariantSha256(byte[] data) => Convert.ToHexString(SHA256.HashData(data));

        // -----------------------------------------------------------------
        // Test-only backend / download manager injection
        // -----------------------------------------------------------------

        private static object CreateVariantDeterministicBackend(Assembly vesper)
        {
            Type backendType = vesper.GetType("Vesper.DownloadBackend", true)!;
            var ab = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("VesperVariantMediaTestBackend"), AssemblyBuilderAccess.Run);
            var attrType = typeof(System.Runtime.CompilerServices.IgnoresAccessChecksToAttribute);
            var attrCtor = attrType.GetConstructor(new[] { typeof(string) })!;
            ab.SetCustomAttribute(new CustomAttributeBuilder(attrCtor, new object[] { "Vesper" }));
            var mb = ab.DefineDynamicModule("VesperVariantMediaTestBackend");
            var tb = mb.DefineType("VesperVariantMediaTestBackend.DeterministicBackend",
                TypeAttributes.Public | TypeAttributes.Class, backendType);

            var baseCtor = backendType.GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
                null, Type.EmptyTypes, null) ?? throw new MissingMethodException("DownloadBackend()");
            var ctor = tb.DefineConstructor(MethodAttributes.Public, CallingConventions.Standard, Type.EmptyTypes);
            var cil = ctor.GetILGenerator();
            cil.Emit(OpCodes.Ldarg_0);
            cil.Emit(OpCodes.Call, baseCtor);
            cil.Emit(OpCodes.Ret);

            var createBase = backendType.GetMethod("CreatePublicHttpHandler",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;
            var createMethod = tb.DefineMethod("CreatePublicHttpHandler",
                MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.HideBySig | MethodAttributes.NewSlot,
                createBase.ReturnType, Type.EmptyTypes);
            var il = createMethod.GetILGenerator();
            il.Emit(OpCodes.Call, typeof(VariantMediaFakeTransport)
                .GetMethod(nameof(VariantMediaFakeTransport.CreatePublicHandler), BindingFlags.Public | BindingFlags.Static)!);
            il.Emit(OpCodes.Ret);
            tb.DefineMethodOverride(createMethod, createBase);

            foreach (var abstractMethod in backendType
                         .GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                         .Where(m => m.IsAbstract))
            {
                var parameters = abstractMethod.GetParameters();
                var om = tb.DefineMethod(abstractMethod.Name,
                    MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.HideBySig | MethodAttributes.NewSlot,
                    abstractMethod.ReturnType, parameters.Select(p => p.ParameterType).ToArray());
                var oil = om.GetILGenerator();
                oil.Emit(OpCodes.Newobj, typeof(NotSupportedException).GetConstructor(Type.EmptyTypes)!);
                oil.Emit(OpCodes.Throw);
                tb.DefineMethodOverride(om, abstractMethod);
            }

            var autoProp = backendType.GetProperty("AutoShowWindow",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (autoProp?.GetGetMethod(true) is { } autoGetter)
            {
                var gm = tb.DefineMethod("get_AutoShowWindow",
                    MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.HideBySig |
                    MethodAttributes.SpecialName | MethodAttributes.NewSlot,
                    typeof(bool), Type.EmptyTypes);
                var gil = gm.GetILGenerator();
                gil.Emit(OpCodes.Ldc_I4_0);
                gil.Emit(OpCodes.Ret);
                tb.DefineMethodOverride(gm, autoGetter);
            }

            Type fakeType = tb.CreateType() ?? throw new InvalidOperationException("CreateType returned null");
            return Activator.CreateInstance(fakeType) ?? throw new InvalidOperationException("backend instance failed");
        }

        private static object CreateVariantLiveBackend(Assembly vesper, Window window)
        {
            Type backendType = vesper.GetType("Vesper.DownloadBackend", true)!;
            var createLive = backendType.GetMethod("CreateLive",
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(Window) }, null)
                ?? throw new MissingMethodException("DownloadBackend.CreateLive(Window)");
            return createLive.Invoke(null, new object[] { window })!;
        }

        private static object InstallVariantDownloadManager(Assembly vesper, Window window, object backend, string downloadsDir)
        {
            Type dmType = vesper.GetType("Vesper.DownloadManager", true)!;
            Type backendType = vesper.GetType("Vesper.DownloadBackend", true)!;
            var ctor = dmType.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .FirstOrDefault(c =>
                {
                    var p = c.GetParameters();
                    return p.Length == 3 && p[0].ParameterType == typeof(Window)
                        && p[1].ParameterType == backendType && p[2].ParameterType == typeof(string);
                }) ?? throw new MissingMethodException("DownloadManager(Window, DownloadBackend, string)");
            object manager = ctor.Invoke(new object?[] { window, backend, downloadsDir });
            var field = FindField(window.GetType(), "_downloadManager")
                ?? throw new MissingFieldException("MainWindow._downloadManager");
            field.SetValue(window, manager);
            return manager;
        }

        // -----------------------------------------------------------------
        // Real MainWindow setup / real rows / real buttons
        // -----------------------------------------------------------------

        private Window? CreateVariantWindow(Assembly vesper, out bool closed)
        {
            closed = false;
            var windowType = vesper.GetType("Vesper.MainWindow", false);
            if (windowType == null || !typeof(Window).IsAssignableFrom(windowType))
            {
                Fail("variant-mainwindow-type", "Vesper.MainWindow Window type not found");
                return null;
            }
            Window? window;
            try
            {
                window = (Window?)Activator.CreateInstance(windowType);
            }
            catch (Exception ex)
            {
                Fail("variant-mainwindow-create", Describe(ex));
                return null;
            }
            if (window == null)
            {
                Fail("variant-mainwindow-create", "Activator.CreateInstance returned null");
                return null;
            }

            bool loaded = false;
            bool closedFlag = false;
            window.Loaded += (_, _) => loaded = true;
            window.Closed += (_, _) => closedFlag = true;
            window.ShowInTaskbar = false;
            window.ShowActivated = false;
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.WindowState = WindowState.Normal;
            window.Left = -32000;
            window.Top = -32000;
            window.Width = 1280;
            window.Height = 800;
            try
            {
                window.Show();
                if (Application.Current != null)
                    DetachVesperErrorDialog(Application.Current, Application.Current.GetType());
            }
            catch (Exception ex)
            {
                Fail("variant-mainwindow-show", Describe(ex));
                return null;
            }
            bool gotLoaded = PumpUntil(() => loaded || closedFlag, TimeSpan.FromMilliseconds(12000));
            closed = closedFlag;
            Log.Line($"variant_mainwindow type={window.GetType().FullName} loaded={gotLoaded} visible={window.IsVisible} left={window.Left:F0} top={window.Top:F0} width={window.ActualWidth:F0} height={window.ActualHeight:F0}");
            Check("variant-mainwindow-loaded-offscreen", gotLoaded && loaded && window.IsVisible && window.Left <= -10000 && window.Top <= -10000,
                $"loaded={loaded}; visible={window.IsVisible}; left={window.Left}; top={window.Top}");
            if (!gotLoaded || closedFlag)
            {
                closed = closedFlag;
                return null;
            }

            // Let startup async error work settle while catalog is blocked; detail state is set explicitly.
            PumpFor(TimeSpan.FromMilliseconds(250));
            try { window.UpdateLayout(); } catch { }
            return window;
        }

        private void SetupVariantDetail(Assembly vesper, Window window)
        {
            var film = CreateVesper(vesper, "Film", "zona/movies/qa-variant-film", "QA Variant", "", 2024, false, false, "", "", "", 7.5, 0, 1, 0, 0);
            FindField(window.GetType(), "_detailFilm")!.SetValue(window, film);
            FindField(window.GetType(), "_detailClosing")!.SetValue(window, false);
            FindField(window.GetType(), "_isClosing")!.SetValue(window, false);
            FindField(window.GetType(), "_selectedSeason")!.SetValue(window, 0);
            FindField(window.GetType(), "_selectedEpisode")!.SetValue(window, 0);
            var openField = FindField(window.GetType(), "_detailOpenVersion")!;
            openField.SetValue(window, (int)openField.GetValue(window)! + 1);
            InvokePrivate(window, "ResetOnlineUi");
            InvokePrivate(window, "SwitchSourcePanel", "online");
            var overlay = FindNamed<UIElement>(window, "DetailOverlay");
            var card = FindNamed<UIElement>(window, "DetailSourceOptionsCard");
            if (overlay == null || card == null)
                throw new MissingMemberException("DetailOverlay or DetailSourceOptionsCard not found");
            overlay.Visibility = Visibility.Visible;
            if (overlay is UIElement ui) ui.IsHitTestVisible = true;
            card.Visibility = Visibility.Visible;
            try { InvokePrivate(window, "UpdateDetailSizing"); } catch { }
            try { window.UpdateLayout(); } catch { }
            PumpFor(TimeSpan.FromMilliseconds(150));
            Check("variant-detail-online-ready",
                _currentSourceTabValue(window) == "online"
                && FindNamed<UIElement>(window, "OnlinePanel")?.Visibility == Visibility.Visible
                && card.Visibility == Visibility.Visible,
                $"tab={_currentSourceTabValue(window)}; options_card={card.Visibility}");
        }

        private static string _currentSourceTabValue(Window window)
            => FindField(window.GetType(), "_currentSourceTab")?.GetValue(window) as string ?? string.Empty;

        private static Array MakeVariantOptions(Assembly vesper, string urlA, string urlB)
        {
            var streamType = vesper.GetType("Vesper.StreamOption", true)!;
            var array = Array.CreateInstance(streamType, 2);
            array.SetValue(CreateVesper(vesper, "StreamOption", VariantLabelA, urlA, 1080, VariantStudioA), 0);
            array.SetValue(CreateVesper(vesper, "StreamOption", VariantLabelB, urlB, 720, VariantStudioB), 1);
            return array;
        }

        private VariantRowsUi LoadVariantRows(Window window, Assembly vesper, Array options, MethodInfo resetCache, string stage)
        {
            _discoveryOverrideValue = options;
            try { resetCache.Invoke(null, null); } catch { }
            var quality = FindNamed<Button>(window, "QualityVoiceButton")
                ?? throw new MissingMemberException("QualityVoiceButton not found");
            try { window.UpdateLayout(); } catch { }
            PumpFor(TimeSpan.FromMilliseconds(80));
            bool clickable = quality.IsVisible && quality.IsEnabled;
            Check($"variant-load-button-{stage}", clickable,
                $"visible={quality.IsVisible}; enabled={quality.IsEnabled}; actual={quality.ActualWidth:0.#}x{quality.ActualHeight:0.#}");
            if (!clickable)
                throw new InvalidOperationException($"QualityVoiceButton not clickable for {stage}");
            quality.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

            bool loaded = PumpUntil(() =>
            {
                try { window.UpdateLayout(); } catch { }
                var rows = FindField(window.GetType(), "_onlineRows")?.GetValue(window) as IList;
                var content = FindNamed<UIElement>(window, "OnlineContentPanel");
                var list = FindNamed<ItemsControl>(window, "OnlineOptionsList");
                return rows?.Count == 2 && content?.Visibility == Visibility.Visible && list?.Visibility == Visibility.Visible;
            }, TimeSpan.FromMilliseconds(10000));
            if (!loaded)
            {
                var rows = FindField(window.GetType(), "_onlineRows")?.GetValue(window) as IList;
                string errTitle = FindNamed<TextBlock>(window, "OnlineErrorTitle")?.Text ?? string.Empty;
                string errHint = FindNamed<TextBlock>(window, "OnlineErrorHint")?.Text ?? string.Empty;
                var content = FindNamed<UIElement>(window, "OnlineContentPanel");
                var error = FindNamed<UIElement>(window, "OnlineErrorPanel");
                throw new InvalidOperationException(
                    $"rows did not load for {stage}: rows={rows?.Count}; content={content?.Visibility}; error={error?.Visibility}; title=\"{errTitle}\"; hint=\"{errHint}\"");
            }

            bool containers = PumpUntil(() =>
            {
                try { window.UpdateLayout(); } catch { }
                DoEvents();
                var list = FindNamed<ItemsControl>(window, "OnlineOptionsList");
                if (list == null) return false;
                var c0 = list.ItemContainerGenerator.ContainerFromIndex(0) as FrameworkElement;
                var c1 = list.ItemContainerGenerator.ContainerFromIndex(1) as FrameworkElement;
                return c0 != null && c1 != null
                    && CollectVisual<Button>(c0).Any() && CollectVisual<Button>(c1).Any();
            }, TimeSpan.FromMilliseconds(4000));
            if (!containers)
                throw new InvalidOperationException($"option row controls were not generated for {stage}");
            PumpFor(TimeSpan.FromMilliseconds(150));
            return ReadVariantRows(window, stage);
        }

        private VariantRowsUi ReadVariantRows(Window window, string stage)
        {
            var rows = FindField(window.GetType(), "_onlineRows")?.GetValue(window) as IList
                ?? throw new MissingFieldException("_onlineRows");
            if (rows.Count != 2)
                throw new InvalidOperationException($"expected 2 rows for {stage}, found {rows.Count}");
            var list = FindNamed<ItemsControl>(window, "OnlineOptionsList")
                ?? throw new MissingMemberException("OnlineOptionsList");
            var items = new List<VariantRowUi>();
            for (int i = 0; i < 2; i++)
            {
                object row = rows[i]!;
                var container = list.ItemContainerGenerator.ContainerFromIndex(i) as FrameworkElement
                    ?? throw new InvalidOperationException($"no visual container for row {i} in {stage}");
                var buttons = CollectVisual<Button>(container).ToList();
                Button? download = buttons.FirstOrDefault(b => string.Equals(b.Content as string, "Скачать", StringComparison.Ordinal));
                Button? play = buttons.FirstOrDefault(b => !string.Equals(b.Content as string, "Скачать", StringComparison.Ordinal));
                if (play == null || download == null)
                    throw new InvalidOperationException($"row {i} buttons missing play={play != null} download={download != null}");
                string label = ReadPropString(row, "Label");
                string secondary = ReadPropString(row, "Secondary");
                string auto = ReadPropString(row, "AutomationName");
                string dlAuto = ReadPropString(row, "DownloadAutomationName");
                string url = ReadOptionUrl(row);
                items.Add(new VariantRowUi(row, label, secondary, auto, dlAuto, url, play, download,
                    BoundsIn(play, window), BoundsIn(download, window)));
            }
            return new VariantRowsUi(rows, items);
        }

        private void CheckVariantRows(VariantRowsUi rows, string stage, string expectedUrlB)
        {
            Check($"variant-rows-count-{stage}", rows.Items.Count == 2 && rows.Rows.Count == 2,
                $"items={rows.Items.Count}; rows={rows.Rows.Count}");
            if (rows.Items.Count != 2)
                return;
            var a = rows.Items[0];
            var b = rows.Items[1];
            bool labels = a.Label == VariantLabelA && a.Secondary.Contains("1080p", StringComparison.Ordinal)
                && a.Secondary.Contains(VariantStudioA, StringComparison.Ordinal)
                && b.Label == VariantLabelB && b.Secondary.Contains("720p", StringComparison.Ordinal)
                && b.Secondary.Contains(VariantStudioB, StringComparison.Ordinal);
            Check($"variant-rows-labels-{stage}", labels,
                $"row0=\"{a.Label}\"/\"{a.Secondary}\"; row1=\"{b.Label}\"/\"{b.Secondary}\"");
            bool automation = !string.IsNullOrWhiteSpace(a.AutomationName) && !string.IsNullOrWhiteSpace(b.AutomationName)
                && a.AutomationName == $"{a.Label}, {a.Secondary}"
                && b.AutomationName == $"{b.Label}, {b.Secondary}"
                && a.DownloadAutomationName == "Скачать: " + a.Label
                && b.DownloadAutomationName == "Скачать: " + b.Label;
            Check($"variant-rows-automation-{stage}", automation,
                $"row0=\"{a.AutomationName}\" dl=\"{a.DownloadAutomationName}\"; row1=\"{b.AutomationName}\" dl=\"{b.DownloadAutomationName}\"");
            bool buttons = a.PlayButton.IsVisible && a.PlayButton.IsEnabled && a.PlayButton.ActualWidth > 0 && a.PlayButton.ActualHeight > 0
                && a.DownloadButton.IsVisible && a.DownloadButton.IsEnabled && a.DownloadButton.ActualWidth > 0 && a.DownloadButton.ActualHeight > 0
                && b.PlayButton.IsVisible && b.PlayButton.IsEnabled && b.PlayButton.ActualWidth > 0 && b.PlayButton.ActualHeight > 0
                && b.DownloadButton.IsVisible && b.DownloadButton.IsEnabled && b.DownloadButton.ActualWidth > 0 && b.DownloadButton.ActualHeight > 0
                && ReferenceEquals(a.PlayButton.DataContext, a.Row) && ReferenceEquals(a.DownloadButton.DataContext, a.Row)
                && ReferenceEquals(b.PlayButton.DataContext, b.Row) && ReferenceEquals(b.DownloadButton.DataContext, b.Row)
                && AutomationProperties.GetName(b.PlayButton) == b.AutomationName
                && AutomationProperties.GetName(b.DownloadButton) == b.DownloadAutomationName;
            Check($"variant-rows-real-buttons-{stage}", buttons,
                $"row0_play={a.PlayButton.ActualWidth:0.#}x{a.PlayButton.ActualHeight:0.#} row0_dl={a.DownloadButton.ActualWidth:0.#}x{a.DownloadButton.ActualHeight:0.#}; " +
                $"row1_play={b.PlayButton.ActualWidth:0.#}x{b.PlayButton.ActualHeight:0.#} row1_dl={b.DownloadButton.ActualWidth:0.#}x{b.DownloadButton.ActualHeight:0.#}; " +
                $"names=[\"{AutomationProperties.GetName(b.PlayButton)}\", \"{AutomationProperties.GetName(b.DownloadButton)}\"]");
            bool urlOk = string.Equals(b.OptionUrl, expectedUrlB, StringComparison.Ordinal)
                && !string.Equals(a.OptionUrl, expectedUrlB, StringComparison.Ordinal)
                && (!string.IsNullOrEmpty(a.OptionUrl));
            Check($"variant-rows-selected-url-{stage}", urlOk,
                $"row0_url=\"{a.OptionUrl}\"; row1_url=\"{b.OptionUrl}\"; expected_row1=\"{expectedUrlB}\"");
        }

        private static void BindVariantRowTransport(Assembly vesper, Window window, IList rows, int index,
            string label, string url, int height, string studio)
        {
            object option = CreateVesper(vesper, "StreamOption", label, url, height, studio);
            object row = rows[index]!;
            var optionField = row.GetType()
                .GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .FirstOrDefault(f => f.Name.Contains("Option", StringComparison.Ordinal))
                ?? throw new MissingFieldException(row.GetType().FullName, "<Option>k__BackingField");
            optionField.SetValue(row, option);
            var options = FindField(window.GetType(), "_onlineOptions")?.GetValue(window) as IList
                ?? throw new MissingFieldException("_onlineOptions");
            options[index] = option;
            var filtered = (IList)FindField(window.GetType(), "_filteredOnline")!.GetValue(window)!;
            filtered[index] = option;
            if (!ReferenceEquals(ReadOptionObject(row), option))
                throw new InvalidOperationException("row option binding did not stick");
        }

        // -----------------------------------------------------------------
        // Native playback verification
        // -----------------------------------------------------------------

        private VariantPlayResult RunVariantPlayback(Window window, Assembly vesper, Button playButton,
            string expectedUrl, string snapshotPath, bool live)
        {
            if (File.Exists(snapshotPath)) { try { File.Delete(snapshotPath); } catch { } }
            int dispBefore = DispatcherExceptionCount();
            playButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

            int attachMs = live ? Math.Max(_opt.PlayerTimeoutMs, 45000) : 12000;
            FrameworkElement? player = null;
            bool attached = PumpUntil(() =>
            {
                player = FindVariantPlayer(window);
                return player != null;
            }, TimeSpan.FromMilliseconds(attachMs));
            if (!attached || player == null)
            {
                string toast = FindNamed<TextBlock>(window, "ToastText")?.Text ?? string.Empty;
                string attachDetail = $"player not attached within {attachMs}ms; active={IsVariantPlaybackActive(vesper, window)}; toast=\"{toast}\"";
                return new VariantPlayResult(false, false, false, false, false, false, false, false, 0, 0, 0, null,
                    string.Empty, expectedUrl, string.Empty, string.Empty, string.Empty, string.Empty, toast, attachDetail);
            }

            // Mute immediately through the real player MuteButton, plus direct Mute once engine exists.
            bool muteClick = false;
            var muteButton = FindNamed<Button>(player, "MuteButton");
            if (muteButton != null)
            {
                try
                {
                    muteButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    muteClick = true;
                }
                catch { }
            }

            var watch = Stopwatch.StartNew();
            int timeoutMs = live ? Math.Max(_opt.PlayerTimeoutMs, 60000) : 15000;
            long maxTimeMs = 0, durationMs = 0, playerPosMs = 0;
            bool playing = false, snapshotRequested = false, snapshotOk = false, muted = false, videoOutput = false;
            bool errorVisible = false;
            int snapshotAttempts = 0;
            string errorTitle = string.Empty, errorText = string.Empty;

            while (watch.ElapsedMilliseconds < timeoutMs)
            {
                PumpFor(TimeSpan.FromMilliseconds(15));
                var videoView = FindNamed<VideoView>(player, "PlayerView");
                VlcMediaPlayer? mp = videoView?.MediaPlayer;
                if (mp != null)
                {
                    try
                    {
                        if (!mp.Mute) mp.Mute = true;
                        muted = mp.Mute;
                    }
                    catch { }
                    long t = 0;
                    try { t = mp.Time; } catch { }
                    if (t > maxTimeMs) maxTimeMs = t;
                    long l = 0;
                    try { l = mp.Length; } catch { }
                    if (l > durationMs) durationMs = l;
                    bool nativePlaying = false;
                    try { nativePlaying = mp.IsPlaying; } catch { }
                    if (nativePlaying || VariantReadBoolField(player, "_isPlaying"))
                        playing = true;
                    long pos = VariantReadLongField(player, "_positionMs");
                    if (pos > playerPosMs) playerPosMs = pos;
                    long dur = VariantReadLongField(player, "_durationMs");
                    if (dur > durationMs) durationMs = dur;
                    if (VariantReadBoolField(player, "_hasVideoOutput"))
                        videoOutput = true;

                    if (!snapshotRequested && playing && (t >= 80 || maxTimeMs >= 80))
                    {
                        snapshotRequested = true;
                        snapshotAttempts++;
                        try { mp.TakeSnapshot(0, snapshotPath, 0, 0); } catch { }
                    }
                    if (snapshotRequested && !snapshotOk && File.Exists(snapshotPath))
                    {
                        long len = 0;
                        try { len = new FileInfo(snapshotPath).Length; } catch { }
                        if (len > 500) snapshotOk = true;
                    }
                    if (VariantReadBoolField(player, "_hasEnded") && !snapshotOk && snapshotAttempts < 2)
                    {
                        // Short deterministic clip ended before the snapshot landed: restart via real play/pause button.
                        var playPause = FindNamed<Button>(player, "PlayPauseButton");
                        if (playPause != null)
                        {
                            try { playPause.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)); } catch { }
                        }
                        snapshotRequested = false;
                        muted = false;
                        PumpFor(TimeSpan.FromMilliseconds(120));
                    }
                }

                if (VariantPlayerErrorVisible(player, out errorTitle, out errorText))
                {
                    errorVisible = true;
                    break;
                }

                if (muted && playing && maxTimeMs >= 100 && playerPosMs > 0 && snapshotOk && durationMs > 0)
                    break;
                if (muted && playing && maxTimeMs >= 100 && playerPosMs > 0 && snapshotOk && durationMs <= 0
                    && watch.ElapsedMilliseconds > 8000)
                    break;
            }

            if (!snapshotOk)
            {
                PumpUntil(() =>
                {
                    if (!File.Exists(snapshotPath)) return false;
                    try { return new FileInfo(snapshotPath).Length > 500; } catch { return false; }
                }, TimeSpan.FromMilliseconds(1500));
            }
            PngStats? stats = AnalyzeVariantSnapshot(snapshotPath);
            if (stats != null) snapshotOk = true;
            if (!videoOutput && stats != null && !stats.Blank) videoOutput = true;

            string sourceUrl = ReadVariantPlayerSourceUrl(player);
            string title = FindNamed<TextBlock>(player, "TitleText")?.Text ?? string.Empty;
            string meta = FindNamed<TextBlock>(player, "MetaText")?.Text ?? string.Empty;
            string toastText = FindNamed<TextBlock>(window, "ToastText")?.Text ?? string.Empty;
            bool sourceMatches = string.Equals(sourceUrl, expectedUrl, StringComparison.Ordinal);
            bool closed = CloseVariantPlayer(window, vesper, player);
            int dispDelta = DispatcherExceptionCount() - dispBefore;
            string snapshotInfo = stats == null ? "missing" : $"{stats.Width}x{stats.Height} bytes={stats.Bytes} colors={stats.Colors} luma_std={stats.LumaStd} luma=[{stats.LumaMin}..{stats.LumaMax}] transparent={stats.TransparentPct}% blank={stats.Blank}";
            string detail = $"attached={attached}; muted={muted} (mute_button={muteClick}); playing={playing}; max_time={maxTimeMs}ms; player_pos={playerPosMs}ms; duration={durationMs}ms; " +
                $"source=\"{sourceUrl}\"; expected=\"{expectedUrl}\"; title=\"{title}\"; meta=\"{meta}\"; frame=[{snapshotInfo}]; error={errorVisible} \"{errorTitle}\"/\"{errorText}\"; " +
                $"toast=\"{toastText}\"; closed={closed}; dispatcher_delta={dispDelta}";
            Log.Line("variant_play_result " + detail);
            return new VariantPlayResult(attached, closed, muted, playing, videoOutput, snapshotOk, errorVisible,
                sourceMatches, maxTimeMs, durationMs, playerPosMs, stats, sourceUrl, expectedUrl, title, meta,
                errorTitle, errorText, toastText, detail);
        }

        private void CheckVariantPlayback(VariantPlayResult play, string stage)
        {
            Check($"variant-play-attached-{stage}", play.Attached, play.Detail);
            Check($"variant-play-source-{stage}", play.SourceMatches,
                $"player_source=\"{play.SourceUrl}\"; expected=\"{play.ExpectedUrl}\"");
            Check($"variant-play-title-{stage}", play.Title.Contains("QA Variant", StringComparison.Ordinal)
                && play.Meta.Contains(VariantStudioB, StringComparison.Ordinal)
                && play.Meta.Contains(VariantLabelB, StringComparison.Ordinal),
                $"title=\"{play.Title}\"; meta=\"{play.Meta}\"");
            Check($"variant-play-muted-{stage}", play.Muted, "native LibVLC MediaPlayer.Mute=true after real MuteButton click");
            Check($"variant-play-progress-{stage}", play.Playing && play.MaxTimeMs >= 100 && play.PlayerPositionMs > 0,
                $"playing={play.Playing}; native_time={play.MaxTimeMs}ms; player_ui_position={play.PlayerPositionMs}ms");
            Check($"variant-play-duration-{stage}", play.DurationMs > 1000 && (stage == "live" || play.DurationMs < 4000),
                $"duration={play.DurationMs}ms");
            Check($"variant-play-frame-{stage}", play.SnapshotOk && play.Snapshot != null && !play.Snapshot.Blank && play.Snapshot.Colors >= 8,
                play.Snapshot == null
                    ? "no native LibVLC snapshot"
                    : $"png={play.Snapshot.Path} {play.Snapshot.Width}x{play.Snapshot.Height} bytes={play.Snapshot.Bytes} colors={play.Snapshot.Colors} luma_std={play.Snapshot.LumaStd} blank={play.Snapshot.Blank}");
            Check($"variant-play-no-error-{stage}", !play.ErrorVisible,
                play.ErrorVisible ? $"ErrorPanel: \"{play.ErrorTitle}\" / \"{play.ErrorText}\"; toast=\"{play.Toast}\"" : "ErrorPanel hidden");
            Check($"variant-play-closed-{stage}", play.Closed, "real CloseButton stopped playback and PlaybackHost restored the slot");
        }

        private static FrameworkElement? FindVariantPlayer(Window window)
        {
            var slot = FindNamed<Panel>(window, "DetailPlayerSlot");
            return slot?.Children.OfType<FrameworkElement>()
                .FirstOrDefault(e => string.Equals(e.GetType().FullName, "Vesper.PlayerWindow", StringComparison.Ordinal));
        }

        private bool CloseVariantPlayer(Window window, Assembly vesper, FrameworkElement player)
        {
            var close = FindNamed<Button>(player, "CloseButton");
            if (close != null)
            {
                try { close.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)); } catch { }
            }
            var slot = FindNamed<Panel>(window, "DetailPlayerSlot");
            bool closed = PumpUntil(() =>
            {
                DoEvents();
                return FindVariantPlayer(window) == null
                    && !IsVariantPlaybackActive(vesper, window)
                    && (slot == null || (slot.Visibility == Visibility.Collapsed && slot.Children.Count == 0));
            }, TimeSpan.FromMilliseconds(10000));
            if (!closed)
            {
                try { StopVariantPlayback(vesper, window); } catch { }
                PumpFor(TimeSpan.FromMilliseconds(200));
            }
            else
            {
                PumpFor(TimeSpan.FromMilliseconds(180));
            }
            return closed;
        }

        private static bool IsVariantPlaybackActive(Assembly vesper, Window window)
        {
            try
            {
                var hostType = vesper.GetType("Vesper.PlaybackHost", true)!;
                var isActive = hostType.GetMethod("IsActive",
                    BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(Window) }, null);
                return isActive != null && (bool)(isActive.Invoke(null, new object?[] { window }) ?? false);
            }
            catch
            {
                return false;
            }
        }

        private static void StopVariantPlayback(Assembly vesper, Window window)
        {
            var hostType = vesper.GetType("Vesper.PlaybackHost", true)!;
            var stop = hostType.GetMethod("Stop",
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(Window) }, null);
            stop?.Invoke(null, new object?[] { window });
        }

        private static bool VariantPlayerErrorVisible(FrameworkElement player, out string title, out string text)
        {
            title = string.Empty;
            text = string.Empty;
            try
            {
                var panel = FindNamed<UIElement>(player, "ErrorPanel");
                title = FindNamed<TextBlock>(player, "ErrorTitleText")?.Text ?? string.Empty;
                text = FindNamed<TextBlock>(player, "ErrorText")?.Text ?? string.Empty;
                return panel != null && panel.Visibility == Visibility.Visible;
            }
            catch
            {
                return false;
            }
        }

        private static string ReadVariantPlayerSourceUrl(FrameworkElement player)
        {
            try
            {
                object? source = FindField(player.GetType(), "_source")?.GetValue(player);
                return source?.GetType().GetProperty("Url")?.GetValue(source) as string ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        private static PngStats? AnalyzeVariantSnapshot(string path)
        {
            try
            {
                if (!File.Exists(path)) return null;
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                var decoder = BitmapDecoder.Create(fs, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                if (decoder.Frames.Count == 0) return null;
                BitmapSource frame = decoder.Frames[0];
                int width = frame.PixelWidth, height = frame.PixelHeight;
                if (width <= 0 || height <= 0) return null;
                BitmapSource converted = frame.Format == PixelFormats.Bgra32
                    ? frame
                    : new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
                int stride = width * 4;
                byte[] pixels = new byte[stride * height];
                converted.CopyPixels(pixels, stride, 0);
                var colors = new HashSet<int>();
                long transparent = 0, counted = 0;
                double sum = 0, sumSq = 0, min = 255, max = 0;
                for (int y = 0; y < height; y++)
                {
                    int row = y * stride;
                    for (int x = 0; x < width; x++)
                    {
                        int i = row + x * 4;
                        byte b = pixels[i], g = pixels[i + 1], r = pixels[i + 2], a = pixels[i + 3];
                        if (a < 250) transparent++;
                        colors.Add(((r >> 4) << 8) | ((g >> 4) << 4) | (b >> 4));
                        double luma = 0.299 * r + 0.587 * g + 0.114 * b;
                        if (a < 250) luma *= a / 255.0;
                        if (luma < min) min = luma;
                        if (luma > max) max = luma;
                        sum += luma;
                        sumSq += luma * luma;
                        counted++;
                    }
                }
                long total = (long)width * height;
                double mean = counted > 0 ? sum / counted : 0;
                double variance = counted > 0 ? Math.Max(0, sumSq / counted - mean * mean) : 0;
                double std = Math.Sqrt(variance);
                double transparentPct = total > 0 ? transparent * 100.0 / total : 0;
                bool blank = colors.Count < 8 || std < 2.0 || transparentPct > 60.0;
                return new PngStats(path, width, height, new FileInfo(path).Length, colors.Count,
                    Math.Round(std, 2), Math.Round(transparentPct, 2), (int)min, (int)max, blank, 0);
            }
            catch (Exception ex)
            {
                Log.Line("variant_snapshot_analyze_error=" + Describe(ex));
                return null;
            }
        }

        // -----------------------------------------------------------------
        // Download verification (actual DownloadManager)
        // -----------------------------------------------------------------

        private static IList ReadDownloadItems(object manager)
        {
            var items = manager.GetType().GetProperty("Items", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                ?.GetValue(manager) as IList;
            return items ?? throw new MissingMemberException(manager.GetType().FullName, "Items");
        }

        private VariantDownloadResult RunVariantDownload(Window window, Assembly vesper, Button downloadButton,
            string downloadsDir, int timeoutMs)
        {
            object manager = FindField(window.GetType(), "_downloadManager")!.GetValue(window)!;
            IList items = ReadDownloadItems(manager);
            int before = items.Count;
            downloadButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            bool added = PumpUntil(() =>
            {
                DoEvents();
                return items.Count == before + 1;
            }, TimeSpan.FromMilliseconds(5000));
            object? item = items.Count == before + 1 ? items[items.Count - 1] : null;
            bool terminal = false;
            if (item != null)
            {
                terminal = PumpUntil(() =>
                {
                    DoEvents();
                    return !ReadBoolProp(item, "IsActive");
                }, TimeSpan.FromMilliseconds(timeoutMs));
            }
            string title = string.Empty, subtitle = string.Empty, status = string.Empty, state = string.Empty, filePath = string.Empty;
            long received = 0, total = 0;
            bool completed = false, failed = false;
            if (item != null)
            {
                title = ReadPropString(item, "Title");
                subtitle = ReadPropString(item, "Subtitle");
                status = ReadPropString(item, "StatusText");
                state = item.GetType().GetProperty("State", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(item)?.ToString() ?? string.Empty;
                filePath = ReadPropString(item, "FilePath");
                received = ReadLongProp(item, "BytesReceived");
                total = ReadLongProp(item, "TotalBytes");
                completed = ReadBoolProp(item, "IsCompleted");
                failed = ReadBoolProp(item, "IsFailed");
            }
            var detail = $"added={added}; before={before}; after={items.Count}; terminal={terminal}; completed={completed}; failed={failed}; state=\"{state}\"; " +
                $"status=\"{status}\"; title=\"{title}\"; subtitle=\"{subtitle}\"; path=\"{filePath}\"; bytes={received}/{total}";
            Log.Line("variant_download_result " + detail);
            return new VariantDownloadResult(added, terminal, completed, failed, title, subtitle, status, state, filePath, received, total, detail);
        }

        private void CheckVariantDownloadBasic(VariantDownloadResult dl, string stage)
        {
            Check($"variant-download-added-{stage}", dl.Added && dl.Terminal,
                $"added={dl.Added}; terminal={dl.Terminal}; state=\"{dl.State}\"; status=\"{dl.StatusText}\"");
            Check($"variant-download-completed-{stage}", dl.Completed && !dl.Failed,
                $"completed={dl.Completed}; failed={dl.Failed}; state=\"{dl.State}\"; status=\"{dl.StatusText}\"; detail={dl.Detail}");
            Check($"variant-download-metadata-{stage}",
                dl.Title.Contains("QA Variant", StringComparison.Ordinal)
                && dl.Subtitle.Contains("720p", StringComparison.Ordinal)
                && dl.Subtitle.Contains(VariantStudioB, StringComparison.Ordinal)
                && !dl.Subtitle.Contains("1080p", StringComparison.Ordinal)
                && !dl.Subtitle.Contains(VariantStudioA, StringComparison.Ordinal),
                $"title=\"{dl.Title}\"; subtitle=\"{dl.Subtitle}\"");
        }

        private void VerifyDeterministicDownload(VariantDownloadResult dl, string downloadsDir,
            FakeHttpsTransport fake, long requestsBefore, byte[] expectedA, byte[] expectedB)
        {
            string fullDir = Path.GetFullPath(downloadsDir);
            string filePath = dl.FilePath;
            bool underDir = !string.IsNullOrEmpty(filePath) && IsUnder(filePath, fullDir);
            bool exists = File.Exists(filePath);
            byte[] fileBytes = exists ? File.ReadAllBytes(filePath) : Array.Empty<byte>();
            string hash = fileBytes.Length > 0 ? VariantSha256(fileBytes) : string.Empty;
            Check("variant-download-isolated-path", underDir && exists,
                $"path=\"{filePath}\"; downloads_dir=\"{fullDir}\"; under={underDir}; exists={exists}");
            Check("variant-download-exact-chosen-bytes",
                exists && fileBytes.Length == expectedB.Length && fileBytes.AsSpan().SequenceEqual(expectedB)
                && !fileBytes.AsSpan().SequenceEqual(expectedA)
                && dl.TotalBytes == expectedB.Length && dl.BytesReceived == expectedB.Length,
                $"file_bytes={fileBytes.Length}; fixture_b={expectedB.Length}; fixture_a={expectedA.Length}; sha256={hash}; expected_sha256={VariantSha256(expectedB)}; item_bytes={dl.BytesReceived}/{dl.TotalBytes}");
            Check("variant-download-filename-b", Path.GetFileName(filePath).Contains("720p", StringComparison.Ordinal)
                && Path.GetFileName(filePath).Contains(VariantStudioB, StringComparison.Ordinal)
                && Path.GetExtension(filePath).Equals(".mp4", StringComparison.OrdinalIgnoreCase),
                "file=\"" + Path.GetFileName(filePath) + "\"");

            string[] dirFiles = Directory.Exists(fullDir) ? Directory.GetFiles(fullDir) : Array.Empty<string>();
            bool partsLeft = dirFiles.Any(f => f.EndsWith(".part", StringComparison.OrdinalIgnoreCase));
            Check("variant-download-no-part-leftovers", !partsLeft && dirFiles.Length == 1,
                "files=[" + string.Join(", ", dirFiles.Select(Path.GetFileName)) + "]");

            var requests = fake.RequestsSnapshot();
            var newRequests = requests.Skip((int)requestsBefore).ToArray();
            bool exactlyChosen = newRequests.Length == 1
                && newRequests[0].Method == "GET"
                && string.Equals(newRequests[0].Url, VariantChosenHttps, StringComparison.Ordinal)
                && newRequests[0].Accept.Contains("video/mp4", StringComparison.OrdinalIgnoreCase)
                && newRequests[0].UserAgent.Contains("Vesper/2.5.0", StringComparison.Ordinal)
                && newRequests.All(r => !string.Equals(r.Url, VariantFirstHttps, StringComparison.Ordinal));
            Check("variant-download-https-transport-chosen-only", exactlyChosen,
                $"new_requests=[{string.Join("; ", newRequests.Select(r => r.Method + " " + r.Url + " accept=\"" + r.Accept + "\" ua=\"" + r.UserAgent + "\""))}]");
            Check("variant-download-same-source-bytes-as-play", exists && fileBytes.AsSpan().SequenceEqual(expectedB),
                $"play_loopback_b_sha256={VariantSha256(expectedB)}; download_file_sha256={hash}");
            Log.Line($"variant_download_file path={filePath} bytes={fileBytes.Length} sha256={hash}");
        }

        private void VerifyLiveDownload(VariantDownloadResult dl, string downloadsDir, string liveUrl)
        {
            string fullDir = Path.GetFullPath(downloadsDir);
            string filePath = dl.FilePath;
            bool underDir = !string.IsNullOrEmpty(filePath) && IsUnder(filePath, fullDir);
            bool exists = File.Exists(filePath);
            byte[] fileBytes = exists ? File.ReadAllBytes(filePath) : Array.Empty<byte>();
            string sha = fileBytes.Length > 0 ? VariantSha256(fileBytes) : string.Empty;
            Check("variant-live-download-isolated-path", underDir && exists,
                $"path=\"{filePath}\"; downloads_dir=\"{fullDir}\"; under={underDir}; exists={exists}");
            Check("variant-live-download-filename", exists && Path.GetFileName(filePath).Contains("720p", StringComparison.Ordinal)
                && Path.GetFileName(filePath).Contains(VariantStudioB, StringComparison.Ordinal)
                && Path.GetExtension(filePath).Equals(".mp4", StringComparison.OrdinalIgnoreCase),
                "file=\"" + Path.GetFileName(filePath) + "\"");
            string[] dirFiles = Directory.Exists(fullDir) ? Directory.GetFiles(fullDir) : Array.Empty<string>();
            bool partsLeft = dirFiles.Any(f => f.EndsWith(".part", StringComparison.OrdinalIgnoreCase));
            Check("variant-live-download-no-part-leftovers", !partsLeft && dirFiles.Length == 1,
                "files=[" + string.Join(", ", dirFiles.Select(Path.GetFileName)) + "]");

            Log.Line($"variant_live_download file={filePath} bytes={fileBytes.Length} sha256={sha}");
            Log.Line($"variant_live_sha256={sha} length={fileBytes.Length}");

            VariantReference reference;
            try
            {
                reference = Task.Run(() => FetchVariantReferenceAsync(liveUrl)).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                Fail("variant-live-reference-fetch", Describe(ex));
                return;
            }
            string refHash = reference.Sha256;
            Log.Line($"variant_live_reference status={reference.Status} content_type=\"{reference.ContentType}\" length={reference.Length} sha256={refHash}");
            Check("variant-live-reference-ok", reference.Status == 200 && reference.Bytes.Length > 1000,
                $"status={reference.Status}; content_type=\"{reference.ContentType}\"; length={reference.Length}");
            Check("variant-live-download-matches-reference",
                exists && fileBytes.Length == reference.Bytes.Length && fileBytes.Length == reference.Length
                && string.Equals(sha, refHash, StringComparison.Ordinal) && fileBytes.AsSpan().SequenceEqual(reference.Bytes),
                $"download={fileBytes.Length}/{sha}; reference={reference.Bytes.Length}/{refHash}");
            Log.Line($"SHA256 {sha}  {Path.GetFileName(filePath)} ({fileBytes.Length} bytes)");
        }

        private static async Task<VariantReference> FetchVariantReferenceAsync(string url)
        {
            using var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                UseProxy = false,
                AutomaticDecompression = DecompressionMethods.None,
                ConnectTimeout = TimeSpan.FromSeconds(15),
            };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(120) };
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("User-Agent", "Vesper-VariantMediaSmoke/1.0");
            using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
            byte[] bytes = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            return new VariantReference((int)response.StatusCode, bytes.LongLength, VariantSha256(bytes),
                response.Content.Headers.ContentType?.MediaType ?? string.Empty, bytes);
        }

        // -----------------------------------------------------------------
        // Stale row + persistence checks
        // -----------------------------------------------------------------

        private void CheckVariantStaleRow(Window window, Assembly vesper, VariantRowUi oldRow, object manager,
            FakeHttpsTransport? fake, LoopbackRangeServer? serverB, string stage)
        {
            IList items = ReadDownloadItems(manager);
            int itemsBefore = items.Count;
            int fakeBefore = fake?.RequestsSnapshot().Length ?? 0;
            long serverBefore = serverB?.RequestCount ?? 0;
            int dispBefore = DispatcherExceptionCount();

            try { oldRow.PlayButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)); } catch { }
            try { InvokePrivate(window, "OnlineOption_Click", oldRow.PlayButton, new RoutedEventArgs()); } catch { }
            PumpFor(TimeSpan.FromMilliseconds(400));
            bool noPlayer = FindVariantPlayer(window) == null && !IsVariantPlaybackActive(vesper, window);
            bool serverUnchanged = (serverB?.RequestCount ?? serverBefore) == serverBefore;

            try { oldRow.DownloadButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)); } catch { }
            try { InvokePrivate(window, "OnlineDownload_Click", oldRow.DownloadButton, new RoutedEventArgs()); } catch { }
            PumpFor(TimeSpan.FromMilliseconds(400));
            int fakeAfter = fake?.RequestsSnapshot().Length ?? fakeBefore;
            bool itemsSame = items.Count == itemsBefore;
            bool fakeSame = fakeAfter == fakeBefore;
            int dispDelta = DispatcherExceptionCount() - dispBefore;
            Check($"variant-stale-row-ignored-{stage}",
                noPlayer && serverUnchanged && itemsSame && fakeSame && dispDelta == 0,
                $"no_player={noPlayer}; server_unchanged={serverUnchanged}; items={itemsBefore}->{items.Count}; fake_requests={fakeBefore}->{fakeAfter}; dispatcher_delta={dispDelta}; old_row_in_list={(FindField(window.GetType(), "_onlineRows")?.GetValue(window) as IList)?.Contains(oldRow.Row)}");
        }

        private void CheckVariantPersistence(string[] needles, string stage)
        {
            bool choiceFile = false;
            var hits = new List<string>();
            var files = new List<string>();
            try
            {
                foreach (string file in Directory.EnumerateFiles(_isolatedDir, "*", SearchOption.AllDirectories))
                {
                    string relative = Path.GetRelativePath(_isolatedDir, file);
                    files.Add(relative);
                    string name = Path.GetFileName(file);
                    if (name.StartsWith("online-choice", StringComparison.OrdinalIgnoreCase))
                    {
                        choiceFile = true;
                        hits.Add("choice-file:" + relative);
                        continue;
                    }
                    string ext = Path.GetExtension(file).ToLowerInvariant();
                    if (ext is ".mp4" or ".ts" or ".m4s" or ".png") continue;
                    if (ext is not (".json" or ".txt" or ".log" or ".xml" or ".config" or ".ini" or ".cache" or ".dat" or "")) continue;
                    var info = new FileInfo(file);
                    if (info.Length > 4 * 1024 * 1024) continue;
                    string text = File.ReadAllText(file);
                    foreach (string needle in needles)
                    {
                        if (string.IsNullOrEmpty(needle)) continue;
                        if (text.Contains(needle, StringComparison.OrdinalIgnoreCase))
                        {
                            hits.Add(relative + "~" + needle);
                            break;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Check($"variant-choice-url-not-persisted-{stage}", false, "scan error: " + Describe(ex));
                return;
            }
            bool ok = !choiceFile && hits.Count == 0;
            Check($"variant-choice-url-not-persisted-{stage}", ok,
                $"online_choice_file={choiceFile}; matches=[{string.Join(", ", hits)}]; isolated_files=[{string.Join(", ", files.Take(24))}]");
        }

        private static string SnapshotVariantDirectory(string directory)
        {
            try
            {
                if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory)) return "<absent>";
                var entries = Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
                    .Select(f =>
                    {
                        var info = new FileInfo(f);
                        return Path.GetRelativePath(directory, f) + "|" + info.Length + "|" + info.LastWriteTimeUtc.Ticks;
                    })
                    .OrderBy(x => x, StringComparer.OrdinalIgnoreCase);
                return string.Join("\n", entries);
            }
            catch (Exception ex)
            {
                return "<error:" + ex.Message + ">";
            }
        }

        private static string ShortVariantSnapshot(string snapshot)
        {
            if (snapshot == "<absent>" || snapshot.StartsWith("<error", StringComparison.Ordinal)) return snapshot;
            string[] lines = snapshot.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            return lines.Length == 0 ? "empty" : $"{lines.Length} file(s): " + string.Join("; ", lines.Take(5));
        }

        // -----------------------------------------------------------------
        // Reflection helpers
        // -----------------------------------------------------------------

        private static object? ReadOptionObject(object row)
            => row.GetType().GetProperty("Option", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(row);

        private static string ReadOptionUrl(object row)
        {
            object? option = ReadOptionObject(row);
            return option?.GetType().GetProperty("Url", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(option) as string ?? string.Empty;
        }

        private static string ReadPropString(object target, string name)
            => target.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(target) as string ?? string.Empty;

        private static bool ReadBoolProp(object target, string name)
        {
            object? value = target.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(target);
            return value is bool b && b;
        }

        private static long ReadLongProp(object target, string name)
        {
            object? value = target.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(target);
            return value is long l ? l : value is int i ? i : 0L;
        }

        private static bool VariantReadBoolField(object target, string name)
            => FindField(target.GetType(), name)?.GetValue(target) is bool b && b;

        private static long VariantReadLongField(object target, string name)
        {
            object? value = FindField(target.GetType(), name)?.GetValue(target);
            return value is long l ? l : value is int i ? i : 0L;
        }
    }
}
