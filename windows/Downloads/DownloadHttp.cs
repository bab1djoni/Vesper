using System.Net;
using System.Net.Sockets;

namespace Vesper;

/// <summary>HTTP-обработчики загрузок: без прокси, cookies, авторизации и автоматических редиректов.</summary>
internal static class DownloadHttp
{
    internal const string UserAgent = VideoRequest.UserAgent;

    internal static HttpMessageHandler CreatePublicHandler()
    {
        return new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            MaxConnectionsPerServer = 4,
            ConnectCallback = ConnectPublicAsync,
        };
    }

    internal static HttpMessageHandler CreateLoopbackHandler()
    {
        return new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            PooledConnectionLifetime = TimeSpan.FromMinutes(1),
            MaxConnectionsPerServer = 4,
        };
    }

    private static async ValueTask<Stream> ConnectPublicAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        string host = context.DnsEndPoint.Host;
        int port = context.DnsEndPoint.Port;
        if (port != 443)
            throw new HttpRequestException("Защищённое соединение недоступно");

        IPAddress[] addresses;
        if (IPAddress.TryParse(host.Trim('[', ']'), out IPAddress? literal))
        {
            addresses = new[] { literal };
        }
        else
        {
            try
            {
                addresses = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new HttpRequestException("Адрес сайта недоступен", ex);
            }
        }

        if (addresses.Length == 0)
            throw new HttpRequestException("Адрес сайта недоступен");
        foreach (IPAddress address in addresses)
        {
            if (!DownloadSources.IsPublicAddress(address))
                throw new HttpRequestException("Адрес сайта недоступен");
        }

        Exception? last = null;
        foreach (IPAddress address in addresses)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                await socket.ConnectAsync(new IPEndPoint(address, port), timeout.Token).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                socket.Dispose();
                throw;
            }
            catch (Exception ex)
            {
                last = ex;
                socket.Dispose();
            }
        }

        throw new HttpRequestException("Адрес сайта недоступен", last);
    }
}
