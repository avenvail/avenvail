using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Data;
using Avenvail.Api.Files;
using Avenvail.Api.Jobs;
using Avenvail.Api.Storage;
using Avenvail.Plugins;

namespace Avenvail.Api.Processing;

/// <summary>
/// Reads the start of files stored as <c>application/octet-stream</c> again after type detection learned new video and
/// audio formats, so files uploaded before can reach the processors for them. Queued once by the migration that ships
/// the new detection; queue it again from a new migration when detection learns more.
/// </summary>
/// <remarks>
/// Each job works for a few minutes at most. It then queues a continuation that starts after the last file it committed,
/// in the same transaction, so a retry or a restart never reads the same files again.
/// </remarks>
public sealed class RedetectFileTypesJob(AvenvailDbContext db, IStorageProvider storage, FileProcessing processing, JobQueue queue, ILogger<RedetectFileTypesJob> logger) : IJobHandler
{
    public const string Type = "redetect-file-types";
    internal static int BatchSize { get; set; } = 100;
    private const int PrefixBytes = 4096;

    /// <summary>How long one job works before it hands the rest to a continuation.</summary>
    internal static TimeSpan Slice { get; set; } = TimeSpan.FromMinutes(5);

    public async Task RunAsync(JobContext job, CancellationToken ct)
    {
        var after = After(job.Payload);
        var changed = 0;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            var files = await db.Files.Include(f => f.Blob)
                .Where(f => f.MimeType == ContentTypes.OctetStream && f.BlobId != null && (f.State == FileState.Active || f.State == FileState.Trashed) && f.Id.CompareTo(after) > 0)
                .OrderBy(f => f.Id)
                .Take(BatchSize)
                .ToListAsync(ct);
            if (files.Count == 0)
            {
                break;
            }
            foreach (var file in files)
            {
                if (await DetectAsync(file, ct) is not { } type)
                {
                    continue;
                }
                file.MimeType = type;
                if (file.State == FileState.Active)
                {
                    await processing.QueueAsync(file, ct: ct);
                }
                changed++;
            }
            after = files[^1].Id;
            var more = files.Count == BatchSize && clock.Elapsed >= Slice;
            if (more)
            {
                queue.Add(Type, new { after });
            }
            await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();
            if (more)
            {
                logger.LogInformation("Recognized {Count} stored files as video or audio; continuing after {FileId}", changed, after);
                return;
            }
        }
        logger.LogInformation("Recognized {Count} stored files as video or audio", changed);
    }

    private static Guid After(string payload)
    {
        using var json = System.Text.Json.JsonDocument.Parse(payload);
        return json.RootElement.TryGetProperty("after", out var after) && after.TryGetGuid(out var id) ? id : Guid.Empty;
    }

    /// <summary>The file's type when it's now recognized as video or audio; other types are left as they were stored.</summary>
    private async Task<string?> DetectAsync(StoredFile file, CancellationToken ct)
    {
        var prefix = new byte[PrefixBytes];
        int read;
        try
        {
            await using var stream = await storage.OpenReadAsync(file.Blob!.ObjectKey, null, ct);
            read = await stream.ReadAtLeastAsync(prefix, prefix.Length, throwOnEndOfStream: false, ct);
        }
        catch (StorageObjectNotFoundException)
        {
            return null;
        }
        var type = ContentTypes.Detect(prefix.AsSpan(0, read), file.OriginalName);
        return type.StartsWith("video/", StringComparison.Ordinal) || type.StartsWith("audio/", StringComparison.Ordinal) ? type : null;
    }
}
