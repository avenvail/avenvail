using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Avenvail.Plugins.Documents;

public sealed class PdfRenderException(string message, bool passwordProtected = false) : Exception(message)
{
    public bool PasswordProtected { get; } = passwordProtected;
}

/// <summary>A page rendered to straight BGRA pixels, top row first.</summary>
public sealed record PdfPageImage(int Width, int Height, byte[] Bgra, int PageCount);

/// <summary>
/// Renders PDF pages with PDFium (the bblanchon build: no JavaScript, no XFA). PDFium is not thread-safe, so every
/// call goes through one lock. Rendering is progressive, so cancellation and the time limit are checked while it runs.
/// </summary>
public static unsafe partial class Pdfium
{
    private const string Library = "pdfium";
    private const int ErrPassword = 4;
    private const int ErrSecurity = 5;
    private const int RenderToBeContinued = 1;
    private const int RenderDone = 2;
    private const int BitmapBgra = 4;
    private const int FlagAnnotations = 0x01;

    private static readonly Lock Gate = new();
    private static bool initialized;

    /// <summary>Renders one page so its longer edge is at most <paramref name="maxEdge"/> pixels, on white.</summary>
    public static PdfPageImage RenderPage(ReadOnlySpan<byte> pdf, int pageIndex, int maxEdge, long maxPixels, TimeSpan timeLimit, CancellationToken ct)
    {
        lock (Gate)
        {
            if (!initialized)
            {
                FPDF_InitLibrary();
                initialized = true;
            }
            fixed (byte* data = pdf)
            {
                var doc = FPDF_LoadMemDocument64(data, (nuint)pdf.Length, null);
                if (doc == 0)
                {
                    throw FPDF_GetLastError().Value switch
                    {
                        ErrPassword => new PdfRenderException("The PDF is password protected.", passwordProtected: true),
                        ErrSecurity => new PdfRenderException("The PDF uses encryption PDFium doesn't support."),
                        _ => new PdfRenderException("The PDF could not be read."),
                    };
                }
                try
                {
                    var count = FPDF_GetPageCount(doc);
                    if (count <= 0)
                    {
                        throw new PdfRenderException("The PDF has no pages.");
                    }
                    if (pageIndex >= count)
                    {
                        throw new PdfRenderException($"The PDF has only {count} pages.");
                    }
                    var page = FPDF_LoadPage(doc, pageIndex);
                    if (page == 0)
                    {
                        throw new PdfRenderException("The page could not be read.");
                    }
                    try
                    {
                        return Render(page, count, maxEdge, maxPixels, timeLimit, ct);
                    }
                    finally
                    {
                        FPDF_ClosePage(page);
                    }
                }
                finally
                {
                    FPDF_CloseDocument(doc);
                }
            }
        }
    }

    private static PdfPageImage Render(nint page, int pageCount, int maxEdge, long maxPixels, TimeSpan timeLimit, CancellationToken ct)
    {
        var points = (W: FPDF_GetPageWidthF(page), H: FPDF_GetPageHeightF(page));
        if (!(points.W > 0 && points.H > 0) || float.IsInfinity(points.W) || float.IsInfinity(points.H))
        {
            throw new PdfRenderException("The page has no size.");
        }
        var scale = maxEdge / Math.Max(points.W, points.H);
        var width = Math.Max(1, (int)Math.Round(points.W * scale));
        var height = Math.Max(1, (int)Math.Round(points.H * scale));
        if ((long)width * height > maxPixels)
        {
            throw new PdfRenderException("The page is too large to render.");
        }

        var stride = width * 4;
        var pixels = new byte[stride * height];
        fixed (byte* buffer = pixels)
        {
            var bitmap = FPDFBitmap_CreateEx(width, height, BitmapBgra, buffer, stride);
            if (bitmap == 0)
            {
                throw new PdfRenderException("PDFium could not allocate the page image.");
            }
            try
            {
                FPDFBitmap_FillRect(bitmap, 0, 0, width, height, new CULong(0xFFFFFFFF));
                var pause = new Pause { Version = 1, NeedToPauseNow = &AlwaysPause };
                var deadline = Stopwatch.StartNew();
                var status = FPDF_RenderPageBitmap_Start(bitmap, page, 0, 0, width, height, 0, FlagAnnotations, &pause);
                try
                {
                    while (status == RenderToBeContinued)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (deadline.Elapsed > timeLimit)
                        {
                            throw new PdfRenderException($"The page took longer than {timeLimit.TotalSeconds:0} seconds to render.");
                        }
                        status = FPDF_RenderPage_Continue(page, &pause);
                    }
                }
                finally
                {
                    FPDF_RenderPage_Close(page);
                }
                if (status != RenderDone)
                {
                    throw new PdfRenderException("The page could not be rendered.");
                }
            }
            finally
            {
                FPDFBitmap_Destroy(bitmap);
            }
        }
        return new PdfPageImage(width, height, pixels, pageCount);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Pause
    {
        public int Version;
        public delegate* unmanaged[Cdecl]<Pause*, int> NeedToPauseNow;
        public nint User;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int AlwaysPause(Pause* pause) => 1;

    [LibraryImport(Library)]
    private static partial void FPDF_InitLibrary();

    [LibraryImport(Library)]
    private static partial nint FPDF_LoadMemDocument64(byte* data, nuint size, byte* password);

    [LibraryImport(Library)]
    private static partial CULong FPDF_GetLastError();

    [LibraryImport(Library)]
    private static partial int FPDF_GetPageCount(nint document);

    [LibraryImport(Library)]
    private static partial nint FPDF_LoadPage(nint document, int index);

    [LibraryImport(Library)]
    private static partial float FPDF_GetPageWidthF(nint page);

    [LibraryImport(Library)]
    private static partial float FPDF_GetPageHeightF(nint page);

    [LibraryImport(Library)]
    private static partial nint FPDFBitmap_CreateEx(int width, int height, int format, byte* firstScan, int stride);

    [LibraryImport(Library)]
    private static partial int FPDFBitmap_FillRect(nint bitmap, int left, int top, int width, int height, CULong color);

    [LibraryImport(Library)]
    private static partial int FPDF_RenderPageBitmap_Start(nint bitmap, nint page, int startX, int startY, int sizeX, int sizeY, int rotate, int flags, Pause* pause);

    [LibraryImport(Library)]
    private static partial int FPDF_RenderPage_Continue(nint page, Pause* pause);

    [LibraryImport(Library)]
    private static partial void FPDF_RenderPage_Close(nint page);

    [LibraryImport(Library)]
    private static partial void FPDFBitmap_Destroy(nint bitmap);

    [LibraryImport(Library)]
    private static partial void FPDF_ClosePage(nint page);

    [LibraryImport(Library)]
    private static partial void FPDF_CloseDocument(nint document);
}
