using System.Net;

namespace Vesper;

// Also used by the online provider parser, which does not need the downloader.
internal static partial class SegmentedVideo
{
    internal const int MaxSegments = 4096;
    internal const int MaxVariants = 64;

    /// <summary>Test seam for DNS lookups. Production leaves this null.</summary>
    internal static Func<Uri, CancellationToken, Task<IPAddress[]>>? DnsOverride { get; set; }

    /// <summary>Test seam for HTTP requests. Production leaves this null.</summary>
    internal static Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? HttpOverride { get; set; }
}
