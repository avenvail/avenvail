using Microsoft.Extensions.Options;
using Avenvail.Api.Common;
using Avenvail.Api.Configuration;

namespace Avenvail.Api.Security;

/// <summary>
/// CSRF control for the same-origin SPA (see docs/adr/0003): every unsafe /api request that does
/// not carry a Bearer credential must come from the configured origin and carry a custom header
/// that a cross-site form cannot set. Bearer requests carry no ambient credentials, and neither do
/// workflow webhooks, whose only credential is the secret in their URL.
/// </summary>
public sealed class CsrfOriginCheck(RequestDelegate next, IOptions<AvenvailOptions> options)
{
    public const string HeaderName = "X-Avenvail-Request";

    private readonly string _origin = options.Value.BaseOrigin;

    public async Task InvokeAsync(HttpContext ctx)
    {
        var request = ctx.Request;
        if (!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method) && !HttpMethods.IsOptions(request.Method) &&
            request.Path.StartsWithSegments("/api") &&
            !request.Path.StartsWithSegments(Workflows.WebhookEndpoints.Path) &&
            !request.Headers.Authorization.ToString().StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            if (!OriginMatches(request) || request.Headers[HeaderName] != "1")
            {
                await ApiProblems.Write(ctx, StatusCodes.Status403Forbidden, "csrf_rejected",
                    "Cross-site request rejected. Browser requests must come from the configured base URL.");
                return;
            }
        }
        await next(ctx);
    }

    private bool OriginMatches(HttpRequest request)
    {
        var origin = request.Headers.Origin.ToString();
        if (origin.Length == 0 && Uri.TryCreate(request.Headers.Referer.ToString(), UriKind.Absolute, out var referer))
        {
            origin = referer.GetLeftPart(UriPartial.Authority);
        }
        return string.Equals(origin, _origin, StringComparison.OrdinalIgnoreCase);
    }
}
