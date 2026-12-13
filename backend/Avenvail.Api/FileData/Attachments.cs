using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Data;
using Avenvail.Api.Files;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Api.FileData;

public sealed class AttachmentException(string code, string message, object? args = null) : Exception(message)
{
    public string Code { get; } = code;
    public object? Args { get; } = args;
}

/// <param name="Replaced">Blobs of attachments this one replaced, to purge once the transaction commits.</param>
public sealed record AttachmentCommit(Attachment Attachment, bool Created, IReadOnlyList<Guid> Replaced);

/// <summary>
/// Stores attachments in two halves like uploads (ADR 0007): <see cref="WriteBlobAsync"/> writes the text as a blob
/// outside any transaction, then <see cref="CommitAsync"/> adds the row and its search entry in the caller's
/// transaction. A refused or failed commit leaves a Pending blob that the caller releases or the reconciler removes.
/// </summary>
public sealed class Attachments(BlobWriter writer, StorageReconciler reconciler)
{
    public const int MaxNameLength = 100;
    public const int MaxBytes = 1024 * 1024;

    /// <summary>Attachments a person or a step can give a file. The transcript's own don't count.</summary>
    public const int MaxPerFile = 50;

    public static string Kind(AttachmentKind kind) => kind switch
    {
        AttachmentKind.Markdown => "markdown",
        AttachmentKind.Json => "json",
        _ => "text",
    };

    public static AttachmentKind? ParseKind(string? kind) => kind switch
    {
        "text" => AttachmentKind.Text,
        "markdown" => AttachmentKind.Markdown,
        "json" => AttachmentKind.Json,
        _ => null,
    };

    public static string ContentType(string kind) => kind switch
    {
        "markdown" => "text/markdown; charset=utf-8",
        "json" => "application/json; charset=utf-8",
        _ => "text/plain; charset=utf-8",
    };

    public static string Extension(string kind) => kind switch
    {
        "markdown" => ".md",
        "json" => ".json",
        _ => ".txt",
    };

    /// <summary>Text and Markdown are searchable; JSON isn't.</summary>
    public static bool Searchable(string kind) => kind is "text" or "markdown";

    public static string? CleanName(string? name)
    {
        var clean = name?.Trim();
        return string.IsNullOrEmpty(clean) || clean.Length > MaxNameLength || clean.Any(char.IsControl) ? null : clean;
    }

    public static string Normalize(string name) => name.ToLowerInvariant();

    /// <summary>Checks the text against the kind and the size limit, and returns its UTF-8 bytes.</summary>
    public static byte[] Encode(AttachmentKind kind, string text, int maxBytes = MaxBytes)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length > maxBytes)
        {
            throw new AttachmentException("attachment_too_large", $"Attachments can be at most {maxBytes / 1024} KiB.", new { maxBytes });
        }
        if (kind == AttachmentKind.Json)
        {
            try
            {
                using var _ = JsonDocument.Parse(bytes);
            }
            catch (JsonException)
            {
                throw new AttachmentException("attachment_json_invalid", "A JSON attachment must be valid JSON.");
            }
        }
        return bytes;
    }

    public async Task<WrittenBlob> WriteBlobAsync(byte[] bytes, CancellationToken ct)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        return await writer.WriteAsync(stream, bytes.Length, ct);
    }

    public Task ReleaseAsync(WrittenBlob blob) => writer.ReleaseAsync(blob);

    /// <summary>
    /// Adds the attachment inside <paramref name="db"/>'s open transaction. With <see cref="AttachmentConflict.KeepExisting"/>
    /// and an existing name, the existing attachment is returned and nothing changes (the caller releases the blob).
    /// </summary>
    public static async Task<AttachmentCommit> CommitAsync(
        AvenvailDbContext db,
        Guid fileId,
        Guid ownerId,
        string name,
        string kind,
        string text,
        WrittenBlob blob,
        AttachmentConflict onConflict,
        string source,
        string? provenance,
        CancellationToken ct)
    {
        var normalized = Normalize(name);
        var existing = await db.Set<Attachment>().Where(a => a.FileId == fileId).ToListAsync(ct);
        var replaced = new List<Guid>();
        var same = existing.FirstOrDefault(a => a.NormalizedName == normalized);
        if (same is not null && same.Source == ProvenanceSources.Transcript && source != ProvenanceSources.Transcript && onConflict is AttachmentConflict.Replace or AttachmentConflict.Fail)
        {
            throw new AttachmentException("attachment_protected", $"'{same.Name}' is the file's transcript. Change it on the Transcript tab.");
        }
        if (same is not null)
        {
            switch (onConflict)
            {
                case AttachmentConflict.KeepExisting:
                    return new AttachmentCommit(same, false, []);
                case AttachmentConflict.Fail:
                    throw new AttachmentException("attachment_exists", $"The file already has an attachment named '{same.Name}'.");
                case AttachmentConflict.Rename:
                    name = FreeName(name, existing.Select(a => a.NormalizedName).ToHashSet());
                    normalized = Normalize(name);
                    break;
                default:
                    await db.Search.RemoveAttachmentAsync(db, same.Id, ct);
                    db.Remove(same);
                    await db.Blobs.Where(b => b.Id == same.BlobId).ExecuteUpdateAsync(u => u.SetProperty(b => b.State, BlobState.PendingDelete), ct);
                    replaced.Add(same.BlobId);
                    await db.SaveChangesAsync(ct);
                    break;
            }
        }
        else if (source != ProvenanceSources.Transcript && existing.Count(a => a.Source != ProvenanceSources.Transcript) >= MaxPerFile)
        {
            throw new AttachmentException("attachment_limit", $"A file can have at most {MaxPerFile} attachments.", new { max = MaxPerFile });
        }
        if (!await BlobWriter.ActivateAsync(db, blob, ct))
        {
            throw new AttachmentException("storage_commit_lost", "The attachment's content was reclaimed before it was committed.");
        }
        var attachment = new Attachment
        {
            FileId = fileId,
            OwnerId = ownerId,
            Name = name,
            NormalizedName = normalized,
            Kind = kind,
            BlobId = blob.Id,
            Size = blob.Size,
            Source = source,
            Provenance = provenance,
        };
        db.Add(attachment);
        await db.SaveChangesAsync(ct);
        if (Searchable(kind))
        {
            await db.Search.AddAttachmentAsync(db, attachment.Id, fileId, text, ct);
        }
        return new AttachmentCommit(attachment, true, replaced);
    }

    /// <summary>Removes the attachment and its search entry in the caller's unit of work; returns its blob to purge after commit.</summary>
    public static async Task<Guid> RemoveAsync(AvenvailDbContext db, Attachment attachment, CancellationToken ct)
    {
        await db.Search.RemoveAttachmentAsync(db, attachment.Id, ct);
        db.Remove(attachment);
        await db.Blobs.Where(b => b.Id == attachment.BlobId).ExecuteUpdateAsync(u => u.SetProperty(b => b.State, BlobState.PendingDelete), ct);
        return attachment.BlobId;
    }

    public async Task PurgeAsync(IEnumerable<Guid> blobIds)
    {
        foreach (var id in blobIds)
        {
            await reconciler.TryPurgeAsync(id, CancellationToken.None);
        }
    }

    private static string FreeName(string name, HashSet<string> taken)
    {
        var stem = Path.GetFileNameWithoutExtension(name);
        var extension = Path.GetExtension(name);
        for (var i = 2; ; i++)
        {
            var suffix = $" ({i})";
            var room = MaxNameLength - suffix.Length - extension.Length;
            var candidate = (stem.Length > room ? stem[..Math.Max(room, 1)] : stem) + suffix + extension;
            if (!taken.Contains(Normalize(candidate)))
            {
                return candidate;
            }
        }
    }

    public static AttachmentValue ToValue(Attachment a) =>
        new(a.Id, a.Name, ParseKind(a.Kind) ?? AttachmentKind.Text, a.Size, a.CreatedAt);

    public static async Task<IReadOnlyList<AttachmentValue>> ValuesAsync(AvenvailDbContext db, Guid fileId, CancellationToken ct) =>
        [.. (await db.Set<Attachment>().AsNoTracking().Where(a => a.FileId == fileId).OrderBy(a => a.NormalizedName).ToListAsync(ct)).Select(ToValue)];
}
