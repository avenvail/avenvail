using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.ApiDocs;
using Avenvail.Api.Common;
using Avenvail.Api.Data;
using Avenvail.Api.Files;
using Avenvail.Api.Security;

namespace Avenvail.Api.Auth;

/// <summary>
/// Account management for administrators. Administrators manage accounts, not their contents: nothing here
/// reads another user's files.
/// </summary>
public static class UserEndpoints
{
    public const int MaxUserNameLength = 64;

    public sealed record UserItem(
        Guid Id, string UserName, [property: ApiValues("admin", "member")] string Role, [property: ApiValues("active", "disabled", "pending")] string Status, DateTime CreatedAt, DateTime? LastSignInAt, DateTime? SetupLinkExpiresAt,
        int FileCount, long StorageBytes, bool Sso, bool TwoFactor, int Passkeys, string? TimeZone);

    public sealed record CreateUserRequest(string? UserName, string? Role);

    public sealed record CreatedUser(UserItem User, string SetupUrl, DateTime ExpiresAt);

    public sealed record UpdateUserRequest(string? Role, bool? Disabled);

    /// <param name="RevokedTokens">How many API tokens were revoked.</param>
    public sealed record SetupLinkResult(string SetupUrl, DateTime ExpiresAt, int RevokedTokens = 0);

    public sealed record DeletedUser(int DeletedFiles);

    public sealed record AuditItem(Guid Id, string Action, string? Actor, string? Target, string? Details, DateTime CreatedAt);

    public static void MapUserEndpoints(this IEndpointRouteBuilder app)
    {
        var users = app.MapGroup("/api/v1/users").RequireAuthorization(AuthPolicies.Admin);
        users.MapGet("/", ListAsync).WithName("ListUsers").WithSummary("List users").Produces<ItemList<UserItem>>();
        users.MapPost("/", CreateAsync).RequireIdentityConfirmation().DisableAntiforgery().WithName("CreateUser").WithSummary("Create a user").Produces<CreatedUser>(StatusCodes.Status201Created);
        users.MapPatch("/{id:guid}", UpdateAsync).RequireIdentityConfirmation().DisableAntiforgery().WithName("UpdateUser").WithSummary("Update a user").Produces<UserItem>();
        users.MapPost("/{id:guid}/setup-link", SetupLinkAsync).RequireIdentityConfirmation().DisableAntiforgery().WithName("CreateSetupLink").WithSummary("Create a new setup link").Produces<SetupLinkResult>();
        users.MapDelete("/{id:guid}", DeleteAsync).RequireIdentityConfirmation().DisableAntiforgery().WithName("DeleteUser").WithSummary("Delete a user").Produces<DeletedUser>();
        users.MapGet("/audit", AuditAsync).WithName("ListAuditLog").WithSummary("List the audit log").Produces<ItemList<AuditItem>>();
    }

    public static string RoleName(UserRole role) => role == UserRole.Admin ? "admin" : "member";

    private static UserRole? ParseRole(string? role) => role switch
    {
        "admin" => UserRole.Admin,
        "member" => UserRole.Member,
        _ => null,
    };

    private static async Task<IResult> ListAsync(AvenvailDbContext db, CancellationToken ct)
    {
        var items = await Items(db, db.Users.Where(u => u.DeletedAt == null).OrderBy(u => u.CreatedAt).ThenBy(u => u.Id)).ToListAsync(ct);
        return Results.Ok(new { items });
    }

    /// <summary>Creates an account without a password and returns a one-time link where the user chooses one.</summary>
    private static async Task<IResult> CreateAsync(CreateUserRequest body, ClaimsPrincipal principal, AvenvailDbContext db, UserManager<User> users, UserAccounts accounts, CancellationToken ct)
    {
        var name = body.UserName?.Trim() ?? "";
        if (name.Length is 0 or > MaxUserNameLength)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "user_name_invalid",
                $"User names must be 1 to {MaxUserNameLength} characters.", new { maxLength = MaxUserNameLength });
        }
        if (ParseRole(body.Role ?? "member") is not { } role)
        {
            return RoleInvalid();
        }
        var user = new User { UserName = name, Role = role };
        var link = accounts.IssueSetupLink(user);
        var result = await users.CreateAsync(user);
        if (!result.Succeeded)
        {
            return AuthEndpoints.IdentityRejected(result, users.Options);
        }
        Audit.Add(db, Audit.ActorId(principal), "user.created", user.Id, new { userName = user.UserName, role = RoleName(role) });
        await db.SaveChangesAsync(ct);
        var item = await Items(db, db.Users.Where(u => u.Id == user.Id)).SingleAsync(ct);
        return Results.Created($"/api/v1/users/{user.Id}", new CreatedUser(item, link.Url, link.ExpiresAt));
    }

    /// <summary>Changes the role or disables and re-enables the account. Disabling signs the user out and stops their tokens and shares.</summary>
    private static async Task<IResult> UpdateAsync(Guid id, UpdateUserRequest body, ClaimsPrincipal principal, AvenvailDbContext db, UserManager<User> users, CancellationToken ct)
    {
        UserRole? role = null;
        if (body.Role is not null && (role = ParseRole(body.Role)) is null)
        {
            return RoleInvalid();
        }
        var actorId = Audit.ActorId(principal);
        if (id == actorId && (role is not null || body.Disabled is not null))
        {
            return Self();
        }
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var user = await FindAsync(db, id, ct);
        if (user is null)
        {
            return ApiProblems.NotFound();
        }
        var demoting = user.Role == UserRole.Admin && ((role is { } r && r != UserRole.Admin) || body.Disabled == true);
        if (demoting && !await db.Users.AnyAsync(u => u.Id != id && u.Role == UserRole.Admin && u.DisabledAt == null && u.DeletedAt == null, ct))
        {
            return ApiProblems.Result(StatusCodes.Status409Conflict, "last_admin", "At least one active administrator must remain.");
        }

        if (role is { } newRole && newRole != user.Role)
        {
            Audit.Add(db, actorId, "user.role_changed", user.Id, new { from = RoleName(user.Role), to = RoleName(newRole) });
            user.Role = newRole;
        }
        if (body.Disabled == true && user.DisabledAt is null)
        {
            user.DisabledAt = DateTime.UtcNow;
            user.SecurityStamp = Guid.NewGuid().ToString();
            Audit.Add(db, actorId, "user.disabled", user.Id);
        }
        else if (body.Disabled == false && user.DisabledAt is not null)
        {
            user.DisabledAt = null;
            Audit.Add(db, actorId, "user.enabled", user.Id);
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return Results.Ok(await Items(db, db.Users.Where(u => u.Id == id)).SingleAsync(ct));
    }

    /// <summary>Resets the password: the user is signed out, the old password stops working and the new link lets them choose one.</summary>
    /// <param name="revokeTokens">Also revoke the user's API tokens, for an account that may be compromised.</param>
    private static async Task<IResult> SetupLinkAsync(Guid id, [FromQuery] bool? revokeTokens, ClaimsPrincipal principal, AvenvailDbContext db, UserAccounts accounts, CancellationToken ct)
    {
        var actorId = Audit.ActorId(principal);
        if (id == actorId)
        {
            return Self();
        }
        var user = await FindAsync(db, id, ct);
        if (user is null)
        {
            return ApiProblems.NotFound();
        }
        var hadPassword = user.PasswordHash is not null || await db.UserLogins.AnyAsync(l => l.UserId == id, ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var link = await accounts.ResetPasswordAsync(user);
        var revoked = revokeTokens == true ? await accounts.RevokeTokensAsync(user.Id, ct) : 0;
        Audit.Add(db, actorId, hadPassword ? "user.password_reset" : "user.setup_link_issued", user.Id, revokeTokens == true ? new { revokedTokens = revoked } : null);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return Results.Ok(new SetupLinkResult(link.Url, link.ExpiresAt, revoked));
    }

    private static async Task<IResult> DeleteAsync(Guid id, ClaimsPrincipal principal, AvenvailDbContext db, UserAccounts accounts, CancellationToken ct)
    {
        var actorId = Audit.ActorId(principal);
        if (id == actorId)
        {
            return Self();
        }
        var user = await FindAsync(db, id, ct);
        if (user is null)
        {
            return ApiProblems.NotFound();
        }
        if (user.Role == UserRole.Admin && !await db.Users.AnyAsync(u => u.Id != id && u.Role == UserRole.Admin && u.DisabledAt == null && u.DeletedAt == null, ct))
        {
            return ApiProblems.Result(StatusCodes.Status409Conflict, "last_admin", "At least one active administrator must remain.");
        }
        var userName = user.UserName;
        var deleted = await accounts.DeleteAsync(user, ct);
        Audit.Add(db, actorId, "user.deleted", id, new { userName, deletedFiles = deleted });
        await db.SaveChangesAsync(ct);
        return Results.Ok(new DeletedUser(deleted));
    }

    private static async Task<IResult> AuditAsync(int? limit, AvenvailDbContext db, CancellationToken ct)
    {
        var take = Math.Clamp(limit ?? 100, 1, 500);
        var items = await db.AuditEvents
            .OrderByDescending(a => a.CreatedAt).ThenByDescending(a => a.Id)
            .Take(take)
            .Select(a => new AuditItem(
                a.Id,
                a.Action,
                db.Users.Where(u => u.Id == a.ActorId).Select(u => u.UserName).FirstOrDefault(),
                db.Users.Where(u => u.Id == a.TargetId).Select(u => u.UserName).FirstOrDefault(),
                a.Details,
                a.CreatedAt))
            .ToListAsync(ct);
        return Results.Ok(new { items });
    }

    private static Task<User?> FindAsync(AvenvailDbContext db, Guid id, CancellationToken ct) =>
        db.Users.SingleOrDefaultAsync(u => u.Id == id && u.DeletedAt == null, ct);

    private static IQueryable<UserItem> Items(AvenvailDbContext db, IQueryable<User> users) =>
        users.Select(u => new UserItem(
            u.Id,
            u.UserName!,
            u.Role == UserRole.Admin ? "admin" : "member",
            u.DisabledAt != null ? "disabled" : u.PasswordHash == null && !db.UserLogins.Any(l => l.UserId == u.Id) ? "pending" : "active",
            u.CreatedAt,
            u.LastSignInAt,
            u.SetupTokenHash != null ? u.SetupTokenExpiresAt : null,
            db.Files.Count(f => f.OwnerId == u.Id && f.State == FileState.Active),
            db.Files.Where(f => f.OwnerId == u.Id && f.State != FileState.Deleted).Sum(f => (long?)f.Size) ?? 0,
            db.UserLogins.Any(l => l.UserId == u.Id),
            u.TwoFactorEnabled,
            db.UserPasskeys.Count(p => p.UserId == u.Id),
            u.TimeZone));

    private static IResult RoleInvalid() =>
        ApiProblems.Result(StatusCodes.Status400BadRequest, "user_role_invalid", "Role must be admin or member.");

    private static IResult Self() =>
        ApiProblems.Result(StatusCodes.Status409Conflict, "user_self_change", "You can't change your own role, disable or delete yourself, or reset your own password here.");
}
