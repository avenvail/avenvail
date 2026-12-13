using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Avenvail.Workers.Shared;
using Microsoft.Extensions.Logging.Abstractions;

namespace Avenvail.Transcribe.Worker;

/// <summary>
/// <c>models list | download | cancel | remove | refresh</c>, run inside the worker's container. While the worker runs,
/// every command goes through its API, so removals get the same in-use checks and downloads show in Avenvail. With no
/// worker running, the command takes the models volume's lock and does the work itself.
/// </summary>
public static class ModelsCli
{
    private const string Usage = """
        Usage: models <command>

          list               Show the catalog's models and which are installed
          download <model>   Download a model and check its SHA-256 before installing it
          cancel <model>     Cancel a download
          remove <model>     Delete an installed model (refused while a transcription uses it)
          refresh            Check models copied into the models volume by hand

        Models: {0}
        """;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static async Task<int> RunAsync(string[] args, IConfiguration config, TextWriter output, TextWriter error, HttpMessageHandler? apiHandler = null, ModelDownloadClient? downloads = null, Catalog? catalog = null)
    {
        catalog ??= Catalog.Load();
        if (args is not (["list"] or ["refresh"] or ["download" or "cancel" or "remove", _]))
        {
            await error.WriteLineAsync(string.Format(CultureInfo.InvariantCulture, Usage, string.Join(", ", catalog.Models.Select(m => m.Id))));
            return args is [] or ["help"] or ["--help"] or ["-h"] ? 0 : 2;
        }
        WorkerSettings settings;
        try
        {
            settings = WorkerSettings.From(config, requireToken: false);
        }
        catch (InvalidOperationException e)
        {
            await error.WriteLineAsync(e.Message);
            return 2;
        }
        var port = config["ASPNETCORE_HTTP_PORTS"]?.Split(';')[0] ?? "8080";
        using var http = new HttpClient(apiHandler ?? new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(2) }) { BaseAddress = new Uri($"http://127.0.0.1:{port}"), Timeout = TimeSpan.FromMinutes(10) };
        if (settings.Token is not null)
        {
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", settings.Token);
        }
        try
        {
            if (await WorkerRunningAsync(http))
            {
                return await ThroughWorkerAsync(args, http, output, error);
            }
            using var held = ModelsLock.TryAcquire(settings.ModelsDirectory);
            if (held is null)
            {
                await error.WriteLineAsync($"Another container is using {settings.ModelsDirectory}. Run this command in the worker that uses it: docker compose exec avenvail-transcribe models {string.Join(' ', args)}");
                return 1;
            }
            using var client = downloads ?? ModelDownloadClient.CreateDefault();
            using var store = new ModelStore(settings.ModelsDirectory, catalog, client, NullLogger.Instance);
            return await DirectlyAsync(args, store, output, error);
        }
        catch (WorkerException e)
        {
            await error.WriteLineAsync(e.Message);
            return 1;
        }
    }

    private static async Task<bool> WorkerRunningAsync(HttpClient http)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            return (await http.GetAsync(new Uri("/health", UriKind.Relative), timeout.Token)).IsSuccessStatusCode;
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
        {
            return false;
        }
    }

    private static async Task<int> ThroughWorkerAsync(string[] args, HttpClient http, TextWriter output, TextWriter error)
    {
        switch (args)
        {
            case ["list"]:
                Print(await GetAsync<ModelList>(http, HttpMethod.Get, "/v1/models"), output);
                return 0;
            case ["refresh"]:
                Print(await GetAsync<ModelList>(http, HttpMethod.Post, "/v1/models/refresh"), output);
                return 0;
            case ["cancel", var id]:
                await SendAsync(http, HttpMethod.Delete, $"/v1/models/{Uri.EscapeDataString(id)}/download");
                await output.WriteLineAsync($"Cancelled the download of {id}.");
                return 0;
            case ["remove", var id]:
                await SendAsync(http, HttpMethod.Delete, $"/v1/models/{Uri.EscapeDataString(id)}");
                await output.WriteLineAsync($"Removed {id}.");
                return 0;
            case ["download", var id]:
                await SendAsync(http, HttpMethod.Post, $"/v1/models/{Uri.EscapeDataString(id)}/download");
                await output.WriteLineAsync($"Downloading {id}. Stopping this command doesn't stop the download; run `models cancel {id}` for that.");
                var lastPercent = -1;
                while (true)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1));
                    var entry = (await GetAsync<ModelList>(http, HttpMethod.Get, "/v1/models")).Models.Single(m => m.Id == id);
                    switch (entry.Status)
                    {
                        case ModelStatuses.Downloading:
                            var percent = (int)((entry.Progress ?? 0) * 100);
                            if (percent / 10 != lastPercent / 10)
                            {
                                await output.WriteLineAsync($"{percent,3}%  {Mib(entry.DownloadedBytes ?? 0)} of {Mib(entry.Size)}");
                                lastPercent = percent;
                            }
                            break;
                        case ModelStatuses.Installed:
                            await output.WriteLineAsync($"Installed {id}.");
                            return 0;
                        case ModelStatuses.Verifying:
                            break;
                        default:
                            await error.WriteLineAsync(entry.Error?.Message ?? $"The download of {id} stopped.");
                            return 1;
                    }
                }
            default:
                return 2;
        }
    }

    private static async Task<int> DirectlyAsync(string[] args, ModelStore store, TextWriter output, TextWriter error)
    {
        await output.WriteLineAsync("No worker is running; working on the models volume directly.");
        await store.RefreshAsync(CancellationToken.None);
        switch (args)
        {
            case ["list"] or ["refresh"]:
                Print(ModelListing.Build(store, null, null), output);
                return 0;
            case ["cancel", _]:
                await error.WriteLineAsync("Nothing is downloading: downloads run in the worker, and it isn't running.");
                return 1;
            case ["remove", var id]:
                store.Remove(id);
                await output.WriteLineAsync($"Removed {id}.");
                return 0;
            case ["download", var id]:
                var model = store.Catalog.Find(id) ?? throw new WorkerException(404, "model_unknown", $"There's no model called '{id}' in this worker's catalog.");
                store.StartDownload(id);
                await output.WriteLineAsync($"Downloading {id} ({Mib(model.Size)}). Press Ctrl+C to cancel.");
                ConsoleCancelEventHandler cancel = (_, e) =>
                {
                    e.Cancel = true;
                    store.CancelDownload(id);
                };
                Console.CancelKeyPress += cancel;
                try
                {
                    var running = store.CurrentDownload ?? Task.CompletedTask;
                    var lastPercent = -1;
                    while (!running.IsCompleted)
                    {
                        await Task.WhenAny(running, Task.Delay(TimeSpan.FromSeconds(1)));
                        if (store.StatusOf(model) is { Status: ModelStatuses.Downloading, Progress: { } progress } && (int)(progress * 100) / 10 != lastPercent / 10)
                        {
                            lastPercent = (int)(progress * 100);
                            await output.WriteLineAsync($"{lastPercent,3}%");
                        }
                    }
                }
                finally
                {
                    Console.CancelKeyPress -= cancel;
                }
                var (status, _, _, failure) = store.StatusOf(model);
                if (status == ModelStatuses.Installed)
                {
                    await output.WriteLineAsync($"Installed {id}.");
                    return 0;
                }
                await error.WriteLineAsync(failure?.Message ?? $"The download of {id} was cancelled.");
                return 1;
            default:
                return 2;
        }
    }

    internal static void Print(ModelList list, TextWriter output)
    {
        output.WriteLine($"{"MODEL",-16}{"LABEL",-18}{"SIZE",10}  STATUS");
        foreach (var m in list.Models)
        {
            var status = m.Status switch
            {
                ModelStatuses.Downloading => $"downloading {(m.Progress ?? 0) * 100:0}%",
                ModelStatuses.Invalid => $"invalid: {m.Error?.Message}",
                ModelStatuses.Available when m.Error is { } e => $"not installed (last download failed: {e.Message})",
                ModelStatuses.Available => "not installed",
                var s => s + (m.Loaded ? ", loaded" : "") + (m.Recommended ? ", recommended" : ""),
            };
            output.WriteLine($"{m.Id,-16}{m.Label,-18}{Mib(m.Size),10}  {status}");
        }
        foreach (var file in list.UnknownFiles)
        {
            output.WriteLine($"{file.Name}: not in the catalog, never loaded ({Mib(file.Size)})");
        }
        if (list.FreeBytes is { } free)
        {
            output.WriteLine($"{Mib(free)} free on the models volume");
        }
    }

    private static async Task<T> GetAsync<T>(HttpClient http, HttpMethod method, string path)
    {
        using var response = await SendAsync(http, method, path, keep: true);
        return (await response.Content.ReadFromJsonAsync<T>(Json))!;
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient http, HttpMethod method, string path, bool keep = false)
    {
        var response = await http.SendAsync(new HttpRequestMessage(method, new Uri(path, UriKind.Relative)));
        if (!response.IsSuccessStatusCode)
        {
            ErrorBody? body = null;
            try
            {
                body = await response.Content.ReadFromJsonAsync<ErrorBody>(Json);
            }
            catch (JsonException)
            {
            }
            response.Dispose();
            throw new WorkerException((int)response.StatusCode, body?.Error.Code ?? "failed", body?.Error.Message ?? $"The worker answered {(int)response.StatusCode}.");
        }
        if (!keep)
        {
            response.Dispose();
        }
        return response;
    }

    private static string Mib(long bytes) => $"{bytes / (1024.0 * 1024):N0} MiB";
}
