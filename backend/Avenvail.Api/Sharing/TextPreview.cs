using System.Text;
using Avenvail.Api.Data;
using Avenvail.Api.Files;
using Avenvail.Api.Storage;

namespace Avenvail.Api.Sharing;

/// <summary>The start of a text file, decoded for the share page.</summary>
public sealed record TextPreview(string Text, bool Truncated)
{
    public const int MaxBytes = 512 * 1024;

    /// <summary>Markup and emails are shown as source, encoded; they are still never served inline.</summary>
    public static bool Supports(string mimeType) =>
        mimeType is ContentTypes.PlainText or "text/html" or ContentTypes.Email or "application/xml" or "image/svg+xml";

    public static async Task<TextPreview?> ReadAsync(IStorageProvider storage, Blob blob, string mimeType, CancellationToken ct)
    {
        if (blob.Size == 0)
        {
            return new TextPreview("", false);
        }
        var length = (int)Math.Min(blob.Size, MaxBytes);
        var buffer = new byte[length];
        try
        {
            await using var stream = await storage.OpenReadAsync(blob.ObjectKey, length < blob.Size ? new ReadRange(0, length) : null, ct);
            await stream.ReadExactlyAsync(buffer, ct);
        }
        catch (Exception e) when (e is StorageObjectNotFoundException or EndOfStreamException)
        {
            return null;
        }
        return Decode(buffer, length < blob.Size, TextEncodings.For(mimeType));
    }

    public static TextPreview Decode(ReadOnlySpan<byte> bytes, bool truncated, Encoding? encoding = null)
    {
        if (bytes.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
        {
            bytes = bytes[3..];
        }
        if (truncated)
        {
            // Drop a character cut in half by the byte limit.
            var cut = 0;
            while (cut < Math.Min(3, bytes.Length) && (bytes[^(cut + 1)] & 0xC0) == 0x80)
            {
                cut++;
            }
            var lead = cut < bytes.Length ? bytes[^(cut + 1)] : 0;
            var expected = lead >= 0xF0 ? 4 : lead >= 0xE0 ? 3 : lead >= 0xC0 ? 2 : 1;
            if (cut + 1 < expected)
            {
                bytes = bytes[..^(cut + 1)];
            }
        }
        var text = (encoding ?? Encoding.UTF8).GetString(bytes);
        return new TextPreview(text.Contains('\r') ? text.Replace("\r\n", "\n", StringComparison.Ordinal) : text, truncated);
    }

    /// <summary>The first words, on one line, for link previews.</summary>
    public string Summary(int max = 200)
    {
        var builder = new StringBuilder(max);
        var space = false;
        foreach (var c in Text)
        {
            if (char.IsWhiteSpace(c))
            {
                space = builder.Length > 0;
                continue;
            }
            if (space)
            {
                builder.Append(' ');
                space = false;
            }
            builder.Append(c);
            if (builder.Length >= max)
            {
                builder.Append('…');
                break;
            }
        }
        return builder.ToString();
    }
}
