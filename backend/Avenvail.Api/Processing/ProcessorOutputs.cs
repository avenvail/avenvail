using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Data;
using Avenvail.Api.FileData;

namespace Avenvail.Api.Processing;

/// <summary>What processors made from files: derivatives (such as thumbnails) and text attachments.</summary>
public static class ProcessorOutputs
{
    public static string Provenance(string processorId) => new JsonObject { ["processor"] = processorId }.ToJsonString();

    /// <summary>
    /// Removes what <paramref name="processorId"/> made from the file, or what every processor made when it's null.
    /// Facts such as width and height stay. Returns the blobs to purge after the caller saves. Facts and the file are untouched.
    /// </summary>
    public static async Task<List<Guid>> RemoveAsync(AvenvailDbContext db, Guid fileId, string? processorId, CancellationToken ct)
    {
        var purge = new List<Guid>();
        var derivatives = await db.Derivatives.Include(d => d.Blob)
            .Where(d => d.FileId == fileId && (processorId == null || d.Processor == processorId))
            .ToListAsync(ct);
        foreach (var d in derivatives)
        {
            d.Blob.State = BlobState.PendingDelete;
            purge.Add(d.BlobId);
        }
        db.Derivatives.RemoveRange(derivatives);

        var attachments = await db.Set<Attachment>()
            .Where(a => a.FileId == fileId && a.Source == ProvenanceSources.Processor)
            .ToListAsync(ct);
        foreach (var a in attachments.Where(a => processorId is null || a.Provenance == Provenance(processorId)))
        {
            purge.Add(await Attachments.RemoveAsync(db, a, ct));
        }
        return purge;
    }

    public sealed record Usage(int Files, long Bytes);

    /// <summary>How many files have output from each processor, trashed files included, and how much storage it takes.</summary>
    public static async Task<Dictionary<string, Usage>> UsageAsync(AvenvailDbContext db, IEnumerable<string> processorIds, CancellationToken ct)
    {
        var usage = new Dictionary<string, Usage>();
        foreach (var id in processorIds)
        {
            var provenance = Provenance(id);
            var derivatives = db.Derivatives.Where(d => d.Processor == id);
            var attachments = db.Set<Attachment>().Where(a => a.Source == ProvenanceSources.Processor && a.Provenance == provenance);
            var files = await derivatives.Select(d => d.FileId).Union(attachments.Select(a => a.FileId)).CountAsync(ct);
            var bytes = files == 0 ? 0 : await derivatives.SumAsync(d => d.Blob.Size, ct) + await attachments.SumAsync(a => a.Size, ct);
            usage[id] = new Usage(files, bytes);
        }
        return usage;
    }
}
