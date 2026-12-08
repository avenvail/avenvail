using System.Net.Http.Headers;
using System.Text;
using Microsoft.Extensions.Options;
using Avenvail.Api.Configuration;
using Avenvail.Api.Connections;
using Avenvail.Api.Data;
using Avenvail.Api.Files;
using Avenvail.Api.Storage;
using Avenvail.Api.Workflows;
using Avenvail.Plugins.Connections;

namespace Avenvail.Api.Library;

/// <param name="State">active once saved, or pending while an intake workflow checks it.</param>
public sealed record SavedFile(Guid Id, string Name, string MimeType, long Size, string State);

/// <summary>Adds files to a person's library from text or a web address, through intake like any upload.</summary>
public sealed class LibraryUploads(IServiceScopeFactory scopes, AvenvailDbContext db, IntakeService intake, OutboundHttp outbound, IOptions<AvenvailOptions> options)
{
    public static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(60);

    internal bool PublicOnly { get; set; } = true;

    internal TimeSpan Timeout { get; set; } = FetchTimeout;

    /// <summary>Saves text as a new paste. A name without an extension gets <c>.md</c>.</summary>
    public Task<LibraryResult<SavedFile>> SaveTextAsync(LibraryActor actor, string? name, string? text, Guid? folderId, CancellationToken ct) =>
        scopes.InOwnScopeAsync((LibraryUploads s) => s.SaveTextCoreAsync(actor, name, text, folderId, ct));

    /// <summary>Fetches a public http or https address into the library. Private and loopback addresses are refused.</summary>
    public Task<LibraryResult<SavedFile>> FetchAsync(LibraryActor actor, string? url, string? name, Guid? folderId, CancellationToken ct) =>
        scopes.InOwnScopeAsync((LibraryUploads s) => s.FetchCoreAsync(actor, url, name, folderId, ct));

    internal async Task<LibraryResult<SavedFile>> SaveTextCoreAsync(LibraryActor actor, string? name, string? text, Guid? folderId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return new LibraryProblem(StatusCodes.Status400BadRequest, "text_required", "There's no text to save.");
        }
        var fileName = UploadService.SanitizeFileName(string.IsNullOrWhiteSpace(name) ? "Note.md" : name.Trim());
        if (!Path.HasExtension(fileName))
        {
            fileName += ".md";
        }
        var bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.LongLength > options.Value.MaxUploadBytes)
        {
            return TooLarge();
        }
        await using var content = new MemoryStream(bytes);
        return await SaveAsync(actor, fileName, content, folderId, FileOrigins.Paste, ct);
    }

    internal async Task<LibraryResult<SavedFile>> FetchCoreAsync(LibraryActor actor, string? url, string? name, Guid? folderId, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var address) || address.Scheme is not ("http" or "https"))
        {
            return new LibraryProblem(StatusCodes.Status400BadRequest, "url_invalid", "Give an absolute http or https address.");
        }
        var limit = options.Value.MaxUploadBytes;
        using var client = outbound.Create(new OutboundPolicy(false, Timeout, OutboundOrigins.Any, MaxResponseBytes: (int)Math.Min(limit, int.MaxValue), PublicOnly: PublicOnly));
        try
        {
            using var response = await client.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode)
            {
                return FetchFailed($"The address answered {(int)response.StatusCode} {response.ReasonPhrase}.");
            }
            if (response.Content.Headers.ContentLength > limit)
            {
                return TooLarge();
            }
            var fileName = UploadService.SanitizeFileName(!string.IsNullOrWhiteSpace(name) ? name.Trim() : NameFrom(response.Content.Headers.ContentDisposition, address));
            await using var content = await response.Content.ReadAsStreamAsync(ct);
            return await SaveAsync(actor, fileName, content, folderId, null, ct);
        }
        catch (Exception e) when (e is OutboundLimitException || e is OutboundSendException { InnerException: OutboundLimitException })
        {
            return TooLarge();
        }
        catch (Exception e) when (e is HttpRequestException or OutboundBlockedException or OutboundSendException or IOException or TimeoutException
            || (e is TaskCanceledException && !ct.IsCancellationRequested))
        {
            return FetchFailed(e is OutboundBlockedException or OutboundSendException { InnerException: OutboundBlockedException } ? "That address isn't allowed." : e is TimeoutException or OutboundSendException { InnerException: TimeoutException } ? "The address didn't answer in time." : "The address couldn't be fetched.");
        }
    }

    private async Task<LibraryResult<SavedFile>> SaveAsync(LibraryActor actor, string fileName, Stream content, Guid? folderId, string? origin, CancellationToken ct)
    {
        if (folderId is { } id && await FolderEndpoints.ActiveAsync(db, id, actor.OwnerId, ct) is null)
        {
            return LibraryProblems.FolderNotFound;
        }
        try
        {
            var result = await intake.UploadAsync(new UploadRequest(actor.OwnerId, fileName, content, UploadVisibility.Private, FolderId: folderId, Origin: origin), actor.TokenId, ct);
            var file = result.Upload.File;
            return new SavedFile(file.Id, file.DisplayName, file.MimeType, file.Size, result.State);
        }
        catch (UploadTooLargeException)
        {
            return TooLarge();
        }
        catch (InsufficientStorageException e)
        {
            return new LibraryProblem(StatusCodes.Status507InsufficientStorage, "storage_full", e.Message);
        }
        catch (UploadAbandonedException e)
        {
            return new LibraryProblem(StatusCodes.Status503ServiceUnavailable, "upload_abandoned", e.Message);
        }
        catch (FileTypeNotAllowedException e)
        {
            return new LibraryProblem(StatusCodes.Status415UnsupportedMediaType, "file_type_not_allowed", e.Message);
        }
        catch (IntakeException e)
        {
            return new LibraryProblem(e.Status, e.Code, e.Message);
        }
    }

    private static string NameFrom(ContentDispositionHeaderValue? disposition, Uri address)
    {
        var fromHeader = (disposition?.FileNameStar ?? disposition?.FileName)?.Trim('"');
        if (!string.IsNullOrWhiteSpace(fromHeader))
        {
            return fromHeader;
        }
        var last = Uri.UnescapeDataString(address.Segments.LastOrDefault()?.Trim('/') ?? "");
        return last.Length > 0 ? last : address.IdnHost;
    }

    private LibraryProblem TooLarge() => new(StatusCodes.Status413PayloadTooLarge, "upload_too_large",
        $"The file exceeds this server's {UploadEndpoints.FormatBytes(options.Value.MaxUploadBytes)} upload limit.", new { maxBytes = options.Value.MaxUploadBytes });

    private static LibraryProblem FetchFailed(string detail) => new(StatusCodes.Status502BadGateway, "fetch_failed", detail);
}
