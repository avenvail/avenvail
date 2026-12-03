using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Avenvail.Api.Configuration;
using Avenvail.Api.Storage;

namespace Avenvail.Tests;

/// <summary>
/// Runs the S3 provider against a fake endpoint that refuses what Cloudflare R2 refuses: streaming
/// SigV4 (aws-chunked) bodies, checksum trailers and unequal multipart part sizes.
/// </summary>
public sealed class S3RequestShapeTests : IAsyncLifetime
{
    private readonly StrictS3 _server = new();

    public Task InitializeAsync()
    {
        _server.Start();
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        _server.Dispose();
        return Task.CompletedTask;
    }

    [Theory]
    [InlineData(1)]
    [InlineData((S3StorageProvider.PartSize * 2) + 123)]
    public async Task Uploads_use_plain_signed_bodies_without_checksum_trailers(int size)
    {
        using var storage = new S3StorageProvider(_server.Options);
        var data = RandomNumberGenerator.GetBytes(size);

        var stored = await storage.PutAsync("blobs/shape", new MemoryStream(data), CancellationToken.None);

        Assert.Equal(size, stored.Size);
        Assert.Empty(_server.Rejections);
        Assert.Equal(data, _server.Objects["blobs/shape"]);
    }

    [Fact]
    public async Task Range_reads_send_a_range_header()
    {
        using var storage = new S3StorageProvider(_server.Options);
        await storage.PutAsync("blobs/range", new MemoryStream(Encoding.ASCII.GetBytes("0123456789")), CancellationToken.None);

        await using var stream = await storage.OpenReadAsync("blobs/range", new ReadRange(2, 3), CancellationToken.None);
        using var reader = new StreamReader(stream);

        Assert.Equal("234", await reader.ReadToEndAsync());
        Assert.Empty(_server.Rejections);
    }

    private sealed class StrictS3 : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly Dictionary<string, SortedDictionary<int, byte[]>> _uploads = [];
        private CancellationTokenSource? _stop;

        public Dictionary<string, byte[]> Objects { get; } = [];
        public List<string> Rejections { get; } = [];
        public S3Options Options { get; private set; } = new();

        public void Start()
        {
            var port = FreePort();
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            _listener.Start();
            Options = new S3Options
            {
                ServiceUrl = $"http://127.0.0.1:{port}",
                AllowInsecureHttp = true,
                Region = "auto",
                Bucket = "bucket",
                AccessKey = "key",
                SecretKey = "secret",
            };
            _stop = new CancellationTokenSource();
            _ = Task.Run(() => LoopAsync(_stop.Token));
        }

        public void Dispose()
        {
            _stop?.Cancel();
            _listener.Close();
        }

        private async Task LoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                HttpListenerContext context;
                try
                {
                    context = await _listener.GetContextAsync();
                }
                catch (Exception) when (ct.IsCancellationRequested || !_listener.IsListening)
                {
                    return;
                }
                try
                {
                    await HandleAsync(context.Request, context.Response);
                }
                finally
                {
                    context.Response.Close();
                }
            }
        }

        private async Task HandleAsync(HttpListenerRequest request, HttpListenerResponse response)
        {
            var path = request.Url!.AbsolutePath;
            var key = path.StartsWith("/bucket/", StringComparison.Ordinal) ? Uri.UnescapeDataString(path["/bucket/".Length..]) : "";
            var query = request.QueryString;
            using var body = new MemoryStream();
            await request.InputStream.CopyToAsync(body);
            var bytes = body.ToArray();

            if (Reject(request, bytes) is { } reason)
            {
                lock (Rejections)
                {
                    Rejections.Add($"{request.HttpMethod} {request.Url.PathAndQuery}: {reason}");
                }
                response.StatusCode = 501;
                await WriteXmlAsync(response, $"<Error><Code>NotImplemented</Code><Message>{reason}</Message></Error>");
                return;
            }

            switch (request.HttpMethod)
            {
                case "HEAD":
                    response.StatusCode = Objects.ContainsKey(key) ? 200 : 404;
                    return;
                case "GET" when Objects.TryGetValue(key, out var stored):
                    var slice = stored;
                    if (request.Headers["Range"] is { } range && range.StartsWith("bytes=", StringComparison.Ordinal))
                    {
                        var bounds = range["bytes=".Length..].Split('-');
                        var start = int.Parse(bounds[0]);
                        var end = Math.Min(int.Parse(bounds[1]), stored.Length - 1);
                        slice = stored[start..(end + 1)];
                        response.StatusCode = 206;
                        response.AddHeader("Content-Range", $"bytes {start}-{end}/{stored.Length}");
                    }
                    response.ContentLength64 = slice.Length;
                    await response.OutputStream.WriteAsync(slice);
                    return;
                case "GET":
                    response.StatusCode = 404;
                    return;
                case "POST" when query["uploads"] is not null || request.Url.Query.Contains("uploads"):
                    var uploadId = Guid.NewGuid().ToString("N");
                    _uploads[uploadId] = [];
                    await WriteXmlAsync(response, $"<InitiateMultipartUploadResult><Bucket>bucket</Bucket><Key>{key}</Key><UploadId>{uploadId}</UploadId></InitiateMultipartUploadResult>");
                    return;
                case "PUT" when query["partNumber"] is { } part:
                    _uploads[query["uploadId"]!][int.Parse(part)] = bytes;
                    response.AddHeader("ETag", $"\"{Convert.ToHexStringLower(MD5.HashData(bytes))}\"");
                    return;
                case "POST" when query["uploadId"] is { } id:
                    var parts = _uploads[id].Values.ToList();
                    if (parts.Count > 1 && parts[..^1].Any(p => p.Length != parts[0].Length))
                    {
                        Rejections.Add("parts before the last differ in size");
                        response.StatusCode = 400;
                        return;
                    }
                    Objects[key] = parts.SelectMany(p => p).ToArray();
                    _uploads.Remove(id);
                    await WriteXmlAsync(response, $"<CompleteMultipartUploadResult><Bucket>bucket</Bucket><Key>{key}</Key><ETag>\"x-{parts.Count}\"</ETag></CompleteMultipartUploadResult>");
                    return;
                case "PUT":
                    Objects[key] = bytes;
                    response.AddHeader("ETag", $"\"{Convert.ToHexStringLower(MD5.HashData(bytes))}\"");
                    return;
                case "DELETE":
                    Objects.Remove(key);
                    response.StatusCode = 204;
                    return;
                default:
                    response.StatusCode = 400;
                    return;
            }
        }

        private static string? Reject(HttpListenerRequest request, byte[] body)
        {
            var sha = request.Headers["x-amz-content-sha256"];
            if (sha is not null && sha.StartsWith("STREAMING-", StringComparison.Ordinal))
            {
                return $"streaming payload {sha}";
            }
            if (request.Headers["Content-Encoding"]?.Contains("aws-chunked") == true)
            {
                return "aws-chunked content encoding";
            }
            if (request.Headers["x-amz-trailer"] is { } trailer)
            {
                return $"trailer {trailer}";
            }
            if (request.Headers.AllKeys.FirstOrDefault(k => k?.StartsWith("x-amz-checksum-", StringComparison.OrdinalIgnoreCase) == true) is { } checksum)
            {
                return $"checksum header {checksum}";
            }
            if (sha is { Length: 64 } && sha != Convert.ToHexStringLower(SHA256.HashData(body)))
            {
                return "payload hash mismatch";
            }
            return null;
        }

        private static async Task WriteXmlAsync(HttpListenerResponse response, string xml)
        {
            var bytes = Encoding.UTF8.GetBytes($"<?xml version=\"1.0\" encoding=\"UTF-8\"?>{xml.Replace("<InitiateMultipartUploadResult>", "<InitiateMultipartUploadResult xmlns=\"http://s3.amazonaws.com/doc/2006-03-01/\">").Replace("<CompleteMultipartUploadResult>", "<CompleteMultipartUploadResult xmlns=\"http://s3.amazonaws.com/doc/2006-03-01/\">")}");
            response.ContentType = "application/xml";
            response.ContentLength64 = bytes.Length;
            await response.OutputStream.WriteAsync(bytes);
        }

        private static int FreePort()
        {
            using var socket = new TcpListener(IPAddress.Loopback, 0);
            socket.Start();
            return ((IPEndPoint)socket.LocalEndpoint).Port;
        }
    }
}
