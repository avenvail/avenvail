using System.Security.Claims;
using System.Text.Json;
using Avenvail.Api.Data;

namespace Avenvail.Api.Auth;

public static class Audit
{
    /// <param name="actorId">Null when the change came from the admin command line.</param>
    public static void Add(AvenvailDbContext db, Guid? actorId, string action, Guid? targetId, object? details = null) =>
        db.AuditEvents.Add(new AuditEvent
        {
            ActorId = actorId,
            Action = action,
            TargetId = targetId,
            Details = details is null ? null : JsonSerializer.Serialize(details),
        });

    public static Guid ActorId(ClaimsPrincipal user) => Guid.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);
}
