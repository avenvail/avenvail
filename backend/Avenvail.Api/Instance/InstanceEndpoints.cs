using System.Diagnostics;
using System.Reflection;
using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.Extensions.Options;
using Avenvail.Api.Configuration;
using Avenvail.Api.Security;
using Avenvail.Api.Storage;

namespace Avenvail.Api.Instance;

/// <summary>Read-only instance details and a storage round-trip check for the dashboard. Session only; storage details and the check are for administrators.</summary>
public static class InstanceEndpoints
{
    public sealed record StorageInfo(string Provider, string? Endpoint, string? Bucket, string? Prefix, long? AvailableBytes);

    public sealed record InstanceInfo(string Version, string BaseUrl, string UploadUrl, long MaxUploadBytes, long UploadChunkBytes, int TrashRetentionDays, StorageInfo? Storage, string ShortLinkUrl);

    public sealed record StorageTestStep(string Name, bool Ok, long ElapsedMs, string? Error);

    public sealed record StorageTestResult(bool Ok, string Provider, StorageTestStep[] Steps);

    private const int ProbeBytes = 64 * 1024;

    public static void MapInstanceEndpoints(this IEndpointRouteBuilder app)
    {
        var instance = app.MapGroup("/api/v1/instance").RequireAuthorization(AuthPolicies.Session);
        instance.MapGet("", Info).WithName("GetInstance").WithSummary("Get instance information");
        app.MapGet("/api/v1/instance/source", Source).WithName("GetSourceCode").WithSummary("Get the license and source code link");
        instance.MapPost("/storage-test", StorageTestAsync).RequireAuthorization(AuthPolicies.Admin).DisableAntiforgery().WithName("TestStorage").WithSummary("Test the storage backend");
    }

    internal static readonly string Version =
        typeof(InstanceEndpoints).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? "unknown";

    /// <summary>The license and where to get this instance's source code. Anyone may read it, signed in or not.</summary>
    private static SourceCode.SourceInfo Source(IOptions<AvenvailOptions> options) => SourceInfo(options.Value);

    internal static SourceCode.SourceInfo SourceInfo(AvenvailOptions o) =>
        new(SourceCode.License, SourceCode.Url(o.SourceUrl, Version, o.SourceRevision));

    private static InstanceInfo Info(ClaimsPrincipal user, IOptions<AvenvailOptions> options, IStorageProvider storage)
    {
        var o = options.Value;
        if (!AuthPolicies.IsAdmin(user))
        {
            return new InstanceInfo(Version, o.BaseUri.ToString().TrimEnd('/'), o.Url("/api/v1/uploads"), o.MaxUploadBytes, o.ResumableUploads.ChunkBytes, o.TrashRetentionDays, null, o.Url("/api/v1/short-links"));
        }
        var available = storage is IStorageCapacity capacity ? capacity.GetAvailableBytes() : null;
        var info = storage.Id == "s3"
            ? new StorageInfo("s3", EndpointOrigin(o.Storage.S3.ServiceUrl), o.Storage.S3.Bucket, NullIfEmpty(o.Storage.S3.Prefix.Trim('/')), available)
            : new StorageInfo(storage.Id, null, null, null, available);
        return new InstanceInfo(Version, o.BaseUri.ToString().TrimEnd('/'), o.Url("/api/v1/uploads"), o.MaxUploadBytes, o.ResumableUploads.ChunkBytes, o.TrashRetentionDays, info, o.Url("/api/v1/short-links"));
    }

    /// <summary>Writes, stats, reads back and deletes a random probe object under <c>probes/</c>.</summary>
    private static async Task<StorageTestResult> StorageTestAsync(IStorageProvider storage, ILoggerFactory loggers, CancellationToken ct)
    {
        var log = loggers.CreateLogger(typeof(InstanceEndpoints));
        var key = $"probes/{Guid.CreateVersion7():N}";
        var payload = RandomNumberGenerator.GetBytes(ProbeBytes);
        var steps = new List<StorageTestStep>();
        var written = false;

        async Task<bool> Step(string name, Func<Task> action)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                await action();
                steps.Add(new StorageTestStep(name, true, sw.ElapsedMilliseconds, null));
                return true;
            }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                log.LogWarning(e, "Storage test step {Step} failed", name);
                steps.Add(new StorageTestStep(name, false, sw.ElapsedMilliseconds, Describe(e)));
                return false;
            }
        }

        var ok = await Step("write", async () =>
        {
            using var content = new MemoryStream(payload, writable: false);
            await storage.PutAsync(key, content, ct);
            written = true;
        })
        && await Step("stat", async () =>
        {
            var meta = await storage.StatAsync(key, ct);
            if (meta.Size != ProbeBytes)
            {
                throw new InvalidDataException($"Stored size is {meta.Size} bytes, expected {ProbeBytes}.");
            }
        })
        && await Step("read", async () =>
        {
            await using var stream = await storage.OpenReadAsync(key, null, ct);
            using var copy = new MemoryStream();
            await stream.CopyToAsync(copy, ct);
            if (!CryptographicOperations.FixedTimeEquals(copy.ToArray(), payload))
            {
                throw new InvalidDataException("The bytes read back do not match the bytes written.");
            }
        });

        if (written)
        {
            ok &= await Step("delete", async () =>
            {
                await storage.DeleteAsync(key, ct);
                try
                {
                    await storage.StatAsync(key, ct);
                    throw new InvalidDataException("The probe object still exists after delete.");
                }
                catch (StorageObjectNotFoundException)
                {
                }
            });
        }

        return new StorageTestResult(ok, storage.Id, [.. steps]);
    }

    private static string Describe(Exception e)
    {
        var message = e.GetBaseException().Message;
        return message.Length > 300 ? message[..300] + "…" : message;
    }

    private static string? EndpointOrigin(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.GetLeftPart(UriPartial.Authority) : null;

    private static string? NullIfEmpty(string value) => value.Length == 0 ? null : value;
}
