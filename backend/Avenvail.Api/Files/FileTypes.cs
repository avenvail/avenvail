using System.Text.RegularExpressions;

namespace Avenvail.Api.Files;

/// <summary>
/// File type filters, matched on the detected MIME type: a kind of file from <see cref="FileCategories"/> (such as
/// <c>image</c> or <c>document</c>), or a MIME type, exact (<c>image/png</c>) or by family (<c>image/*</c>).
/// </summary>
public static partial class FileTypes
{
    public const int MaxCount = 20;

    /// <summary>The kinds offered as presets. "other" is left out: it means "none of the presets".</summary>
    public static readonly string[] Presets = [.. FileCategories.All.Where(c => c != "other")];

    [GeneratedRegex("^[a-z0-9][a-z0-9!#$&^_.+-]{0,126}/(\\*|[a-z0-9][a-z0-9!#$&^_.+-]{0,126})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MimePattern();

    private static readonly Dictionary<string, string> AcceptByPreset = new()
    {
        ["image"] = "image/*",
        ["video"] = "video/*",
        ["audio"] = "audio/*",
        ["document"] = ".pdf,.rtf,.epub,.doc,.docx,.xls,.xlsx,.ppt,.pptx,.odt,.ods,.odp,.eml",
        ["text"] = "text/*,.txt,.md,.csv,.json,.xml,.log",
        ["archive"] = ".zip,.gz,.tgz,.tar,.7z,.rar,.bz2,.xz,.zst",
    };

    public static bool IsValid(string? pattern) =>
        pattern is not null && (Presets.Contains(pattern, StringComparer.Ordinal) || MimePattern().IsMatch(pattern));

    /// <summary>Trims, drops empty entries and duplicates. Returns null for an empty list, which means every type.</summary>
    public static IReadOnlyList<string>? Normalize(IEnumerable<string?>? patterns)
    {
        var list = (patterns ?? [])
            .Select(p => p?.Trim() ?? "")
            .Where(p => p.Length > 0)
            .Select(p => Presets.Contains(p, StringComparer.OrdinalIgnoreCase) ? p.ToLowerInvariant() : p)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return list.Count == 0 ? null : list;
    }

    /// <summary>A message naming what's wrong with the list, or null when it's valid.</summary>
    public static string? Problem(IReadOnlyList<string>? patterns)
    {
        if (patterns is null)
        {
            return null;
        }
        if (patterns.Count > MaxCount)
        {
            return $"List at most {MaxCount} file types.";
        }
        var invalid = patterns.FirstOrDefault(p => !IsValid(p));
        return invalid is null ? null : $"\"{invalid}\" isn't a file type. Use a kind such as image or document, or a MIME type such as image/png or image/*.";
    }

    /// <summary>True when the list is empty or any entry matches.</summary>
    public static bool Matches(IReadOnlyList<string>? patterns, string mimeType)
    {
        if (patterns is not { Count: > 0 })
        {
            return true;
        }
        var mime = mimeType.Split(';', 2)[0].Trim();
        string? category = null;
        foreach (var p in patterns)
        {
            if (Presets.Contains(p, StringComparer.Ordinal))
            {
                if ((category ??= FileCategories.Of(mime)) == p)
                {
                    return true;
                }
            }
            else if (p.EndsWith("/*", StringComparison.Ordinal)
                ? mime.StartsWith(p[..^1], StringComparison.OrdinalIgnoreCase)
                : string.Equals(p, mime, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>The value for a file input's <c>accept</c> attribute: a hint for the picker, never the check.</summary>
    public static string? Accept(IReadOnlyList<string>? patterns) =>
        patterns is { Count: > 0 } ? string.Join(',', patterns.Select(p => AcceptByPreset.GetValueOrDefault(p, p))) : null;
}

/// <summary>The file's detected type isn't one the upload accepts. Nothing was kept.</summary>
public sealed class FileTypeNotAllowedException(string mimeType) : Exception($"Files of type {mimeType} aren't accepted here.")
{
    public string MimeType { get; } = mimeType;
}
