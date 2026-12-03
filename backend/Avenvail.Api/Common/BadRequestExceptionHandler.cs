using Microsoft.AspNetCore.Diagnostics;

namespace Avenvail.Api.Common;

public sealed class BadRequestExceptionHandler : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        if (exception is not BadHttpRequestException bad || httpContext.Response.HasStarted)
        {
            return false;
        }
        await ApiProblems.Write(httpContext, bad.StatusCode, "bad_request", "The request could not be read.");
        return true;
    }
}
