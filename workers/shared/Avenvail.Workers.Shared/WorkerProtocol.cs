using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Avenvail.Workers.Shared;

public static class WorkerProtocol
{
    /// <summary>Protect versioned endpoints and return the worker error envelope for expected failures.</summary>
    public static void UseWorkerProtocol(this IApplicationBuilder app, string? secret, string tokenSetting, int retryAfterSeconds = 10)
    {
        var token = secret is null ? null : Encoding.UTF8.GetBytes(secret);
        app.Use(async (context, next) =>
        {
            try
            {
                if (token is not null && context.Request.Path.StartsWithSegments("/v1"))
                {
                    var header = context.Request.Headers.Authorization.ToString();
                    var given = Encoding.UTF8.GetBytes(header.StartsWith("Bearer ", StringComparison.Ordinal) ? header[7..] : "");
                    if (!CryptographicOperations.FixedTimeEquals(given, token))
                    {
                        throw new WorkerException(401, "unauthorized", $"The token doesn't match this worker's {tokenSetting}.");
                    }
                }
                await next(context);
            }
            catch (WorkerException e) when (!context.Response.HasStarted)
            {
                if (e.Retryable)
                {
                    context.Response.Headers.RetryAfter = retryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
                }
                context.Response.StatusCode = e.Status;
                await context.Response.WriteAsJsonAsync(new ErrorBody(e.Detail), context.RequestAborted);
            }
        });
    }
}
