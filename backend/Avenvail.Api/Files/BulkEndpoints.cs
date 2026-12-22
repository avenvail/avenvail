using System.Security.Claims;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Common;
using Avenvail.Api.Data;
using Avenvail.Api.Security;

namespace Avenvail.Api.Files;

/// <summary>
/// Bulk file and trash actions. They take explicit IDs only and report a result per ID, so a client can show
/// which items failed while the rest stay applied.
/// </summary>
public static class BulkEndpoints
{
    public const int MaxItems = 500;

    public static void MapBulkEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/v1/files/bulk", FilesAsync).RequireAuthorization(AuthPolicies.FilesWrite).DisableAntiforgery().WithName("BulkFiles").WithSummary("Act on several files").Produces<BulkResult>();
        app.MapPost("/api/v1/trash/bulk", TrashAsync).RequireAuthorization(AuthPolicies.FilesWrite).DisableAntiforgery().WithName("BulkTrash").WithSummary("Act on several trashed items").Produces<BulkResult>();
    }

    /// <param name="Action">move, tag, untag or trash.</param>
    /// <param name="FolderId">Destination for move; null moves to the root.</param>
    /// <param name="Tag">Tag name for tag; created when the owner has none by that name.</param>
    /// <param name="TagId">Tag to take off for untag.</param>
    public sealed record FileBulkRequest(string? Action, Guid[]? Ids, Guid? FolderId, string? Tag, Guid? TagId);

    /// <param name="Action">restore or delete.</param>
    public sealed record TrashBulkRequest(string? Action, Guid[]? Ids);

    public sealed record BulkItem(Guid Id, bool Ok, string? Code);

    /// <param name="Trashed">For trash: false when retention is zero and the files were deleted for good.</param>
    public sealed record BulkResult(IReadOnlyList<BulkItem> Items, int Succeeded, int Failed, bool? Trashed = null, TagEndpoints.TagRef? Tag = null);

    private static async Task<IResult> FilesAsync(FileBulkRequest body, ClaimsPrincipal user, Library.LibraryFiles files, CancellationToken ct) =>
        (await files.BulkAsync(Library.LibraryActor.From(user), body, ct)).ToHttp(Results.Ok);

    /// <summary>Restores or deletes trashed files and folders one by one, so one failure leaves the others applied.</summary>
    private static async Task<IResult> TrashAsync(TrashBulkRequest body, ClaimsPrincipal user, AvenvailDbContext db, FileLifecycleService lifecycle, CancellationToken ct)
    {
        if (body.Action is not ("restore" or "delete"))
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "bulk_action_invalid", "Action must be restore or delete.");
        }
        if (Ids(body.Ids) is not { } ids)
        {
            return IdsInvalid();
        }
        var ownerId = FileEndpoints.OwnerId(user);
        var items = new List<BulkItem>(ids.Count);
        foreach (var id in ids)
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            try
            {
                if (await TrashEndpoints.FindFolderAsync(db, id, ownerId, ct) is { } folder)
                {
                    if (body.Action == "restore")
                    {
                        await lifecycle.RestoreFolderAsync(folder, ct);
                    }
                    else
                    {
                        await lifecycle.DeleteFolderAsync(folder, ct);
                    }
                }
                else if (await TrashEndpoints.FindAsync(db, id, ownerId, ct) is { } file)
                {
                    if (body.Action == "restore")
                    {
                        await lifecycle.RestoreAsync(file, ct);
                    }
                    else
                    {
                        await lifecycle.DeleteAsync([file], ct);
                    }
                }
                else
                {
                    items.Add(new BulkItem(id, false, "not_found"));
                    continue;
                }
                await tx.CommitAsync(ct);
                db.ChangeTracker.Clear();
                items.Add(new BulkItem(id, true, null));
            }
            catch (DbUpdateConcurrencyException)
            {
                db.ChangeTracker.Clear();
                items.Add(new BulkItem(id, false, "revision_conflict"));
            }
        }
        var succeeded = items.Count(i => i.Ok);
        return Results.Ok(new BulkResult(items, succeeded, items.Count - succeeded));
    }

    internal static List<Guid>? Ids(Guid[]? ids) =>
        ids is { Length: > 0 } && ids.Distinct().Count() is var n && n <= MaxItems ? [.. ids.Distinct()] : null;

    internal static readonly Library.LibraryProblem IdsInvalidProblem =
        new(StatusCodes.Status400BadRequest, "bulk_ids_invalid", $"Send between 1 and {MaxItems} IDs.", new { max = MaxItems });

    private static IResult IdsInvalid() => IdsInvalidProblem.ToResult();
}
