using System.Globalization;

namespace Avenvail.Media.Worker;

public static class EncodeEndpoints
{
    public static void Map(WebApplication app, WorkerSettings settings)
    {
        app.MapPost("/v1/jobs", SubmitAsync);

        app.MapGet("/v1/jobs", (HttpContext context, EncodeJobs jobs) =>
        {
            var key = context.Request.Query["key"].ToString();
            if (key.Length == 0)
            {
                throw new WorkerException(400, "request_invalid", "Find a job by its Idempotency-Key: /v1/jobs?key=...");
            }
            return Results.Json((jobs.FindByKey(key) ?? throw JobNotFound()).Status());
        });

        app.MapGet("/v1/jobs/{id}", (string id, EncodeJobs jobs) => Results.Json((jobs.Find(id) ?? throw JobNotFound()).Status()));

        app.MapGet("/v1/jobs/{id}/result", (string id, HttpContext context, EncodeJobs jobs) =>
        {
            var job = jobs.Find(id) ?? throw JobNotFound();
            var result = job.Result ?? throw new WorkerException(409, "no_result", job.Status() switch
            {
                { Skipped: true } => "The job was skipped, so there's no result: keep the input.",
                { State: JobStates.Failed } => "The job failed; its status says why.",
                { State: JobStates.Cancelled } => "The job was cancelled.",
                _ => "The job hasn't finished. Ask for its status until it has.",
            });
            FileStream stream;
            try
            {
                stream = new FileStream(job.Output, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1, FileOptions.Asynchronous | FileOptions.SequentialScan);
            }
            catch (FileNotFoundException)
            {
                throw JobNotFound();
            }
            context.Response.RegisterForDispose(job.Download());
            var headers = context.Response.Headers;
            if (result.Width is { } width && result.Height is { } height)
            {
                headers["Avenvail-Width"] = width.ToString(CultureInfo.InvariantCulture);
                headers["Avenvail-Height"] = height.ToString(CultureInfo.InvariantCulture);
            }
            if (result.DurationMs is { } duration)
            {
                headers["Avenvail-Duration-Ms"] = duration.ToString(CultureInfo.InvariantCulture);
            }
            return Results.Stream(stream, result.ContentType, enableRangeProcessing: true);
        });

        app.MapDelete("/v1/jobs/{id}", (string id, EncodeJobs jobs) => jobs.Delete(id) switch
        {
            (EncodeDeletion.Forgotten, _) => Results.NoContent(),
            (EncodeDeletion.Cancelling, { } job) => Results.Json(job.Status(), statusCode: 202),
            _ => throw JobNotFound(),
        });
    }

    private static WorkerException JobNotFound() =>
        new(404, "job_not_found", "There's no such job. It may have expired, or the worker restarted since it started.");

    /// <summary>
    /// Takes the file to encode as the request body and the recipe in a header. Everything that can be refused is refused
    /// before the body is read: a known idempotency key, the recipe, room among the jobs, the input limit, and scratch room
    /// for the input and the largest result the job may make.
    /// </summary>
    private static async Task<IResult> SubmitAsync(HttpContext context, EncodeJobs jobs, ScratchDisk disk, EncodeBudget budget, ScratchSpace space, WorkerSettings settings)
    {
        var key = IdempotencyKey(context.Request);
        var recipe = Recipe.Parse(context.Request.Headers[Recipe.HeaderName].ToString());
        if (jobs.FindByKey(key) is { } existing)
        {
            return existing.CanonicalRecipe == recipe.Canonical() ? Results.Json(existing.Status()) : throw EncodeJobs.IdempotencyConflict();
        }
        using var receiving = jobs.BeginReceiving();
        var length = context.Request.ContentLength ?? throw new WorkerException(411, "length_required", "Send the file's size as Content-Length.");
        if (length <= 0)
        {
            throw new WorkerException(400, "request_invalid", "Send the file as the request body.");
        }
        if (length > settings.MaxInputBytes)
        {
            throw new WorkerException(413, "input_too_large", $"The file is larger than this worker's limit of {Mib(settings.MaxInputBytes)} MiB.");
        }
        var maxOutput = Math.Min(Math.Min(recipe.MaxOutputBytes, settings.MaxEncodeOutputBytes), settings.EncodeScratchBytes - length);
        if (maxOutput <= 0)
        {
            throw new WorkerException(413, "input_too_large", $"The file leaves no room for a result in this worker's encode scratch space of {Mib(settings.EncodeScratchBytes)} MiB. Raise MEDIA_ENCODE_SCRATCH_BYTES.");
        }
        var room = recipe.IsAnimatedWebp ? Math.Min(Recipe.MaxAnimatedWebpBytes, settings.EncodeScratchBytes - length) : maxOutput;
        var reservation = disk.Reserve(budget.Budget, length + room,
            $"The file and its result need more than this worker's encode scratch space of {Mib(settings.EncodeScratchBytes)} MiB. Raise MEDIA_ENCODE_SCRATCH_BYTES.");
        var id = Guid.NewGuid().ToString("N");
        var input = space.FileFor(id, ".in");
        var output = space.FileFor(id, ".out");
        var handedOver = false;
        try
        {
            await BodyReceiver.ReceiveAsync(context.Request.Body, input, length, context.RequestAborted);
            var (job, created, status) = jobs.Add(key, recipe, input, output, length, maxOutput, reservation, room, receiving);
            if (!created)
            {
                return Results.Json(status);
            }
            handedOver = true;
            context.Response.Headers.Location = $"/v1/jobs/{job.Id}";
            return Results.Json(status, statusCode: 202);
        }
        finally
        {
            if (!handedOver)
            {
                ScratchSpace.Delete(input);
                reservation.Dispose();
            }
        }
    }

    internal static string IdempotencyKey(HttpRequest request)
    {
        var key = request.Headers["Idempotency-Key"].ToString();
        return key.Length is 0 or > 200 || key.Any(c => c is < '!' or > '~')
            ? throw new WorkerException(400, "request_invalid", "Send an Idempotency-Key header of up to 200 printable characters, the same for every retry of one job.")
            : key;
    }

    private static string Mib(long bytes) => (bytes / (1024.0 * 1024)).ToString("N0", CultureInfo.InvariantCulture);
}
