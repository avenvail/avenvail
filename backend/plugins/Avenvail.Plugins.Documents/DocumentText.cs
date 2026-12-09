using System.Text;

namespace Avenvail.Plugins.Documents;

public enum DocumentFormat
{
    Pdf,
    Word,
    Spreadsheet,
    Presentation,
    OpenDocument,
    Epub,
    Rtf,
    Html,
    Email,
    Text,
}

/// <param name="Pages">Pages, slides, sheets or chapters read, where the format has them.</param>
/// <param name="UnreadPages">PDF pages that could not be read; their text is missing.</param>
/// <param name="Truncated">Not all of the document's text is included: it had more than <see cref="DocumentText.MaxTextBytes"/>, more pages than are read, or more bytes than are decoded.</param>
public sealed record ExtractedText(string Text, DocumentFormat Format, int? Pages, bool Truncated, int UnreadPages = 0);

public sealed class DocumentTextException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Reads the text a document already contains, with no OCR: PDF text layers, Office Open XML, OpenDocument, EPUB,
/// RTF, HTML, email and plain text. Everything is managed code with bounded reads, so it runs in the core image.
/// </summary>
public static class DocumentText
{
    public const long MaxInputBytes = 100L * 1024 * 1024;
    public const long MaxUnpackedBytes = 200L * 1024 * 1024;
    public const int MaxTextInputBytes = 8 * 1024 * 1024;
    public const int MaxTextBytes = 1024 * 1024;
    public const int MaxPages = 2_000;

    private const string OoxmlPrefix = "application/vnd.openxmlformats-officedocument.";

    public static DocumentFormat? FormatOf(string mimeType, string name)
    {
        var type = mimeType.Split(';', 2)[0].Trim().ToLowerInvariant();
        var extension = Path.GetExtension(name).ToLowerInvariant();
        return type switch
        {
            "application/pdf" => DocumentFormat.Pdf,
            OoxmlPrefix + "wordprocessingml.document" => DocumentFormat.Word,
            OoxmlPrefix + "spreadsheetml.sheet" => DocumentFormat.Spreadsheet,
            OoxmlPrefix + "presentationml.presentation" => DocumentFormat.Presentation,
            "application/vnd.oasis.opendocument.text"
                or "application/vnd.oasis.opendocument.spreadsheet"
                or "application/vnd.oasis.opendocument.presentation" => DocumentFormat.OpenDocument,
            "application/epub+zip" => DocumentFormat.Epub,
            "application/rtf" or "text/rtf" => DocumentFormat.Rtf,
            "text/html" or "application/xhtml+xml" => DocumentFormat.Html,
            "message/rfc822" => DocumentFormat.Email,
            "text/plain" when extension == ".eml" => DocumentFormat.Email,
            "text/plain" or "text/markdown" or "text/csv" or "text/tab-separated-values" => DocumentFormat.Text,
            _ => null,
        };
    }

    public static bool Supports(string mimeType, string name) => FormatOf(mimeType, name) is not null;

    /// <summary>
    /// Reads the text. <paramref name="ct"/> is checked as the document is read, but a single call into the PDF or
    /// email parser can't be interrupted, so cancelling may take effect only when that call returns.
    /// </summary>
    /// <param name="content">Seekable, starting at position 0.</param>
    public static ExtractedText Extract(Stream content, string mimeType, string name, CancellationToken ct)
    {
        var format = FormatOf(mimeType, name) ?? throw new DocumentTextException($"{mimeType} isn't a document type text can be read from.");
        if (content.CanSeek && content.Length > MaxInputBytes)
        {
            throw new DocumentTextException($"The file is larger than {MaxInputBytes / (1024 * 1024)} MiB.");
        }
        var output = new TextBuilder(ct);
        try
        {
            switch (format)
            {
                case DocumentFormat.Pdf:
                    PdfText.Read(content, output);
                    break;
                case DocumentFormat.Word or DocumentFormat.Spreadsheet or DocumentFormat.Presentation or DocumentFormat.OpenDocument or DocumentFormat.Epub:
                    PackageText.Read(format, content, output);
                    break;
                case DocumentFormat.Rtf:
                    RtfText.Read(PlainText.Decode(content, output), output);
                    break;
                case DocumentFormat.Html:
                    HtmlText.Read(PlainText.Decode(content, output), output);
                    break;
                case DocumentFormat.Email:
                    EmailText.Read(content, output);
                    break;
                default:
                    output.Append(PlainText.Decode(content, output));
                    break;
            }
        }
        catch (TextBuilder.FullException)
        {
        }
        return new ExtractedText(output.ToString(), format, output.Pages, output.Truncated, output.UnreadPages);
    }
}

/// <summary>Collects text up to <see cref="DocumentText.MaxTextBytes"/> UTF-8 bytes, dropping control characters and collapsing blank lines.</summary>
internal sealed class TextBuilder
{
    internal sealed class FullException : Exception;

    private const int TickInterval = 4096;

    private readonly StringBuilder _text = new();
    private int _bytes;
    private int _ticks;

    public TextBuilder(CancellationToken ct = default) => Cancellation = ct;

    public CancellationToken Cancellation { get; }

    public int? Pages { get; set; }

    public int UnreadPages { get; set; }

    public bool Truncated { get; private set; }
    private int _newlines = 2;
    private bool _space;

    public void Append(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }
        foreach (var c in text)
        {
            Append(c);
        }
    }

    public void Append(char c)
    {
        if (c == '\r')
        {
            return;
        }
        if (c == '\n')
        {
            if (_newlines == 0)
            {
                Line();
            }
            else
            {
                Paragraph();
            }
            return;
        }
        if (c is ' ' or '\t' or ' ' || char.IsWhiteSpace(c))
        {
            _space = c != '\t' || _space;
            if (c == '\t' && _newlines == 0)
            {
                Put('\t');
                _space = false;
            }
            return;
        }
        if (char.IsControl(c) || c == '￾' || c == '￿')
        {
            return;
        }
        if (_space && _newlines == 0 && _text.Length > 0 && _text[^1] != '\t')
        {
            Put(' ');
        }
        _space = false;
        Put(c);
        _newlines = 0;
    }

    public void MarkTruncated() => Truncated = true;

    /// <summary>Call in every parsing loop: checks for cancellation now and then.</summary>
    public void Tick()
    {
        if (++_ticks >= TickInterval)
        {
            _ticks = 0;
            Cancellation.ThrowIfCancellationRequested();
        }
    }

    /// <summary>Ends the current line, if it has anything on it.</summary>
    public void Line()
    {
        _space = false;
        if (_newlines == 0)
        {
            Put('\n');
            _newlines = 1;
        }
    }

    /// <summary>
    /// Ends the page with a form feed on its own line, after every page including the last, which search uses to tell
    /// which page a match is on (a one-page PDF's text ends with one too).
    /// </summary>
    public void PageBreak()
    {
        Line();
        _space = false;
        Put('\f');
        Put('\n');
        _newlines = 2;
    }

    /// <summary>Ends the current line and leaves one blank line.</summary>
    public void Paragraph()
    {
        Line();
        _space = false;
        if (_newlines == 1)
        {
            Put('\n');
            _newlines = 2;
        }
    }

    private void Put(char c)
    {
        var size = c < 0x80 ? 1 : c < 0x800 ? 2 : char.IsSurrogate(c) ? 2 : 3;
        if (_bytes + size > DocumentText.MaxTextBytes || (char.IsHighSurrogate(c) && _bytes + 4 > DocumentText.MaxTextBytes))
        {
            Truncated = true;
            throw new FullException();
        }
        _bytes += size;
        _text.Append(c);
        Tick();
    }

    public override string ToString() => TextLimits.TrimKeepingPages(_text.ToString());
}
