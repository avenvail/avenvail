using System.Globalization;
using System.Text;

namespace Avenvail.Api.Files;

public static class TagNames
{
    public const int MaxLength = 50;

    /// <summary>Returns the trimmed name with inner whitespace collapsed, or null when it is empty, too long or has a comma or control characters.</summary>
    public static string? Clean(string? name)
    {
        if (name is null)
        {
            return null;
        }
        var collapsed = string.Join(' ', name.Normalize(NormalizationForm.FormC).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (collapsed.Length is 0 or > MaxLength)
        {
            return null;
        }
        foreach (var c in collapsed)
        {
            if (c == ',' || char.IsControl(c) || CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.Format)
            {
                return null;
            }
        }
        return collapsed;
    }

    public static string Normalize(string name) => name.Normalize(NormalizationForm.FormC).ToUpperInvariant();
}
