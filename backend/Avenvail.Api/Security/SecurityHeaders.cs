namespace Avenvail.Api.Security;

/// <summary>
/// Baseline headers for every response; routes that set their own CSP (raw bytes, share pages) keep it.
/// The dashboard's script, style and connect rules come from a CSP meta tag that the frontend build writes with inline script hashes.
/// </summary>
public sealed class SecurityHeaders(RequestDelegate next)
{
    public const string DefaultCsp = "frame-ancestors 'none'; base-uri 'self'; object-src 'none'; form-action 'self'";

    public const string PermissionsPolicy = "accelerometer=(), browsing-topics=(), camera=(), display-capture=(), geolocation=(), gyroscope=(), hid=(), magnetometer=(), microphone=(), midi=(), payment=(), serial=(), usb=()";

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
            headers.TryAdd("Cross-Origin-Opener-Policy", "same-origin");
            headers.TryAdd("Permissions-Policy", PermissionsPolicy);
            return Task.CompletedTask;
        });
        return next(context);
    }
}
