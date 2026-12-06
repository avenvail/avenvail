namespace Avenvail.Api.Instance;

/// <summary>Where users of this instance can get its source code, as the AGPL's network-use clause asks.</summary>
public static class SourceCode
{
    public const string License = "AGPL-3.0-or-later";

    public const string DefaultUrl = "https://github.com/avenvail/avenvail/tree/{revision}";

    public sealed record SourceInfo(string License, string Url);

    /// <summary>Fills <c>{revision}</c> with the commit the build came from, else the release tag, else <c>main</c>.</summary>
    public static string Url(string template, string version, string revision) =>
        template.Replace("{revision}", revision.Length > 0 ? revision : IsRelease(version) ? $"v{version}" : "main", StringComparison.Ordinal);

    private static bool IsRelease(string version) =>
        System.Version.TryParse(version.Split('-')[0], out var parsed) && parsed > new System.Version(0, 0, 0) && !version.Contains("-dev", StringComparison.Ordinal);
}
