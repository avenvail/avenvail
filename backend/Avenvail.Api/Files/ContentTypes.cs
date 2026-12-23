using System.Buffers.Binary;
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
    public const string Email = "message/rfc822";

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
        "video/mp4", "video/webm", "audio/mpeg", "audio/ogg", "audio/wav", "audio/flac", "audio/mp4", "audio/aac",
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
        if (MediaType(prefix, fileName) is { } media) return media;
        var utf16 = Utf16Charset(prefix);
        if (utf16 is null && prefix.Length > 1 && prefix[0] == 0xFF && (prefix[1] & 0xF6) == 0xF0) return "audio/aac";
        if (utf16 is null && (prefix.StartsWith("ID3"u8) || (prefix.Length > 1 && prefix[0] == 0xFF && (prefix[1] & 0xE0) == 0xE0))) return "audio/mpeg";
        if (prefix.StartsWith((ReadOnlySpan<byte>)[0x1A, 0x45, 0xDF, 0xA3]))
        {
            return Path.GetExtension(fileName).ToLowerInvariant() switch
            {
                ".webm" => "video/webm",
                ".mka" => "audio/x-matroska",
                _ => "video/x-matroska",
            };
        }
        if (prefix.Length >= 12 && prefix[4..8].SequenceEqual("ftyp"u8))
        {
            var brand = prefix[8..12];
            if (brand.SequenceEqual("avif"u8) || brand.SequenceEqual("avis"u8)) return "image/avif";
            if (brand.SequenceEqual("M4A "u8) || brand.SequenceEqual("M4B "u8)) return "audio/mp4";
            if (Path.GetExtension(fileName).ToLowerInvariant() is ".m4a" or ".m4b") return "audio/mp4";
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
        var email = extension.Equals(".eml", StringComparison.OrdinalIgnoreCase);
        if (LooksLikeText(prefix))
        {
            return email ? Email : PlainText;
        }
        if (LooksLikeLatin1(prefix))
        {
            return email ? Email : Latin1Text;
        }
        return OctetStream;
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

    private static readonly byte[] AsfHeader = [0x30, 0x26, 0xB2, 0x75, 0x8E, 0x66, 0xCF, 0x11, 0xA6, 0xD9, 0x00, 0xAA, 0x00, 0x62, 0xCE, 0x6C];
    private static readonly byte[] Wave64Header = [(byte)'r', (byte)'i', (byte)'f', (byte)'f', 0x2E, 0x91, 0xCF, 0x11, 0xA5, 0xD6, 0x28, 0xDB, 0x04, 0xC1, 0x00, 0x00];

    /// <summary>
    /// The other video and audio containers the media worker reads, so their files reach it. Signatures made of printable
    /// characters also check the header's binary fields and that the start isn't text, so a note that begins
    /// "MAC address" stays text.
    /// </summary>
    private static string? MediaType(ReadOnlySpan<byte> prefix, string fileName)
    {
        if (IsRiff(prefix, "AVI "u8) && !LooksLikeText(prefix)) return "video/x-msvideo";
        if (prefix.Length >= 9 && prefix.StartsWith("FLV\u0001"u8) && (prefix[4] & 0xFA) == 0 && prefix[5..9].SequenceEqual((ReadOnlySpan<byte>)[0, 0, 0, 9])) return "video/x-flv";
        if (prefix.StartsWith(AsfHeader))
        {
            return Path.GetExtension(fileName).Equals(".wma", StringComparison.OrdinalIgnoreCase) ? "audio/x-ms-wma" : "video/x-ms-asf";
        }
        if (prefix.StartsWith((ReadOnlySpan<byte>)[0x00, 0x00, 0x01, 0xBA]) || prefix.StartsWith((ReadOnlySpan<byte>)[0x00, 0x00, 0x01, 0xB3])) return "video/mpeg";
        if (prefix.Length > 376 && prefix[0] == 0x47 && prefix[188] == 0x47 && prefix[376] == 0x47 && !LooksLikeText(prefix)) return "video/mp2t";
        if (prefix.Length >= 12 && prefix.StartsWith("FORM"u8) && (prefix[8..12].SequenceEqual("AIFF"u8) || prefix[8..12].SequenceEqual("AIFC"u8))
            && !LooksLikeText(prefix)) return "audio/aiff";
        if (prefix.StartsWith("caff\0\u0001\0\0"u8)) return "audio/x-caf";
        if (prefix.Length >= 10 && prefix.StartsWith("wvpk"u8) && BinaryPrimitives.ReadUInt16LittleEndian(prefix[8..]) is >= 0x402 and <= 0x410 && !LooksLikeText(prefix)) return "audio/x-wavpack";
        if (prefix.Length >= 6 && prefix.StartsWith("MAC "u8) && BinaryPrimitives.ReadUInt16LittleEndian(prefix[4..]) is >= 3800 and <= 4200 && !LooksLikeText(prefix)) return "audio/x-ape";
        if ((prefix.StartsWith("#!AMR\n"u8) || prefix.StartsWith("#!AMR-WB\n"u8)) && !LooksLikeText(prefix)) return "audio/amr";
        if (prefix.StartsWith(Wave64Header)) return "audio/x-w64";
        if (prefix.StartsWith((ReadOnlySpan<byte>)[0x1F, 0x07, 0x00, 0x3F]) || prefix.StartsWith((ReadOnlySpan<byte>)[0x1F, 0x07, 0x00, 0xBF])) return "video/x-dv";
        return null;
    }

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
