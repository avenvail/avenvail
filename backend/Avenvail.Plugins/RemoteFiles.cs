using System.Globalization;

namespace Avenvail.Plugins.Workflows;

/// <summary>What a step that stores files somewhere else does when the name is already taken there.</summary>
public enum RemoteConflict
{
    Rename,
    Replace,
    Skip,
    Fail,
}

/// <summary>Checks folder paths and file names that steps store files under on another service.</summary>
public static class RemotePath
{
    public const int MaxDepth = 32;

    public const int MaxRenames = 99;

    /// <summary>The folder's parts. Backslashes count as slashes; empty parts are dropped. Fails with <c>input_invalid</c> on <c>..</c> and the like.</summary>
    public static IReadOnlyList<string> Segments(string? folder)
    {
        var parts = (folder ?? "").Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(p => p.Length > 0)
            .ToList();
        if (parts.Count > MaxDepth)
        {
            throw new NodeException("input_invalid", $"The folder is more than {MaxDepth} levels deep.");
        }
        foreach (var part in parts)
        {
            Check(part, "folder");
        }
        return parts;
    }

    public static string FileName(string name)
    {
        var trimmed = name.Trim();
        if (trimmed.IndexOfAny(['/', '\\']) >= 0)
        {
            throw new NodeException("input_invalid", "The file name can't contain / or \\. Put folders in Folder.");
        }
        Check(trimmed, "file name");
        return trimmed;
    }

    /// <summary>The name with a number before its extension, such as <c>shot (2).png</c>.</summary>
    public static string Numbered(string name, int n)
    {
        var dot = name.LastIndexOf('.');
        return dot > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{name[..dot]} ({n}){name[dot..]}")
            : string.Create(CultureInfo.InvariantCulture, $"{name} ({n})");
    }

    private static void Check(string part, string what)
    {
        if (part.Length == 0 || part is "." or ".." || part.Length > 255 || part.Any(char.IsControl))
        {
            throw new NodeException("input_invalid", $"“{part}” isn't a valid {what}.");
        }
    }
}
