using System.Text;

namespace Avenvail.Plugins;

/// <summary>Cuts text to a limit without splitting a character.</summary>
public static class TextLimits
{
    /// <summary>At most <paramref name="maxBytes"/> bytes of UTF-8, such as an attachment's size limit.</summary>
    public static string CutUtf8(string text, int maxBytes)
    {
        if (text.Length <= maxBytes / 3)
        {
            return text;
        }
        var bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length <= maxBytes)
        {
            return text;
        }
        var end = maxBytes;
        while (end > 0 && (bytes[end] & 0xC0) == 0x80)
        {
            end--;
        }
        return Encoding.UTF8.GetString(bytes, 0, end);
    }

    /// <summary>At most <paramref name="maxChars"/> UTF-16 characters, never ending between a surrogate pair.</summary>
    public static string Preview(string text, int maxChars)
    {
        if (text.Length <= maxChars)
        {
            return text;
        }
        var end = maxChars;
        if (end > 0 && char.IsHighSurrogate(text[end - 1]))
        {
            end--;
        }
        return text[..end];
    }
}
