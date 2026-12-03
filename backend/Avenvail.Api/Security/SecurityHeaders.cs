namespace Avenvail.Api.Security;

/// <summary>Baseline headers for every response; routes that set their own CSP (raw bytes, share pages) keep it.</summary>
public sealed class SecurityHeaders(RequestDelegate next)
{
    public const string DefaultCsp = "frame-ancestors 'none'; base-uri 'self'; object-src 'none'";

    public Task InvokeAsync(HttpContext context)
    {
        context.Response.OnStarting(() =>
        {
            var headers = context.Response.Headers;
            if (!headers.ContainsKey("Content-Security-Policy"))
            {
                headers.ContentSecurityPolicy = DefaultCsp;
                headers.XFrameOptions = "DENY";
            }
            headers.TryAdd("X-Content-Type-Options", "nosniff");
            headers.TryAdd("Referrer-Policy", "strict-origin-when-cross-origin");
            return Task.CompletedTask;
        });
        return next(context);
    }
}
