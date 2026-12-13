using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Connections;
using Avenvail.Api.Data;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Api.Transcription;

/// <summary>The Transcription entry's options on the Processing settings page, beyond on/off, size limit and connection.</summary>
/// <param name="Language">BCP 47, or null to detect.</param>
/// <param name="MaxDurationSeconds">The longest recording transcribed automatically.</param>
/// <param name="AllowMembers">Whether members may transcribe with the instance connection. Null follows the connection: on when it's local, off when it's hosted.</param>
public sealed record TranscriptionOptions(
    string? Language = null,
    bool Translate = false,
    bool Audio = true,
    bool Video = true,
    double MaxDurationSeconds = TranscriptionOptions.DefaultMaxDurationSeconds,
    bool? AllowMembers = null)
{
    public const double DefaultMaxDurationSeconds = 3600;
    public const double MaxAllowedDurationSeconds = 24 * 3600;

    public static TranscriptionOptions Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new();
        }
        try
        {
            return JsonSerializer.Deserialize<TranscriptionOptions>(json, WorkflowJson.Options) ?? new();
        }
        catch (JsonException)
        {
            return new();
        }
    }

    public string Serialize() => JsonSerializer.Serialize(this, WorkflowJson.Options);
}

/// <summary>The instance's transcription connection, as an administrator chose it on the Processing settings page.</summary>
/// <param name="Model">The model the connection transcribes with, for labels such as "Instance default · small".</param>
/// <param name="Local">Whether the connection sends recordings no further than the local network.</param>
/// <param name="AutomaticConfirmed">An administrator confirmed automatic use of a hosted destination. Always true when local.</param>
/// <param name="MembersAllowed">Whether members may transcribe with it, after the hosted opt-in.</param>
/// <param name="BulkConfirmed">An administrator confirmed retranscribing many files at once with a hosted destination. Always true when local.</param>
public sealed record InstanceTranscription(
    Connection Connection,
    TranscriptionOptions Options,
    EffectiveDestination? Destination,
    string? Model,
    bool Local,
    bool Worker,
    bool CanTranslate,
    bool AutomaticConfirmed,
    bool MembersAllowed,
    bool BulkConfirmed);

public sealed class TranscriptionProcessing(AvenvailDbContext db, HostedAuthorizations hosted)
{
    public const string WorkerTypeId = "avenvail.transcription.worker";

    public async Task<(Guid? ConnectionId, TranscriptionOptions Options)> SettingsAsync(CancellationToken ct)
    {
        var setting = await db.ProcessorSettings.AsNoTracking().SingleOrDefaultAsync(s => s.Processor == TranscriptionProcessor.ProcessorId, ct);
        return (setting?.ConnectionId, TranscriptionOptions.Parse(setting?.Options));
    }

    /// <summary>The chosen connection with what it may be used for, or null when none is chosen or it can't transcribe for the instance.</summary>
    public async Task<InstanceTranscription?> InstanceAsync(CancellationToken ct)
    {
        var (connectionId, options) = await SettingsAsync(ct);
        if (connectionId is not { } id)
        {
            return null;
        }
        var connection = await db.Set<Connection>().AsNoTracking()
            .SingleOrDefaultAsync(c => c.Id == id && db.Users.Any(u => u.Id == c.OwnerId && u.Role == UserRole.Admin && u.DisabledAt == null), ct);
        return connection is null ? null : await DescribeAsync(connection, options, ct);
    }

    public async Task<InstanceTranscription> DescribeAsync(Connection connection, TranscriptionOptions options, CancellationToken ct)
    {
        var destination = hosted.DestinationOf(connection);
        var local = destination is { Hosted: false };
        var features = ConnectionService.FeaturesOf(connection);
        var canTranslate = features.TryGetValue(SpeechTranscription.CapabilityKey, out var offered) && offered.Contains(SpeechTranscription.Translate);
        var automatic = local || await ConfirmedByAdminAsync(connection, destination, HostedUses.Automatic, ct);
        var members = options.AllowMembers ?? local;
        if (members && !local)
        {
            members = await ConfirmedByAdminAsync(connection, destination, HostedUses.MemberAccess, ct);
        }
        var bulk = local || await ConfirmedByAdminAsync(connection, destination, HostedUses.Bulk, ct);
        return new InstanceTranscription(connection, options, destination, ModelOf(connection), local, connection.TypeId == WorkerTypeId, canTranslate, automatic, members, bulk);
    }

    /// <summary>
    /// Whether a request may use the instance connection, the one rule the picker, requests and the checks before sending share:
    /// processing (automatic and bulk) always, a person's own request or their workflow's when they're an admin or members may use it.
    /// </summary>
    public static bool MayUse(InstanceTranscription instance, TranscriptionOrigin origin, bool admin) =>
        origin is TranscriptionOrigin.Automatic or TranscriptionOrigin.Bulk
        || (origin is TranscriptionOrigin.Manual or TranscriptionOrigin.Workflow && (admin || instance.MembersAllowed));

    public Task<bool> IsActiveAdminAsync(Guid? userId, CancellationToken ct) =>
        userId is { } id ? db.Users.AnyAsync(u => u.Id == id && u.Role == UserRole.Admin && u.DisabledAt == null, ct) : Task.FromResult(false);

    /// <summary>
    /// Whether sending to the connection's destination was confirmed for this use: by its owner, or for the instance connection
    /// by any active admin, as the processing settings show it. A local destination needs no confirmation.
    /// </summary>
    public async Task<bool> UseConfirmedAsync(Connection connection, string use, CancellationToken ct)
    {
        var destination = hosted.DestinationOf(connection);
        if (destination is null)
        {
            return false;
        }
        if (!destination.Hosted || await hosted.IsAuthorizedAsync(connection.OwnerId, connection, use, ct))
        {
            return true;
        }
        var (instanceId, _) = await SettingsAsync(ct);
        return instanceId == connection.Id && await ConfirmedByAdminAsync(connection, destination, use, ct);
    }

    private async Task<bool> ConfirmedByAdminAsync(Connection connection, EffectiveDestination? destination, string use, CancellationToken ct) =>
        destination is not null && await db.Set<HostedAuthorization>().AnyAsync(a => a.ConnectionId == connection.Id && a.Use == use && a.Destination == destination.Origin
            && db.Users.Any(u => u.Id == a.UserId && u.Role == UserRole.Admin && u.DisabledAt == null), ct);

    /// <summary>The model a transcription connection names in its settings, or null.</summary>
    public static string? ModelOf(Connection connection)
    {
        try
        {
            using var doc = JsonDocument.Parse(connection.Settings);
            foreach (var key in new[] { "transcriptionModel", "model" })
            {
                if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty(key, out var value)
                    && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } model)
                {
                    return model.Trim();
                }
            }
        }
        catch (JsonException)
        {
        }
        return null;
    }
}
