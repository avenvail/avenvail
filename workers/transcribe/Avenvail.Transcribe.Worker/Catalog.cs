using System.Text.Json;
using System.Text.RegularExpressions;

namespace Avenvail.Transcribe.Worker;

/// <summary>A model the worker may download or accept, pinned to one file by its size and SHA-256.</summary>
public sealed record CatalogModel(
    string Id,
    string Label,
    string Description,
    string FileName,
    Uri Url,
    string Sha256,
    long Size,
    string Quantization,
    bool Translate,
    bool Recommended,
    PeakMemory PeakMemory)
{
    public IReadOnlyList<string> Features => Translate
        ? ["segments", "words", "language-detection", "confidence", "translate"]
        : ["segments", "words", "language-detection", "confidence"];
}

/// <summary>
/// The models this worker knows, from the version-controlled models.json built into it. Nothing outside it is ever
/// downloaded or loaded, and its addresses are fixed: no request can name another.
/// </summary>
public sealed partial class Catalog
{
    /// <summary>The hosts a model download may be served from, including the redirects Hugging Face answers with.</summary>
    public static readonly IReadOnlyList<string> DownloadHosts = ["huggingface.co", "hf.co"];

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public Catalog(IReadOnlyList<CatalogModel> models)
    {
        Validate(models);
        Models = models;
    }

    public IReadOnlyList<CatalogModel> Models { get; }

    public CatalogModel Default => Models.FirstOrDefault(m => m.Recommended) ?? Models[0];

    public CatalogModel? Find(string id) => Models.FirstOrDefault(m => m.Id == id);

    public CatalogModel? ForFile(string fileName) => Models.FirstOrDefault(m => m.FileName == fileName);

    public static Catalog Load()
    {
        using var stream = typeof(Catalog).Assembly.GetManifestResourceStream("models.json")
            ?? throw new InvalidOperationException("models.json isn't built into the worker.");
        return Parse(stream);
    }

    public static Catalog Parse(Stream json)
    {
        var file = JsonSerializer.Deserialize<CatalogFile>(json, Json) ?? throw new InvalidOperationException("models.json is empty.");
        if (file.Version != 1)
        {
            throw new InvalidOperationException($"models.json has version {file.Version}; this worker reads version 1.");
        }
        return new Catalog(file.Models);
    }

    /// <summary>Whether a download may be served from this host: Hugging Face's own, or one of its subdomains.</summary>
    public static bool IsDownloadHost(Uri uri) =>
        uri.Scheme == Uri.UriSchemeHttps && DownloadHosts.Any(h => uri.Host.Equals(h, StringComparison.OrdinalIgnoreCase) || uri.Host.EndsWith("." + h, StringComparison.OrdinalIgnoreCase));

    private static void Validate(IReadOnlyList<CatalogModel> models)
    {
        if (models.Count == 0)
        {
            throw new InvalidOperationException("models.json lists no models.");
        }
        foreach (var model in models)
        {
            if (!Id().IsMatch(model.Id) || !FileName().IsMatch(model.FileName))
            {
                throw new InvalidOperationException($"models.json: '{model.Id}' needs a lowercase id and a plain .bin file name.");
            }
            if (!Sha256().IsMatch(model.Sha256) || model.Size <= 0)
            {
                throw new InvalidOperationException($"models.json: '{model.Id}' needs a lowercase SHA-256 and a size.");
            }
            if (!IsDownloadHost(model.Url) || !PinnedRevision().IsMatch(model.Url.AbsolutePath) || !model.Url.AbsolutePath.EndsWith("/" + model.FileName, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"models.json: '{model.Id}' must be downloaded from Hugging Face, pinned to a commit, under its own file name.");
            }
        }
        if (models.Select(m => m.Id).Distinct().Count() != models.Count || models.Select(m => m.FileName).Distinct().Count() != models.Count)
        {
            throw new InvalidOperationException("models.json: ids and file names must be unique.");
        }
        if (models.Count(m => m.Recommended) > 1)
        {
            throw new InvalidOperationException("models.json: at most one model is recommended.");
        }
    }

    private sealed record CatalogFile(int Version, IReadOnlyList<CatalogModel> Models);

    [GeneratedRegex("^[a-z0-9][a-z0-9.-]{0,63}$")]
    private static partial Regex Id();

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,127}\\.bin$")]
    private static partial Regex FileName();

    [GeneratedRegex("^[0-9a-f]{64}$")]
    private static partial Regex Sha256();

    [GeneratedRegex("/resolve/[0-9a-f]{40}/")]
    private static partial Regex PinnedRevision();
}
