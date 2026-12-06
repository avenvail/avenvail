using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Xml;
using System.Xml.Linq;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Plugins.S3;

public sealed class S3ConnectionType(TimeProvider clock) : IConnectionType<S3Connection.Settings>
{
    public const string TestKey = ".avenvail-connection-test";

    /// <summary>Attempts at one key when S3 answers 409: a concurrent write or delete interrupted the put, which AWS says to retry.</summary>
    public const int MaxConflictAttempts = 3;

    private const int MaxErrorBytes = 16 * 1024;

    private static readonly string[] CredentialCodes = ["InvalidAccessKeyId", "SignatureDoesNotMatch", "InvalidToken", "ExpiredToken", "InvalidSecurity", "Unauthorized"];

    public object CreateClient(ConnectionContext<S3Connection.Settings> connection, Capability capability) => new Client(connection, clock);

    /// <summary>Reads one byte of an object that usually doesn't exist, which changes nothing and tells the key, bucket and region apart.</summary>
    public async Task<ConnectionTestResult> TestAsync(ConnectionContext<S3Connection.Settings> connection, CancellationToken ct)
    {
        var client = new Client(connection, clock);
        IReadOnlyList<string> folder;
        try
        {
            folder = S3Connection.FolderOf(connection.Settings);
        }
        catch (NodeException e)
        {
            return new ConnectionTestResult([new ConnectionCheck(ConnectionChecks.Model, "Folder", CheckStatus.Failed, e.Message)]);
        }
        using var request = client.Request(HttpMethod.Get, client.ObjectUri([.. folder, TestKey]));
        request.Headers.Range = new RangeHeaderValue(0, 0);
        client.Sign(request, S3Signer.EmptyPayload);
        var (response, failure) = await Outbound.ProbeAsync(connection.Http, request, ct);
        if (response is null)
        {
            return new ConnectionTestResult([new ConnectionCheck(ConnectionChecks.Reachable, "Reachable", CheckStatus.Failed, failure)]);
        }
        using (response)
        {
            var reachable = new ConnectionCheck(ConnectionChecks.Reachable, "Reachable", CheckStatus.Passed, "The service answered.");
            var credentials = new ConnectionCheck(ConnectionChecks.Auth, "Access key", CheckStatus.Passed, "The service accepted the access key.");
            var bucket = new ConnectionCheck(ConnectionChecks.Model, "Bucket", CheckStatus.Passed, "The bucket exists.");
            if (response.IsSuccessStatusCode)
            {
                return new ConnectionTestResult([reachable, credentials, bucket]);
            }
            var error = await ReadErrorAsync(response, ct);
            if (error is null)
            {
                return new ConnectionTestResult([reachable, new ConnectionCheck("s3", "S3", CheckStatus.Failed,
                    string.Create(CultureInfo.InvariantCulture, $"The address answered with {(int)response.StatusCode}, but not like an S3 service. Check the endpoint."))]);
            }
            var region = response.Headers.TryGetValues("x-amz-bucket-region", out var regions) ? regions.FirstOrDefault() : null;
            return error.Code switch
            {
                "NoSuchKey" => new ConnectionTestResult([reachable, credentials, bucket]),
                "NoSuchBucket" => new ConnectionTestResult([reachable, credentials, bucket with { Status = CheckStatus.Failed, Message = "The bucket doesn't exist. Create it, or check its name." }]),
                "AccessDenied" => new ConnectionTestResult([reachable, credentials, bucket with
                {
                    Status = CheckStatus.Warning,
                    Message = "The key can't read from the bucket, so Avenvail couldn't check it. Copying only needs permission to write.",
                }]),
                _ when CredentialCodes.Contains(error.Code) => new ConnectionTestResult([reachable, credentials with
                {
                    Status = CheckStatus.Failed,
                    Message = "The service refused the access key ID or secret.",
                }]),
                "RequestTimeTooSkewed" => new ConnectionTestResult([reachable, credentials with
                {
                    Status = CheckStatus.Failed,
                    Message = "The service refused the request because this server's clock is wrong.",
                }]),
                "PermanentRedirect" or "AuthorizationHeaderMalformed" or "IllegalLocationConstraintException" => new ConnectionTestResult([reachable, credentials, bucket with
                {
                    Status = CheckStatus.Failed,
                    Message = region is { Length: > 0 }
                        ? $"The bucket is in {region}. Use that region's endpoint, or set Region."
                        : "The bucket is in another region. Use that region's endpoint, or set Region.",
                }]),
                _ => new ConnectionTestResult([reachable, new ConnectionCheck("s3", "S3", CheckStatus.Failed,
                    Outbound.Sanitize($"The service answered {(int)response.StatusCode} {error.Code}: {error.Message}"))]),
            };
        }
    }

    internal sealed record S3Error(string Code, string? Message);

    /// <summary>The S3 error document's code and message, or null when the body isn't one.</summary>
    internal static async Task<S3Error?> ReadErrorAsync(HttpResponseMessage response, CancellationToken ct)
    {
        string text;
        try
        {
            text = await Outbound.ReadTextAsync(response, MaxErrorBytes, ct);
        }
        catch (NodeException)
        {
            return null;
        }
        if (text.Length == 0)
        {
            return response.StatusCode switch
            {
                HttpStatusCode.NotFound => new S3Error("NotFound", null),
                HttpStatusCode.Forbidden => new S3Error("Forbidden", null),
                _ => null,
            };
        }
        try
        {
            using var reader = XmlReader.Create(new StringReader(text), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            var root = XDocument.Load(reader).Root;
            var code = root?.Elements().FirstOrDefault(e => e.Name.LocalName == "Code")?.Value;
            return root?.Name.LocalName == "Error" && !string.IsNullOrEmpty(code)
                ? new S3Error(code, root.Elements().FirstOrDefault(e => e.Name.LocalName == "Message")?.Value)
                : null;
        }
        catch (XmlException)
        {
            return null;
        }
    }

    /// <summary>The classified step error for a failed S3 response. S3 stores nothing on a 4xx answer.</summary>
    internal static async Task<NodeException> FailureAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var status = (int)response.StatusCode;
        var error = await ReadErrorAsync(response, ct);
        var detail = error is null ? null : Outbound.Sanitize(error.Message is { Length: > 0 } m ? $"{error.Code}: {m}" : error.Code);
        var outcome = status is >= 400 and < 500 ? ExternalOutcome.Rejected : ExternalOutcome.Uncertain;
        return (status, error?.Code) switch
        {
            (503, "SlowDown") or (429, _) => Outbound.Classified("provider_throttled", $"The service asked to slow down ({status}).", ExternalOutcome.Uncertain, TimeSpan.FromSeconds(30), detail: detail),
            (_, "NoSuchBucket") => Outbound.Classified("s3_bucket_missing", "The connection's bucket doesn't exist.", outcome, retryable: false, detail: detail),
            (401 or 403, _) => Outbound.Classified("connection_auth_failed", $"The service refused the access key ({status}).", outcome, retryable: false, detail: detail),
            ( >= 500 or 408, _) => Outbound.Classified("provider_error", $"The service failed ({status}).", ExternalOutcome.Uncertain, detail: detail),
            _ => Outbound.Classified("provider_rejected", $"The service refused the request ({status}).", outcome, retryable: false, detail: detail),
        };
    }

    internal sealed class Client(ConnectionContext<S3Connection.Settings> connection, TimeProvider clock) : IS3Client
    {
        private readonly Uri _bucket = S3Connection.BucketUri(connection.Settings);
        private readonly string _region = S3Connection.RegionOf(connection.Settings);

        public async Task<S3Result> PutAsync(IReadOnlyList<string> folder, string name, OutboundFile file, RemoteConflict conflict, CancellationToken ct)
        {
            IReadOnlyList<string> prefix = [.. S3Connection.FolderOf(connection.Settings), .. folder];
            var candidate = name;
            for (var attempt = 1; ; attempt++)
            {
                IReadOnlyList<string> parts = [.. prefix, candidate];
                if (conflict == RemoteConflict.Replace)
                {
                    await PutObjectAsync(parts, file, ifNoneMatch: false, ct);
                    return Result(parts, true);
                }
                if (!await ExistsAsync(parts, ct) && await PutObjectAsync(parts, file, ifNoneMatch: true, ct))
                {
                    return Result(parts, true);
                }
                switch (conflict)
                {
                    case RemoteConflict.Skip:
                        return Result(parts, false);
                    case RemoteConflict.Fail:
                        throw new NodeException("s3_object_exists", $"“{string.Join('/', parts)}” already exists in the bucket.");
                }
                if (attempt > RemotePath.MaxRenames)
                {
                    throw new NodeException("s3_object_exists", string.Create(CultureInfo.InvariantCulture, $"“{name}” and {RemotePath.MaxRenames} numbered copies already exist."));
                }
                candidate = RemotePath.Numbered(name, attempt + 1);
            }
        }

        private S3Result Result(IReadOnlyList<string> parts, bool written)
        {
            var key = string.Join('/', parts);
            var url = connection.Settings.PublicUrl is { Length: > 0 } publicUrl && S3Connection.TryPublicUri(publicUrl, parts) is { } link
                ? link
                : ObjectUri(parts);
            return new S3Result(connection.Settings.Bucket, key, url, written);
        }

        /// <summary>
        /// Puts the object; with <paramref name="ifNoneMatch"/>, only when the key is free, so an object created since the
        /// check is never overwritten. False when the key was taken (412). A 409 stored nothing, so it puts the same key again.
        /// </summary>
        private async Task<bool> PutObjectAsync(IReadOnlyList<string> parts, OutboundFile file, bool ifNoneMatch, CancellationToken ct)
        {
            for (var attempt = 1; ; attempt++)
            {
                using var request = Request(HttpMethod.Put, ObjectUri(parts));
                request.Content = Outbound.FileContent(file);
                if (ifNoneMatch)
                {
                    request.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
                }
                Sign(request, S3Signer.UnsignedPayload);
                using var response = await SendAsync(request, ct);
                if (ifNoneMatch && response.StatusCode == HttpStatusCode.PreconditionFailed)
                {
                    return false;
                }
                if (response.StatusCode == HttpStatusCode.Conflict && attempt < MaxConflictAttempts)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt), clock, ct);
                    continue;
                }
                if (!response.IsSuccessStatusCode)
                {
                    throw await FailureAsync(response, ct);
                }
                return true;
            }
        }

        /// <summary>A 403 counts as free: without permission to list, S3 answers 403 for a missing key, and the conditional put still guards it.</summary>
        private async Task<bool> ExistsAsync(IReadOnlyList<string> parts, CancellationToken ct)
        {
            using var request = Request(HttpMethod.Head, ObjectUri(parts));
            Sign(request, S3Signer.EmptyPayload);
            using var response = await SendAsync(request, ct);
            if (response.IsSuccessStatusCode)
            {
                return true;
            }
            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden)
            {
                return false;
            }
            throw await FailureAsync(response, ct);
        }

        internal Uri ObjectUri(IReadOnlyList<string> parts) => new(_bucket, string.Join('/', parts.Select(S3Signer.Escape)));

        internal HttpRequestMessage Request(HttpMethod method, Uri address) => new(method, address);

        internal void Sign(HttpRequestMessage request, string payloadHash) =>
            S3Signer.Sign(request, connection.Settings.AccessKeyId, connection.Settings.SecretAccessKey, _region, clock.GetUtcNow(), payloadHash);

        private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            try
            {
                return await connection.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            }
            catch (Exception e) when (Outbound.Failure(e, ct) is { } failure)
            {
                throw failure;
            }
        }
    }
}
