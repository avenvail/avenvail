using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Avenvail.Api.Data;
using Avenvail.Api.Files;
using Avenvail.Api.Storage;

namespace Avenvail.Tests;

/// <summary>Crash safety: what an interrupted upload or failed delete leaves behind is repaired.</summary>
public sealed class ReconciliationTests : IDisposable
{
    private readonly AvenvailFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    private async Task<Guid> ReserveAsync(DateTime createdAt, BlobState state, bool writeObject)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        var id = Guid.CreateVersion7();
        var key = $"blobs/test/{id:N}";
        if (writeObject)
        {
            await scope.ServiceProvider.GetRequiredService<IStorageProvider>().PutAsync(key, new MemoryStream([1, 2, 3]), CancellationToken.None);
        }
        db.Blobs.Add(new Blob { Id = id, ProviderId = "local", ObjectKey = key, Sha256 = [], State = state, CreatedAt = createdAt });
        await db.SaveChangesAsync();
        return id;
    }

    private async Task<BlobState> StateOf(Guid blobId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        return (await db.Blobs.SingleAsync(b => b.Id == blobId)).State;
    }

    private async Task<int> BlobCount()
    {
        using var scope = _factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<AvenvailDbContext>().Blobs.CountAsync();
    }

    private static MultipartFormDataContent Multipart(byte[] bytes, string fileName)
    {
        var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        content.Add(file, "file", fileName);
        return content;
    }

    [Fact]
    public async Task Upload_that_crashed_before_commit_is_cleaned_up_after_the_grace_period()
    {
        var blobId = await ReserveAsync(DateTime.UtcNow.AddDays(-2), BlobState.Pending, writeObject: true);
        Assert.Single(_factory.StoredObjects());

        var result = await _factory.ReconcileAsync();

        Assert.Equal(1, result.AbandonedUploads);
        Assert.Equal(1, result.DeletedObjects);
        Assert.Empty(_factory.StoredObjects());
        Assert.Equal(BlobState.Deleted, await StateOf(blobId));
    }

    [Fact]
    public async Task Upload_still_in_progress_is_left_alone()
    {
        var blobId = await ReserveAsync(DateTime.UtcNow.AddMinutes(-5), BlobState.Pending, writeObject: true);

        var result = await _factory.ReconcileAsync();

        Assert.Equal(new ReconcileResult(0, 0, 0), result);
        Assert.Single(_factory.StoredObjects());
        Assert.Equal(BlobState.Pending, await StateOf(blobId));
    }

    [Fact]
    public async Task Failed_object_delete_is_retried()
    {
        var blobId = await ReserveAsync(DateTime.UtcNow, BlobState.PendingDelete, writeObject: true);

        var result = await _factory.ReconcileAsync();

        Assert.Equal(1, result.DeletedObjects);
        Assert.Empty(_factory.StoredObjects());
        Assert.Equal(BlobState.Deleted, await StateOf(blobId));
    }

    [Fact]
    public async Task Blob_still_referenced_by_an_active_file_is_never_deleted()
    {
        using var client = _factory.TokenClient();
        var upload = await (await client.PostAsync("/api/v1/uploads", Multipart([1, 2, 3], "keep.txt"))).Content.ReadFromJsonAsync<JsonElement>();
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
            await db.Blobs.ExecuteUpdateAsync(s => s.SetProperty(b => b.State, BlobState.PendingDelete));
        }

        var result = await _factory.ReconcileAsync();

        Assert.Equal(0, result.DeletedObjects);
        Assert.Single(_factory.StoredObjects());
        using var anon = _factory.AnonymousClient();
        Assert.Equal(HttpStatusCode.OK, (await anon.GetAsync(new Uri(upload.GetProperty("url").GetString()!).PathAndQuery)).StatusCode);
    }

    [Fact]
    public async Task Stale_staging_files_are_purged_and_fresh_ones_kept()
    {
        _ = _factory.Services.GetRequiredService<IStorageProvider>();
        var staging = Path.Combine(_factory.DataDir, "blobs", ".staging");
        var stale = Path.Combine(staging, "stale");
        var fresh = Path.Combine(staging, "fresh");
        await File.WriteAllBytesAsync(stale, [1]);
        await File.WriteAllBytesAsync(fresh, [1]);
        File.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddDays(-2));

        var result = await _factory.ReconcileAsync();

        Assert.Equal(1, result.PartialWrites);
        Assert.False(File.Exists(stale));
        Assert.True(File.Exists(fresh));
    }

    [Fact]
    public async Task Successful_upload_activates_its_reservation()
    {
        using var client = _factory.TokenClient();
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsync("/api/v1/uploads", Multipart([1, 2, 3], "a.txt"))).StatusCode);

        using var scope = _factory.Services.CreateScope();
        var blob = await scope.ServiceProvider.GetRequiredService<AvenvailDbContext>().Blobs.SingleAsync();
        Assert.Equal(BlobState.Active, blob.State);
        Assert.Equal(3, blob.Size);
        Assert.Equal(System.Security.Cryptography.SHA256.HashData([1, 2, 3]), blob.Sha256);
    }

    [Fact]
    public async Task Rejected_upload_leaves_no_reservation_or_object()
    {
        using var client = _factory.TokenClient();
        var response = await client.PostAsync("/api/v1/uploads", Multipart(new byte[_factory.MaxUploadBytes + 1], "big.bin"));

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Equal(0, await BlobCount());
        Assert.Empty(_factory.StoredObjects());
    }

    [Fact]
    public async Task Upload_reclaimed_by_the_reconciler_mid_write_fails_and_leaves_nothing()
    {
        using var scope = _factory.Services.CreateScope();
        var uploads = scope.ServiceProvider.GetRequiredService<UploadService>();
        var content = new ReclaimingStream(_factory, [1, 2, 3]);

        await Assert.ThrowsAsync<UploadAbandonedException>(() =>
            uploads.UploadAsync(new UploadRequest(_factory.AdminId(), "slow.txt", content, UploadVisibility.Unlisted), CancellationToken.None));

        Assert.Empty(_factory.StoredObjects());
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        Assert.Equal(0, await db.Files.CountAsync());
        Assert.Equal(0, await db.Shares.CountAsync());
        Assert.Equal(1, (await _factory.ReconcileAsync()).DeletedObjects);
    }

    [Fact]
    public async Task Upload_is_refused_below_the_free_disk_floor()
    {
        using var factory = new AvenvailFactory { MinFreeDiskBytes = long.MaxValue / 2 };
        using var client = factory.TokenClient();

        var response = await client.PostAsync("/api/v1/uploads", Multipart([1, 2, 3], "a.txt"));

        Assert.Equal(HttpStatusCode.InsufficientStorage, response.StatusCode);
        Assert.Equal("storage_full", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        Assert.Empty(factory.StoredObjects());
    }

    /// <summary>Simulates the reconciler claiming the reservation while bytes are still arriving.</summary>
    private sealed class ReclaimingStream(AvenvailFactory factory, byte[] data) : MemoryStream(data)
    {
        private bool _reclaimed;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (!_reclaimed)
            {
                _reclaimed = true;
                using var scope = factory.Services.CreateScope();
                await scope.ServiceProvider.GetRequiredService<AvenvailDbContext>().Blobs
                    .Where(b => b.State == BlobState.Pending)
                    .ExecuteUpdateAsync(s => s.SetProperty(b => b.State, BlobState.PendingDelete), ct);
            }
            return await base.ReadAsync(buffer, ct);
        }
    }
}
