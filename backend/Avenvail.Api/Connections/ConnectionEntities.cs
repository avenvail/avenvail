using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Data;
using Avenvail.Api.Workflows;

namespace Avenvail.Api.Connections;

/// <summary>A user's account with an outside service. Secret settings are encrypted at rest and never leave the server.</summary>
public sealed class Connection
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public Guid OwnerId { get; init; }
    public required string TypeId { get; init; }
    /// <summary>The preset the connection was set up from, if any. Informational; it never changes how the connection works.</summary>
    public string? PresetId { get; set; }
    public required string Name { get; set; }
    /// <summary>The settings that aren't secret, as JSON.</summary>
    public string Settings { get; set; } = "{}";
    /// <summary>The secret settings as JSON, protected with Data Protection.</summary>
    public string? Secrets { get; set; }
    /// <summary>The connection type's settings version the settings were stored with.</summary>
    public int SettingsVersion { get; set; } = 1;
    /// <summary>The features it provides, by capability key (<c>id@version</c>), as JSON.</summary>
    public string Features { get; set; } = "{}";
    public int Revision { get; set; } = 1;
    /// <summary>Lets an admin's connection reach private network addresses.</summary>
    public bool AllowPrivateNetwork { get; set; }
    public int? MaxRequestsPerMinute { get; set; }
    public int? MaxRequestsPerDay { get; set; }
    public int? MaxConcurrent { get; set; }
    /// <summary>A daily budget of tokens, enforced with reservations before each request.</summary>
    public long? MaxTokensPerDay { get; set; }
    /// <summary>Shorter than the type's timeout, or null for the type's.</summary>
    public int? TimeoutSeconds { get; set; }
    public DateTime? LastTestedAt { get; set; }
    /// <summary>A <see cref="Avenvail.Plugins.Connections.ConnectionTestStatus"/>, lowercase.</summary>
    public string? LastTestStatus { get; set; }
    /// <summary>The last test's checks, as JSON.</summary>
    public string? LastTest { get; set; }
    public DateTime CreatedAt { get; init; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>A connection's usage on one UTC day. Every request counts, retries and probes included.</summary>
public sealed class ConnectionUsage
{
    public Guid ConnectionId { get; init; }
    public DateOnly Day { get; init; }
    public int Requests { get; set; }
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    /// <summary>Tokens charged against the daily budget: reported counts, plus estimates for requests that never reported.</summary>
    public long ChargedTokens { get; set; }
    /// <summary>Requests whose provider didn't report token counts.</summary>
    public int UnknownTokenRequests { get; set; }
}

/// <summary>A connection a revision's steps use, so a connection in use can't be deleted.</summary>
public sealed class WorkflowRevisionConnection
{
    public Guid RevisionId { get; init; }
    public Guid ConnectionId { get; init; }
}

public static class ConnectionModel
{
    public static void Configure(ModelBuilder model)
    {
        model.Entity<Connection>(c =>
        {
            c.ToTable("Connections");
            c.HasOne<User>().WithMany().HasForeignKey(x => x.OwnerId).OnDelete(DeleteBehavior.Cascade);
            c.Property(x => x.TypeId).HasMaxLength(100);
            c.Property(x => x.PresetId).HasMaxLength(100);
            c.Property(x => x.Name).HasMaxLength(100);
            c.Property(x => x.LastTestStatus).HasMaxLength(20);
            c.Property(x => x.Revision).IsConcurrencyToken();
            c.HasIndex(x => new { x.OwnerId, x.Name });
        });
        model.Entity<ConnectionUsage>(u =>
        {
            u.ToTable("ConnectionUsage");
            u.HasKey(x => new { x.ConnectionId, x.Day });
            u.HasOne<Connection>().WithMany().HasForeignKey(x => x.ConnectionId).OnDelete(DeleteBehavior.Cascade);
        });
        model.Entity<WorkflowRevisionConnection>(r =>
        {
            r.ToTable("WorkflowRevisionConnections");
            r.HasKey(x => new { x.RevisionId, x.ConnectionId });
            r.HasOne<WorkflowRevision>().WithMany().HasForeignKey(x => x.RevisionId).OnDelete(DeleteBehavior.Cascade);
            r.HasOne<Connection>().WithMany().HasForeignKey(x => x.ConnectionId).OnDelete(DeleteBehavior.Cascade);
            r.HasIndex(x => x.ConnectionId);
        });
    }
}
