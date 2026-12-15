using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Reflection;
using Microsoft.Extensions.Options;
using Avenvail.Api.Configuration;
using Avenvail.Plugins.Connections;

namespace Avenvail.Api.Connections;

/// <summary>Where requests may go, beyond the address rules. There is no default: unrestricted is always explicit.</summary>
public sealed class OutboundOrigins
{
    /// <summary>Any address the rules allow. Only for requests that carry no connection's credentials.</summary>
    public static readonly OutboundOrigins Any = new(null);

    private OutboundOrigins(IReadOnlyList<Uri>? only) => Only = only;

    /// <summary>The only origins allowed, or null for any. Empty allows none.</summary>
    public IReadOnlyList<Uri>? Only { get; }

    public static OutboundOrigins Of(IEnumerable<Uri> origins) => new([.. origins]);
}

/// <param name="AllowPrivate">The request may reach private, loopback and link-local addresses.</param>
/// <param name="Timeout">For the whole request, reading the response included.</param>
/// <param name="Origins">Where requests, redirects and reach checks may go.</param>
/// <param name="Usage">Counts and limits the requests, for a connection's client.</param>
/// <param name="BeforeSend">Runs right before each request goes out, after the checks and usage limits.</param>
/// <param name="PublicOnly">Only public addresses, ignoring the instance's private-network setting and allowed hosts.</param>
public sealed record OutboundPolicy(
    bool AllowPrivate,
    TimeSpan Timeout,
    OutboundOrigins Origins,
    int MaxRequestBytes = OutboundHttp.MaxRequestBytes,
    DelegatingHandler? Usage = null,
    Func<CancellationToken, Task>? BeforeSend = null,
    int MaxResponseBytes = OutboundHttp.MaxResponseBytes,
    long MaxUploadBytes = 0,
    bool PublicOnly = false,
    long MaxDownloadBytes = 0);

/// <summary>
/// The only way Avenvail sends requests to addresses users choose: nodes, connection tests and worker manifests all use
/// it. It refuses private addresses after DNS and on every connect, follows at most three redirects and checks each,
/// and limits request and response sizes.
/// </summary>
public sealed class OutboundHttp
{
    public const int MaxRedirects = 3;
    public const int MaxRequestBytes = 256 * 1024;
    public const int MaxResponseBytes = 1024 * 1024;
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

    public static readonly string UserAgent =
        $"Avenvail/{typeof(OutboundHttp).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0"}";

    private readonly SocketsHttpHandler _public;
    private readonly SocketsHttpHandler _private;
    private readonly SocketsHttpHandler _publicOnly;
    private readonly bool _allowPrivate;
    private readonly HashSet<string> _allowedHosts;

    public OutboundHttp(IOptions<AvenvailOptions> options)
    {
        var outbound = options.Value.Outbound;
        var allowed = new HashSet<string>(outbound.AllowedHosts.Select(h => h.Trim().TrimEnd('.')), StringComparer.OrdinalIgnoreCase);
        _allowPrivate = outbound.AllowPrivateNetworks;
        _allowedHosts = allowed;
        _public = Primary(false, allowed);
        _private = Primary(true, allowed);
        _publicOnly = Primary(false, []);
    }

    public HttpClient Create(OutboundPolicy policy)
    {
        HttpMessageHandler inner = new Shared(policy.PublicOnly ? _publicOnly : policy.AllowPrivate || _allowPrivate ? _private : _public);
        if (policy.BeforeSend is { } before)
        {
            inner = new BeforeSendHandler(before) { InnerHandler = inner };
        }
        if (policy.Usage is { } usage)
        {
            usage.InnerHandler = inner;
            inner = usage;
        }
        var guard = new GuardHandler(policy) { InnerHandler = inner };
        return new HttpClient(guard, disposeHandler: true) { Timeout = System.Threading.Timeout.InfiniteTimeSpan, MaxResponseContentBufferSize = policy.MaxResponseBytes };
    }

    /// <summary>
    /// Opens a connection to the address under the same rules, with TLS for https, and closes it without sending
    /// anything. For connection tests where any request could make a receiver act.
    /// </summary>
    public async Task ReachAsync(OutboundPolicy policy, Uri address, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(policy.Timeout);
        try
        {
            GuardHandler.Check(address, policy.Origins);
            await using var stream = await ConnectAsync(address.IdnHost, address.Port, Private(policy), Hosts(policy), limit.Token);
            if (address.Scheme == Uri.UriSchemeHttps)
            {
                await using var tls = new System.Net.Security.SslStream(stream);
                await tls.AuthenticateAsClientAsync(new System.Net.Security.SslClientAuthenticationOptions { TargetHost = address.IdnHost }, limit.Token);
            }
        }
        catch (OperationCanceledException e) when (!ct.IsCancellationRequested)
        {
            throw new OutboundSendException(false, new TimeoutException("The service didn't accept the connection in time.", e));
        }
        catch (System.Security.Authentication.AuthenticationException e)
        {
            throw new OutboundSendException(false, new HttpRequestException(HttpRequestError.SecureConnectionError, null, e));
        }
        catch (Exception e) when (e is SocketException or IOException or OutboundBlockedException)
        {
            throw new OutboundSendException(false, e);
        }
    }

    /// <summary>
    /// Opens a TCP connection to <paramref name="host"/> and <paramref name="port"/> under the same rules, for
    /// connections that don't speak HTTP. The origins must include that host and port, whatever their scheme.
    /// </summary>
    public async Task<Stream> OpenAsync(OutboundPolicy policy, string host, int port, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(policy.Timeout);
        try
        {
            CheckSocket(host, port, policy.Origins);
            return await ConnectAsync(host, port, Private(policy), Hosts(policy), limit.Token);
        }
        catch (OperationCanceledException e) when (!ct.IsCancellationRequested)
        {
            throw new OutboundSendException(false, new TimeoutException("The service didn't accept the connection in time.", e));
        }
        catch (Exception e) when (e is SocketException or IOException or OutboundBlockedException)
        {
            throw new OutboundSendException(false, e);
        }
    }

    private bool Private(OutboundPolicy policy) => !policy.PublicOnly && (policy.AllowPrivate || _allowPrivate);

    private HashSet<string> Hosts(OutboundPolicy policy) => policy.PublicOnly ? [] : _allowedHosts;

    private static void CheckSocket(string host, int port, OutboundOrigins origins)
    {
        if (origins.Only is { Count: 0 })
        {
            throw new OutboundBlockedException("This connection has no address it may send to.");
        }
        if (origins.Only is { } only && !only.Any(o => o.Port == port && string.Equals(o.IdnHost, host.TrimEnd('.'), StringComparison.OrdinalIgnoreCase)))
        {
            throw new OutboundBlockedException($"This connection only sends to {string.Join(", ", only.Select(o => $"{o.Host}:{o.Port}").Distinct())}, not {host}:{port}.");
        }
    }

    /// <summary>A client for addresses that aren't a connection's, with the default timeout. It carries no credentials, so it may go to any origin.</summary>
    public HttpClient Create() => Create(new OutboundPolicy(false, DefaultTimeout, OutboundOrigins.Any));

    private static SocketsHttpHandler Primary(bool allowPrivate, HashSet<string> allowedHosts) => new()
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.All,
        ConnectTimeout = TimeSpan.FromSeconds(10),
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        ConnectCallback = async (context, ct) => await ConnectAsync(context.DnsEndPoint.Host, context.DnsEndPoint.Port, allowPrivate, allowedHosts, ct),
        PlaintextStreamFilter = (context, ct) => ValueTask.FromResult<Stream>(new WriteTracker(context.PlaintextStream)),
    };

    /// <summary>Resolves the host and connects only to an address the rules permit, checked on every connect.</summary>
    private static async Task<Stream> ConnectAsync(string hostName, int port, bool allowPrivate, HashSet<string> allowedHosts, CancellationToken ct)
    {
        var host = hostName.TrimEnd('.');
        var addresses = IPAddress.TryParse(host.Trim('[', ']'), out var literal) ? [literal] : await Dns.GetHostAddressesAsync(host, ct);
        var listed = allowedHosts.Contains(host);
        var permitted = addresses.Where(a => listed || (allowPrivate ? !AddressRules.IsMetadata(a) : AddressRules.IsPublic(a))).ToList();
        if (permitted.Count == 0)
        {
            throw new OutboundBlockedException($"Avenvail doesn't send requests to {host} because it's a private, local or reserved address.");
        }
        Exception? last = null;
        foreach (var address in permitted)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, port), ct);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException e)
            {
                socket.Dispose();
                last = e;
            }
        }
        throw last!;
    }

    /// <summary>Whether any of the current request was written to a connection.</summary>
    private sealed class Dispatch
    {
        public volatile bool Sent;
    }

    private static readonly AsyncLocal<Dispatch?> Current = new();

    /// <summary>Checks each hop's address, follows redirects itself, limits sizes, and applies one deadline to the whole exchange.</summary>
    private sealed class GuardHandler(OutboundPolicy policy) : DelegatingHandler
    {
        private static readonly HashSet<string> KeptAcrossOrigins = new(StringComparer.OrdinalIgnoreCase) { "Accept", "Accept-Language", "Accept-Encoding", "User-Agent" };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var deadline = new CancellationTokenSource(policy.Timeout + UploadAllowance(request.Content));
            var dispatch = new Dispatch();
            var outer = Current.Value;
            Current.Value = dispatch;
            try
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
                var response = await SendGuardedAsync(request, dispatch, linked.Token);
                if (DownloadAllowance(response) is { } allowance)
                {
                    deadline.CancelAfter(policy.Timeout + allowance);
                }
                var limited = await LimitAsync(response, Math.Max(policy.MaxResponseBytes, policy.MaxDownloadBytes), deadline, linked.Token);
                deadline = null;
                return limited;
            }
            catch (Exception e) when (!ct.IsCancellationRequested && e is HttpRequestException or IOException or SocketException or TimeoutException or OperationCanceledException or OutboundBlockedException or OutboundLimitException)
            {
                var cause = e is OperationCanceledException && deadline?.IsCancellationRequested == true ? new TimeoutException("The service didn't answer in time.", e) : e;
                throw new OutboundSendException(dispatch.Sent, cause);
            }
            finally
            {
                Current.Value = outer;
                deadline?.Dispose();
            }
        }

        private async Task<HttpResponseMessage> SendGuardedAsync(HttpRequestMessage request, Dispatch dispatch, CancellationToken ct)
        {
            byte[]? body = null;
            HttpContentHeaders? contentHeaders = null;
            var streamed = Streams(request.Content) ? request.Content : null;
            if (streamed is not null)
            {
                if (policy.MaxUploadBytes <= 0)
                {
                    throw new OutboundLimitException("This connection doesn't send files.", request: true);
                }
                if (streamed.Headers.ContentLength is not { } length || length > policy.MaxUploadBytes + policy.MaxRequestBytes)
                {
                    throw new OutboundLimitException($"Files sent through this connection may be at most {Size(policy.MaxUploadBytes)}.", request: true);
                }
            }
            else if (request.Content is not null)
            {
                if (request.Content.Headers.ContentLength > policy.MaxRequestBytes)
                {
                    throw TooLarge();
                }
                body = await ReadLimitedAsync(request.Content, policy.MaxRequestBytes, ct);
                contentHeaders = request.Content.Headers;
            }
            var current = request;
            for (var hop = 0; ; hop++)
            {
                Check(current.RequestUri, policy.Origins);
                current.Version = HttpVersion.Version11;
                current.VersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
                current.Headers.UserAgent.Clear();
                current.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
                if (body is not null)
                {
                    current.Content = Content(body, contentHeaders!);
                }
                else if (streamed is not null)
                {
                    current.Content = streamed;
                }
                var response = await base.SendAsync(current, ct);
                dispatch.Sent = true;
                if (!IsRedirect(response.StatusCode) || response.Headers.Location is not { } location)
                {
                    return response;
                }
                response.Dispose();
                if (hop >= MaxRedirects)
                {
                    throw new OutboundBlockedException($"The service redirected more than {MaxRedirects} times.");
                }
                var target = location.IsAbsoluteUri ? location : new Uri(current.RequestUri!, location);
                if (current.RequestUri!.Scheme == Uri.UriSchemeHttps && target.Scheme == Uri.UriSchemeHttp)
                {
                    throw new OutboundBlockedException("The service redirected from https to http, which Avenvail doesn't follow.");
                }
                var method = current.Method;
                if (response.StatusCode == HttpStatusCode.SeeOther || (response.StatusCode is HttpStatusCode.Moved or HttpStatusCode.Found && method == HttpMethod.Post))
                {
                    method = method == HttpMethod.Head ? HttpMethod.Head : HttpMethod.Get;
                    body = null;
                    streamed = null;
                }
                var next = new HttpRequestMessage(method, target) { Version = current.Version };
                var sameOrigin = Uri.Compare(current.RequestUri, target, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0;
                foreach (var header in current.Headers)
                {
                    if (sameOrigin || KeptAcrossOrigins.Contains(header.Key))
                    {
                        next.Headers.TryAddWithoutValidation(header.Key, header.Value);
                    }
                }
                current = next;
            }
        }

        /// <summary>Whether the body streams a file: an <see cref="OutboundFileContent"/>, or multipart content with one.</summary>
        private static bool Streams(HttpContent? content) =>
            content is OutboundFileContent || (content is MultipartContent parts && parts.Any(p => p is OutboundFileContent));

        /// <summary>
        /// Extra time to receive a large file a connection may download, at the same rate as uploads, from when its headers
        /// arrive. Only for a declared length over the buffered response limit and within the download limit.
        /// </summary>
        private TimeSpan? DownloadAllowance(HttpResponseMessage response) =>
            response.Content.Headers.ContentLength is { } length && length > policy.MaxResponseBytes && length <= policy.MaxDownloadBytes
                ? TimeSpan.FromSeconds(length / (double)Outbound.MinUploadBytesPerSecond)
                : null;

        private TimeSpan UploadAllowance(HttpContent? content) =>
            policy.MaxUploadBytes > 0 && Streams(content) && content!.Headers.ContentLength is { } length
                ? TimeSpan.FromSeconds(Math.Min(length, policy.MaxUploadBytes) / (double)Outbound.MinUploadBytesPerSecond)
                : TimeSpan.Zero;

        public static void Check(Uri? uri, OutboundOrigins origins)
        {
            if (uri is not { IsAbsoluteUri: true } || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                throw new OutboundBlockedException("Avenvail only sends requests to http and https addresses.");
            }
            if (!string.IsNullOrEmpty(uri.UserInfo))
            {
                throw new OutboundBlockedException("Addresses with a user name or password in them aren't allowed. Use the connection's credentials instead.");
            }
            if (origins.Only is { Count: 0 })
            {
                throw new OutboundBlockedException("This connection has no address it may send to.");
            }
            if (origins.Only is { } only && !only.Any(o => Uri.Compare(o, uri, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0))
            {
                throw new OutboundBlockedException($"This connection only sends to {string.Join(", ", only.Select(o => o.Host).Distinct())}, not {uri.Host}.");
            }
        }

        /// <summary>Counts the bytes actually read; a declared length only refuses early.</summary>
        private static async Task<byte[]> ReadLimitedAsync(HttpContent content, int max, CancellationToken ct)
        {
            await using var stream = await content.ReadAsStreamAsync(ct);
            using var buffer = new MemoryStream();
            var chunk = new byte[16 * 1024];
            int read;
            while ((read = await stream.ReadAsync(chunk, ct)) > 0)
            {
                if (buffer.Length + read > max)
                {
                    throw new OutboundLimitException($"Requests to this connection may be at most {Size(max)}.", request: true);
                }
                buffer.Write(chunk, 0, read);
            }
            return buffer.ToArray();
        }

        private static ByteArrayContent Content(byte[] body, HttpContentHeaders headers)
        {
            var content = new ByteArrayContent(body);
            foreach (var header in headers.Where(h => !h.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)))
            {
                content.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
            return content;
        }

        private static bool IsRedirect(HttpStatusCode status) => status is HttpStatusCode.Moved or HttpStatusCode.Found or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;

        private static async Task<HttpResponseMessage> LimitAsync(HttpResponseMessage response, long maxBytes, CancellationTokenSource deadline, CancellationToken ct)
        {
            if (response.RequestMessage?.Method != HttpMethod.Head && response.Content.Headers.ContentLength > maxBytes)
            {
                response.Dispose();
                throw new OutboundLimitException($"The service's response is larger than {Size(maxBytes)}.");
            }
            var inner = await response.Content.ReadAsStreamAsync(ct);
            var limited = new StreamContent(new LimitedStream(inner, maxBytes, deadline));
            foreach (var header in response.Content.Headers)
            {
                limited.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
            response.Content = limited;
            return response;
        }

        private OutboundLimitException TooLarge() => new($"Requests to this connection may be at most {Size(policy.MaxRequestBytes)}.", request: true);

        private static string Size(long bytes) => bytes switch
        {
            >= 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024 * 1024):0.#} GiB",
            >= 1024 * 1024 => $"{bytes / (1024 * 1024)} MiB",
            _ => $"{bytes / 1024} KiB",
        };
    }

    private sealed class BeforeSendHandler(Func<CancellationToken, Task> before) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            await before(ct);
            return await base.SendAsync(request, ct);
        }
    }

    /// <summary>Marks the request in flight as sent on its first write. HTTP/1.1 writes in the request's own flow.</summary>
    private sealed class WriteTracker(Stream inner) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override int Read(Span<byte> buffer) => inner.Read(buffer);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => inner.ReadAsync(buffer, offset, count, ct);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => inner.ReadAsync(buffer, ct);

        public override void Write(byte[] buffer, int offset, int count)
        {
            Mark();
            inner.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Mark();
            inner.Write(buffer);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        {
            Mark();
            return inner.WriteAsync(buffer, offset, count, ct);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            Mark();
            return inner.WriteAsync(buffer, ct);
        }

        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken ct) => inner.FlushAsync(ct);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        private static void Mark()
        {
            if (Current.Value is { } dispatch)
            {
                dispatch.Sent = true;
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }
            base.Dispose(disposing);
        }

        public override ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    /// <summary>Keeps the pooled handler alive when a client is disposed.</summary>
    private sealed class Shared(HttpMessageHandler pooled) : DelegatingHandler(pooled)
    {
        protected override void Dispose(bool disposing)
        {
        }
    }

    /// <summary>Limits a response body's size, and the time to read it to what is left of the request's timeout.</summary>
    private sealed class LimitedStream(Stream inner, long max, CancellationTokenSource deadline) : Stream
    {
        private long _read;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _read; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
            try
            {
                return Count(await inner.ReadAsync(buffer, linked.Token));
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                throw new TimeoutException("The service didn't finish answering in time.");
            }
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

        private int Count(int read)
        {
            _read += read;
            if (_read > max)
            {
                throw new OutboundLimitException($"The service's response is larger than {max / 1024} KiB.");
            }
            return read;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
                deadline.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}

/// <summary>A stream that releases something it holds, such as a usage slot, when it's disposed.</summary>
public sealed class HoldingStream(Stream inner, IDisposable held) : Stream
{
    public override bool CanRead => inner.CanRead;
    public override bool CanSeek => false;
    public override bool CanWrite => inner.CanWrite;
    public override bool CanTimeout => inner.CanTimeout;
    public override int ReadTimeout { get => inner.ReadTimeout; set => inner.ReadTimeout = value; }
    public override int WriteTimeout { get => inner.WriteTimeout; set => inner.WriteTimeout = value; }
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
    public override int Read(Span<byte> buffer) => inner.Read(buffer);
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => inner.ReadAsync(buffer, offset, count, ct);
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => inner.ReadAsync(buffer, ct);
    public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
    public override void Write(ReadOnlySpan<byte> buffer) => inner.Write(buffer);
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) => inner.WriteAsync(buffer, offset, count, ct);
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) => inner.WriteAsync(buffer, ct);
    public override void Flush() => inner.Flush();
    public override Task FlushAsync(CancellationToken ct) => inner.FlushAsync(ct);
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            inner.Dispose();
            held.Dispose();
        }
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        await inner.DisposeAsync();
        held.Dispose();
        GC.SuppressFinalize(this);
    }
}

public static class AddressRules
{
    /// <summary>A routable public address: not private, loopback, link-local, carrier-grade NAT, multicast or reserved.</summary>
    public static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            return !(b[0] is 0 or 10 or 127 or >= 224
                || (b[0] == 100 && b[1] >= 64 && b[1] < 128)
                || (b[0] == 169 && b[1] == 254)
                || (b[0] == 172 && b[1] >= 16 && b[1] < 32)
                || (b[0] == 192 && b[1] == 0 && b[2] is 0 or 2)
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 198 && b[1] is 18 or 19)
                || (b[0] == 198 && b[1] == 51 && b[2] == 100)
                || (b[0] == 203 && b[1] == 0 && b[2] == 113));
        }
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var b = address.GetAddressBytes();
            return !(IPAddress.IsLoopback(address) || address.Equals(IPAddress.IPv6None) || address.IsIPv6LinkLocal || address.IsIPv6SiteLocal
                || address.IsIPv6Multicast || (b[0] & 0xfe) == 0xfc || (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0d && b[3] == 0xb8)
                || (b[0] == 0 && b[1] == 0x64 && b[2] == 0xff && b[3] == 0x9b));
        }
        return false;
    }

    /// <summary>Link-local and cloud metadata addresses, refused even where private networks are allowed.</summary>
    public static bool IsMetadata(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }
        var b = address.GetAddressBytes();
        return address.AddressFamily == AddressFamily.InterNetwork
            ? b[0] == 169 && b[1] == 254
            : address.IsIPv6LinkLocal || address.Equals(IPAddress.Parse("fd00:ec2::254"));
    }
}
