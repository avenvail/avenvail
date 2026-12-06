using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Avenvail.Api.Configuration;
using Avenvail.Api.Data;
using Avenvail.Api.Files;
using Avenvail.Api.Security;

namespace Avenvail.Api.Auth;

/// <summary>Account changes an administrator makes on behalf of another user.</summary>
public sealed class UserAccounts(AvenvailDbContext db, UserManager<User> users, FileLifecycleService lifecycle, IOptions<AvenvailOptions> options)
{
    public static readonly TimeSpan SetupLinkLifetime = TimeSpan.FromDays(7);

    private const int BatchSize = 200;

    public sealed record SetupLink(string Url, DateTime ExpiresAt);

    /// <summary>Replaces any earlier link. The caller saves.</summary>
    public SetupLink IssueSetupLink(User user)
    {
        var token = SecretTokens.Generate();
        user.SetupTokenHash = SecretTokens.Hash(token);
        user.SetupTokenExpiresAt = DateTime.UtcNow.Add(SetupLinkLifetime);
        // A fragment never reaches the server, so the token stays out of proxy and access logs.
        return new SetupLink(options.Value.Url($"/join#{token}"), user.SetupTokenExpiresAt.Value);
    }

    /// <summary>The user behind an unused, unexpired setup link.</summary>
    public Task<User?> FindBySetupTokenAsync(string token, CancellationToken ct)
    {
        if (token.Length is < 20 or > 100)
        {
            return Task.FromResult<User?>(null);
        }
        var hash = SecretTokens.Hash(token);
        var now = DateTime.UtcNow;
        return db.Users.SingleOrDefaultAsync(u => u.SetupTokenHash == hash && u.SetupTokenExpiresAt > now && u.DisabledAt == null && u.DeletedAt == null, ct);
    }

    /// <summary>
    /// Signs the user out everywhere and removes their password, single sign-on link, two-factor authentication and
    /// passkeys, so only a new setup link gets them back in.
    /// </summary>
    public async Task<SetupLink> ResetPasswordAsync(User user)
    {
        user.PasswordHash = null;
        await db.UserLogins.Where(l => l.UserId == user.Id).ExecuteDeleteAsync();
        await db.UserPasskeys.Where(p => p.UserId == user.Id).ExecuteDeleteAsync();
        await TwoFactor.ClearAsync(users, user);
        var link = IssueSetupLink(user);
        await users.UpdateSecurityStampAsync(user);
        return link;
    }

    /// <summary>Revokes every API token the user still has; returns how many.</summary>
    public Task<int> RevokeTokensAsync(Guid userId, CancellationToken ct) => RevokeTokensAsync(db, userId, ct);

    public static Task<int> RevokeTokensAsync(AvenvailDbContext db, Guid userId, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        return db.ApiTokens.Where(t => t.OwnerId == userId && t.RevokedAt == null)
            .ExecuteUpdateAsync(u => u.SetProperty(t => t.RevokedAt, now), ct);
    }

    /// <summary>
    /// Signs the user out, revokes their tokens and frees the name, then deletes every file they own for good
    /// (shares stop working) along with their folders and tags. The row stays as a tombstone for the deleted files.
    /// </summary>
    public async Task<int> DeleteAsync(User user, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        user.DeletedAt = now;
        user.DisabledAt ??= now;
        user.PasswordHash = null;
        user.SetupTokenHash = null;
        user.SetupTokenExpiresAt = null;
        user.UserName = $"deleted-{user.Id:N}";
        user.NormalizedUserName = users.NormalizeName(user.UserName);
        user.Email = null;
        user.NormalizedEmail = null;
        user.SecurityStamp = Guid.NewGuid().ToString();
        await db.UserLogins.Where(l => l.UserId == user.Id).ExecuteDeleteAsync(ct);
        await db.UserPasskeys.Where(p => p.UserId == user.Id).ExecuteDeleteAsync(ct);
        await db.UserTokens.Where(t => t.UserId == user.Id).ExecuteDeleteAsync(ct);
        user.TwoFactorEnabled = false;
        await RevokeTokensAsync(user.Id, ct);
        await db.SaveChangesAsync(ct);

        var deleted = 0;
        while (true)
        {
            var batch = await db.Files.Include(f => f.Blob).Include(f => f.Shares).AsSplitQuery()
                .Where(f => f.OwnerId == user.Id && f.State != FileState.Deleted)
                .OrderBy(f => f.Id)
                .Take(BatchSize)
                .ToListAsync(ct);
            if (batch.Count == 0)
            {
                break;
            }
            await lifecycle.DeleteAsync(batch, ct);
            deleted += batch.Count;
            db.ChangeTracker.Clear();
        }

        await db.Folders.Where(f => f.OwnerId == user.Id && f.State != FolderState.Deleted)
            .ExecuteUpdateAsync(u => u.SetProperty(f => f.State, FolderState.Deleted).SetProperty(f => f.Revision, f => f.Revision + 1), ct);
        await db.FileTags.Where(ft => db.Tags.Any(t => t.Id == ft.TagId && t.OwnerId == user.Id)).ExecuteDeleteAsync(ct);
        await db.Tags.Where(t => t.OwnerId == user.Id).ExecuteDeleteAsync(ct);
        return deleted;
    }
}
