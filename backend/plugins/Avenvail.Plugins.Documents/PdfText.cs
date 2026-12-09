using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using UglyToad.PdfPig.Exceptions;

namespace Avenvail.Plugins.Documents;

/// <summary>
/// Reads each page's text layer. A page without text (a scan) is read successfully and adds nothing; a page the
/// parser fails on is counted in <see cref="TextBuilder.UnreadPages"/>, and a PDF with no readable page fails.
/// </summary>
internal static class PdfText
{
    public static void Read(Stream content, TextBuilder output)
    {
        PdfDocument document;
        try
        {
            document = PdfDocument.Open(content, new ParsingOptions { UseLenientParsing = true, SkipMissingFonts = true });
        }
        catch (PdfDocumentEncryptedException e)
        {
            throw new DocumentTextException("The PDF is protected with a password.", e);
        }
        catch (Exception e) when (e is not OperationCanceledException and not OutOfMemoryException)
        {
            throw new DocumentTextException("The PDF could not be read.", e);
        }
        using (document)
        {
            var pages = Math.Min(document.NumberOfPages, DocumentText.MaxPages);
            output.Pages = pages;
            if (document.NumberOfPages > DocumentText.MaxPages)
            {
                output.MarkTruncated();
            }
            Exception? last = null;
            for (var number = 1; number <= pages; number++)
            {
                output.Cancellation.ThrowIfCancellationRequested();
                string text;
                try
                {
                    text = ContentOrderTextExtractor.GetText(document.GetPage(number));
                }
                catch (Exception e) when (e is not OperationCanceledException and not OutOfMemoryException)
                {
                    output.UnreadPages++;
                    last = e;
                    text = "";
                }
                output.Append(text);
                if (number < pages)
                {
                    output.PageBreak();
                }
            }
            if (pages > 0 && output.UnreadPages == pages)
            {
                throw new DocumentTextException(pages == 1 ? "The PDF's page could not be read." : $"None of the PDF's {pages} pages could be read.", last);
            }
        }
    }
}
