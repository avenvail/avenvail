using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Avenvail.Api.Auth;
using Avenvail.Api.Data;
using Avenvail.Api.Security;

namespace Avenvail.Tests;

/// <summary>Revoking tokens together with a password change or reset happens entirely or not at all.</summary>
public sealed class TokenRevocationTests : IDisposable
{
    private readonly AvenvailFactory _factory = new()
    {
        ExtraServices = s => s.ConfigureDbContext<AvenvailDbContext>(o => o.AddInterceptors(new FailRevocationAudit())),
    };

    public void Dispose() => _factory.Dispose();

    private sealed class FailRevocationAudit : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<AuditEvent>().Any(e => e.State == EntityState.Added &&
                (e.Entity.Action == "user.tokens_revoked" || e.Entity.Details?.Contains("revokedTokens", StringComparison.Ordinal) == true)))
            {
                throw new InvalidOperationException("Audit write failed.");
            }
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private async Task<HttpStatusCode?> SendAsync(HttpMethod method, string path, object? body, string cookie)
    {
        using var client = _factory.AnonymousClient();
        try
        {
            return (await client.SendAsync(AvenvailFactory.SameOrigin(method, path, body is null ? null : JsonContent.Create(body), cookie))).StatusCode;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    [Fact]
    public async Task A_failed_password_change_keeps_the_old_password_and_the_tokens()
    {
        using var kept = _factory.TokenClient(_factory.IssueToken([AvenvailClaims.FilesRead]));
        var session = await _factory.LoginAsync();

        var status = await SendAsync(HttpMethod.Post, "/api/v1/auth/password",
            new { currentPassword = AvenvailFactory.AdminPassword, newPassword = "a brand new passphrase", revokeTokens = true }, session);

        Assert.NotEqual(HttpStatusCode.NoContent, status);
        Assert.Equal(HttpStatusCode.OK, (await kept.GetAsync("/api/v1/files")).StatusCode);
        await _factory.LoginAsync();
    }

    [Fact]
    public async Task A_failed_admin_reset_keeps_the_password_and_the_tokens()
    {
        var bobId = _factory.CreateUser("bob");
        using var kept = _factory.TokenClient(_factory.IssueToken(bobId, [AvenvailClaims.FilesRead]));
        var admin = await _factory.ConfirmedLoginAsync();

        var status = await SendAsync(HttpMethod.Post, $"/api/v1/users/{bobId}/setup-link?revokeTokens=true", null, admin);

        Assert.NotEqual(HttpStatusCode.OK, status);
        Assert.Equal(HttpStatusCode.OK, (await kept.GetAsync("/api/v1/files")).StatusCode);
        await _factory.LoginAsync("bob");
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        Assert.Null((await db.Users.SingleAsync(u => u.Id == bobId)).SetupTokenHash);
    }

    [Fact]
    public async Task A_failed_reset_password_command_keeps_the_password_and_the_tokens()
    {
        using var kept = _factory.TokenClient(_factory.IssueToken([AvenvailClaims.FilesRead]));
        using var output = new StringWriter();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            AdminCommands.RunAsync(_factory.Services, _factory.DataDir, ["admin", "reset-password", AvenvailFactory.AdminUserName, "--revoke-tokens"], output));

        Assert.Equal(HttpStatusCode.OK, (await kept.GetAsync("/api/v1/files")).StatusCode);
        await _factory.LoginAsync();
    }
}
