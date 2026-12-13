using System.Net;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Data;

namespace Avenvail.Api.Connections;

/// <summary>
/// Where a connection actually sends data: the scheme, host and port of its resolved address. A preset or hosting hint never
/// decides whether data leaves the instance; this does.
/// </summary>
/// <param name="Hosted">
/// False only for loopback and private ranges, single-label names such as Compose services, Docker's host names and the
/// private-use suffixes (.local, .lan, .home, .internal, .home.arpa, .localdomain), as the app's hosting labels treat them.
/// </param>
public sealed record EffectiveDestination(string Origin, string Host, bool Hosted)
{
    public static EffectiveDestination? Of(Uri? endpoint)
    {
        if (endpoint is null || !endpoint.IsAbsoluteUri || endpoint.Scheme is not ("http" or "https") || endpoint.IdnHost is not { Length: > 0 } host)
        {
            return null;
        }
        host = host.TrimEnd('.').ToLowerInvariant();
        var origin = $"{endpoint.Scheme}://{(endpoint.HostNameType == UriHostNameType.IPv6 ? $"[{host.Trim('[', ']')}]" : host)}:{endpoint.Port}";
        return new EffectiveDestination(origin, host.Trim('[', ']'), !IsLocal(host));
    }

    private static readonly string[] PrivateSuffixes = [".local", ".lan", ".home", ".internal", ".home.arpa", ".localdomain", ".localhost"];

    public static bool IsLocal(string host)
    {
        host = host.Trim('[', ']').TrimEnd('.').ToLowerInvariant();
        if (IPAddress.TryParse(host, out var address))
        {
            return !AddressRules.IsPublic(address);
        }
        if (host == "localhost" || PrivateSuffixes.Any(s => host.EndsWith(s, StringComparison.Ordinal) && host.Length > s.Length))
        {
            return true;
        }
        return host.Length is > 0 and <= 63 && !host.Contains('.', StringComparison.Ordinal) && host.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    }
}

/// <summary>What a user agreed to send to a hosted destination.</summary>
public static class HostedUses
{
    public const string Automatic = "automatic";
    public const string MemberAccess = "member";
    public const string Bulk = "bulk";
    public const string Workflow = "workflow";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal) { Automatic, MemberAccess, Bulk, Workflow };
}

/// <summary>
/// A user's confirmation that a connection may send data to a hosted destination for one use. It only counts while the
/// connection still points at <see cref="Destination"/>; changing the address removes it.
/// </summary>
public sealed class HostedAuthorization
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public Guid UserId { get; init; }
    public Guid ConnectionId { get; init; }
    public required string Destination { get; init; }
    public required string Use { get; init; }
    public DateTime CreatedAt { get; init; } = DateTime.UtcNow;

    internal static void Configure(ModelBuilder model) =>
        model.Entity<HostedAuthorization>(e =>
        {
            e.ToTable("HostedAuthorizations");
            e.HasKey(x => x.Id);
            e.Property(x => x.Destination).HasMaxLength(300);
            e.Property(x => x.Use).HasMaxLength(20);
            e.HasIndex(x => new { x.ConnectionId, x.UserId, x.Use, x.Destination }).IsUnique();
            e.HasOne<Connection>().WithMany().HasForeignKey(x => x.ConnectionId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });
}

public sealed class HostedAuthorizations(AvenvailDbContext db, ConnectionService connections)
{
    private const int UniqueViolation = 2067;

    public EffectiveDestination? DestinationOf(Connection connection) =>
        connections.Registry.Type(connection.TypeId) is { } type ? EffectiveDestination.Of(connections.EndpointOf(connection, type)) : null;

    /// <summary>
    /// True for a local destination, or when the user confirmed this use for the connection's current destination. A connection
    /// without a usable address is never authorized.
    /// </summary>
    public async Task<bool> IsAuthorizedAsync(Guid userId, Connection connection, string use, CancellationToken ct)
    {
        if (DestinationOf(connection) is not { } destination)
        {
            return false;
        }
        return !destination.Hosted || await db.Set<HostedAuthorization>()
            .AnyAsync(a => a.ConnectionId == connection.Id && a.UserId == userId && a.Use == use && a.Destination == destination.Origin, ct);
    }

    /// <summary>The uses the user confirmed for the connection's current destination.</summary>
    public async Task<IReadOnlyList<string>> UsesAsync(Guid userId, Connection connection, CancellationToken ct)
    {
        if (DestinationOf(connection) is not { Hosted: true } destination)
        {
            return [];
        }
        return await db.Set<HostedAuthorization>()
            .Where(a => a.ConnectionId == connection.Id && a.UserId == userId && a.Destination == destination.Origin)
            .OrderBy(a => a.Use).Select(a => a.Use).ToListAsync(ct);
    }

    /// <summary>Records the confirmation for the destination the user was shown; refused, and dropped, when the saved connection points elsewhere now.</summary>
    public async Task<bool> AuthorizeAsync(Guid userId, Connection connection, string use, string shownDestination, CancellationToken ct)
    {
        if (DestinationOf(connection) is not { } destination || destination.Origin != shownDestination)
        {
            return false;
        }
        if (!destination.Hosted || await db.Set<HostedAuthorization>()
            .AnyAsync(a => a.ConnectionId == connection.Id && a.UserId == userId && a.Use == use && a.Destination == destination.Origin, ct))
        {
            return !destination.Hosted || await StillSendsToAsync(connection.Id, destination.Origin, ct);
        }
        var authorization = new HostedAuthorization { UserId = userId, ConnectionId = connection.Id, Destination = destination.Origin, Use = use };
        db.Add(authorization);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException e) when (e.InnerException is SqliteException { SqliteExtendedErrorCode: UniqueViolation })
        {
            db.Entry(authorization).State = EntityState.Detached;
            return await db.Set<HostedAuthorization>()
                .AnyAsync(a => a.ConnectionId == connection.Id && a.UserId == userId && a.Use == use && a.Destination == destination.Origin, ct)
                ? await StillSendsToAsync(connection.Id, destination.Origin, ct)
                : throw new InvalidOperationException("Recording the confirmation conflicted with one that doesn't exist.", e);
        }
        return await StillSendsToAsync(connection.Id, destination.Origin, ct);
    }

    /// <summary>
    /// Removes every authorization of a connection whose destination changed, including any for the new one left from an earlier
    /// time it pointed there. Saved with the caller's changes.
    /// </summary>
    public static async Task ForgetDestinationsAsync(AvenvailDbContext db, Guid connectionId, CancellationToken ct) =>
        db.RemoveRange(await db.Set<HostedAuthorization>().Where(a => a.ConnectionId == connectionId).ToListAsync(ct));

    /// <summary>
    /// Takes back an authorization that was recorded for a destination the connection no longer has, because its address
    /// changed while it was being confirmed.
    /// </summary>
    /// <returns>False when the connection is gone or no longer sends to <paramref name="destination"/>.</returns>
    public async Task<bool> StillSendsToAsync(Guid connectionId, string destination, CancellationToken ct)
    {
        var current = await db.Set<Connection>().AsNoTracking().SingleOrDefaultAsync(c => c.Id == connectionId, ct);
        if (current is not null && DestinationOf(current)?.Origin == destination)
        {
            return true;
        }
        await db.Set<HostedAuthorization>().Where(a => a.ConnectionId == connectionId && a.Destination == destination).ExecuteDeleteAsync(ct);
        return false;
    }
}
