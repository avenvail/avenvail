using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Data;

namespace Avenvail.Api.Assistant;

/// <summary>
/// The administrator's switch for the MCP server. It is off until an administrator turns it on, and a missing row means
/// nobody has chosen yet, so an upgrade never changes what an administrator chose.
/// </summary>
public sealed class AssistantSettings(AvenvailDbContext db)
{
    internal const string Key = "assistants.mcp";
    private const string On = "on";
    private const string Off = "off";

    public async Task<bool> IsEnabledAsync(CancellationToken ct) =>
        await db.InstanceSettings.AsNoTracking().Where(s => s.Key == Key).Select(s => s.Value).SingleOrDefaultAsync(ct) == On;

    /// <summary>Null when an administrator has never turned it on or off.</summary>
    public async Task<bool?> ChoiceAsync(CancellationToken ct) =>
        await db.InstanceSettings.AsNoTracking().Where(s => s.Key == Key).Select(s => s.Value).SingleOrDefaultAsync(ct) switch
        {
            On => true,
            Off => false,
            _ => null,
        };

    public Task SetAsync(bool enabled, CancellationToken ct) => db.SetInstanceSettingAsync(Key, enabled ? On : Off, ct);
}
