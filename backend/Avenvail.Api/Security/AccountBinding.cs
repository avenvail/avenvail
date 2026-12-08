using Avenvail.Api.Auth;
using Avenvail.Api.Common;

namespace Avenvail.Api.Security;

/// <summary>
/// The dashboard names the account it loaded in <see cref="HeaderName"/>. When the browser's session now belongs to
/// someone else (a sign-in proxy switched it, or another tab signed in as another user), the request is refused so
/// nothing is read or written as the other account behind a page that still shows the first.
/// </summary>
public sealed class AccountBinding(RequestDelegate next)
{
    public const string HeaderName = "X-Avenvail-User";
    public const string ChangedCode = "account_changed";

    public async Task InvokeAsync(HttpContext ctx)
    {
        if (Expected(ctx.Request) is { Length: > 0 } expected &&
            AuthPolicies.IsSession(ctx.User) &&
            (!Guid.TryParse(expected, out var expectedId) || Audit.ActorId(ctx.User) != expectedId))
        {
            await WriteChangedAsync(ctx);
            return;
        }
        await next(ctx);
    }

    // EventSource can't send headers, so the live stream names the account in its query.
    private static string Expected(HttpRequest request) =>
        request.Headers[HeaderName].ToString() is { Length: > 0 } header ? header
        : request.Path.Equals("/api/v1/events", StringComparison.OrdinalIgnoreCase) ? request.Query["account"].ToString()
        : "";

    public static Task WriteChangedAsync(HttpContext ctx) =>
        ApiProblems.Write(ctx, StatusCodes.Status409Conflict, ChangedCode,
            "This browser is now signed in to another account. Reload the page before you continue.");
}
