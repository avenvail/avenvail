using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Avenvail.Api.Configuration;
using Avenvail.Api.Data;
using Avenvail.Api.Maintenance;
using Avenvail.Api.Security;
using Avenvail.Api.Storage;

namespace Avenvail.Api.Auth;

/// <summary>Local maintenance commands, run as <c>dotnet Avenvail.Api.dll admin ...</c> on the host or in the container.</summary>
public static class AdminCommands
{
    private const string Usage = """
        Usage:
          admin reset-password <user name> [--revoke-tokens]
          admin make-admin <user name>
          admin rename-user <user name> <new user name>
          admin backup <file or folder> [--no-blobs] [--keep <count>]
          admin verify-backup <file>
          admin restore <file> [--force]
          admin rebuild-search
        """;

    public static bool IsAdminCommand(string[] args) => args is ["admin", ..];

    public static async Task<int> RunAsync(IServiceProvider services, string dataDir, string[] args, TextWriter output)
    {
        try
        {
            switch (args)
            {
                case ["admin", "reset-password", var userName, .. var flags] when flags is [] or ["--revoke-tokens"]:
                    return await ResetPasswordAsync(services, userName, flags is ["--revoke-tokens"], output);
                case ["admin", "make-admin", var userName]:
                    return await MakeAdminAsync(services, userName, output);
                case ["admin", "rename-user", var userName, var newName]:
                    return await RenameUserAsync(services, userName, newName, output);
                case ["admin", "backup", var target, .. var flags] when ParseBackupFlags(flags) is { } parsed:
                    await Backups(services, dataDir, output).CreateAsync(target, parsed.IncludeBlobs, parsed.Keep, CancellationToken.None);
                    return 0;
                case ["admin", "verify-backup", var archive]:
                    await Backups(services, dataDir, output).VerifyAsync(archive, CancellationToken.None);
                    return 0;
                case ["admin", "restore", var archive, .. var flags] when flags is [] or ["--force"]:
                    var result = await Backups(services, dataDir, output).RestoreAsync(archive, flags is ["--force"], CancellationToken.None);
                    return result.Problems.Count == 0 ? 0 : 1;
                case ["admin", "rebuild-search"]:
                    return await RebuildSearchAsync(services, output);
                default:
                    await output.WriteLineAsync(Usage);
                    return 2;
            }
        }
        catch (Exception e) when (e is BackupException or DataDirectoryLockedException)
        {
            await output.WriteLineAsync(e.Message);
            return 1;
        }
        catch (UnauthorizedAccessException e)
        {
            await output.WriteLineAsync($"{e.Message} Avenvail runs as user 1654, so that user must be able to read and write the folder (for example `sudo chown 1654 backups`).");
            return 1;
        }
    }

    private static BackupService Backups(IServiceProvider services, string dataDir, TextWriter output) =>
        new(dataDir, services.GetRequiredService<IStorageProvider>(), services.GetRequiredService<IOptions<AvenvailOptions>>().Value, output);

    private static (bool IncludeBlobs, int? Keep)? ParseBackupFlags(string[] flags)
    {
        var includeBlobs = true;
        int? keep = null;
        for (var i = 0; i < flags.Length; i++)
        {
            switch (flags[i])
            {
                case "--no-blobs":
                    includeBlobs = false;
                    break;
                case "--keep" when i + 1 < flags.Length && int.TryParse(flags[i + 1], out var count) && count > 0:
                    keep = count;
                    i++;
                    break;
                default:
                    return null;
            }
        }
        return (includeBlobs, keep);
    }

    private static async Task<int> RebuildSearchAsync(IServiceProvider services, TextWriter output)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        DatabaseMigrator.Migrate(db);
        var logger = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("Avenvail.Search");
        var repair = await db.Search.RebuildAsync(db, scope.ServiceProvider.GetRequiredService<IStorageProvider>(), logger, CancellationToken.None);
        await output.WriteLineAsync($"Search index rebuilt: {repair.FilesRefreshed} files and {repair.AttachmentsAdded} attachments indexed.");
        return 0;
    }

    private static async Task<int> ResetPasswordAsync(IServiceProvider services, string userName, bool revokeTokens, TextWriter output)
    {
        using var scope = services.CreateScope();
        DatabaseMigrator.Migrate(scope.ServiceProvider.GetRequiredService<AvenvailDbContext>());
        var users = scope.ServiceProvider.GetRequiredService<UserManager<User>>();
        var user = await users.FindByNameAsync(userName);
        if (user is null || user.DeletedAt is not null)
        {
            await output.WriteLineAsync($"No user named '{userName}'.");
            return 1;
        }

        var password = SecretTokens.Generate()[..24];
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        await using var tx = await db.Database.BeginTransactionAsync();
        await users.RemovePasswordAsync(user);
        var result = await users.AddPasswordAsync(user, password);
        if (!result.Succeeded)
        {
            await output.WriteLineAsync(string.Join(" ", result.Errors.Select(e => e.Description)));
            return 1;
        }
        user.SetupTokenHash = null;
        user.SetupTokenExpiresAt = null;
        var hadTwoFactor = user.TwoFactorEnabled;
        await TwoFactor.ClearAsync(users, user);
        var passkeys = await db.UserPasskeys.Where(p => p.UserId == user.Id).ExecuteDeleteAsync();
        var unlinked = await db.UserLogins.Where(l => l.UserId == user.Id).ExecuteDeleteAsync() > 0;
        await users.SetLockoutEndDateAsync(user, null);
        await users.ResetAccessFailedCountAsync(user);
        var revoked = revokeTokens ? await UserAccounts.RevokeTokensAsync(db, user.Id, CancellationToken.None) : 0;
        Audit.Add(db, null, "user.password_reset", user.Id, revokeTokens ? new { via = "cli", revokedTokens = revoked } : (object)new { via = "cli" });
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        await output.WriteLineAsync($"Password for '{user.UserName}' reset. Other sessions are signed out. New password: {password}");
        await output.WriteLineAsync(revokeTokens
            ? $"Revoked {revoked} API token(s)."
            : "API tokens keep working. Add --revoke-tokens to revoke them too.");
        if (hadTwoFactor)
        {
            await output.WriteLineAsync("Two-factor authentication was turned off. Turn it on again in Settings › Sign-in and security.");
        }
        if (passkeys > 0)
        {
            await output.WriteLineAsync($"Removed {passkeys} passkey(s). Add them again in Settings › Sign-in and security.");
        }
        if (unlinked)
        {
            await output.WriteLineAsync("Single sign-on was unlinked. Link it again in Settings › Sign-in and security.");
        }
        if (user.DisabledAt is not null)
        {
            await output.WriteLineAsync($"'{user.UserName}' is disabled. Run `admin make-admin {user.UserName}` or re-enable them in Settings > Users to let them sign in.");
        }
        return 0;
    }

    /// <summary>Recovery when no administrator can sign in: makes the user an active administrator.</summary>
    private static async Task<int> MakeAdminAsync(IServiceProvider services, string userName, TextWriter output)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        DatabaseMigrator.Migrate(db);
        var users = scope.ServiceProvider.GetRequiredService<UserManager<User>>();
        var user = await users.FindByNameAsync(userName);
        if (user is null || user.DeletedAt is not null)
        {
            await output.WriteLineAsync($"No user named '{userName}'.");
            return 1;
        }
        if (user.Role != UserRole.Admin)
        {
            Audit.Add(db, null, "user.role_changed", user.Id, new { from = UserEndpoints.RoleName(user.Role), to = UserEndpoints.RoleName(UserRole.Admin), via = "cli" });
            user.Role = UserRole.Admin;
        }
        if (user.DisabledAt is not null)
        {
            Audit.Add(db, null, "user.enabled", user.Id, new { via = "cli" });
            user.DisabledAt = null;
        }
        await db.SaveChangesAsync();
        await output.WriteLineAsync($"'{user.UserName}' is now an active administrator.");
        return 0;
    }

    /// <summary>Gives an account the name a sign-in proxy sends for that person, such as their email address.</summary>
    private static async Task<int> RenameUserAsync(IServiceProvider services, string userName, string newName, TextWriter output)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        DatabaseMigrator.Migrate(db);
        var users = scope.ServiceProvider.GetRequiredService<UserManager<User>>();
        var user = await users.FindByNameAsync(userName);
        if (user is null || user.DeletedAt is not null)
        {
            await output.WriteLineAsync($"No user named '{userName}'.");
            return 1;
        }
        newName = newName.Trim();
        if (newName.Length is 0 or > UserEndpoints.MaxUserNameLength)
        {
            await output.WriteLineAsync($"User names must be 1 to {UserEndpoints.MaxUserNameLength} characters.");
            return 1;
        }
        var oldName = user.UserName;
        var result = await users.SetUserNameAsync(user, newName);
        if (!result.Succeeded)
        {
            await output.WriteLineAsync(string.Join(" ", result.Errors.Select(e => e.Description)));
            return 1;
        }
        Audit.Add(db, null, "user.renamed", user.Id, new { from = oldName, to = user.UserName, via = "cli" });
        await db.SaveChangesAsync();
        await output.WriteLineAsync($"'{oldName}' is now '{user.UserName}'. Their sessions are signed out; API tokens keep working.");
        return 0;
    }
}
