using System.Security.Claims;
using System.Text.Json.Nodes;
using Avenvail.Api.Common;
using Avenvail.Api.Security;
using Avenvail.Api.FileData;

namespace Avenvail.Api.Library;

/// <summary>Why a library operation was refused: an HTTP status, a stable code, an English detail and optional args for translation.</summary>
public sealed record LibraryProblem(int Status, string Code, string Detail, object? Args = null)
{
    public IResult ToResult() => ApiProblems.Result(Status, Code, Detail, Args);
}

/// <summary>A library operation's value, or the problem that stopped it.</summary>
public readonly struct LibraryResult<T>
{
    private LibraryResult(T? value, LibraryProblem? problem)
    {
        Value = value;
        Problem = problem;
    }

    public T? Value { get; }

    public LibraryProblem? Problem { get; }

    public static LibraryResult<T> Ok(T value) => new(value, null);

    public static implicit operator LibraryResult<T>(T value) => new(value, null);

    public static implicit operator LibraryResult<T>(LibraryProblem problem) => new(default, problem);

    public IResult ToHttp(Func<T, IResult> ok) => Problem?.ToResult() ?? ok(Value!);
}

/// <summary>Who is acting on a library: the owner, and the API or assistant token they used, if any.</summary>
public sealed record LibraryActor(Guid OwnerId, Guid? TokenId, bool Assistant = false)
{
    public static LibraryActor From(ClaimsPrincipal user) => new(
        Guid.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!),
        Guid.TryParse(user.FindFirstValue(AvenvailClaims.TokenId), out var tokenId) ? tokenId : null);

    /// <summary>The provenance recorded with a field value this actor writes.</summary>
    public (string Source, string? Details) Provenance => TokenId is { } id
        ? (Assistant ? ProvenanceSources.Assistant : ProvenanceSources.Api, new JsonObject { ["tokenId"] = id.ToString() }.ToJsonString())
        : (ProvenanceSources.User, null);
}

public static class LibraryProblems
{
    public static readonly LibraryProblem NotFound = new(StatusCodes.Status404NotFound, "not_found", "The requested resource does not exist.");

    public static readonly LibraryProblem FileConflict = new(StatusCodes.Status409Conflict, "revision_conflict", "The file changed since you loaded it. Reload it and try again.");

    public static readonly LibraryProblem FolderConflict = new(StatusCodes.Status409Conflict, "revision_conflict", "The folder changed since you loaded it. Reload and try again.");

    public static readonly LibraryProblem FolderNotFound = new(StatusCodes.Status404NotFound, "folder_not_found", "That folder no longer exists.");

    public static readonly LibraryProblem TagNotFound = new(StatusCodes.Status404NotFound, "tag_not_found", "That tag no longer exists.");

    public static readonly LibraryProblem FieldNotFound = new(StatusCodes.Status404NotFound, "field_not_found", "That field no longer exists.");

    public static readonly LibraryProblem WorkflowNotFound = new(StatusCodes.Status404NotFound, "workflow_not_found", "That workflow no longer exists.");

    public static LibraryProblem RevisionRequired(string thing) =>
        new(StatusCodes.Status400BadRequest, "revision_required", $"Send the {thing}'s current revision with the change.");
}
