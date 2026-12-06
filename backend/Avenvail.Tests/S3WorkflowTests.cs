using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Amazon.S3.Model;
using Avenvail.Plugins.S3;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace Avenvail.Tests;

/// <summary>The S3 connection and the Copy and Move to S3 steps, against a fake S3 service and, when one is set up, a real one.</summary>
public sealed partial class AiWorkflowTests
{
    private Receiver? _s3;

    /// <summary>Objects on the fake service, by bucket and decoded key, with their bodies.</summary>
    private readonly ConcurrentDictionary<string, string> _s3Objects = new(StringComparer.Ordinal);

    /// <summary>How many puts the fake answers with 409, as when a concurrent delete interrupts them.</summary>
    private int _s3Conflicts;

    private async Task<Receiver> S3ServerAsync()
    {
        if (_s3 is not null)
        {
            return _s3;
        }
        _s3 = await Receiver.StartAsync();
        _s3.Handle = async ctx =>
        {
            var path = Uri.UnescapeDataString(ctx.Request.Path.Value!).TrimStart('/');
            var bucket = path.Split('/')[0];
            if (!ctx.Request.Headers.Authorization.ToString().StartsWith("AWS4-HMAC-SHA256 Credential=AKID/", StringComparison.Ordinal))
            {
                await ErrorAsync(403, "InvalidAccessKeyId", "The AWS Access Key Id you provided does not exist in our records.");
                return;
            }
            if (bucket != "photos")
            {
                await ErrorAsync(404, "NoSuchBucket", "The specified bucket does not exist");
                return;
            }
            var exists = _s3Objects.ContainsKey(path);
            switch (ctx.Request.Method)
            {
                case "GET" when !exists:
                    await ErrorAsync(404, "NoSuchKey", "The specified key does not exist.");
                    break;
                case "HEAD":
                    ctx.Response.StatusCode = exists ? 200 : 404;
                    break;
                case "PUT" when exists && ctx.Request.Headers.IfNoneMatch == "*":
                    await ErrorAsync(412, "PreconditionFailed", "At least one of the pre-conditions you specified did not hold");
                    break;
                case "PUT" when Interlocked.Decrement(ref _s3Conflicts) >= 0:
                    await ErrorAsync(409, "ConditionalRequestConflict", "A conflicting operation occurred.");
                    break;
                case "PUT":
                    _s3Objects[path] = _s3.Requests.Last().Body;
                    ctx.Response.Headers.ETag = "\"etag\"";
                    break;
                default:
                    ctx.Response.StatusCode = 405;
                    break;
            }

            Task ErrorAsync(int status, string code, string message)
            {
                ctx.Response.StatusCode = status;
                ctx.Response.ContentType = "application/xml";
                return ctx.Response.WriteAsync($"<?xml version=\"1.0\" encoding=\"UTF-8\"?><Error><Code>{code}</Code><Message>{message}</Message></Error>");
            }
        };
        return _s3;
    }

    private async Task<Guid> S3ConnectionAsync(string accessKey = "AKID", string bucket = "photos", string? folder = "avenvail", string? publicUrl = null, HttpStatusCode expected = HttpStatusCode.Created)
    {
        var server = await S3ServerAsync();
        var created = await ApiAsync(HttpMethod.Post, "/api/v1/connections", new
        {
            typeId = "avenvail.s3.bucket",
            presetId = "minio",
            name = $"Bucket {Guid.NewGuid():N}"[..14],
            settings = new { endpoint = server.Url, bucket, accessKeyId = accessKey, secretAccessKey = "secret", folder, publicUrl },
        }, expected);
        return expected == HttpStatusCode.Created ? created.GetProperty("id").GetGuid() : Guid.Empty;
    }

    private async Task<(JsonElement Run, Guid File)> S3RunAsync(string type, object settings)
    {
        var workflow = await WorkflowAsync($"S3 {Guid.NewGuid():N}"[..12], settings, type);
        var file = await UploadAsync();
        return (await StartAsync(workflow, file), file);
    }

    private static string Check(JsonElement connection, string id) =>
        connection.GetProperty("lastTest").GetProperty("checks").EnumerateArray().Single(c => c.GetProperty("id").GetString() == id).GetProperty("status").GetString()!;

    [Fact]
    public async Task S3_connections_are_listed_under_storage_with_presets()
    {
        var types = await ApiAsync(HttpMethod.Get, "/api/v1/connection-types");
        var s3 = types.GetProperty("items").EnumerateArray().Single(t => t.GetProperty("id").GetString() == "avenvail.s3.bucket");
        Assert.Equal("storage", s3.GetProperty("category").GetString());
        Assert.Equal(["r2", "b2", "minio", "aws", "wasabi", "s3"], s3.GetProperty("presets").EnumerateArray().Select(p => p.GetProperty("id").GetString()));
    }

    [Fact]
    public async Task Testing_an_S3_connection_reads_a_missing_object_and_tells_key_and_bucket_apart()
    {
        var good = await ApiAsync(HttpMethod.Post, $"/api/v1/connections/{await S3ConnectionAsync()}/test");
        Assert.Equal("passed", good.GetProperty("lastTest").GetProperty("status").GetString());
        var probe = _s3!.Requests.Last();
        Assert.Equal("GET", probe.Method);
        Assert.Equal("/photos/avenvail/.avenvail-connection-test", probe.Path);
        Assert.Equal("bytes=0-0", probe.Headers["Range"]);

        var badKey = await ApiAsync(HttpMethod.Post, $"/api/v1/connections/{await S3ConnectionAsync(accessKey: "WRONG")}/test");
        Assert.Equal("failed", Check(badKey, "auth"));

        var missing = await ApiAsync(HttpMethod.Post, $"/api/v1/connections/{await S3ConnectionAsync(bucket: "nowhere")}/test");
        Assert.Equal("passed", Check(missing, "auth"));
        Assert.Equal("failed", Check(missing, "model"));
    }

    [Fact]
    public async Task Copy_to_S3_streams_the_file_under_the_connection_folder()
    {
        var connection = await S3ConnectionAsync(publicUrl: "https://files.example.com/");
        var (run, file) = await S3RunAsync("avenvail.s3.copy@1", new { connection = new { id = connection }, folder = "Uploads / 2026", name = new { template = "{{ subject.name | upper }}" } });
        Assert.Equal("succeeded", run.GetProperty("run").GetProperty("state").GetString());
        var outputs = Outputs(run);
        Assert.Equal("avenvail/Uploads/2026/HELLO.TXT", outputs.GetProperty("key").GetString());
        Assert.Equal("photos", outputs.GetProperty("bucket").GetString());
        Assert.Equal("https://files.example.com/avenvail/Uploads/2026/HELLO.TXT", outputs.GetProperty("url").GetString());
        Assert.True(outputs.GetProperty("written").GetBoolean());

        var put = _s3!.Requests.Single(r => r.Method == "PUT");
        Assert.Equal("/photos/avenvail/Uploads/2026/HELLO.TXT", put.Path);
        Assert.Equal("hello", put.Body);
        Assert.Equal("*", put.Headers["If-None-Match"]);
        Assert.Equal("UNSIGNED-PAYLOAD", put.Headers["x-amz-content-sha256"]);
        Assert.StartsWith("text/plain", put.Headers["Content-Type"]);
        Assert.DoesNotContain(put.Headers.Keys, h => h.Equals("x-amz-acl", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("Active", await WithDbAsync(db => db.Files.Where(f => f.Id == file).Select(f => f.State.ToString()).SingleAsync()));
    }

    [Fact]
    public async Task Copy_to_S3_numbers_leaves_or_fails_on_a_taken_key()
    {
        var connection = await S3ConnectionAsync(folder: null);
        _s3Objects["photos/hello.txt"] = "old";
        _s3Objects["photos/hello (2).txt"] = "old";

        var (renamed, _) = await S3RunAsync("avenvail.s3.copy@1", new { connection = new { id = connection } });
        Assert.Equal("hello (3).txt", Outputs(renamed).GetProperty("key").GetString());
        Assert.EndsWith("/photos/hello%20%283%29.txt", Outputs(renamed).GetProperty("url").GetString());

        var (left, _) = await S3RunAsync("avenvail.s3.copy@1", new { connection = new { id = connection }, onConflict = "skip" });
        Assert.False(Outputs(left).GetProperty("written").GetBoolean());

        var (failed, _) = await S3RunAsync("avenvail.s3.copy@1", new { connection = new { id = connection }, onConflict = "fail" });
        Assert.Equal("s3_object_exists", Step(failed).GetProperty("errorCode").GetString());

        var (replaced, _) = await S3RunAsync("avenvail.s3.copy@1", new { connection = new { id = connection }, onConflict = "replace" });
        Assert.Equal("hello.txt", Outputs(replaced).GetProperty("key").GetString());
        Assert.Equal("hello", _s3Objects["photos/hello.txt"]);
        Assert.False(_s3!.Requests.Last().Headers.ContainsKey("If-None-Match"));
    }

    [Fact]
    public async Task Move_to_S3_trashes_the_file_only_after_it_is_stored()
    {
        var connection = await S3ConnectionAsync();
        var (moved, file) = await S3RunAsync("avenvail.s3.move@1", new { connection = new { id = connection }, folder = "Archive" });
        Assert.Equal("succeeded", moved.GetProperty("run").GetProperty("state").GetString());
        Assert.True(_s3Objects.ContainsKey("photos/avenvail/Archive/hello.txt"));
        Assert.Equal("Trashed", await WithDbAsync(db => db.Files.Where(f => f.Id == file).Select(f => f.State.ToString()).SingleAsync()));

        var broken = await S3ConnectionAsync(bucket: "nowhere");
        var (failed, kept) = await S3RunAsync("avenvail.s3.move@1", new { connection = new { id = broken } });
        Assert.Equal("s3_bucket_missing", Step(failed).GetProperty("errorCode").GetString());
        Assert.Equal("Active", await WithDbAsync(db => db.Files.Where(f => f.Id == kept).Select(f => f.State.ToString()).SingleAsync()));
    }

    [Fact]
    public async Task Copy_to_S3_puts_the_same_key_again_after_a_409()
    {
        var connection = await S3ConnectionAsync(folder: null);
        _s3Conflicts = 1;
        var (run, _) = await S3RunAsync("avenvail.s3.copy@1", new { connection = new { id = connection } });
        Assert.Equal("succeeded", run.GetProperty("run").GetProperty("state").GetString());
        Assert.Equal("hello.txt", Outputs(run).GetProperty("key").GetString());
        Assert.Equal(["/photos/hello.txt", "/photos/hello.txt"], _s3!.Requests.Where(r => r.Method == "PUT").Select(r => r.Path));

        _s3Conflicts = S3ConnectionType.MaxConflictAttempts;
        var (failed, _) = await S3RunAsync("avenvail.s3.copy@1", new { connection = new { id = connection }, name = "other.txt" });
        Assert.Equal("provider_rejected", Step(failed).GetProperty("errorCode").GetString());
        Assert.False(_s3Objects.ContainsKey("photos/other.txt"));
    }

    [Fact]
    public async Task Move_to_S3_keeps_the_file_when_it_leaves_an_existing_object()
    {
        var connection = await S3ConnectionAsync(folder: null);
        _s3Objects["photos/hello.txt"] = "someone else's";
        var (left, file) = await S3RunAsync("avenvail.s3.move@1", new { connection = new { id = connection }, onConflict = "skip" });
        Assert.Equal("succeeded", left.GetProperty("run").GetProperty("state").GetString());
        Assert.False(Outputs(left).GetProperty("written").GetBoolean());
        Assert.Equal("someone else's", _s3Objects["photos/hello.txt"]);
        Assert.Equal("Active", await WithDbAsync(db => db.Files.Where(f => f.Id == file).Select(f => f.State.ToString()).SingleAsync()));
    }

    [Fact]
    public async Task S3_public_addresses_keep_their_path_and_refuse_queries()
    {
        await S3ConnectionAsync(publicUrl: "https://cdn.example.com/files?sig=1", expected: HttpStatusCode.UnprocessableEntity);
        await S3ConnectionAsync(publicUrl: "https://cdn.example.com/files#top", expected: HttpStatusCode.UnprocessableEntity);
        await S3ConnectionAsync(publicUrl: "https://cdn.exa mple.com/files", expected: HttpStatusCode.UnprocessableEntity);
        await S3ConnectionAsync(publicUrl: "https://[bad/files", expected: HttpStatusCode.UnprocessableEntity);
        await S3ConnectionAsync(folder: "../up", expected: HttpStatusCode.UnprocessableEntity);
        var connection = await S3ConnectionAsync(folder: null, publicUrl: "https://cdn.example.com/files");
        var (run, _) = await S3RunAsync("avenvail.s3.copy@1", new { connection = new { id = connection }, name = "a b#c?.txt" });
        Assert.Equal("https://cdn.example.com/files/a%20b%23c%3F.txt", Outputs(run).GetProperty("url").GetString());
    }

    [Fact]
    public async Task S3_folders_and_names_cannot_climb_out_of_the_connection_folder()
    {
        var connection = await S3ConnectionAsync();
        var (run, _) = await S3RunAsync("avenvail.s3.copy@1", new { connection = new { id = connection }, folder = "../secrets" });
        Assert.Equal("input_invalid", Step(run).GetProperty("errorCode").GetString());
        var (named, _) = await S3RunAsync("avenvail.s3.copy@1", new { connection = new { id = connection }, name = "a/b.txt" });
        Assert.Equal("input_invalid", Step(named).GetProperty("errorCode").GetString());
        Assert.DoesNotContain(_s3!.Requests, r => r.Method == "PUT");
    }

    /// <summary>Signatures, escaping and conditional puts against a real service, when AVENVAIL_TEST_S3_SERVICE_URL is set.</summary>
    [Fact]
    public async Task Copy_to_S3_stores_objects_in_a_real_bucket()
    {
        if (S3TestEnvironment.Options is not { } options)
        {
            return;
        }
        await S3TestEnvironment.EnsureBucketAsync();
        var prefix = $"steps/{Guid.NewGuid():N}";
        try
        {
            var endpoint = new UriBuilder(options.ServiceUrl!) { Host = "127.0.0.1" }.Uri.ToString();
            async Task<Guid> ConnectionAsync(string bucket, string secret) => (await ApiAsync(HttpMethod.Post, "/api/v1/connections", new
            {
                typeId = "avenvail.s3.bucket",
                presetId = "s3",
                name = $"Real {Guid.NewGuid():N}"[..12],
                settings = new { endpoint, bucket, accessKeyId = options.AccessKey, secretAccessKey = secret, folder = prefix, region = options.Region, addressStyle = "path" },
            }, HttpStatusCode.Created)).GetProperty("id").GetGuid();
            var connection = await ConnectionAsync(options.Bucket!, options.SecretKey!);
            var tested = await ApiAsync(HttpMethod.Post, $"/api/v1/connections/{connection}/test");
            Assert.Equal("passed", tested.GetProperty("lastTest").GetProperty("status").GetString());
            var wrongSecret = await ApiAsync(HttpMethod.Post, $"/api/v1/connections/{await ConnectionAsync(options.Bucket!, "wrong-secret")}/test");
            Assert.Equal("failed", Check(wrongSecret, "auth"));
            var noBucket = await ApiAsync(HttpMethod.Post, $"/api/v1/connections/{await ConnectionAsync("avenvail-missing-bucket", options.SecretKey!)}/test");
            Assert.Equal("failed", Check(noBucket, "model"));

            var settings = new { connection = new { id = connection }, folder = "Shots", name = "shot (draft) [1]!+é.txt" };
            var (first, _) = await S3RunAsync("avenvail.s3.copy@1", settings);
            var (second, _) = await S3RunAsync("avenvail.s3.copy@1", settings);
            Assert.Equal($"{prefix}/Shots/shot (draft) [1]!+é.txt", Outputs(first).GetProperty("key").GetString());
            Assert.Equal($"{prefix}/Shots/shot (draft) [1]!+é (2).txt", Outputs(second).GetProperty("key").GetString());

            using var client = Avenvail.Api.Storage.S3StorageProvider.CreateClient(options);
            var listing = await client.ListObjectsV2Async(new ListObjectsV2Request { BucketName = options.Bucket, Prefix = prefix + "/" });
            Assert.Equal(2, listing.S3Objects.Count);
            using var stored = await client.GetObjectAsync(options.Bucket, $"{prefix}/Shots/shot (draft) [1]!+é (2).txt");
            Assert.Equal("text/plain", stored.Headers.ContentType.Split(';')[0]);
            using var reader = new StreamReader(stored.ResponseStream);
            Assert.Equal("hello", await reader.ReadToEndAsync());
        }
        finally
        {
            await S3TestEnvironment.DeletePrefixAsync(prefix);
        }
    }
}
