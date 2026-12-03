using System.Diagnostics;
using Microsoft.AspNetCore.Mvc;

namespace Avenvail.Api.Common;

/// <summary>
/// Problem Details with a stable machine-readable <c>code</c>, optional <c>args</c> and an English <c>detail</c>.
/// The dashboard translates <c>code</c> with <c>args</c>; ShareX shows <c>detail</c> via <c>ErrorMessage: {json:detail}</c>.
/// </summary>
public static class ApiProblems
{
    public static IResult Result(int status, string code, string detail, object? args = null)
    {
        var extensions = new Dictionary<string, object?> { ["code"] = code };
        if (args is not null)
        {
            extensions["args"] = args;
        }
        return Results.Problem(statusCode: status, detail: detail, extensions: extensions);
    }

    public static Task Write(HttpContext ctx, int status, string code, string detail)
    {
        ctx.Response.StatusCode = status;
        var problem = new ProblemDetails
        {
            Status = status,
            Detail = detail,
            Extensions =
            {
                ["code"] = code,
                ["traceId"] = Activity.Current?.Id ?? ctx.TraceIdentifier,
            },
        };
        return ctx.Response.WriteAsJsonAsync(problem, options: null, contentType: "application/problem+json");
    }

    public static IResult NotFound() => Result(StatusCodes.Status404NotFound, "not_found", "The requested resource does not exist.");
}
