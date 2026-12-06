using System.IO.Compression;
using System.Text.RegularExpressions;
using System.Xml;

namespace Avenvail.Plugins.Documents;

/// <summary>Reads zip-based documents: Office Open XML, OpenDocument and EPUB, with a cap on unpacked bytes.</summary>
internal static partial class PackageText
{
    public const int MaxEntries = 10_000;

    private static readonly XmlRules Word = new(TextOnly: true,
        Text: ["t"], Paragraph: ["p"], Break: ["br", "cr"], Tab: ["tab"], Skip: ["pPr", "delText", "instrText", "rPr"]);

    private static readonly XmlRules Slide = new(TextOnly: true,
        Text: ["t"], Paragraph: ["p"], Break: ["br"], Tab: [], Skip: ["rPr", "pPr", "endParaRPr"]);

    private static readonly XmlRules OpenDocument = new(TextOnly: false,
        Text: [], Paragraph: ["p", "h"], Break: ["line-break"], Tab: ["tab"],
        Skip: ["automatic-styles", "font-face-decls", "styles", "scripts", "forms", "tracked-changes"],
        Space: "s", Cell: "table-cell", Row: "table-row");

    public static int? Read(DocumentFormat format, Stream content, TextBuilder output, CancellationToken ct)
    {
        ZipArchive zip;
        try
        {
            zip = new ZipArchive(content, ZipArchiveMode.Read, leaveOpen: true);
            if (zip.Entries.Count > MaxEntries)
            {
                throw new DocumentTextException($"The document has more than {MaxEntries} parts.");
            }
        }
        catch (InvalidDataException e)
        {
            throw new DocumentTextException("The document isn't a valid zip package.", e);
        }
        using (zip)
        {
            var budget = new Budget(DocumentText.MaxUnpackedBytes);
            try
            {
                return format switch
                {
                    DocumentFormat.Word => ReadWord(zip, budget, output, ct),
                    DocumentFormat.Spreadsheet => SpreadsheetText.Read(zip, budget, output, ct),
                    DocumentFormat.Presentation => ReadSlides(zip, budget, output, ct),
                    DocumentFormat.OpenDocument => ReadOpenDocument(zip, budget, output),
                    _ => ReadEpub(zip, budget, output, ct),
                };
            }
            catch (Exception e) when (e is XmlException or InvalidDataException)
            {
                throw new DocumentTextException("The document is damaged and could not be read.", e);
            }
        }
    }

    private static int? ReadWord(ZipArchive zip, Budget budget, TextBuilder output, CancellationToken ct)
    {
        var body = zip.GetEntry("word/document.xml") ?? throw new DocumentTextException("The document has no body.");
        Walk(body, budget, Word, output);
        foreach (var part in new[] { "word/footnotes.xml", "word/endnotes.xml" })
        {
            ct.ThrowIfCancellationRequested();
            if (zip.GetEntry(part) is { } entry)
            {
                output.Paragraph();
                Walk(entry, budget, Word, output);
            }
        }
        return null;
    }

    private static int? ReadSlides(ZipArchive zip, Budget budget, TextBuilder output, CancellationToken ct)
    {
        var slides = Numbered(zip, SlidePattern());
        foreach (var slide in slides)
        {
            ct.ThrowIfCancellationRequested();
            Walk(slide.Entry, budget, Slide, output);
            if (zip.GetEntry($"ppt/notesSlides/notesSlide{slide.Number}.xml") is { } notes)
            {
                output.Line();
                Walk(notes, budget, Slide, output);
            }
            output.Paragraph();
        }
        return slides.Count;
    }

    private static int? ReadOpenDocument(ZipArchive zip, Budget budget, TextBuilder output)
    {
        var body = zip.GetEntry("content.xml") ?? throw new DocumentTextException("The document has no content.");
        Walk(body, budget, OpenDocument, output);
        return null;
    }

    private static int? ReadEpub(ZipArchive zip, Budget budget, TextBuilder output, CancellationToken ct)
    {
        var chapters = EpubChapters(zip, budget);
        foreach (var chapter in chapters)
        {
            ct.ThrowIfCancellationRequested();
            using var stream = budget.Open(chapter);
            HtmlText.Read(PlainText.Decode(stream), output);
            output.Paragraph();
        }
        return chapters.Count;
    }

    /// <summary>The spine's documents in reading order, or every XHTML part by name when the package has no usable spine.</summary>
    private static List<ZipArchiveEntry> EpubChapters(ZipArchive zip, Budget budget)
    {
        string? opfPath = null;
        if (zip.GetEntry("META-INF/container.xml") is { } container)
        {
            using var reader = budget.Xml(container);
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "rootfile")
                {
                    opfPath = reader.GetAttribute("full-path");
                    break;
                }
            }
        }
        var chapters = new List<ZipArchiveEntry>();
        if (opfPath is not null && zip.GetEntry(opfPath) is { } opf)
        {
            var folder = opfPath.Contains('/') ? opfPath[..(opfPath.LastIndexOf('/') + 1)] : "";
            var manifest = new Dictionary<string, string>();
            var spine = new List<string>();
            using (var reader = budget.Xml(opf))
            {
                while (reader.Read())
                {
                    if (reader.NodeType != XmlNodeType.Element)
                    {
                        continue;
                    }
                    if (reader.LocalName == "item" && reader.GetAttribute("id") is { } id && reader.GetAttribute("href") is { } href)
                    {
                        manifest[id] = href;
                    }
                    else if (reader.LocalName == "itemref" && reader.GetAttribute("idref") is { } idref)
                    {
                        spine.Add(idref);
                    }
                }
            }
            foreach (var idref in spine)
            {
                if (manifest.TryGetValue(idref, out var href) && zip.GetEntry(folder + Uri.UnescapeDataString(href.Split('#')[0])) is { } entry)
                {
                    chapters.Add(entry);
                }
            }
        }
        if (chapters.Count == 0)
        {
            chapters.AddRange(zip.Entries
                .Where(e => e.FullName.EndsWith(".xhtml", StringComparison.OrdinalIgnoreCase) || e.FullName.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
                .OrderBy(e => e.FullName, StringComparer.Ordinal));
        }
        return chapters;
    }

    internal static List<(int Number, ZipArchiveEntry Entry)> Numbered(ZipArchive zip, Regex pattern) =>
        [.. zip.Entries
            .Select(e => (Match: pattern.Match(e.FullName), Entry: e))
            .Where(x => x.Match.Success)
            .Select(x => (int.Parse(x.Match.Groups[1].ValueSpan, System.Globalization.CultureInfo.InvariantCulture), x.Entry))
            .OrderBy(x => x.Item1)];

    internal static void Walk(ZipArchiveEntry entry, Budget budget, XmlRules rules, TextBuilder output)
    {
        using var reader = budget.Xml(entry);
        var inText = 0;
        var read = true;
        while (!read || reader.Read())
        {
            read = true;
            if (reader.EOF)
            {
                break;
            }
            switch (reader.NodeType)
            {
                case XmlNodeType.Element:
                    var name = reader.LocalName;
                    if (rules.Skip.Contains(name))
                    {
                        if (!reader.IsEmptyElement)
                        {
                            reader.Skip();
                            read = false;
                        }
                        break;
                    }
                    if (rules.Break.Contains(name))
                    {
                        output.Line();
                    }
                    else if (rules.Tab.Contains(name))
                    {
                        output.Append('\t');
                    }
                    else if (name == rules.Space)
                    {
                        var count = int.TryParse(reader.GetAttribute("c", reader.NamespaceURI), out var c) ? Math.Clamp(c, 1, 100) : 1;
                        output.Append(new string(' ', count));
                    }
                    else if (rules.Text.Contains(name) && !reader.IsEmptyElement)
                    {
                        inText++;
                    }
                    else if (reader.IsEmptyElement && rules.Paragraph.Contains(name))
                    {
                        output.Line();
                    }
                    break;
                case XmlNodeType.EndElement:
                    var end = reader.LocalName;
                    if (rules.Text.Contains(end))
                    {
                        inText = Math.Max(0, inText - 1);
                    }
                    else if (rules.Paragraph.Contains(end) || end == rules.Row)
                    {
                        output.Line();
                    }
                    else if (end == rules.Cell)
                    {
                        output.Append('\t');
                    }
                    break;
                case XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.SignificantWhitespace or XmlNodeType.Whitespace:
                    if (inText > 0 || (!rules.TextOnly && reader.NodeType is XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.SignificantWhitespace))
                    {
                        output.Append(reader.Value);
                    }
                    break;
            }
        }
    }

    [GeneratedRegex(@"^ppt/slides/slide(\d{1,5})\.xml$")]
    private static partial Regex SlidePattern();
}

/// <param name="TextOnly">Only character data inside <paramref name="Text"/> elements is text; otherwise all character data is.</param>
internal sealed record XmlRules(
    bool TextOnly,
    HashSet<string> Text,
    HashSet<string> Paragraph,
    HashSet<string> Break,
    HashSet<string> Tab,
    HashSet<string> Skip,
    string? Space = null,
    string? Cell = null,
    string? Row = null);

/// <summary>Counts bytes unpacked across a package's parts and stops reading past the limit, so a zip bomb can't exhaust memory or time.</summary>
internal sealed class Budget(long limit)
{
    private static readonly XmlReaderSettings Settings = new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        IgnoreComments = true,
        IgnoreProcessingInstructions = true,
        CloseInput = true,
        MaxCharactersInDocument = DocumentText.MaxUnpackedBytes,
    };

    private long _left = limit;

    public Stream Open(ZipArchiveEntry entry) => new BudgetStream(entry.Open(), this);

    public XmlReader Xml(ZipArchiveEntry entry) => XmlReader.Create(Open(entry), Settings);

    private void Spend(int bytes)
    {
        _left -= bytes;
        if (_left < 0)
        {
            throw new DocumentTextException($"The document unpacks to more than {DocumentText.MaxUnpackedBytes / (1024 * 1024)} MiB.");
        }
    }

    private sealed class BudgetStream(Stream inner, Budget budget) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = inner.Read(buffer, offset, count);
            budget.Spend(read);
            return read;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
