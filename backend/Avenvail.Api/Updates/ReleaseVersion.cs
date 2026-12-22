using System.Text.RegularExpressions;

namespace Avenvail.Api.Updates;

/// <summary>A release number: <c>1.2.3</c>, or <c>1.2.3-rc.1</c> for a build that comes before it.</summary>
public sealed partial record ReleaseVersion(Version Number, string Prerelease)
{
    public bool IsStable => Prerelease.Length == 0;

    /// <summary>False for builds of <c>main</c> and local builds, which are all numbered 0.0.0.</summary>
    public bool IsRelease => Number > new Version(0, 0, 0);

    public static ReleaseVersion? Parse(string? value) =>
        value is { Length: <= 64 } && Pattern().Match(value) is { Success: true } match && Version.TryParse(match.Groups[1].Value, out var number)
            ? new ReleaseVersion(number, match.Groups[2].Value)
            : null;

    /// <summary>Whether a stable release should be offered to someone running this version. A release candidate is older than its final release.</summary>
    public bool IsOlderThan(ReleaseVersion stable) =>
        stable.IsStable && (stable.Number > Number || (stable.Number == Number && !IsStable));

    public override string ToString() => IsStable ? Number.ToString() : $"{Number}-{Prerelease}";

    [GeneratedRegex(@"^v?([0-9]+\.[0-9]+\.[0-9]+)(?:-([0-9A-Za-z.-]+))?(?:\+[0-9A-Za-z.-]+)?\z")]
    private static partial Regex Pattern();
}
