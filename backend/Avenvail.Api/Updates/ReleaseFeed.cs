using System.Text.Json;

namespace Avenvail.Api.Updates;

/// <summary>Asks GitHub for Avenvail's latest stable release. The request says nothing about this instance, not even its version.</summary>
public sealed class ReleaseFeed(HttpClient http)
{
    public const string LatestUrl = "https://api.github.com/repos/avenvail/avenvail/releases/latest";
    private const int MaxResponseBytes = 1024 * 1024;

    /// <summary>Follows a few redirects, which GitHub answers with after a repository is renamed.</summary>
    public static SocketsHttpHandler CreateHandler() => new() { UseCookies = false, MaxAutomaticRedirections = 3 };

    public static void Configure(HttpClient client)
    {
        client.Timeout = TimeSpan.FromSeconds(10);
        client.MaxResponseContentBufferSize = MaxResponseBytes;
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Avenvail");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
    }

    /// <summary>Null when the answer isn't a stable release.</summary>
    public async Task<ReleaseVersion?> LatestAsync(CancellationToken ct)
    {
        using var response = await http.GetAsync(LatestUrl, ct);
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
        return json.RootElement.ValueKind == JsonValueKind.Object
            && json.RootElement.TryGetProperty("tag_name", out var tag) && tag.ValueKind == JsonValueKind.String
            && ReleaseVersion.Parse(tag.GetString()) is { IsStable: true } release
                ? release
                : null;
    }
}
