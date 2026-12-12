using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Avenvail.Transcribe.Worker.Tests;

public sealed class ModelTests : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly WorkerFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    private async Task<ModelEntry> WaitForAsync(string id, Func<ModelEntry, bool> until)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            var entry = (await _factory.ModelsAsync()).Models.Single(m => m.Id == id);
            if (until(entry) || DateTime.UtcNow > deadline)
            {
                return entry;
            }
            await Task.Delay(25);
        }
    }

    private IEnumerable<string> Partials()
    {
        var folder = Path.Combine(_factory.Models, ModelStore.PartialFolder);
        return Directory.Exists(folder) ? Directory.EnumerateFiles(folder) : [];
    }

    [Fact]
    public async Task StartsWithNoModelsAndSaysItIsNotReady()
    {
        var manifest = (await _factory.Authorized().GetFromJsonAsync<Manifest>(new Uri("/v1/manifest", UriKind.Relative), Json))!;

        Assert.False(manifest.Ready);
        Assert.Empty(manifest.Models);
        Assert.Equal("alpha", manifest.DefaultModel);
        Assert.Equal("avenvail.transcribe", manifest.Id);
        Assert.Contains("jv", manifest.Languages);
        Assert.All((await _factory.ModelsAsync()).Models, m => Assert.Equal(ModelStatuses.Available, m.Status));
        Assert.Empty(_factory.HuggingFace.Requests);
    }

    [Fact]
    public async Task RefusesRequestsWithoutTheToken()
    {
        var client = _factory.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(new Uri("/health", UriKind.Relative))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(new Uri("/v1/manifest", UriKind.Relative))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsync(new Uri("/v1/models/alpha/download", UriKind.Relative), null)).StatusCode);
    }

    [Fact]
    public async Task DownloadsVerifyBeforeInstalling()
    {
        var response = await _factory.Authorized().PostAsync(new Uri("/v1/models/alpha/download", UriKind.Relative), null);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

        var entry = await WaitForAsync("alpha", m => m.Status == ModelStatuses.Installed);

        Assert.Equal(ModelStatuses.Installed, entry.Status);
        Assert.Equal(TestModels.Alpha, await File.ReadAllBytesAsync(Path.Combine(_factory.Models, "alpha.bin")));
        Assert.Empty(Partials());
        var manifest = (await _factory.Authorized().GetFromJsonAsync<Manifest>(new Uri("/v1/manifest", UriKind.Relative), Json))!;
        Assert.True(manifest.Ready);
        Assert.Equal(["alpha"], manifest.Models.Select(m => m.Id));
        Assert.Contains("translate", manifest.Models[0].Features);
        Assert.Equal(HttpStatusCode.Conflict, (await _factory.Authorized().PostAsync(new Uri("/v1/models/alpha/download", UriKind.Relative), null)).StatusCode);
    }

    [Fact]
    public async Task DiscardsACorruptedDownload()
    {
        var corrupted = (byte[])TestModels.Alpha.Clone();
        corrupted[100] = (byte)'x';
        _factory.HuggingFace.Serve("alpha.bin", corrupted);

        await _factory.Authorized().PostAsync(new Uri("/v1/models/alpha/download", UriKind.Relative), null);
        var entry = await WaitForAsync("alpha", m => m.Status == ModelStatuses.Available && m.Error is not null);

        Assert.Equal("checksum_mismatch", entry.Error!.Code);
        Assert.False(File.Exists(Path.Combine(_factory.Models, "alpha.bin")));
        Assert.Empty(Partials());
    }

    [Fact]
    public async Task DiscardsADownloadOfTheWrongSize()
    {
        _factory.HuggingFace.Serve("alpha.bin", [.. TestModels.Alpha, .. "extra"u8.ToArray()]);

        await _factory.Authorized().PostAsync(new Uri("/v1/models/alpha/download", UriKind.Relative), null);
        var entry = await WaitForAsync("alpha", m => m.Error is not null);

        Assert.Equal("download_size_mismatch", entry.Error!.Code);
        Assert.False(File.Exists(Path.Combine(_factory.Models, "alpha.bin")));
        Assert.Empty(Partials());
    }

    [Fact]
    public async Task CancellingADownloadLeavesNothingBehind()
    {
        _factory.HuggingFace.Hang("beta.bin", TestModels.Beta[..1000]);

        await _factory.Authorized().PostAsync(new Uri("/v1/models/beta/download", UriKind.Relative), null);
        var downloading = await WaitForAsync("beta", m => m.DownloadedBytes == 1000);
        Assert.Equal(ModelStatuses.Downloading, downloading.Status);
        Assert.Equal(HttpStatusCode.Conflict, (await _factory.Authorized().PostAsync(new Uri("/v1/models/alpha/download", UriKind.Relative), null)).StatusCode);

        var cancel = await _factory.Authorized().DeleteAsync(new Uri("/v1/models/beta/download", UriKind.Relative));
        Assert.Equal(HttpStatusCode.Accepted, cancel.StatusCode);
        var entry = await WaitForAsync("beta", m => m.Status == ModelStatuses.Available);

        Assert.Equal(ModelStatuses.Available, entry.Status);
        Assert.Null(entry.Error);
        Assert.Empty(Partials());
        Assert.False(File.Exists(Path.Combine(_factory.Models, "beta.bin")));
    }

    [Fact]
    public async Task FollowsRedirectsOnlyToHuggingFace()
    {
        _factory.HuggingFace.Redirect("alpha.bin", "https://cdn-lfs.hf.co/alpha.bin");
        _factory.HuggingFace.Routes["https://cdn-lfs.hf.co/alpha.bin"] = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(TestModels.Alpha) });
        _factory.HuggingFace.Redirect("beta.bin", "https://example.com/beta.bin");

        await _factory.Authorized().PostAsync(new Uri("/v1/models/alpha/download", UriKind.Relative), null);
        Assert.Equal(ModelStatuses.Installed, (await WaitForAsync("alpha", m => m.Status == ModelStatuses.Installed)).Status);
        await _factory.Authorized().PostAsync(new Uri("/v1/models/beta/download", UriKind.Relative), null);
        var beta = await WaitForAsync("beta", m => m.Error is not null);

        Assert.Equal("download_redirect_refused", beta.Error!.Code);
        Assert.DoesNotContain(_factory.HuggingFace.Requests, u => u.Host == "example.com");
    }

    [Fact]
    public async Task NoRequestCanNameWhatToDownload()
    {
        var unknown = await _factory.Authorized().PostAsync(new Uri("/v1/models/gamma/download", UriKind.Relative), null);
        var withUrl = await _factory.Authorized().PostAsync(new Uri("/v1/models/alpha/download?url=https%3A%2F%2Fexample.com%2Fevil.bin", UriKind.Relative),
            JsonContent.Create(new { url = "https://example.com/evil.bin" }));

        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, withUrl.StatusCode);
        await WaitForAsync("alpha", m => m.Status == ModelStatuses.Installed);
        Assert.All(_factory.HuggingFace.Requests, u => Assert.Equal(TestModels.UrlOf("alpha.bin"), u));
    }

    [Fact]
    public async Task ChecksModelsCopiedInByHand()
    {
        _ = _factory.Server;
        var wrongChecksum = (byte[])TestModels.Beta.Clone();
        wrongChecksum[0] = (byte)'c';

        await _factory.InstallAsync("alpha.bin", TestModels.Alpha);
        await _factory.InstallAsync("beta.bin", wrongChecksum);
        await _factory.InstallAsync("whisper-other.bin", [1, 2, 3]);
        var list = await _factory.ModelsAsync();

        Assert.Equal(ModelStatuses.Installed, list.Models.Single(m => m.Id == "alpha").Status);
        var beta = list.Models.Single(m => m.Id == "beta");
        Assert.Equal(ModelStatuses.Invalid, beta.Status);
        Assert.Equal("checksum_mismatch", beta.Error!.Code);
        Assert.Equal([new UnknownFile("whisper-other.bin", 3)], list.UnknownFiles);
        Assert.Empty(_factory.HuggingFace.Requests);

        var refused = await _factory.SubmitAsync("tone.ogg", "model=beta");
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
    }

    [Fact]
    public async Task AFileOfTheWrongSizeIsInvalidWithoutHashing()
    {
        await _factory.InstallAsync("alpha.bin", TestModels.Alpha[..100]);

        var alpha = (await _factory.ModelsAsync()).Models.Single(m => m.Id == "alpha");

        Assert.Equal(ModelStatuses.Invalid, alpha.Status);
        Assert.Equal("size_mismatch", alpha.Error!.Code);
    }

    [Fact]
    public async Task RemovesAModelAndForgetsItsVerification()
    {
        await _factory.InstallAsync("alpha.bin", TestModels.Alpha);

        var removed = await _factory.Authorized().DeleteAsync(new Uri("/v1/models/alpha", UriKind.Relative));
        var again = await _factory.Authorized().DeleteAsync(new Uri("/v1/models/alpha", UriKind.Relative));

        Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, again.StatusCode);
        Assert.False(File.Exists(Path.Combine(_factory.Models, "alpha.bin")));
        Assert.Equal(ModelStatuses.Available, (await _factory.ModelsAsync()).Models.Single(m => m.Id == "alpha").Status);
    }

    [Fact]
    public async Task RemembersVerifiedFilesUntilTheyChange()
    {
        await _factory.InstallAsync("alpha.bin", TestModels.Alpha);
        var store = new ModelStore(_factory.Models + "-copy", TestModels.Catalog, new ModelDownloadClient(new FakeHuggingFace()), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        var path = Path.Combine(store.Directory, "alpha.bin");
        await File.WriteAllBytesAsync(path, TestModels.Alpha);
        await store.RefreshAsync(default);
        Assert.True(store.IsInstalled("alpha"));

        var tampered = (byte[])TestModels.Alpha.Clone();
        tampered[^1] = (byte)'z';
        await File.WriteAllBytesAsync(path, tampered);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(1));

        Assert.False(store.IsInstalled("alpha"));
        await store.RefreshAsync(default);
        Assert.Equal(ModelStatuses.Invalid, store.StatusOf(TestModels.Catalog.Find("alpha")!).Status);
        store.Dispose();
    }

    [Fact]
    public void TheShippedCatalogIsPinned()
    {
        var catalog = Catalog.Load();

        Assert.Equal(["base", "small", "large-v3-turbo"], catalog.Models.Select(m => m.Id));
        Assert.Equal("small", catalog.Default.Id);
        Assert.False(catalog.Find("large-v3-turbo")!.Translate);
        Assert.All(catalog.Models, m =>
        {
            Assert.True(Catalog.IsDownloadHost(m.Url));
            Assert.Matches("/resolve/[0-9a-f]{40}/", m.Url.AbsolutePath);
        });
    }

    [Theory]
    [InlineData("https://example.com/x/resolve/0123456789abcdef0123456789abcdef01234567/a.bin")]
    [InlineData("http://huggingface.co/x/resolve/0123456789abcdef0123456789abcdef01234567/a.bin")]
    [InlineData("https://huggingface.co/x/resolve/main/a.bin")]
    [InlineData("https://huggingface.co.example.com/x/resolve/0123456789abcdef0123456789abcdef01234567/a.bin")]
    [InlineData("https://huggingface.co/x/resolve/0123456789abcdef0123456789abcdef01234567/other.bin")]
    public void TheCatalogRefusesUnpinnedOrForeignAddresses(string url)
    {
        var model = TestModels.Catalog.Find("alpha")! with { Url = new Uri(url) };

        Assert.Throws<InvalidOperationException>(() => new Catalog([model]));
    }
}
