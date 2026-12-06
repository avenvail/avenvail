using System.IO.Compression;
using System.Text;
using Avenvail.Plugins.Documents;

namespace Avenvail.Tests;

public sealed class DocumentTextTests
{
    private static ExtractedText Extract(byte[] bytes, string mimeType, string name)
    {
        using var stream = new MemoryStream(bytes);
        return DocumentText.Extract(stream, mimeType, name, CancellationToken.None);
    }

    private static ExtractedText Extract(string text, string mimeType, string name) => Extract(Encoding.UTF8.GetBytes(text), mimeType, name);

    [Theory]
    [InlineData("application/pdf", "a.pdf", DocumentFormat.Pdf)]
    [InlineData(TestDocuments.Docx, "a.docx", DocumentFormat.Word)]
    [InlineData(TestDocuments.Xlsx, "a.xlsx", DocumentFormat.Spreadsheet)]
    [InlineData(TestDocuments.Pptx, "a.pptx", DocumentFormat.Presentation)]
    [InlineData("application/vnd.oasis.opendocument.text", "a.odt", DocumentFormat.OpenDocument)]
    [InlineData("application/epub+zip", "a.epub", DocumentFormat.Epub)]
    [InlineData("application/rtf", "a.rtf", DocumentFormat.Rtf)]
    [InlineData("text/html", "a.html", DocumentFormat.Html)]
    [InlineData("text/plain; charset=utf-8", "mail.EML", DocumentFormat.Email)]
    [InlineData("text/plain; charset=utf-8", "notes.md", DocumentFormat.Text)]
    [InlineData("text/plain; charset=utf-8", "data.csv", DocumentFormat.Text)]
    [InlineData("image/png", "a.png", null)]
    [InlineData("application/zip", "a.zip", null)]
    [InlineData("application/msword", "a.doc", null)]
    public void Formats_come_from_the_detected_type(string mimeType, string name, DocumentFormat? expected) =>
        Assert.Equal(expected, DocumentText.FormatOf(mimeType, name));

    [Fact]
    public void Reads_each_page_of_a_pdf_text_layer()
    {
        var result = Extract(TestDocuments.Pdf("Quarterly report\nRevenue grew 12 percent", "Second page about invoices"), "application/pdf", "report.pdf");

        Assert.Equal(2, result.Pages);
        Assert.Contains("Quarterly report", result.Text);
        Assert.Contains("Revenue grew 12 percent", result.Text);
        Assert.Contains("Second page about invoices", result.Text);
        Assert.True(result.Text.IndexOf("Quarterly", StringComparison.Ordinal) < result.Text.IndexOf("Second", StringComparison.Ordinal));
        Assert.False(result.Truncated);
    }

    [Fact]
    public void A_pdf_without_a_text_layer_has_no_text()
    {
        var result = Extract(TestDocuments.Pdf(""), "application/pdf", "scan.pdf");

        Assert.Equal("", result.Text);
        Assert.Equal(1, result.Pages);
    }

    [Fact]
    public void A_damaged_pdf_says_so()
    {
        var e = Assert.Throws<DocumentTextException>(() => Extract("%PDF-1.7\nnot really a pdf", "application/pdf", "broken.pdf"));
        Assert.Equal("The PDF could not be read.", e.Message);
    }

    [Fact]
    public void Reads_word_paragraphs_tabs_and_footnotes_but_not_deleted_text_or_field_codes()
    {
        var body = """
            <w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body>
            <w:p><w:pPr><w:tabs><w:tab w:val="left" w:pos="720"/></w:tabs></w:pPr><w:r><w:t>Name</w:t></w:r><w:r><w:tab/><w:t>Brendan</w:t></w:r></w:p>
            <w:p><w:r><w:t xml:space="preserve">Kept </w:t></w:r><w:del><w:r><w:delText>removed words</w:delText></w:r></w:del><w:r><w:instrText> PAGE </w:instrText></w:r><w:r><w:t>text</w:t><w:br/><w:t>next line</w:t></w:r></w:p>
            <w:p/>
            <w:p><w:r><w:t>Last &amp; final</w:t></w:r></w:p>
            </w:body></w:document>
            """;
        var footnotes = """<w:footnotes xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:footnote><w:p><w:r><w:t>A footnote</w:t></w:r></w:p></w:footnote></w:footnotes>""";
        var result = Extract(TestDocuments.Zip(("word/document.xml", body), ("word/footnotes.xml", footnotes)), TestDocuments.Docx, "letter.docx");

        Assert.Equal("Name\tBrendan\nKept text\nnext line\nLast & final\n\nA footnote", result.Text);
        Assert.Equal(DocumentFormat.Word, result.Format);
    }

    [Fact]
    public void Reads_spreadsheet_sheets_in_workbook_order_with_shared_and_inline_strings()
    {
        var workbook = """
            <workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships">
            <sheets><sheet name="Summary" sheetId="2" r:id="rId2"/><sheet name="Expenses" sheetId="1" r:id="rId1"/></sheets></workbook>
            """;
        var rels = """
            <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
            <Relationship Id="rId1" Type="worksheet" Target="worksheets/sheet1.xml"/><Relationship Id="rId2" Type="worksheet" Target="/xl/worksheets/sheet2.xml"/></Relationships>
            """;
        var strings = """<sst xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><si><t>Item</t></si><si><r><t>Hotel </t></r><r><t>Berlin</t></r><rPh><t>ignored</t></rPh></si></sst>""";
        var expenses = """
            <worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><sheetData>
            <row r="1"><c r="A1" t="s"><v>0</v></c><c r="B1" t="inlineStr"><is><t>Cost</t></is></c></row>
            <row r="2"><c r="A2" t="s"><v>1</v></c><c r="B2"><f>SUM(1,2)</f><v>129.5</v></c><c r="C2" t="b"><v>1</v></c><c r="D2" t="e"><v>#DIV/0!</v></c></row>
            </sheetData></worksheet>
            """;
        var summary = """<worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><sheetData><row><c t="str"><v>Total</v></c></row></sheetData></worksheet>""";
        var result = Extract(TestDocuments.Zip(
            ("xl/workbook.xml", workbook), ("xl/_rels/workbook.xml.rels", rels), ("xl/sharedStrings.xml", strings),
            ("xl/worksheets/sheet1.xml", expenses), ("xl/worksheets/sheet2.xml", summary)), TestDocuments.Xlsx, "budget.xlsx");

        Assert.Equal("Summary\nTotal\n\nExpenses\nItem\tCost\nHotel Berlin\t129.5\tTRUE", result.Text);
        Assert.Equal(2, result.Pages);
    }

    [Fact]
    public void Reads_slides_in_number_order_with_their_notes()
    {
        static string Slide(string text) =>
            $"""<p:sld xmlns:p="http://schemas.openxmlformats.org/presentationml/2006/main" xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main"><p:cSld><p:spTree><p:sp><p:txBody><a:p><a:r><a:rPr lang="en-US"/><a:t>{text}</a:t></a:r></a:p></p:txBody></p:sp></p:spTree></p:cSld></p:sld>""";
        var result = Extract(TestDocuments.Zip(
            ("ppt/slides/slide10.xml", Slide("Tenth")), ("ppt/slides/slide2.xml", Slide("Second")), ("ppt/slides/slide1.xml", Slide("First")),
            ("ppt/notesSlides/notesSlide2.xml", Slide("Speaker note"))), TestDocuments.Pptx, "deck.pptx");

        Assert.Equal("First\n\nSecond\nSpeaker note\n\nTenth", result.Text);
        Assert.Equal(3, result.Pages);
    }

    [Fact]
    public void Reads_opendocument_text_with_spaces_tabs_and_line_breaks()
    {
        var content = """
            <office:document-content xmlns:office="urn:oasis:names:tc:opendocument:xmlns:office:1.0" xmlns:text="urn:oasis:names:tc:opendocument:xmlns:text:1.0" xmlns:style="urn:oasis:names:tc:opendocument:xmlns:style:1.0">
            <office:automatic-styles><style:style style:name="P1">hidden style</style:style></office:automatic-styles>
            <office:body><office:text><text:h>Minutes</text:h><text:p>Two<text:s text:c="2"/>spaces<text:tab/>tab<text:line-break/>broken</text:p><text:p/><text:p>End</text:p></office:text></office:body></office:document-content>
            """;
        var result = Extract(TestDocuments.Zip(("mimetype", "application/vnd.oasis.opendocument.text"), ("content.xml", content)), "application/vnd.oasis.opendocument.text", "minutes.odt");

        Assert.Equal("Minutes\nTwo spaces\ttab\nbroken\nEnd", result.Text);
    }

    [Fact]
    public void Reads_epub_chapters_in_spine_order()
    {
        var container = """<container xmlns="urn:oasis:names:tc:opendocument:xmlns:container"><rootfiles><rootfile full-path="OEBPS/book.opf"/></rootfiles></container>""";
        var opf = """
            <package xmlns="http://www.idpf.org/2007/opf"><manifest><item id="a" href="z%20first.xhtml"/><item id="b" href="a-second.xhtml"/></manifest>
            <spine><itemref idref="a"/><itemref idref="b"/></spine></package>
            """;
        var result = Extract(TestDocuments.Zip(
            ("META-INF/container.xml", container), ("OEBPS/book.opf", opf),
            ("OEBPS/a-second.xhtml", "<html><body><p>Chapter two</p></body></html>"),
            ("OEBPS/z first.xhtml", "<html><head><style>p{}</style></head><body><h1>Chapter one</h1><p>It begins.</p></body></html>")), "application/epub+zip", "book.epub");

        Assert.Equal("Chapter one\nIt begins.\n\nChapter two", result.Text);
        Assert.Equal(2, result.Pages);
    }

    [Fact]
    public void Reads_rtf_text_without_tables_of_fonts_or_pictures()
    {
        var rtf = """{\rtf1\ansi\uc1{\fonttbl{\f0 Arial;}}{\colortbl;\red0\green0\blue0;}{\*\generator Writer;}\f0 Caf\'e9 \b bold\b0\par Price: 5EURO?\tab done{\pict 0123abcd}\par}""".Replace("EURO", "\\u8364", StringComparison.Ordinal);
        var result = Extract(rtf, "application/rtf", "note.rtf");

        Assert.Equal("Café bold\nPrice: 5€\tdone", result.Text);
    }

    [Fact]
    public void Reads_html_without_scripts_or_styles()
    {
        var html = """
            <!doctype html><html><head><title>Release notes</title><style>body { color: red }</style><script>var secret = 1;</script></head>
            <body><h1>Version&nbsp;2</h1><p>Fixed <b>search</b> &amp; uploads.</p><table><tr><td>One</td><td>Two</td></tr></table><noscript>Enable JS</noscript></body></html>
            """;
        var result = Extract(html, "text/html", "notes.html");

        Assert.Equal("Release notes\nVersion 2\nFixed search & uploads.\nOne\tTwo", result.Text);
    }

    [Fact]
    public void Reads_an_email_header_body_and_attachment_names()
    {
        var eml = """
            From: Ada <ada@example.com>
            To: Brendan <brendan@example.com>
            Subject: Invoice 48213
            Date: Fri, 04 Dec 2026 10:00:00 +0000
            MIME-Version: 1.0
            Content-Type: multipart/mixed; boundary="b"

            --b
            Content-Type: text/plain; charset=utf-8

            The invoice is attached.
            --b
            Content-Type: application/pdf; name="invoice.pdf"
            Content-Disposition: attachment; filename="invoice.pdf"
            Content-Transfer-Encoding: base64

            JVBERi0=
            --b--
            """;
        var result = Extract(eml.ReplaceLineEndings("\r\n"), "text/plain; charset=utf-8", "invoice.eml");

        Assert.Contains("Subject: Invoice 48213", result.Text);
        Assert.Contains("From: \"Ada\" <ada@example.com>", result.Text);
        Assert.Contains("Date: 2026-12-04 10:00:00Z", result.Text);
        Assert.Contains("The invoice is attached.", result.Text);
        Assert.Contains("Attachments: invoice.pdf", result.Text);
        Assert.DoesNotContain("JVBERi0", result.Text);
    }

    [Fact]
    public void Decodes_text_by_byte_order_mark_and_falls_back_to_latin1()
    {
        Assert.Equal("Grüße", Extract([.. new byte[] { 0xFF, 0xFE }, .. Encoding.Unicode.GetBytes("Grüße")], "text/plain", "a.txt").Text);
        Assert.Equal("Grüße", Extract(Encoding.Latin1.GetBytes("Grüße"), "text/plain", "a.txt").Text);
        Assert.Equal("a,b\n1,2", Extract("a,b\r\n1,2\r\n\r\n\r\n", "text/plain", "a.csv").Text);
    }

    [Fact]
    public void Long_text_is_cut_to_the_attachment_limit_without_splitting_characters()
    {
        var text = string.Concat(Enumerable.Repeat("Grüße 😀 ", 200_000));
        var result = Extract(text, "text/plain", "long.txt");

        Assert.True(result.Truncated);
        Assert.InRange(Encoding.UTF8.GetByteCount(result.Text), DocumentText.MaxTextBytes - 16, DocumentText.MaxTextBytes);
        Assert.False(char.IsHighSurrogate(result.Text[^1]));
    }

    [Fact]
    public void Unpacked_bytes_are_capped_so_a_zip_bomb_stops_early()
    {
        var bytes = TestDocuments.Zip(("word/document.xml", new string('a', 5000)));
        using var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        var budget = new Budget(1000);
        using var stream = budget.Open(zip.GetEntry("word/document.xml")!);

        Assert.Throws<DocumentTextException>(() => stream.CopyTo(Stream.Null));
    }

    [Fact]
    public void Damaged_packages_and_xml_with_doctypes_are_refused()
    {
        Assert.Throws<DocumentTextException>(() => Extract("PK\u0003\u0004 not a zip", TestDocuments.Docx, "a.docx"));
        Assert.Throws<DocumentTextException>(() => Extract(TestDocuments.Zip(("word/other.xml", "<a/>")), TestDocuments.Docx, "a.docx"));
        var entity = """<!DOCTYPE d [<!ENTITY x "boom">]><w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body><w:p><w:r><w:t>&x;</w:t></w:r></w:p></w:body></w:document>""";
        Assert.Throws<DocumentTextException>(() => Extract(TestDocuments.Zip(("word/document.xml", entity)), TestDocuments.Docx, "a.docx"));
    }
}
