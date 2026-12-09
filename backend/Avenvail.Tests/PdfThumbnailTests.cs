using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;
using Avenvail.Api.Jobs;
using Avenvail.Plugins;
using Avenvail.Plugins.Documents;

namespace Avenvail.Tests;

/// <summary>First-page PDF thumbnails rendered with PDFium.</summary>
public sealed class PdfThumbnailTests : IDisposable
{
    private readonly AvenvailFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    private static ProcessorFile Pdf(byte[] bytes) => new(Guid.NewGuid(), "doc.pdf", "application/pdf", bytes.Length);

    private static async Task<ProcessorResult> ProcessAsync(byte[] bytes) =>
        await new PdfThumbnailProcessor().ProcessAsync(Pdf(bytes), new MemoryStream(bytes), CancellationToken.None);

    /// <summary>A one-page PDF whose /Encrypt dictionary needs a user password nobody knows.</summary>
    internal static byte[] PasswordProtectedPdf()
    {
        var hex = new string('A', 64);
        string[] objects =
        [
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] >>",
            $"<< /Filter /Standard /V 1 /R 2 /O <{hex}> /U <{hex}> /P -4 >>",
        ];
        var pdf = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int>();
        for (var i = 0; i < objects.Length; i++)
        {
            offsets.Add(pdf.Length);
            pdf.Append($"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }
        var xref = pdf.Length;
        pdf.Append($"xref\n0 {objects.Length + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets)
        {
            pdf.Append($"{offset:D10} 00000 n \n");
        }
        pdf.Append($"trailer\n<< /Size {objects.Length + 1} /Root 1 0 R /Encrypt 4 0 R /ID [<{hex[..32]}> <{hex[..32]}>] >>\nstartxref\n{xref}\n%%EOF\n");
        return Encoding.ASCII.GetBytes(pdf.ToString());
    }

    [Fact]
    public async Task The_first_page_becomes_a_webp_thumbnail_800_pixels_tall()
    {
        var result = await ProcessAsync(TestDocuments.Pdf("Quarterly report", "Second page"));

        var thumbnail = Assert.Single(result.Derivatives);
        Assert.Equal(DerivativeKinds.Thumbnail, thumbnail.Kind);
        Assert.Equal("image/webp", thumbnail.ContentType);
        using var bitmap = SKBitmap.Decode(thumbnail.Content);
        Assert.Equal(800, bitmap.Height);
        Assert.Equal(565, bitmap.Width);
        Assert.Equal((thumbnail.Width, thumbnail.Height), (bitmap.Width, bitmap.Height));
        Assert.True(bitmap.GetPixel(5, 5).Red > 245, "The page background should be white.");
        var ink = Enumerable.Range(0, bitmap.Width).Any(x => Enumerable.Range(110, 40).Any(y => bitmap.GetPixel(x, y).Red < 128));
        Assert.True(ink, "The page's text should be drawn near the top.");
    }

    [Fact]
    public void The_pdf_is_read_into_one_buffer_sized_to_the_file()
    {
        using var seekable = new MemoryStream(new byte[5000]) { Position = 1000 };
        Assert.Equal(4000, PdfThumbnailProcessor.BufferSize(seekable, 9999));

        Assert.Equal(1234, PdfThumbnailProcessor.BufferSize(new NonSeekable(), 1234));
        Assert.Equal((int)DocumentText.MaxInputBytes, PdfThumbnailProcessor.BufferSize(new NonSeekable(), long.MaxValue));
    }

    [Fact]
    public async Task A_cancelled_call_stops_before_reading_the_pdf()
    {
        var content = new NonSeekable();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new PdfThumbnailProcessor().ProcessAsync(Pdf(new byte[16]), content, new CancellationToken(canceled: true)));
        Assert.Equal(0, content.Reads);
    }

    private sealed class NonSeekable : MemoryStream
    {
        public int Reads { get; private set; }

        public override bool CanSeek => false;

        public override int Read(byte[] buffer, int offset, int count)
        {
            Reads++;
            return base.Read(buffer, offset, count);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Reads++;
            return base.ReadAsync(buffer, cancellationToken);
        }
    }

    [Fact]
    public async Task A_password_protected_pdf_gets_no_thumbnail_and_no_failure()
    {
        var result = await ProcessAsync(PasswordProtectedPdf());

        Assert.Empty(result.Derivatives);
    }

    [Fact]
    public async Task A_broken_pdf_is_a_permanent_failure()
    {
        var error = await Assert.ThrowsAsync<PermanentJobException>(() => ProcessAsync("%PDF-1.7\nnot really"u8.ToArray()));

        Assert.Equal("The PDF could not be read.", error.Message);
    }

    [Fact]
    public async Task A_cancelled_render_stops()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var bytes = TestDocuments.Pdf("Page");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new PdfThumbnailProcessor().ProcessAsync(Pdf(bytes), new MemoryStream(bytes), cts.Token));
    }

    [Fact]
    public void Only_pdfs_within_the_size_limit_are_accepted()
    {
        var processor = new PdfThumbnailProcessor();

        Assert.True(processor.Accepts(new ProcessorFile(Guid.NewGuid(), "a.pdf", "application/pdf", 1000)));
        Assert.False(processor.Accepts(new ProcessorFile(Guid.NewGuid(), "a.pdf", "application/pdf", DocumentText.MaxInputBytes + 1)));
        Assert.False(processor.Accepts(new ProcessorFile(Guid.NewGuid(), "a.docx", TestDocuments.Docx, 1000)));
    }

    [Fact]
    public async Task An_uploaded_pdf_gets_a_thumbnail_in_the_library_and_on_its_share_page()
    {
        using var client = _factory.TokenClient(_factory.IssueToken([.. Avenvail.Api.Security.AvenvailClaims.AllScopes]));
        var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(TestDocuments.Pdf("Invoice 42"));
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        content.Add(file, "file", "invoice.pdf");
        content.Add(new StringContent("unlisted"), "visibility");
        var upload = await (await client.PostAsync("/api/v1/uploads", content)).Content.ReadFromJsonAsync<JsonElement>();
        var id = upload.GetProperty("id").GetString()!;

        var runner = _factory.Services.GetRequiredService<JobRunner>();
        while (await runner.ClaimAsync("test", CancellationToken.None) is { } job)
        {
            await runner.RunAsync(job, CancellationToken.None);
        }

        var detail = await client.GetFromJsonAsync<JsonElement>($"/api/v1/files/{id}");
        var run = detail.GetProperty("processing").EnumerateArray().Single(p => p.GetProperty("processor").GetString() == "avenvail.documents.pdf-thumbnail");
        Assert.Equal("succeeded", run.GetProperty("state").GetString());
        var thumbnailUrl = detail.GetProperty("thumbnailUrl").GetString()!;
        var thumbnail = await client.GetAsync(thumbnailUrl);
        Assert.Equal(HttpStatusCode.OK, thumbnail.StatusCode);
        Assert.Equal("image/webp", thumbnail.Content.Headers.ContentType!.MediaType);

        var shareUrl = upload.GetProperty("shareUrl").GetString()!;
        using var anonymous = _factory.AnonymousClient();
        var page = await anonymous.GetStringAsync(shareUrl);
        Assert.Contains($"<meta property=\"og:image\" content=\"{shareUrl}/thumbnail\">", page, StringComparison.Ordinal);
        Assert.Contains("<meta property=\"og:image:height\" content=\"800\">", page, StringComparison.Ordinal);
        Assert.Contains($"<img class=\"page\" src=\"{new Uri(shareUrl).AbsolutePath}/thumbnail\" alt=\"Preview of invoice.pdf\">", page, StringComparison.Ordinal);
    }
}
