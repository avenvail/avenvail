using System.Runtime.InteropServices;
using SkiaSharp;

namespace Avenvail.Plugins.Documents;

/// <summary>Makes a WebP thumbnail of a PDF's first page. Password-protected PDFs get none.</summary>
public sealed class PdfThumbnailProcessor : IFileProcessor
{
    public const int MaxEdge = 800;
    public const long MaxPixels = 4_000_000;
    public static readonly TimeSpan TimeLimit = TimeSpan.FromSeconds(30);
    private const int Quality = 80;

    public string Id => "avenvail.documents.pdf-thumbnail";

    public int Version => 1;

    public ProcessorInfo Info => new("PDF thumbnails", "Makes a preview of the first page of PDF files.", MaxInputBytes: DocumentText.MaxInputBytes);

    public bool Accepts(ProcessorFile file) => file.MimeType == "application/pdf" && file.Size <= DocumentText.MaxInputBytes;

    public async Task<ProcessorResult> ProcessAsync(ProcessorFile file, Stream content, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var copy = new MemoryStream(BufferSize(content, file.Size));
        await content.CopyToAsync(copy, ct);
        var bytes = copy.GetBuffer().AsSpan(0, (int)copy.Length);
        PdfPageImage page;
        try
        {
            page = Pdfium.RenderPage(bytes, 0, MaxEdge, MaxPixels, TimeLimit, ct);
        }
        catch (PdfRenderException e) when (e.PasswordProtected)
        {
            return new ProcessorResult();
        }
        catch (PdfRenderException e)
        {
            throw new PermanentJobException(e.Message, e);
        }

        var result = new ProcessorResult();
        result.Derivatives.Add(new DerivativeOutput(DerivativeKinds.Thumbnail, "image/webp", EncodeWebp(page), page.Width, page.Height));
        return result;
    }

    internal static byte[] EncodeWebp(PdfPageImage page)
    {
        var info = new SKImageInfo(page.Width, page.Height, SKColorType.Bgra8888, SKAlphaType.Opaque);
        var handle = GCHandle.Alloc(page.Bgra, GCHandleType.Pinned);
        try
        {
            using var pixmap = new SKPixmap(info, handle.AddrOfPinnedObject(), page.Width * 4);
            using var image = SKImage.FromPixels(pixmap);
            using var data = image.Encode(SKEncodedImageFormat.Webp, Quality) ?? throw new InvalidOperationException("WebP encoding failed.");
            return data.ToArray();
        }
        finally
        {
            handle.Free();
        }
    }

    /// <summary>The whole PDF in one allocation, so a large file doesn't also leave the halves a growing buffer copies through.</summary>
    internal static int BufferSize(Stream content, long size)
    {
        var length = content.CanSeek ? content.Length - content.Position : size;
        return (int)Math.Clamp(length, 0, DocumentText.MaxInputBytes);
    }
}
