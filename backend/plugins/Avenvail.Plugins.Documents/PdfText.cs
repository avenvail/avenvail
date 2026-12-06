using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using UglyToad.PdfPig.Exceptions;

namespace Avenvail.Plugins.Documents;

internal static class PdfText
{
    public static int Read(Stream content, TextBuilder output, CancellationToken ct)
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
            for (var number = 1; number <= pages; number++)
            {
                ct.ThrowIfCancellationRequested();
                string text;
                try
                {
                    text = ContentOrderTextExtractor.GetText(document.GetPage(number));
                }
                catch (Exception e) when (e is not OperationCanceledException and not OutOfMemoryException)
                {
                    continue;
                }
                output.Append(text);
                output.Paragraph();
            }
            if (document.NumberOfPages > DocumentText.MaxPages)
            {
                output.MarkTruncated();
            }
            return pages;
        }
    }
}
