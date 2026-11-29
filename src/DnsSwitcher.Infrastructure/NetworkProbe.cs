using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using DnsSwitcher.Core;

namespace DnsSwitcher.Infrastructure;

public sealed class NetworkProbe(NetworkBinding? binding = null) : INetworkProbe
{
    private const string DnsMediaType = "application/dns-message";

    public async Task<DnsAttempt> ResolveAsync(Resolver resolver, Uri? template, string domain,
        CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        var protocol = template is null ? "DNS" : "DoH";
        var started = Stopwatch.GetTimestamp();
        try
        {
            var id = template is null ? (ushort)RandomNumberGenerator.GetInt32(65536) : (ushort)0;
            var query = DnsMessage.Query(domain, id);
            var reply = template is null
                ? await ClassicDnsAsync(resolver.Address, query, id, timeout.Token)
                : await DohAsync(resolver.Address, template, query, timeout.Token);
            var addresses = DnsMessage.ReadAnswers(reply, id, domain);
            return new(addresses, Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                addresses.Length == 0 ? $"{protocol}: нет записи A." : null);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            return new([], 0, $"{protocol}: тайм-аут.");
        }
        catch (Exception error) when (error is IOException or SocketException or HttpRequestException)
        {
            return new([], 0, $"{protocol}: {Describe(error)}");
        }
    }

    public async Task<string?> CheckSiteAsync(Resolver resolver, Uri? template, string domain,
        IReadOnlyList<IPAddress> addresses, CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var url = new UriBuilder(Uri.UriSchemeHttps, domain).Uri;
        var visited = new HashSet<Uri>();
        try
        {
            for (var count = 0; count <= 5; count++)
            {
                if (!visited.Add(url))
                    return "HTTPS: цикл перенаправлений.";

                if (addresses.Count == 0)
                {
                    var lookup = await ResolveAsync(resolver, template, url.IdnHost.TrimEnd('.'), timeout.Token);
                    if (!lookup.Succeeded)
                        return $"HTTPS: {url.IdnHost}: {lookup.Error}";
                    addresses = lookup.Addresses;
                }

                Uri? next = null;
                var failure = "HTTPS: нет доступных IPv4-адресов.";
                foreach (var address in addresses)
                {
                    timeout.Token.ThrowIfCancellationRequested();
                    using var client = Client(address);
                    try
                    {
                        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                        if (response.IsSuccessStatusCode)
                            return null;

                        var status = (int)response.StatusCode;
                        failure = $"HTTPS: HTTP {status}.";
                        if (status is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location &&
                            Uri.TryCreate(url, location, out var redirected))
                        {
                            next = redirected;
                            break;
                        }
                    }
                    catch (HttpRequestException error)
                    {
                        failure = $"HTTPS: {Describe(error)}";
                    }
                }

                if (next is null)
                    return failure;
                if (count == 5)
                    return "HTTPS: превышен предел перенаправлений.";
                if (next.Scheme != Uri.UriSchemeHttps || next.HostNameType != UriHostNameType.Dns ||
                    next.UserInfo.Length != 0)
                    return "HTTPS: перенаправление должно вести на доменное имя по HTTPS.";
                if (!string.Equals(url.IdnHost, next.IdnHost, StringComparison.OrdinalIgnoreCase))
                    addresses = [];
                url = next;
            }
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            return "HTTPS: тайм-аут.";
        }

        return "HTTPS: превышен предел перенаправлений.";
    }

    private async Task<byte[]> ClassicDnsAsync(IPAddress address, byte[] query, ushort id,
        CancellationToken cancellation)
    {
        using var udp = Open(SocketType.Dgram, ProtocolType.Udp);
        var endpoint = new IPEndPoint(address, 53);
        await udp.ConnectAsync(endpoint, cancellation);
        await udp.SendAsync(query, SocketFlags.None, cancellation);
        var buffer = new byte[ushort.MaxValue];
        var count = await udp.ReceiveAsync(buffer, SocketFlags.None, cancellation);
        var answer = buffer[..count];
        if (!DnsMessage.IsTruncated(answer, id))
            return answer;

        using var tcp = Open(SocketType.Stream, ProtocolType.Tcp);
        await tcp.ConnectAsync(endpoint, cancellation);
        using var stream = new NetworkStream(tcp, ownsSocket: false);
        var length = new byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(length, (ushort)query.Length);
        await stream.WriteAsync(length, cancellation);
        await stream.WriteAsync(query, cancellation);
        await stream.ReadExactlyAsync(length, cancellation);
        answer = new byte[BinaryPrimitives.ReadUInt16BigEndian(length)];
        await stream.ReadExactlyAsync(answer, cancellation);
        return answer;
    }

    private async Task<byte[]> DohAsync(IPAddress address, Uri template, byte[] query, CancellationToken cancellation)
    {
        using var client = Client(address);
        using var request = new HttpRequestMessage(HttpMethod.Post, template);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(DnsMediaType));
        request.Content = new ByteArrayContent(query);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue(DnsMediaType);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentType?.MediaType != DnsMediaType)
            throw new IOException("Сервер вернул ответ другого формата.");

        await using var stream = await response.Content.ReadAsStreamAsync(cancellation);
        var buffer = new byte[ushort.MaxValue + 1];
        var count = await stream.ReadAtLeastAsync(buffer, buffer.Length, false, cancellation);
        if (count == buffer.Length)
            throw new IOException("Слишком большой DNS-ответ.");
        return buffer[..count];
    }

    private Socket Open(SocketType type, ProtocolType protocol) =>
        binding?.Open(type, protocol) ?? new Socket(AddressFamily.InterNetwork, type, protocol);

    private HttpClient Client(IPAddress address)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            ConnectCallback = async (context, token) =>
            {
                var socket = Open(SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), token);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
        };
        return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    private static string Describe(Exception error) =>
        error is HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError }
            ? $"Ошибка TLS: {error.Message}" : error.Message;
}
