using System.Globalization;
using System.Reflection;

namespace Avenvail.Transcribe.Worker;

/// <summary>How many recordings are being received at once.</summary>
public sealed record UploadSlots(SemaphoreSlim Semaphore);

public static class Endpoints
{
    public static void Map(WebApplication app, WorkerSettings settings)
    {
        var version = typeof(Protocol).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";

        app.MapGet("/health", () => "ok");

        app.MapGet("/v1/manifest", (ModelStore store, ModelHost host, ISpeechEngine engine) =>
        {
            var installed = store.Installed();
            return new Manifest(Protocol.Id, version, Protocol.Version, Protocol.Engine, engine.Version, settings.Variant, engine.Runtime,
                installed.Count > 0, store.Catalog.Default.Id,
                [.. installed.Select(m => new InstalledModel(m.Id, m.Label, m.Features, m.Translate))],
                host.LoadedModel, Languages.Bcp47,
                new ManifestLimits(settings.MaxUploadBytes, settings.MaxDuration.TotalSeconds, settings.ScratchBytes, settings.Concurrency, settings.MaxUploads,
                    settings.ResultTtl.TotalSeconds, settings.ModelIdleTimeout.TotalSeconds),
                store.FreeBytes);
        });

        app.MapPost("/v1/jobs", SubmitAsync);

        app.MapGet("/v1/jobs/{id}", (string id, Jobs jobs) => Results.Json((jobs.Find(id) ?? throw JobNotFound()).Status()));

        app.MapGet("/v1/jobs/{id}/result", (string id, Jobs jobs) =>
        {
            var (state, outcome) = (jobs.Find(id) ?? throw JobNotFound()).Outcome();
            return outcome is { } result
                ? Results.Json(result)
                : throw new TranscribeException(409, "job_not_finished", state switch
                {
                    JobStates.Failed => "The job failed; its status says why.",
                    JobStates.Cancelled => "The job was cancelled.",
                    _ => "The job hasn't finished. Ask for its status until it has.",
                });
        });

        app.MapDelete("/v1/jobs/{id}", (string id, Jobs jobs) => jobs.Delete(id) switch
        {
            (JobDeletion.Forgotten, _) => Results.NoContent(),
            (JobDeletion.Cancelling, { } job) => Results.Json(job.Status(), statusCode: 202),
            _ => throw JobNotFound(),
        });

        app.MapGet("/v1/models", (ModelStore store, ModelHost host, Jobs jobs) => ModelListing.Build(store, host, jobs));

        app.MapPost("/v1/models/refresh", async (ModelStore store, ModelHost host, Jobs jobs, IHostApplicationLifetime lifetime) =>
        {
            await store.RefreshAsync(lifetime.ApplicationStopping);
            return ModelListing.Build(store, host, jobs);
        });

        app.MapPost("/v1/models/{id}/download", (string id, ModelStore store, ModelHost host, Jobs jobs) =>
        {
            store.StartDownload(id);
            return Results.Json(ModelListing.Build(store, host, jobs).Models.Single(m => m.Id == id), statusCode: 202);
        });

        app.MapDelete("/v1/models/{id}/download", (string id, ModelStore store) =>
            store.CancelDownload(id) ? Results.Accepted() : throw new TranscribeException(404, "not_downloading", $"{id} isn't downloading."));

        app.MapDelete("/v1/models/{id}", async (string id, Jobs jobs) =>
        {
            await jobs.RemoveModelAsync(id);
            return Results.NoContent();
        });
    }

    private static TranscribeException JobNotFound() =>
        new(404, "job_not_found", "There's no such job. It may have expired, or the worker restarted since it started.");

    /// <summary>
    /// Takes a recording as the request body. Everything that can be refused is refused before the body is read; the file
    /// is then probed, and its claimed length checked, before the job is queued.
    /// </summary>
    private static async Task<IResult> SubmitAsync(HttpContext context, Jobs jobs, AudioDecoder decoder, ScratchBudget scratch, ScratchSpace space, UploadSlots uploads, WorkerSettings settings)
    {
        var request = ParseRequest(context.Request);
        if (jobs.FindByKey(request.IdempotencyKey) is { } existing)
        {
            return existing.Request.SameAs(request) ? Results.Json(existing.Status()) : throw Jobs.IdempotencyConflict();
        }
        jobs.CheckAdmission(request);
        var length = context.Request.ContentLength ?? throw new TranscribeException(411, "length_required", "Send the recording's size as Content-Length.");
        if (length <= 0)
        {
            throw new TranscribeException(400, "request_invalid", "Send the recording as the request body.");
        }
        if (length > settings.MaxUploadBytes)
        {
            throw new TranscribeException(413, "input_too_large", $"The recording is larger than this worker's limit of {settings.MaxUploadBytes / (1024.0 * 1024):N0} MiB.");
        }
        var limit = request.MaxDuration is { } max && max < settings.MaxDuration ? max : settings.MaxDuration;
        var decoded = AudioDecoder.MaxDecodedBytes(limit);
        var reservations = new List<IDisposable> { scratch.Reserve(length + decoded, TooLargeForScratch(length, decoded, limit, settings)) };
        var id = Guid.NewGuid().ToString("N");
        var input = space.FileFor(id, ".in");
        var pcm = space.FileFor(id, ".pcm");
        var handedOver = false;
        try
        {
            if (!uploads.Semaphore.Wait(0, context.RequestAborted))
            {
                throw new TranscribeException(429, "busy", "The worker is receiving as many recordings as it takes at once. Try again shortly.", retryable: true);
            }
            Probe probe;
            try
            {
                await ReceiveAsync(context.Request.Body, input, length, context.RequestAborted);
                probe = await decoder.ProbeAsync(input, context.RequestAborted);
            }
            finally
            {
                uploads.Semaphore.Release();
            }
            if (probe.Duration > limit.TotalSeconds)
            {
                throw AudioDecoder.TooLong(limit);
            }
            var (job, created, status) = jobs.Add(request, input, pcm, probe, new Reservations(reservations));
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
                new Reservations(reservations).Dispose();
            }
        }
    }

    private static string TooLargeForScratch(long length, long decoded, TimeSpan limit, WorkerSettings settings) =>
        $"The recording ({Mib(length)} MiB) and room to decode up to the {AudioDecoder.Describe(limit)} limit ({Mib(decoded)} MiB) " +
        $"are more than this worker's scratch space of {Mib(settings.ScratchBytes)} MiB. Raise TRANSCRIBE_SCRATCH_BYTES, or lower the maximum duration.";

    private static string Mib(long bytes) => (bytes / (1024.0 * 1024)).ToString("N0", System.Globalization.CultureInfo.InvariantCulture);

    internal static JobRequest ParseRequest(HttpRequest request)
    {
        var key = request.Headers["Idempotency-Key"].ToString();
        if (key.Length is 0 or > 200 || key.Any(c => c is < '!' or > '~'))
        {
            throw new TranscribeException(400, "request_invalid", "Send an Idempotency-Key header of up to 200 printable characters, the same for every retry of one job.");
        }
        var model = request.Query["model"].ToString();
        if (model.Length == 0)
        {
            throw new TranscribeException(400, "request_invalid", "Name the model, such as model=small.");
        }
        var languageTag = request.Query["language"].ToString();
        var language = Languages.FromRequest(languageTag);
        var translate = request.Query["translate"].ToString().ToLowerInvariant() switch
        {
            "" or "false" or "0" => false,
            "true" or "1" => true,
            _ => throw new TranscribeException(400, "request_invalid", "translate is true or false."),
        };
        TimeSpan? maxDuration = null;
        if (request.Query["maxDuration"].ToString() is { Length: > 0 } max)
        {
            maxDuration = double.TryParse(max, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) && seconds is > 0 and < 1e6
                ? TimeSpan.FromSeconds(seconds)
                : throw new TranscribeException(400, "request_invalid", "maxDuration is a number of seconds.");
        }
        return new JobRequest(model, language, language is null ? null : languageTag, translate, maxDuration, key);
    }

    /// <summary>Writes the body to scratch space, never more than it declared.</summary>
    internal static async Task ReceiveAsync(Stream body, string path, long length, CancellationToken ct)
    {
        await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous);
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await body.ReadAsync(buffer, ct)) > 0)
        {
            total += read;
            if (total > length)
            {
                throw new TranscribeException(413, "input_too_large", "The body is longer than its Content-Length.");
            }
            await file.WriteAsync(buffer.AsMemory(0, read), ct);
        }
        if (total != length)
        {
            throw new TranscribeException(400, "request_invalid", "The body is shorter than its Content-Length.");
        }
    }

    private sealed class Reservations(List<IDisposable> held) : IDisposable
    {
        public void Dispose()
        {
            foreach (var reservation in held)
            {
                reservation.Dispose();
            }
        }
    }
}

public static class ModelListing
{
    public static ModelList Build(ModelStore store, ModelHost? host, Jobs? jobs) =>
        new([.. store.Catalog.Models.Select(m =>
        {
            var (status, progress, bytes, error) = store.StatusOf(m);
            return new ModelEntry(m.Id, m.Label, m.Description, m.FileName, m.Size, m.Quantization, m.Translate, m.Recommended, m.PeakMemory,
                status, progress, bytes, host?.LoadedModel == m.Id, jobs?.UsesModel(m.Id) == true || host?.IsLeased(m.Id) == true, error);
        })], store.UnknownFiles(), store.FreeBytes);
}
