namespace Avenvail.Plugins;

public static class FileNames
{
    public const int MaxLength = 255;

    /// <summary>
    /// A name from outside as the library saves it: without folders, control characters or dots at its ends, and at most
    /// <see cref="MaxLength"/> characters with its extension kept. Null when nothing is left.
    /// </summary>
    public static string? Clean(string? name)
    {
        var clean = (name ?? "").Replace('\\', '/');
        clean = clean[(clean.LastIndexOf('/') + 1)..];
        clean = new string([.. clean.Where(c => !char.IsControl(c))]).Trim().Trim('.');
        if (clean.Length > MaxLength)
        {
            var ext = Path.GetExtension(clean);
            clean = string.Concat(clean.AsSpan(0, MaxLength - Math.Min(ext.Length, 32)), ext.Length <= 32 ? ext : "");
        }
        return clean.Length == 0 ? null : clean;
    }
}
