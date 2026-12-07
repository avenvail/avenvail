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

    public const string RelationshipsNamespace = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";

    public static void Read(DocumentFormat format, Stream content, TextBuilder output)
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
            var budget = new Budget(DocumentText.MaxUnpackedBytes, output.Cancellation);
            try
            {
                switch (format)
                {
                    case DocumentFormat.Word:
                        ReadWord(zip, budget, output);
                        break;
                    case DocumentFormat.Spreadsheet:
                        SpreadsheetText.Read(zip, budget, output);
                        break;
                    case DocumentFormat.Presentation:
                        ReadSlides(zip, budget, output);
                        break;
                    case DocumentFormat.OpenDocument:
                        ReadOpenDocument(zip, budget, output);
                        break;
                    default:
                        ReadEpub(zip, budget, output);
                        break;
                }
            }
            catch (Exception e) when (e is XmlException or InvalidDataException)
            {
                throw new DocumentTextException("The document is damaged and could not be read.", e);
            }
        }
    }

    private static void ReadWord(ZipArchive zip, Budget budget, TextBuilder output)
    {
        var body = zip.GetEntry("word/document.xml") ?? throw new DocumentTextException("The document has no body.");
        Walk(body, budget, Word, output);
        foreach (var part in new[] { "word/footnotes.xml", "word/endnotes.xml" })
        {
            if (zip.GetEntry(part) is { } entry)
            {
                output.Paragraph();
                Walk(entry, budget, Word, output);
            }
        }
    }

    private static void ReadSlides(ZipArchive zip, Budget budget, TextBuilder output)
    {
        var slides = SlidesInOrder(zip, budget);
        output.Pages = slides.Count;
        foreach (var slide in slides)
        {
            Walk(slide, budget, Slide, output);
            if (RelatedPart(zip, budget, slide.FullName, "/notesSlide") is { } notes)
            {
                output.Line();
                Walk(notes, budget, Slide, output);
            }
            output.Paragraph();
        }
    }

    /// <summary>The slides in presentation.xml's order, or by file number when the package has no usable list.</summary>
    internal static List<ZipArchiveEntry> SlidesInOrder(ZipArchive zip, Budget budget)
    {
        var slides = new List<ZipArchiveEntry>();
        if (zip.GetEntry("ppt/presentation.xml") is { } presentation)
        {
            var relationships = Relationships(zip, budget, presentation.FullName);
            using var reader = budget.Xml(presentation);
            while (reader.Read())
            {
                budget.Tick();
                if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "sldId"
                    && reader.GetAttribute("id", RelationshipsNamespace) is { } id
                    && relationships.TryGetValue(id, out var target) && zip.GetEntry(target.Path) is { } entry)
                {
                    slides.Add(entry);
                }
            }
        }
        if (slides.Count == 0)
        {
            slides.AddRange(Numbered(zip, SlidePattern()).Select(s => s.Entry));
        }
        return slides;
    }

    private static void ReadOpenDocument(ZipArchive zip, Budget budget, TextBuilder output)
    {
        var body = zip.GetEntry("content.xml") ?? throw new DocumentTextException("The document has no content.");
        Walk(body, budget, OpenDocument, output);
    }

    private static void ReadEpub(ZipArchive zip, Budget budget, TextBuilder output)
    {
        var chapters = EpubChapters(zip, budget);
        output.Pages = chapters.Count;
        foreach (var chapter in chapters)
        {
            using var stream = budget.Open(chapter);
            HtmlText.Read(PlainText.Decode(stream, output), output);
            output.Paragraph();
        }
    }

    /// <summary>A part's relationships by id, with each target resolved to a path in the package.</summary>
    internal static Dictionary<string, (string Type, string Path)> Relationships(ZipArchive zip, Budget budget, string part)
    {
        var folder = part.Contains('/') ? part[..part.LastIndexOf('/')] : "";
        var relsPath = (folder.Length > 0 ? folder + "/" : "") + "_rels/" + part[(part.LastIndexOf('/') + 1)..] + ".rels";
        var result = new Dictionary<string, (string, string)>();
        if (zip.GetEntry(relsPath) is not { } rels)
        {
            return result;
        }
        using var reader = budget.Xml(rels);
        while (reader.Read())
        {
            budget.Tick();
            if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "Relationship"
                && reader.GetAttribute("TargetMode") != "External"
                && reader.GetAttribute("Id") is { } id && reader.GetAttribute("Target") is { } target)
            {
                result[id] = (reader.GetAttribute("Type") ?? "", Resolve(folder, target));
            }
        }
        return result;
    }

    internal static string Resolve(string folder, string target)
    {
        var parts = new List<string>();
        if (!target.StartsWith('/'))
        {
            parts.AddRange(folder.Split('/', StringSplitOptions.RemoveEmptyEntries));
        }
        foreach (var segment in Uri.UnescapeDataString(target.Split('#')[0]).Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == "..")
            {
                if (parts.Count > 0)
                {
                    parts.RemoveAt(parts.Count - 1);
                }
            }
            else if (segment != ".")
            {
                parts.Add(segment);
            }
        }
        return string.Join('/', parts);
    }

    private static ZipArchiveEntry? RelatedPart(ZipArchive zip, Budget budget, string part, string typeSuffix) =>
        Relationships(zip, budget, part).Values
            .Where(r => r.Type.EndsWith(typeSuffix, StringComparison.Ordinal))
            .Select(r => zip.GetEntry(r.Path))
            .FirstOrDefault(e => e is not null);

    /// <summary>The spine's documents in reading order, or every XHTML part by name when the package has no usable spine.</summary>
    private static List<ZipArchiveEntry> EpubChapters(ZipArchive zip, Budget budget)
    {
        string? opfPath = null;
        if (zip.GetEntry("META-INF/container.xml") is { } container)
        {
            using var reader = budget.Xml(container);
            while (reader.Read())
            {
                budget.Tick();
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
                    budget.Tick();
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
            budget.Tick();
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
internal sealed class Budget(long limit, CancellationToken ct = default)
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
    private int _ticks;

    /// <summary>Checks for cancellation now and then; call it in every parsing loop.</summary>
    public void Tick()
    {
        if (++_ticks >= 4096)
        {
            _ticks = 0;
            ct.ThrowIfCancellationRequested();
        }
    }

    public Stream Open(ZipArchiveEntry entry) => new BudgetStream(entry.Open(), this);

    public XmlReader Xml(ZipArchiveEntry entry) => XmlReader.Create(Open(entry), Settings);

    private void Spend(int bytes)
    {
        ct.ThrowIfCancellationRequested();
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
