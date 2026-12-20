using System.Net;

namespace Vesper;

internal static partial class SegmentedVideo
{
    /// <summary>Test seam for DNS lookups. Production leaves this null.</summary>
    internal static Func<Uri, CancellationToken, Task<IPAddress[]>>? DnsOverride { get; set; }

    /// <summary>Test seam for HTTP requests. Production leaves this null.</summary>
    internal static Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? HttpOverride { get; set; }
}
