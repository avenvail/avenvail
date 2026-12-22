using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Avenvail.Api.Configuration;
using Avenvail.Api.Data;
using Avenvail.Api.Instance;

namespace Avenvail.Api.Updates;

/// <summary>The version this instance runs. Tests replace it.</summary>
public sealed record RunningVersion(string Value);

/// <summary>
/// Remembers the latest stable release and whether to tell administrators about it. Checks are on by default, but the first
/// one waits until an administrator has answered the notice about them, so nothing is sent before someone could turn them off.
/// </summary>
public sealed class UpdateChecker(AvenvailDbContext db, ReleaseFeed feed, RunningVersion running, IOptions<AvenvailOptions> options, ILogger<UpdateChecker> logger)
{
    private const string EnabledKey = "updates.check";
    private const string LatestKey = "updates.latest";
    private const string DismissedKey = "updates.dismissed";
    private const string On = "on";
    private const string Off = "off";

    /// <param name="Version">The latest stable release.</param>
    /// <param name="ReleaseUrl">Its release notes.</param>
    /// <param name="Dismissed">An administrator hid the sidebar notice for this release.</param>
    public sealed record AvailableUpdate(string Version, string ReleaseUrl, bool Dismissed);

    /// <param name="Enabled">Whether this instance checks for updates.</param>
    /// <param name="CanChange">False when the configuration turned checks off, or this build isn't a release.</param>
    /// <param name="NoticePending">No administrator has answered the notice about this check yet. Until one does, nothing is sent.</param>
    /// <param name="CheckedAt">The last check that got an answer.</param>
    /// <param name="Available">Null when this is the latest release, checks are off or none has succeeded yet.</param>
    public sealed record UpdateStatus(bool Enabled, bool CanChange, bool NoticePending, DateTime? CheckedAt, AvailableUpdate? Available);

    private readonly ReleaseVersion? _current = ReleaseVersion.Parse(running.Value) is { IsRelease: true } version ? version : null;

    private bool Allowed => options.Value.Updates.Check && _current is not null;

    public async Task<UpdateStatus> StatusAsync(CancellationToken ct)
    {
        if (!Allowed)
        {
            return new UpdateStatus(false, false, false, null, null);
        }
        string[] keys = [EnabledKey, LatestKey, DismissedKey];
        var rows = await db.InstanceSettings.AsNoTracking().Where(s => keys.Contains(s.Key)).ToDictionaryAsync(s => s.Key, ct);
        var choice = rows.GetValueOrDefault(EnabledKey)?.Value;
        if (choice == Off)
        {
            return new UpdateStatus(false, true, false, null, null);
        }
        var stored = rows.GetValueOrDefault(LatestKey);
        var available = ReleaseVersion.Parse(stored?.Value) is { } latest && _current!.IsOlderThan(latest)
            ? new AvailableUpdate(latest.ToString(), $"https://github.com/avenvail/avenvail/releases/tag/v{latest}", rows.GetValueOrDefault(DismissedKey)?.Value == latest.ToString())
            : null;
        return new UpdateStatus(true, true, choice is null, stored?.UpdatedAt, available);
    }

    /// <summary>Checks now, if checks are on and the notice was answered. An unreachable GitHub isn't an error: the last answer stays until the next check.</summary>
    public async Task CheckAsync(CancellationToken ct)
    {
        if (await StatusAsync(ct) is not { Enabled: true, NoticePending: false })
        {
            return;
        }
        ReleaseVersion? latest;
        try
        {
            latest = await feed.LatestAsync(ct);
        }
        catch (Exception e) when (!ct.IsCancellationRequested && e is HttpRequestException or OperationCanceledException or JsonException)
        {
            logger.LogInformation("Couldn't check for a new release: {Reason}", e.Message);
            return;
        }
        if (latest is not null)
        {
            await db.SetInstanceSettingAsync(LatestKey, latest.ToString(), ct);
        }
    }

    /// <summary>Turns checks on or off, which also answers the notice.</summary>
    public Task SetEnabledAsync(bool enabled, CancellationToken ct) => db.SetInstanceSettingAsync(EnabledKey, enabled ? On : Off, ct);

    /// <summary>Hides the notice for one release. A later release shows it again.</summary>
    public Task DismissAsync(ReleaseVersion version, CancellationToken ct) => db.SetInstanceSettingAsync(DismissedKey, version.ToString(), ct);
}
