using System.Security.Cryptography;
using Amazon.S3.Model;
using Avenvail.Api.Configuration;
using Avenvail.Api.Storage;

namespace Avenvail.Tests;

/// <summary>
/// The storage contract from ADR 0006, run against every provider. S3 runs when
/// AVENVAIL_TEST_S3_SERVICE_URL is set (see https://docs.avenvail.dev/development#running-the-s3-contract-tests).
/// </summary>
public sealed class StorageContractTests : IAsyncLifetime
{
    private const string Local = "local";
    private const string S3 = "s3";

    private readonly string _localRoot = Directory.CreateTempSubdirectory("avenvail-storage-").FullName;
    private readonly string _s3Prefix = $"contract/{Guid.NewGuid():N}";
    private S3StorageProvider? _s3;

    private static string[] ProviderNames => S3TestEnvironment.Options is null ? [Local] : [Local, S3];

    public static TheoryData<string> Providers() => new(ProviderNames);

    public static TheoryData<string, int> ProvidersAndSizes()
    {
        var data = new TheoryData<string, int>();
        foreach (var provider in ProviderNames)
        {
            foreach (var size in new[] { 0, 1, 64 * 1024, S3StorageProvider.PartSize, (S3StorageProvider.PartSize * 2) + 123 })
            {
                data.Add(provider, size);
            }
        }
        return data;
    }

    public static TheoryData<string, string> ProvidersAndInvalidKeys()
    {
        var data = new TheoryData<string, string>();
        foreach (var provider in ProviderNames)
        {
            foreach (var key in new[] { "", "/a", "a/", "a//b", "../a", "a/../b", "a/./b", ".staging/x", "a/.hidden", "Upper", "a\\b", "a\0b", "a b", new string('a', StorageKeys.MaxLength + 1) })
            {
                data.Add(provider, key);
            }
        }
        return data;
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_s3 is not null)
        {
            await S3TestEnvironment.DeletePrefixAsync(_s3Prefix);
            _s3.Dispose();
        }
        Directory.Delete(_localRoot, recursive: true);
    }

    [Theory]
    [MemberData(nameof(ProvidersAndSizes))]
    public async Task Put_then_read_returns_identical_bytes_and_size(string provider, int size)
    {
        var storage = await CreateAsync(provider);
        var data = Bytes(size);

        var stored = await storage.PutAsync("blobs/round-trip", new MemoryStream(data), CancellationToken.None);

        Assert.Equal("blobs/round-trip", stored.Key);
        Assert.Equal(size, stored.Size);
        Assert.Equal(size, (await storage.StatAsync("blobs/round-trip", CancellationToken.None)).Size);
        Assert.Equal(SHA256.HashData(data), SHA256.HashData(await ReadAllAsync(storage, "blobs/round-trip", null)));
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task Range_reads_return_exactly_the_requested_bytes(string provider)
    {
        var storage = await CreateAsync(provider);
        var data = Bytes(10_000);
        await storage.PutAsync("ranged", new MemoryStream(data), CancellationToken.None);

        foreach (var (offset, length) in new[] { (0L, 1L), (1234L, 4321L), (9_999L, 1L), (0L, 10_000L) })
        {
            var read = await ReadAllAsync(storage, "ranged", new ReadRange(offset, length));
            Assert.Equal(data.AsSpan((int)offset, (int)length).ToArray(), read);
        }
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task Range_outside_the_object_is_rejected(string provider)
    {
        var storage = await CreateAsync(provider);
        await storage.PutAsync("ranged", new MemoryStream(Bytes(100)), CancellationToken.None);

        foreach (var range in new[] { new ReadRange(100, 1), new ReadRange(50, 51), new ReadRange(-1, 10), new ReadRange(0, 0) })
        {
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => storage.OpenReadAsync("ranged", range, CancellationToken.None));
        }
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task Missing_objects_are_not_found_and_delete_is_idempotent(string provider)
    {
        var storage = await CreateAsync(provider);

        await Assert.ThrowsAsync<StorageObjectNotFoundException>(() => storage.OpenReadAsync("missing/deep/key", null, CancellationToken.None));
        await Assert.ThrowsAsync<StorageObjectNotFoundException>(() => storage.OpenReadAsync("missing", new ReadRange(0, 1), CancellationToken.None));
        await Assert.ThrowsAsync<StorageObjectNotFoundException>(() => storage.StatAsync("missing/deep/key", CancellationToken.None));
        await storage.DeleteAsync("missing/deep/key", CancellationToken.None);

        await storage.PutAsync("present", new MemoryStream(Bytes(10)), CancellationToken.None);
        await storage.DeleteAsync("present", CancellationToken.None);
        await storage.DeleteAsync("present", CancellationToken.None);
        await Assert.ThrowsAsync<StorageObjectNotFoundException>(() => storage.StatAsync("present", CancellationToken.None));
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task Keys_are_immutable(string provider)
    {
        var storage = await CreateAsync(provider);
        var original = Bytes(32);
        await storage.PutAsync("immutable", new MemoryStream(original), CancellationToken.None);

        await Assert.ThrowsAsync<StorageObjectExistsException>(() => storage.PutAsync("immutable", new MemoryStream(Bytes(64, seed: 2)), CancellationToken.None));

        Assert.Equal(original, await ReadAllAsync(storage, "immutable", null));
    }

    [Theory]
    [MemberData(nameof(ProvidersAndInvalidKeys))]
    public async Task Invalid_keys_are_rejected_by_every_operation(string provider, string key)
    {
        var storage = await CreateAsync(provider);

        await Assert.ThrowsAsync<ArgumentException>(() => storage.PutAsync(key, new MemoryStream(Bytes(1)), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => storage.OpenReadAsync(key, null, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => storage.StatAsync(key, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => storage.DeleteAsync(key, CancellationToken.None));
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task Put_leaves_the_content_stream_open(string provider)
    {
        var storage = await CreateAsync(provider);
        var source = new SourceStream(Bytes(100));

        await storage.PutAsync("open", source, CancellationToken.None);

        Assert.False(source.Disposed);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task Read_stream_releases_the_object_when_disposed(string provider)
    {
        var storage = await CreateAsync(provider);
        await storage.PutAsync("released", new MemoryStream(Bytes(1000)), CancellationToken.None);

        var stream = await storage.OpenReadAsync("released", new ReadRange(0, 10), CancellationToken.None);
        Assert.Equal(1, await stream.ReadAsync(new byte[1]));
        await stream.DisposeAsync();

        await storage.DeleteAsync("released", CancellationToken.None);
        await Assert.ThrowsAsync<StorageObjectNotFoundException>(() => storage.StatAsync("released", CancellationToken.None));
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task Source_failure_leaves_nothing_behind(string provider)
    {
        var storage = await CreateAsync(provider);

        foreach (var failAt in new[] { 1000, S3StorageProvider.PartSize + 1000 })
        {
            var key = $"failed-{failAt}";
            var source = new SourceStream(Bytes(S3StorageProvider.PartSize * 2), failAt, _ => throw new IOException("client disconnected"));

            await Assert.ThrowsAsync<IOException>(() => storage.PutAsync(key, source, CancellationToken.None));

            await AssertNothingLeftAsync(provider, storage, key);
        }
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task Cancellation_leaves_nothing_behind(string provider)
    {
        var storage = await CreateAsync(provider);

        foreach (var cancelAt in new[] { 1000, S3StorageProvider.PartSize + 1000 })
        {
            var key = $"cancelled-{cancelAt}";
            using var cts = new CancellationTokenSource();
            var source = new SourceStream(Bytes(S3StorageProvider.PartSize * 2), cancelAt, ct =>
            {
                cts.Cancel();
                ct.ThrowIfCancellationRequested();
            });

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => storage.PutAsync(key, source, cts.Token));

            await AssertNothingLeftAsync(provider, storage, key);
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => storage.PutAsync("pre-cancelled", new MemoryStream(Bytes(10)), new CancellationToken(canceled: true)));
        await AssertNothingLeftAsync(provider, storage, "pre-cancelled");
    }

    [Fact]
    public async Task Local_storage_refuses_links_inside_the_root()
    {
        var storage = new LocalStorageProvider(_localRoot);
        var outside = Directory.CreateTempSubdirectory("avenvail-outside-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(outside, "secret"), "outside");
            try
            {
                Directory.CreateSymbolicLink(Path.Combine(_localRoot, "linked"), outside);
            }
            catch (Exception e) when (e is UnauthorizedAccessException or IOException)
            {
                // Creating symlinks on Windows needs Developer Mode or elevation.
                return;
            }

            await Assert.ThrowsAsync<IOException>(() => storage.OpenReadAsync("linked/secret", null, CancellationToken.None));
            await Assert.ThrowsAsync<IOException>(() => storage.StatAsync("linked/secret", CancellationToken.None));
            await Assert.ThrowsAsync<IOException>(() => storage.DeleteAsync("linked/secret", CancellationToken.None));
            await Assert.ThrowsAsync<IOException>(() => storage.PutAsync("linked/new", new MemoryStream(Bytes(1)), CancellationToken.None));

            Assert.True(File.Exists(Path.Combine(outside, "secret")));
            Assert.False(File.Exists(Path.Combine(outside, "new")));
        }
        finally
        {
            Directory.Delete(outside, recursive: true);
        }
    }

    [Fact]
    public async Task Local_storage_copies_a_file_from_another_mount_and_deletes_it_only_once_its_stored()
    {
        var outside = Directory.CreateTempSubdirectory("avenvail-adopt-").FullName;
        var storage = new LocalStorageProvider(_localRoot, p => p.StartsWith(outside, StringComparison.Ordinal) ? "other" : "storage");
        try
        {
            var first = Path.Combine(outside, "first");
            var second = Path.Combine(outside, "second");
            File.WriteAllBytes(first, Bytes(10));
            File.WriteAllBytes(second, Bytes(20));

            Assert.Equal(10, (await storage.AdoptAsync("blobs/copied", first, CancellationToken.None)).Size);
            await Assert.ThrowsAsync<StorageObjectExistsException>(() => storage.AdoptAsync("blobs/copied", second, CancellationToken.None));

            Assert.False(File.Exists(first));
            Assert.Equal(20, new FileInfo(second).Length);
            Assert.Equal(Bytes(10), File.ReadAllBytes(Path.Combine(_localRoot, "blobs", "copied")));
            Assert.Empty(Directory.EnumerateFiles(Path.Combine(_localRoot, ".staging")));
        }
        finally
        {
            Directory.Delete(outside, recursive: true);
        }
    }

    [Fact]
    public void A_path_is_on_the_longest_mount_it_starts_with()
    {
        var root = Path.GetPathRoot(Path.GetTempPath())!;
        Assert.Equal(Path.TrimEndingDirectorySeparator(root), Path.TrimEndingDirectorySeparator(LocalStorageProvider.MountOf(root)!));
        Assert.NotNull(LocalStorageProvider.MountOf(Path.GetTempPath()));
    }

    [Fact]
    public async Task Local_storage_adopts_a_file_or_leaves_it_where_it_was()
    {
        var storage = new LocalStorageProvider(_localRoot);
        var outside = Directory.CreateTempSubdirectory("avenvail-adopt-").FullName;
        try
        {
            var first = Path.Combine(outside, "first");
            var second = Path.Combine(outside, "second");
            File.WriteAllBytes(first, Bytes(10));
            File.WriteAllBytes(second, Bytes(20));

            Assert.Equal(10, (await storage.AdoptAsync("blobs/adopted", first, CancellationToken.None)).Size);
            await Assert.ThrowsAsync<StorageObjectExistsException>(() => storage.AdoptAsync("blobs/adopted", second, CancellationToken.None));

            Assert.False(File.Exists(first));
            Assert.Equal(20, new FileInfo(second).Length);
            Assert.Equal(10, new FileInfo(Path.Combine(_localRoot, "blobs", "adopted")).Length);
            Assert.Empty(Directory.EnumerateFiles(Path.Combine(_localRoot, ".staging")));
        }
        finally
        {
            Directory.Delete(outside, recursive: true);
        }
    }

    [Fact]
    public void Local_storage_reports_free_space()
    {
        Assert.True(new LocalStorageProvider(_localRoot).GetAvailableBytes() > 0);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task Abandoned_partial_writes_are_purged_only_past_the_cutoff(string provider)
    {
        var storage = (IStorageMaintenance)await CreateAsync(provider);
        await LeavePartialWriteAsync(provider, "blobs/crashed");

        Assert.Equal(0, await storage.PurgeAbandonedWritesAsync(DateTime.UtcNow.AddHours(-1), CancellationToken.None));
        Assert.Equal(1, await storage.PurgeAbandonedWritesAsync(DateTime.UtcNow.AddMinutes(5), CancellationToken.None));

        await AssertNothingLeftAsync(provider, (IStorageProvider)storage, "blobs/crashed");
    }

    /// <summary>What a process killed mid-PutAsync leaves behind.</summary>
    private async Task LeavePartialWriteAsync(string provider, string key)
    {
        if (provider == Local)
        {
            await File.WriteAllBytesAsync(Path.Combine(_localRoot, ".staging", Guid.NewGuid().ToString("N")), Bytes(10));
            return;
        }
        using var client = S3StorageProvider.CreateClient(S3TestEnvironment.Options!);
        await client.InitiateMultipartUploadAsync(new InitiateMultipartUploadRequest { BucketName = S3TestEnvironment.Options!.Bucket, Key = $"{_s3Prefix}/{key}" });
    }

    private async Task<IStorageProvider> CreateAsync(string provider)
    {
        if (provider == Local)
        {
            return new LocalStorageProvider(_localRoot);
        }
        var options = S3TestEnvironment.Options!;
        await S3TestEnvironment.EnsureBucketAsync();
        _s3 = new S3StorageProvider(new S3Options
        {
            ServiceUrl = options.ServiceUrl,
            Region = options.Region,
            Bucket = options.Bucket,
            Prefix = _s3Prefix,
            ForcePathStyle = options.ForcePathStyle,
            AccessKey = options.AccessKey,
            SecretKey = options.SecretKey,
            ConditionalWrites = options.ConditionalWrites,
        });
        return _s3;
    }

    private async Task AssertNothingLeftAsync(string provider, IStorageProvider storage, string key)
    {
        await Assert.ThrowsAsync<StorageObjectNotFoundException>(() => storage.StatAsync(key, CancellationToken.None));
        if (provider == Local)
        {
            Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(_localRoot, ".staging")));
        }
        else
        {
            Assert.Empty(await S3TestEnvironment.ListMultipartUploadsAsync(_s3Prefix));
        }
    }

    private static async Task<byte[]> ReadAllAsync(IStorageProvider storage, string key, ReadRange? range)
    {
        await using var stream = await storage.OpenReadAsync(key, range, CancellationToken.None);
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer);
        return buffer.ToArray();
    }

    private static byte[] Bytes(int size, int seed = 1)
    {
        var data = new byte[size];
        new Random(seed).NextBytes(data);
        return data;
    }

    /// <summary>A non-seekable request-body stand-in that can fail part way through.</summary>
    private sealed class SourceStream(byte[] data, long failAt = long.MaxValue, Action<CancellationToken>? fail = null) : Stream
    {
        private int _position;

        public bool Disposed { get; private set; }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(Disposed, this);
            if (_position >= failAt)
            {
                fail!(cancellationToken);
            }
            var limit = (int)Math.Min(data.Length, Math.Max(failAt, _position + 1));
            var n = Math.Min(buffer.Length, limit - _position);
            data.AsSpan(_position, n).CopyTo(buffer.Span);
            _position += n;
            return ValueTask.FromResult(n);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }
}

/// <summary>
/// S3 settings for the contract tests, from AVENVAIL_TEST_S3_* variables. When
/// AVENVAIL_TEST_S3_REQUIRED=1 (CI), a missing endpoint fails the run instead of skipping S3.
/// </summary>
internal static class S3TestEnvironment
{
    private static readonly SemaphoreSlim BucketLock = new(1, 1);
    private static bool _bucketReady;

    public static S3Options? Options { get; } = Load();

    private static S3Options? Load()
    {
        var url = Environment.GetEnvironmentVariable("AVENVAIL_TEST_S3_SERVICE_URL");
        if (string.IsNullOrEmpty(url))
        {
            return Environment.GetEnvironmentVariable("AVENVAIL_TEST_S3_REQUIRED") == "1"
                ? throw new InvalidOperationException("AVENVAIL_TEST_S3_REQUIRED is set but AVENVAIL_TEST_S3_SERVICE_URL is not.")
                : null;
        }
        return new S3Options
        {
            ServiceUrl = url,
            Bucket = Environment.GetEnvironmentVariable("AVENVAIL_TEST_S3_BUCKET") is { Length: > 0 } bucket ? bucket : "avenvail-test",
            Region = Environment.GetEnvironmentVariable("AVENVAIL_TEST_S3_REGION") is { Length: > 0 } region ? region : "us-east-1",
            AccessKey = Environment.GetEnvironmentVariable("AVENVAIL_TEST_S3_ACCESS_KEY") ?? "",
            SecretKey = Environment.GetEnvironmentVariable("AVENVAIL_TEST_S3_SECRET_KEY") ?? "",
            ConditionalWrites = Environment.GetEnvironmentVariable("AVENVAIL_TEST_S3_CONDITIONAL_WRITES") != "false",
        };
    }

    /// <summary>Creates the bucket, retrying while a freshly started service comes up.</summary>
    public static async Task EnsureBucketAsync()
    {
        await BucketLock.WaitAsync();
        try
        {
            if (_bucketReady)
            {
                return;
            }
            using var client = S3StorageProvider.CreateClient(Options!);
            var deadline = DateTime.UtcNow.AddSeconds(60);
            while (true)
            {
                try
                {
                    if (!await CanWriteAsync(client))
                    {
                        var buckets = (await client.ListBucketsAsync()).Buckets ?? [];
                        if (!buckets.Any(b => b.BucketName == Options!.Bucket))
                        {
                            await client.PutBucketAsync(Options!.Bucket);
                        }
                    }
                    await client.PutObjectAsync(new PutObjectRequest { BucketName = Options!.Bucket, Key = "probe", ContentBody = "ok", UseChunkEncoding = false });
                    await client.DeleteObjectAsync(Options.Bucket, "probe");
                    break;
                }
                catch (Exception) when (DateTime.UtcNow < deadline)
                {
                    await Task.Delay(1000);
                }
            }
            _bucketReady = true;
        }
        finally
        {
            BucketLock.Release();
        }
    }

    private static async Task<bool> CanWriteAsync(Amazon.S3.AmazonS3Client client)
    {
        try
        {
            await client.PutObjectAsync(new PutObjectRequest { BucketName = Options!.Bucket, Key = "probe", ContentBody = "ok", UseChunkEncoding = false });
            return true;
        }
        catch (Amazon.S3.AmazonS3Exception)
        {
            return false;
        }
    }

    public static async Task<IReadOnlyList<MultipartUpload>> ListMultipartUploadsAsync(string prefix)
    {
        using var client = S3StorageProvider.CreateClient(Options!);
        var response = await client.ListMultipartUploadsAsync(new ListMultipartUploadsRequest { BucketName = Options!.Bucket, Prefix = prefix + "/" });
        return response.MultipartUploads ?? [];
    }

    public static async Task DeletePrefixAsync(string prefix)
    {
        using var client = S3StorageProvider.CreateClient(Options!);
        var listing = await client.ListObjectsV2Async(new ListObjectsV2Request { BucketName = Options!.Bucket, Prefix = prefix + "/" });
        foreach (var item in listing.S3Objects ?? [])
        {
            await client.DeleteObjectAsync(Options.Bucket, item.Key);
        }
        foreach (var upload in await ListMultipartUploadsAsync(prefix))
        {
            await client.AbortMultipartUploadAsync(Options.Bucket, upload.Key, upload.UploadId);
        }
    }
}
