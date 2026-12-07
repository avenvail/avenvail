using System.Text.Unicode;

namespace Avenvail.Api.Files;

/// <summary>
/// Server-side type detection from magic bytes (plus extension for text) and the serving policy
/// that decides what may render inline on the application origin.
/// </summary>
public static class ContentTypes
{
    public const string OctetStream = "application/octet-stream";
    public const string PlainText = "text/plain; charset=utf-8";

    /// <summary>Text in other encodings. They aren't on the inline allowlist, so they're always served as downloads.</summary>
    public const string Utf16LeText = "text/plain; charset=utf-16le";
    public const string Utf16BeText = "text/plain; charset=utf-16be";
    public const string Latin1Text = "text/plain; charset=iso-8859-1";

    /// <summary>Types that can carry script or markup and must never render inline.</summary>
    private static readonly HashSet<string> ActiveExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".html", ".htm", ".xhtml", ".xht", ".shtml", ".svg", ".svgz", ".xml", ".xsl", ".xslt", ".mht", ".mhtml",
    };

    /// <summary>Passive types allowed to render inline. PDF is excluded until verified under CSP sandbox.</summary>
    private static readonly HashSet<string> InlineAllowlist = new(StringComparer.OrdinalIgnoreCase)
    {
        "image/png", "image/jpeg", "image/gif", "image/webp", "image/avif",
        "video/mp4", "video/webm", "audio/mpeg", "audio/ogg", "audio/wav", "audio/flac", "audio/mp4",
        PlainText,
    };

    public static string Detect(ReadOnlySpan<byte> prefix, string fileName)
    {
        if (prefix.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A])) return "image/png";
        if (prefix.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF])) return "image/jpeg";
        if (prefix.StartsWith("GIF87a"u8) || prefix.StartsWith("GIF89a"u8)) return "image/gif";
        if (IsRiff(prefix, "WEBP"u8)) return "image/webp";
        if (IsRiff(prefix, "WAVE"u8)) return "audio/wav";
        if (prefix.StartsWith("%PDF-"u8)) return "application/pdf";
        if (prefix.StartsWith("OggS"u8)) return "audio/ogg";
        if (prefix.StartsWith("fLaC"u8)) return "audio/flac";
        var utf16 = Utf16Charset(prefix);
        if (utf16 is null && (prefix.StartsWith("ID3"u8) || (prefix.Length > 1 && prefix[0] == 0xFF && (prefix[1] & 0xE0) == 0xE0))) return "audio/mpeg";
        if (prefix.StartsWith((ReadOnlySpan<byte>)[0x1A, 0x45, 0xDF, 0xA3]))
        {
            return Path.GetExtension(fileName).Equals(".webm", StringComparison.OrdinalIgnoreCase) ? "video/webm" : "video/x-matroska";
        }
        if (prefix.Length >= 12 && prefix[4..8].SequenceEqual("ftyp"u8))
        {
            var brand = prefix[8..12];
            if (brand.SequenceEqual("avif"u8) || brand.SequenceEqual("avis"u8)) return "image/avif";
            if (brand.SequenceEqual("M4A "u8)) return "audio/mp4";
            if (brand.SequenceEqual("qt  "u8)) return "video/quicktime";
            return "video/mp4";
        }

        if (prefix.StartsWith("PK\u0003\u0004"u8) || prefix.StartsWith("PK\u0005\u0006"u8)) return ZipType(fileName);
        if (prefix.StartsWith((ReadOnlySpan<byte>)[0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1])) return OleType(fileName);
        if (prefix.StartsWith((ReadOnlySpan<byte>)[0x1F, 0x8B])) return "application/gzip";
        if (prefix.StartsWith((ReadOnlySpan<byte>)[0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C])) return "application/x-7z-compressed";
        if (prefix.StartsWith("Rar!\u001A\u0007"u8)) return "application/vnd.rar";
        if (prefix.StartsWith((ReadOnlySpan<byte>)[0xFD, 0x37, 0x7A, 0x58, 0x5A, 0x00])) return "application/x-xz";
        if (prefix.StartsWith((ReadOnlySpan<byte>)[0x28, 0xB5, 0x2F, 0xFD])) return "application/zstd";
        if (prefix.Length >= 4 && prefix.StartsWith("BZh"u8) && prefix[3] is >= (byte)'1' and <= (byte)'9') return "application/x-bzip2";
        if (prefix.Length >= 262 && prefix[257..262].SequenceEqual("ustar"u8)) return "application/x-tar";
        if (prefix.StartsWith("{\\rtf"u8)) return "application/rtf";

        var extension = Path.GetExtension(fileName);
        if (ActiveExtensions.Contains(extension))
        {
            return extension.ToLowerInvariant() switch
            {
                ".svg" or ".svgz" => "image/svg+xml",
                ".xml" or ".xsl" or ".xslt" => "application/xml",
                _ => utf16 is null ? "text/html" : $"text/html; charset={utf16}",
            };
        }
        if (utf16 is not null)
        {
            return $"text/plain; charset={utf16}";
        }
        if (LooksLikeText(prefix))
        {
            return PlainText;
        }
        return LooksLikeLatin1(prefix) ? Latin1Text : OctetStream;
    }

    /// <summary>Returns the type and disposition to serve: allowlisted passive types inline, everything else as an opaque attachment.</summary>
    public static (string ContentType, bool Inline) ServingPolicy(string detectedType) =>
        InlineAllowlist.Contains(detectedType) ? (detectedType, true) : (detectedType == "application/pdf" ? detectedType : OctetStream, false);

    public static bool IsImage(string type) => type.StartsWith("image/", StringComparison.Ordinal) && InlineAllowlist.Contains(type);

    public static bool IsVideo(string type) => type.StartsWith("video/", StringComparison.Ordinal) && InlineAllowlist.Contains(type);

    public static bool IsAudio(string type) => type.StartsWith("audio/", StringComparison.Ordinal) && InlineAllowlist.Contains(type);

    private static string ZipType(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
    {
        ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        ".pptx" => "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        ".odt" => "application/vnd.oasis.opendocument.text",
        ".ods" => "application/vnd.oasis.opendocument.spreadsheet",
        ".odp" => "application/vnd.oasis.opendocument.presentation",
        ".epub" => "application/epub+zip",
        _ => "application/zip",
    };

    private static string OleType(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
    {
        ".doc" => "application/msword",
        ".xls" => "application/vnd.ms-excel",
        ".ppt" => "application/vnd.ms-powerpoint",
        _ => OctetStream,
    };

    private static bool IsRiff(ReadOnlySpan<byte> prefix, ReadOnlySpan<byte> form) =>
        prefix.Length >= 12 && prefix.StartsWith("RIFF"u8) && prefix[8..12].SequenceEqual(form);

    /// <summary><c>utf-16le</c> or <c>utf-16be</c> for text that starts with a byte order mark.</summary>
    private static string? Utf16Charset(ReadOnlySpan<byte> prefix)
    {
        if (prefix.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE]) && LooksLikeUtf16(prefix[2..], System.Text.Encoding.Unicode))
        {
            return "utf-16le";
        }
        return prefix.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF]) && LooksLikeUtf16(prefix[2..], System.Text.Encoding.BigEndianUnicode) ? "utf-16be" : null;
    }

    private static bool LooksLikeUtf16(ReadOnlySpan<byte> bytes, System.Text.Encoding encoding)
    {
        var text = encoding.GetString(bytes[..(bytes.Length & ~1)]);
        if (text.Length == 0)
        {
            return false;
        }
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if ((char.IsControl(c) && c is not ('\t' or '\n' or '\f' or '\r')) || c == '\uFFFD' && i < text.Length - 1)
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>Single-byte text: no control characters other than tab, line breaks and form feed, and some non-ASCII bytes.</summary>
    private static bool LooksLikeLatin1(ReadOnlySpan<byte> prefix)
    {
        var high = false;
        foreach (var b in prefix)
        {
            if ((b < 0x20 && b is not (0x09 or 0x0A or 0x0C or 0x0D)) || b == 0x7F)
            {
                return false;
            }
            high |= b >= 0x80;
        }
        return high;
    }

    private static bool LooksLikeText(ReadOnlySpan<byte> prefix)
    {
        if (prefix.IsEmpty || prefix.Contains((byte)0))
        {
            return prefix.IsEmpty;
        }
        // The prefix may end mid-sequence; tolerate up to 3 trailing bytes of an incomplete character.
        for (var trim = 0; trim <= Math.Min(3, prefix.Length - 1); trim++)
        {
            if (Utf8.IsValid(prefix[..^trim]))
            {
                return true;
            }
        }
        return false;
    }
}
