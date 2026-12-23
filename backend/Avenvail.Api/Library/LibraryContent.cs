using System.Text;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Data;
using Avenvail.Api.FileData;
using Avenvail.Api.Files;
using Avenvail.Api.Storage;
using Avenvail.Plugins;

namespace Avenvail.Api.Library;

/// <summary>Where text was read from: the file itself, or one of its text attachments.</summary>
public static class TextSourceKinds
{
    public const string File = "file";
    public const string Attachment = "attachment";
}

/// <param name="Source"><see cref="TextSourceKinds"/>.</param>
/// <param name="Offset">The character the text starts at.</param>
/// <param name="NextOffset">Where the next page starts, or null at the end.</param>
/// <param name="Truncated">True when text goes on past <see cref="LibraryContent.MaxOffset"/>, where reading stops.</param>
public sealed record TextPage(string Source, Guid? AttachmentId, string? AttachmentName, int Offset, string Text, int? NextOffset, bool Truncated = false);

/// <summary>A small image of a file: its thumbnail, or a small image file itself.</summary>
public sealed record FilePreview(ReadOnlyMemory<byte> Data, string MimeType);

/// <summary>Reads what is in a person's files: text, a page at a time, and preview images.</summary>
public sealed class LibraryContent(IServiceScopeFactory scopes, AvenvailDbContext db, IStorageProvider storage)
{
    public const int MaxPageLength = 50_000;
    public const int MaxOffset = 10_000_000;
    public const long MaxPreviewBytes = 5 * 1024 * 1024;

    private static readonly string[] PreviewTypes = ["image/png", "image/jpeg", "image/webp", "image/gif"];

    /// <summary>
    /// Reads text from the file, or from <paramref name="attachmentId"/>. Without one it reads a text file itself, otherwise
    /// (and for emails, whose source is mostly headers and encoded parts) the document text, otherwise the file's first text attachment, such as OCR output.
    /// </summary>
    public Task<LibraryResult<TextPage>> ReadTextAsync(LibraryActor actor, Guid fileId, Guid? attachmentId, int offset, int length, CancellationToken ct) =>
        scopes.InOwnScopeAsync((LibraryContent s) => s.ReadTextCoreAsync(actor, fileId, attachmentId, offset, length, ct));

    public Task<LibraryResult<FilePreview>> PreviewAsync(LibraryActor actor, Guid fileId, CancellationToken ct) =>
        scopes.InOwnScopeAsync((LibraryContent s) => s.PreviewCoreAsync(actor, fileId, ct));

    internal async Task<LibraryResult<TextPage>> ReadTextCoreAsync(LibraryActor actor, Guid fileId, Guid? attachmentId, int offset, int length, CancellationToken ct)
    {
        if (offset is < 0 or >= MaxOffset)
        {
            return new LibraryProblem(StatusCodes.Status400BadRequest, "offset_invalid", $"The offset must be between 0 and {MaxOffset - 1}.", new { max = MaxOffset - 1 });
        }
        if (length is < 1 or > MaxPageLength)
        {
            return new LibraryProblem(StatusCodes.Status400BadRequest, "length_invalid", $"The length must be between 1 and {MaxPageLength}.", new { max = MaxPageLength });
        }
        length = Math.Min(length, MaxOffset - offset);
        var file = await db.Files.AsNoTracking().Include(f => f.Blob)
            .SingleOrDefaultAsync(f => f.Id == fileId && f.OwnerId == actor.OwnerId && f.State == FileState.Active, ct);
        if (file is null)
        {
            return LibraryProblems.NotFound;
        }
        var attachments = db.Set<Attachment>().AsNoTracking().Include(a => a.Blob).Where(a => a.FileId == fileId);
        Attachment? attachment;
        if (attachmentId is { } id)
        {
            attachment = await attachments.SingleOrDefaultAsync(a => a.Id == id, ct);
            if (attachment is null)
            {
                return new LibraryProblem(StatusCodes.Status404NotFound, "attachment_not_found", "The file has no attachment with that id.");
            }
        }
        else
        {
            var readable = Sharing.TextPreview.Supports(file.MimeType) && file.Blob is not null;
            attachment = readable && file.MimeType != ContentTypes.Email
                ? null
                : await attachments.Where(a => a.NormalizedName == AttachmentEndpoints.DocumentTextName).FirstOrDefaultAsync(ct);
            if (attachment is null && readable)
            {
                return await ReadAsync(file.Blob!.ObjectKey, TextEncodings.For(file.MimeType), offset, length, ct) is { } text
                    ? Page(TextSourceKinds.File, null, offset, length, text)
                    : LibraryProblems.NotFound;
            }
            attachment ??= await attachments.OrderBy(a => a.CreatedAt).ThenBy(a => a.Id).FirstOrDefaultAsync(ct);
            if (attachment is null)
            {
                return new LibraryProblem(StatusCodes.Status409Conflict, "no_text", "The file has no text to read, such as document text or OCR output.");
            }
        }
        return await ReadAsync(attachment.Blob.ObjectKey, Encoding.UTF8, offset, length, ct) is { } page
            ? Page(TextSourceKinds.Attachment, attachment, offset, length, page)
            : LibraryProblems.NotFound;
    }

    private static TextPage Page(string source, Attachment? attachment, int offset, int length, (string Text, bool More) read)
    {
        var next = offset + read.Text.Length;
        var truncated = read.More && Math.Max(offset + length, next) >= MaxOffset;
        return new TextPage(source, attachment?.Id, attachment?.Name, offset, read.Text, read.More && !truncated ? next : null, truncated);
    }

    internal async Task<LibraryResult<FilePreview>> PreviewCoreAsync(LibraryActor actor, Guid fileId, CancellationToken ct)
    {
        var file = await db.Files.AsNoTracking().Include(f => f.Blob)
            .SingleOrDefaultAsync(f => f.Id == fileId && f.OwnerId == actor.OwnerId && f.State == FileState.Active, ct);
        if (file is null)
        {
            return LibraryProblems.NotFound;
        }
        var thumbnail = await db.Derivatives.AsNoTracking().Include(d => d.Blob)
            .Where(d => d.FileId == fileId && d.Kind == DerivativeKinds.Thumbnail)
            .FirstOrDefaultAsync(ct);
        var (key, size, type) = thumbnail is not null
            ? (thumbnail.Blob.ObjectKey, thumbnail.Blob.Size, thumbnail.ContentType)
            : file.Blob is { } blob && PreviewTypes.Contains(file.MimeType) ? (blob.ObjectKey, blob.Size, file.MimeType) : default;
        if (key is null)
        {
            return new LibraryProblem(StatusCodes.Status409Conflict, "no_preview", "The file has no preview image yet.");
        }
        if (size > MaxPreviewBytes)
        {
            return new LibraryProblem(StatusCodes.Status409Conflict, "preview_too_large", "The file's preview is too large to send.");
        }
        try
        {
            await using var stream = await storage.OpenReadAsync(key, null, ct);
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, ct);
            return new FilePreview(buffer.ToArray(), type!);
        }
        catch (StorageObjectNotFoundException)
        {
            return LibraryProblems.NotFound;
        }
    }

    private async Task<(string Text, bool More)?> ReadAsync(string objectKey, Encoding encoding, int offset, int length, CancellationToken ct)
    {
        Stream stream;
        try
        {
            stream = await storage.OpenReadAsync(objectKey, null, ct);
        }
        catch (StorageObjectNotFoundException)
        {
            return null;
        }
        await using (stream)
        {
            using var reader = new StreamReader(stream, encoding);
            var skip = new char[8192];
            var skipped = 0;
            while (skipped < offset)
            {
                var n = await reader.ReadAsync(skip.AsMemory(0, Math.Min(skip.Length, offset - skipped)), ct);
                if (n == 0)
                {
                    return (string.Empty, false);
                }
                skipped += n;
            }
            var buffer = new char[length + 2];
            var read = 0;
            while (read < buffer.Length)
            {
                var n = await reader.ReadAsync(buffer.AsMemory(read), ct);
                if (n == 0)
                {
                    break;
                }
                read += n;
            }
            var end = Math.Min(read, length);
            if (end < read && char.IsHighSurrogate(buffer[end - 1]))
            {
                end += end > 1 || offset + length >= MaxOffset ? -1 : 1;
            }
            return (new string(buffer, 0, end), read > end);
        }
    }
}
