using System.Text;

namespace Avenvail.Plugins.Documents;

internal static class PlainText
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>Decodes up to <see cref="DocumentText.MaxTextInputBytes"/> bytes: by byte order mark, else UTF-8, else Latin-1.</summary>
    public static string Decode(Stream content)
    {
        var buffer = new byte[DocumentText.MaxTextInputBytes];
        var length = 0;
        int read;
        while (length < buffer.Length && (read = content.Read(buffer, length, buffer.Length - length)) > 0)
        {
            length += read;
        }
        return Decode(buffer.AsSpan(0, length), cut: length == buffer.Length);
    }

    public static string Decode(ReadOnlySpan<byte> bytes, bool cut = false)
    {
        if (bytes.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
        {
            return Encoding.UTF8.GetString(bytes[3..]);
        }
        if (bytes.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE]))
        {
            return Encoding.Unicode.GetString(bytes[2..]);
        }
        if (bytes.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF]))
        {
            return Encoding.BigEndianUnicode.GetString(bytes[2..]);
        }
        try
        {
            return StrictUtf8.GetString(cut ? TrimPartial(bytes) : bytes);
        }
        catch (DecoderFallbackException)
        {
            return Encoding.Latin1.GetString(bytes);
        }
    }

    private static ReadOnlySpan<byte> TrimPartial(ReadOnlySpan<byte> bytes)
    {
        var end = bytes.Length;
        for (var i = 1; i <= Math.Min(3, bytes.Length); i++)
        {
            var b = bytes[^i];
            if ((b & 0xC0) == 0xC0)
            {
                var size = b >= 0xF0 ? 4 : b >= 0xE0 ? 3 : 2;
                if (size > i)
                {
                    end = bytes.Length - i;
                }
                break;
            }
            if ((b & 0x80) == 0)
            {
                break;
            }
        }
        return bytes[..end];
    }
}
