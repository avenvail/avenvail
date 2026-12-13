using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

namespace Avenvail.Transcribe.Worker;

/// <summary>Sends model downloads. Its handler never follows redirects itself, so each one can be checked first.</summary>
public sealed class ModelDownloadClient(HttpMessageHandler handler) : IDisposable
{
    public HttpClient Http { get; } = new(handler) { Timeout = Timeout.InfiniteTimeSpan };

    public static ModelDownloadClient CreateDefault() => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.None,
        ConnectTimeout = TimeSpan.FromSeconds(30),
    });

    public void Dispose() => Http.Dispose();
}

/// <summary>
/// The models volume: which catalog models are on it and verified, downloads into it, and removals from it.
/// A file is only ever loadable once its size and SHA-256 match the catalog, whether it was downloaded or copied in by
/// hand. Verified files are remembered by size and modification time, so unchanged files aren't hashed again.
/// </summary>
public sealed class ModelStore : IDisposable
{
    public const string PartialFolder = ".partial";
    private const string VerifiedFile = ".verified.json";
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(60);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly Catalog _catalog;
    private readonly ModelDownloadClient _client;
    private readonly ILogger _logger;
    private readonly Lock _gate = new();
    private readonly Lock _writing = new();
    private readonly SemaphoreSlim _refreshing = new(1, 1);
    private readonly Dictionary<string, VerifiedRecord> _verified;
    private readonly HashSet<string> _verifying = [];
    private readonly Dictionary<string, ErrorDetail> _lastErrors = [];
    private Download? _download;
    private Task _startup = Task.CompletedTask;

    public ModelStore(string directory, Catalog catalog, ModelDownloadClient client, ILogger logger)
    {
        Directory = directory;
        _catalog = catalog;
        _client = client;
        _logger = logger;
        System.IO.Directory.CreateDirectory(directory);
        var partial = Path.Combine(directory, PartialFolder);
        if (System.IO.Directory.Exists(partial))
        {
            foreach (var file in System.IO.Directory.EnumerateFiles(partial))
            {
                File.Delete(file);
            }
        }
        _verified = ReadVerified();
    }

    public string Directory { get; }

    public Catalog Catalog => _catalog;

    /// <summary>The download running now, if any, for tests and the CLI to wait on.</summary>
    public Task? CurrentDownload
    {
        get
        {
            lock (_gate)
            {
                return _download?.Task;
            }
        }
    }

    public long? FreeBytes
    {
        get
        {
            try
            {
                return new DriveInfo(Path.GetFullPath(Directory)).AvailableFreeSpace;
            }
            catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException)
            {
                return null;
            }
        }
    }

    /// <summary>The path of a model that can be loaded, or null when it isn't installed and verified.</summary>
    public string? PathOf(string id) =>
        _catalog.Find(id) is { } model && StatusOf(model).Status == ModelStatuses.Installed ? Path.Combine(Directory, model.FileName) : null;

    public bool IsInstalled(string id) => PathOf(id) is not null;

    public IReadOnlyList<CatalogModel> Installed() => [.. _catalog.Models.Where(m => StatusOf(m).Status == ModelStatuses.Installed)];

    public (string Status, double? Progress, long? Bytes, ErrorDetail? Error) StatusOf(CatalogModel model)
    {
        lock (_gate)
        {
            if (_download is { } d && d.Model.Id == model.Id)
            {
                var bytes = Interlocked.Read(ref d.Bytes);
                return (ModelStatuses.Downloading, Math.Round((double)bytes / model.Size, 4), bytes, null);
            }
            if (_verifying.Contains(model.FileName))
            {
                return (ModelStatuses.Verifying, null, null, null);
            }
            var file = new FileInfo(Path.Combine(Directory, model.FileName));
            if (!file.Exists)
            {
                return (ModelStatuses.Available, null, null, _lastErrors.GetValueOrDefault(model.Id));
            }
            if (file.Length != model.Size)
            {
                return (ModelStatuses.Invalid, null, null, new ErrorDetail("size_mismatch",
                    $"{model.FileName} is {file.Length:N0} bytes; the catalog's file is {model.Size:N0} bytes. Replace or remove it.", false));
            }
            if (_verified.TryGetValue(model.FileName, out var record) && record.Matches(file))
            {
                return record.Sha256 == model.Sha256
                    ? (ModelStatuses.Installed, null, null, null)
                    : (ModelStatuses.Invalid, null, null, new ErrorDetail("checksum_mismatch",
                        $"{model.FileName} doesn't match the catalog's SHA-256, so it won't be loaded. Replace or remove it.", false));
            }
            return (ModelStatuses.Verifying, null, null, null);
        }
    }

    /// <summary>Files in the models folder that aren't catalog models. They're listed, never loaded.</summary>
    public IReadOnlyList<UnknownFile> UnknownFiles() =>
        [.. new DirectoryInfo(Directory).EnumerateFiles()
            .Where(f => !f.Name.StartsWith('.') && _catalog.ForFile(f.Name) is null)
            .OrderBy(f => f.Name, StringComparer.Ordinal)
            .Select(f => new UnknownFile(f.Name, f.Length))];

    /// <summary>Hashes catalog files that are new or changed since they were last verified, such as ones copied in by hand.</summary>
    public async Task RefreshAsync(CancellationToken ct)
    {
        await _refreshing.WaitAsync(ct);
        try
        {
            var pending = new List<(CatalogModel Model, FileInfo File)>();
            lock (_gate)
            {
                foreach (var name in _verified.Keys.ToList())
                {
                    if (!File.Exists(Path.Combine(Directory, name)))
                    {
                        _verified.Remove(name);
                    }
                }
                foreach (var model in _catalog.Models)
                {
                    var file = new FileInfo(Path.Combine(Directory, model.FileName));
                    if (_download?.Model.Id != model.Id && file.Exists && file.Length == model.Size
                        && !(_verified.TryGetValue(model.FileName, out var record) && record.Matches(file)))
                    {
                        _verifying.Add(model.FileName);
                        pending.Add((model, file));
                    }
                }
            }
            try
            {
                await VerifyAsync(pending, ct);
            }
            finally
            {
                lock (_gate)
                {
                    foreach (var (model, _) in pending)
                    {
                        _verifying.Remove(model.FileName);
                    }
                }
            }
            WriteVerified();
        }
        finally
        {
            _refreshing.Release();
        }
    }

    private async Task VerifyAsync(List<(CatalogModel Model, FileInfo File)> pending, CancellationToken ct)
    {
        foreach (var (model, file) in pending)
        {
            try
            {
                file.Refresh();
                var before = (file.Length, file.LastWriteTimeUtc.Ticks);
                var sha = await HashAsync(file.FullName, ct);
                file.Refresh();
                lock (_gate)
                {
                    if (!file.Exists || (file.Length, file.LastWriteTimeUtc.Ticks) != before || _download?.Model.Id == model.Id)
                    {
                        _logger.LogInformation("{File} changed while it was verified; it'll be verified again", model.FileName);
                        continue;
                    }
                    _verified[model.FileName] = new VerifiedRecord(before.Length, before.Ticks, sha);
                }
                if (sha == model.Sha256)
                {
                    _logger.LogInformation("Verified {Model} ({File})", model.Id, model.FileName);
                }
                else
                {
                    _logger.LogWarning("{File} doesn't match the catalog's SHA-256; it won't be loaded", model.FileName);
                }
            }
            catch (IOException e)
            {
                _logger.LogWarning("Couldn't read {File}: {Reason}", model.FileName, e.Message);
            }
            finally
            {
                lock (_gate)
                {
                    _verifying.Remove(model.FileName);
                }
            }
        }
    }

    /// <summary>Verifies the models volume in the background as the worker starts, then calls <paramref name="done"/>.</summary>
    public void StartRefresh(Action done, CancellationToken ct) =>
        _startup = Task.Run(async () =>
        {
            try
            {
                await RefreshAsync(ct);
                done();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
            }
            catch (Exception e)
            {
                _logger.LogWarning("Couldn't check the models volume: {Reason}", e.Message);
            }
        }, CancellationToken.None);

    /// <summary>Starts downloading a catalog model. One download runs at a time; its progress lives here, not with whoever asked.</summary>
    public void StartDownload(string id)
    {
        var model = _catalog.Find(id) ?? throw new TranscribeException(404, "model_unknown", $"There's no model called '{id}' in this worker's catalog.");
        lock (_gate)
        {
            if (_download is { } running)
            {
                if (running.Model.Id == id)
                {
                    return;
                }
                throw new TranscribeException(409, "download_busy", $"The worker is downloading {running.Model.Id}. Models download one at a time.", retryable: true);
            }
            if (_verifying.Contains(model.FileName))
            {
                throw new TranscribeException(409, "model_verifying", $"{model.Id} is being verified. Check its status again shortly.", retryable: true);
            }
            if (StatusOf(model).Status == ModelStatuses.Installed)
            {
                throw new TranscribeException(409, "already_installed", $"{model.Id} is already installed.");
            }
            if (FreeBytes is { } free && free < model.Size + (64L << 20))
            {
                throw new TranscribeException(507, "not_enough_space",
                    $"{model.Id} needs {Mib(model.Size)} and the models volume has {Mib(free)} free.");
            }
            _lastErrors.Remove(id);
            var download = new Download(model);
            _download = download;
            download.Task = Task.Run(() => RunDownloadAsync(download));
        }
    }

    public bool CancelDownload(string id)
    {
        lock (_gate)
        {
            if (_download is not { } d || d.Model.Id != id)
            {
                return false;
            }
            d.Cancel.Cancel();
            return true;
        }
    }

    /// <summary>Deletes a model's file, valid or not. Whether it's in use is for the caller to have checked.</summary>
    public void Remove(string id)
    {
        var model = _catalog.Find(id) ?? throw new TranscribeException(404, "model_unknown", $"There's no model called '{id}' in this worker's catalog.");
        lock (_gate)
        {
            if (_download?.Model.Id == id)
            {
                throw new TranscribeException(409, "download_busy", $"{id} is downloading. Cancel the download instead.");
            }
            var path = Path.Combine(Directory, model.FileName);
            if (!File.Exists(path))
            {
                throw new TranscribeException(404, "model_not_installed", $"{id} isn't installed.");
            }
            File.Delete(path);
            _verified.Remove(model.FileName);
            _lastErrors.Remove(id);
        }
        WriteVerified();
        _logger.LogInformation("Removed {Model}", model.Id);
    }

    private async Task RunDownloadAsync(Download download)
    {
        var model = download.Model;
        var partialFolder = Path.Combine(Directory, PartialFolder);
        var partial = Path.Combine(partialFolder, model.FileName + ".part");
        var ct = download.Cancel.Token;
        try
        {
            System.IO.Directory.CreateDirectory(partialFolder);
            _logger.LogInformation("Downloading {Model} ({Size})", model.Id, Mib(model.Size));
            using var response = await GetAsync(model.Url, ct);
            if (response.Content.Headers.ContentLength is { } length && length != model.Size)
            {
                throw new TranscribeException(502, "download_size_mismatch", $"The download is {length:N0} bytes; the catalog's file is {model.Size:N0} bytes.");
            }
            await using var body = await response.Content.ReadAsStreamAsync(ct);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var file = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, FileOptions.Asynchronous))
            {
                var buffer = new byte[1 << 20];
                var nextLog = 0.25;
                while (true)
                {
                    using var read = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    read.CancelAfter(ReadTimeout);
                    int count;
                    try
                    {
                        count = await body.ReadAsync(buffer, read.Token);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        throw new TranscribeException(504, "download_stalled", $"The download stalled: nothing arrived for {ReadTimeout.TotalSeconds:0} seconds.", retryable: true);
                    }
                    if (count == 0)
                    {
                        break;
                    }
                    if (Interlocked.Read(ref download.Bytes) + count > model.Size)
                    {
                        throw new TranscribeException(502, "download_size_mismatch", $"The download is larger than the catalog's {model.Size:N0} bytes.");
                    }
                    hash.AppendData(buffer, 0, count);
                    await file.WriteAsync(buffer.AsMemory(0, count), ct);
                    var total = Interlocked.Add(ref download.Bytes, count);
                    if ((double)total / model.Size >= nextLog)
                    {
                        _logger.LogInformation("Downloading {Model}: {Percent:0}%", model.Id, 100.0 * total / model.Size);
                        nextLog += 0.25;
                    }
                }
                await file.FlushAsync(ct);
            }
            if (Interlocked.Read(ref download.Bytes) != model.Size)
            {
                throw new TranscribeException(502, "download_size_mismatch", $"The download ended after {download.Bytes:N0} of {model.Size:N0} bytes.", retryable: true);
            }
            var sha = Convert.ToHexStringLower(hash.GetHashAndReset());
            if (sha != model.Sha256)
            {
                throw new TranscribeException(502, "checksum_mismatch", $"The downloaded file's SHA-256 doesn't match the catalog's, so it was discarded.");
            }
            var final = Path.Combine(Directory, model.FileName);
            File.Move(partial, final, overwrite: true);
            var installed = new FileInfo(final);
            lock (_gate)
            {
                _verified[model.FileName] = new VerifiedRecord(installed.Length, installed.LastWriteTimeUtc.Ticks, sha);
            }
            WriteVerified();
            _logger.LogInformation("Installed {Model}", model.Id);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _logger.LogInformation("Cancelled the download of {Model}", model.Id);
        }
        catch (Exception e)
        {
            var error = e switch
            {
                TranscribeException t => t.Detail,
                HttpRequestException h => new ErrorDetail("download_failed", $"The download failed: {h.Message}", true),
                IOException io => new ErrorDetail("download_failed", $"Couldn't write the model: {io.Message}", true),
                _ => new ErrorDetail("download_failed", "The download failed.", true),
            };
            _logger.LogWarning("Downloading {Model} failed: {Reason}", model.Id, error.Message);
            lock (_gate)
            {
                _lastErrors[model.Id] = error;
            }
        }
        finally
        {
            try
            {
                File.Delete(partial);
            }
            catch (IOException)
            {
            }
            lock (_gate)
            {
                _download = null;
            }
            download.Cancel.Dispose();
        }
    }

    /// <summary>Follows up to five redirects, each only to a Hugging Face host.</summary>
    private async Task<HttpResponseMessage> GetAsync(Uri url, CancellationToken ct)
    {
        for (var hop = 0; hop <= 5; hop++)
        {
            if (!Catalog.IsDownloadHost(url))
            {
                throw new TranscribeException(502, "download_redirect_refused", $"The download redirected to {url.Host}, which isn't a Hugging Face host.");
            }
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd("avenvail-transcribe");
            HttpResponseMessage response;
            using (var headers = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                headers.CancelAfter(ReadTimeout);
                try
                {
                    response = await _client.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headers.Token);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new TranscribeException(504, "download_stalled", $"Hugging Face didn't answer within {ReadTimeout.TotalSeconds:0} seconds.", retryable: true);
                }
            }
            if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } location)
            {
                url = location.IsAbsoluteUri ? location : new Uri(url, location);
                response.Dispose();
                continue;
            }
            if (!response.IsSuccessStatusCode)
            {
                var status = (int)response.StatusCode;
                response.Dispose();
                throw new TranscribeException(502, "download_failed", $"Hugging Face answered {status}.", retryable: status >= 500 || status == 429);
            }
            return response;
        }
        throw new TranscribeException(502, "download_failed", "The download redirected too many times.");
    }

    private static async Task<string> HashAsync(string path, CancellationToken ct)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(file, ct));
    }

    private Dictionary<string, VerifiedRecord> ReadVerified()
    {
        try
        {
            var path = Path.Combine(Directory, VerifiedFile);
            return File.Exists(path)
                ? JsonSerializer.Deserialize<Dictionary<string, VerifiedRecord>>(File.ReadAllText(path), Json) ?? []
                : [];
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private void WriteVerified()
    {
        var path = Path.Combine(Directory, VerifiedFile);
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        lock (_writing)
        {
            string json;
            lock (_gate)
            {
                json = JsonSerializer.Serialize(_verified, Json);
            }
            try
            {
                File.WriteAllText(temporary, json);
                File.Move(temporary, path, overwrite: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning("Couldn't record verified models: {Reason}", e.Message);
                try
                {
                    File.Delete(temporary);
                }
                catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
    }

    private static string Mib(long bytes) => $"{bytes / (1024.0 * 1024):N0} MiB";

    /// <summary>Cancels the running download and waits for it, and for the startup check, to finish.</summary>
    public async Task StopAsync()
    {
        Task? running;
        lock (_gate)
        {
            _download?.Cancel.Cancel();
            running = _download?.Task;
        }
        if (running is not null)
        {
            await running.ConfigureAwait(false);
        }
        await _startup.ConfigureAwait(false);
    }

    public void Dispose() => StopAsync().GetAwaiter().GetResult();

    private sealed class Download(CatalogModel model)
    {
        public CatalogModel Model { get; } = model;
        public CancellationTokenSource Cancel { get; } = new();
        public Task Task { get; set; } = Task.CompletedTask;
        public long Bytes;
    }

    private sealed record VerifiedRecord(long Size, long ModifiedTicks, string Sha256)
    {
        public bool Matches(FileInfo file) => file.Length == Size && file.LastWriteTimeUtc.Ticks == ModifiedTicks;
    }
}
