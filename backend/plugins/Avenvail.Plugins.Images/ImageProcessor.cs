using MetadataExtractor;
using MetadataExtractor.Formats.Exif;
using SkiaSharp;
using Avenvail.Plugins;

namespace Avenvail.Plugins.Images;

/// <summary>Makes a WebP thumbnail with no metadata, upright per EXIF orientation, and reads the size and date taken.</summary>
public sealed class ImageProcessor : IFileProcessor
{
    public const int MaxEdge = 800;
    public const long MaxPixels = 100_000_000;
    private const int Quality = 80;

    internal static readonly HashSet<string> Types = ["image/jpeg", "image/png", "image/gif", "image/webp"];

    public string Id => "avenvail.images.thumbnails";

    public int Version => 1;

    public ProcessorInfo Info => new("Image thumbnails", "Makes previews of JPEG, PNG, GIF and WebP images and reads their size and date taken.");

    public bool Accepts(ProcessorFile file) => Types.Contains(file.MimeType);

    public Task<ProcessorResult> ProcessAsync(ProcessorFile file, Stream content, CancellationToken ct)
    {
        var takenAt = ReadTakenAt(content);
        content.Position = 0;

        using var codec = SKCodec.Create(content) ?? throw new PermanentJobException("The image could not be read.");
        var info = codec.Info;
        if (info.Width <= 0 || info.Height <= 0)
        {
            throw new PermanentJobException("The image has no pixels.");
        }
        if ((long)info.Width * info.Height > MaxPixels)
        {
            throw new PermanentJobException($"The image is larger than {MaxPixels / 1_000_000} megapixels.");
        }
        ct.ThrowIfCancellationRequested();

        var origin = codec.EncodedOrigin;
        var swap = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        var (width, height) = swap ? (info.Height, info.Width) : (info.Width, info.Height);

        var scale = Math.Min(1.0, (double)MaxEdge / Math.Max(info.Width, info.Height));
        var decodeSize = codec.GetScaledDimensions((float)scale);
        if (decodeSize.Width < 1 || decodeSize.Height < 1 || decodeSize.Width > info.Width)
        {
            decodeSize = new SKSizeI(info.Width, info.Height);
        }
        using var decoded = new SKBitmap(new SKImageInfo(decodeSize.Width, decodeSize.Height, SKColorType.Rgba8888, SKAlphaType.Premul));
        var status = codec.GetPixels(decoded.Info, decoded.GetPixels());
        if (status is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
        {
            throw new PermanentJobException($"The image could not be decoded ({status}).");
        }
        ct.ThrowIfCancellationRequested();

        var targetW = Math.Max(1, (int)Math.Round(info.Width * scale));
        var targetH = Math.Max(1, (int)Math.Round(info.Height * scale));
        using var resized = decoded.Width == targetW && decoded.Height == targetH
            ? null
            : decoded.Resize(new SKImageInfo(targetW, targetH, SKColorType.Rgba8888, SKAlphaType.Premul), new SKSamplingOptions(SKCubicResampler.Mitchell))
              ?? throw new PermanentJobException("The image could not be resized.");
        using var turned = Upright(resized ?? decoded, origin);
        var upright = turned ?? resized ?? decoded;
        using var pixels = upright.PeekPixels();
        using var data = pixels.Encode(new SKWebpEncoderOptions(SKWebpEncoderCompression.Lossy, Quality)) ?? throw new InvalidOperationException("WebP encoding failed.");

        var result = new ProcessorResult { Facts = new FileFacts(width, height, takenAt) };
        result.Derivatives.Add(new DerivativeOutput(DerivativeKinds.Thumbnail, "image/webp", data.ToArray(), upright.Width, upright.Height));
        return Task.FromResult(result);
    }

    internal static DateTime? ReadTakenAt(Stream content)
    {
        try
        {
            var directories = ImageMetadataReader.ReadMetadata(content);
            var exif = directories.OfType<ExifSubIfdDirectory>().FirstOrDefault();
            if (exif is not null && exif.TryGetDateTime(ExifDirectoryBase.TagDateTimeOriginal, out var taken) && taken.Year > 1900)
            {
                return DateTime.SpecifyKind(taken, DateTimeKind.Unspecified);
            }
        }
        catch (Exception e) when (e is ImageProcessingException or IOException or ArgumentException)
        {
        }
        return null;
    }

    /// <summary>A new bitmap of the source turned upright per its EXIF origin; the caller disposes both.</summary>
    internal static SKBitmap Orient(SKBitmap source, SKEncodedOrigin origin) => Upright(source, origin) ?? source.Copy();

    /// <summary>The source turned upright per its EXIF origin, or null when it already is, so no copy is made.</summary>
    private static SKBitmap? Upright(SKBitmap source, SKEncodedOrigin origin)
    {
        if (origin is SKEncodedOrigin.TopLeft or SKEncodedOrigin.Default)
        {
            return null;
        }
        var swap = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        var (w, h) = swap ? (source.Height, source.Width) : (source.Width, source.Height);
        var target = new SKBitmap(new SKImageInfo(w, h, source.ColorType, source.AlphaType));
        using var canvas = new SKCanvas(target);
        switch (origin)
        {
            case SKEncodedOrigin.TopRight:
                canvas.Translate(w, 0);
                canvas.Scale(-1, 1);
                break;
            case SKEncodedOrigin.BottomRight:
                canvas.Translate(w, h);
                canvas.RotateDegrees(180);
                break;
            case SKEncodedOrigin.BottomLeft:
                canvas.Translate(0, h);
                canvas.Scale(1, -1);
                break;
            case SKEncodedOrigin.LeftTop:
                canvas.RotateDegrees(90);
                canvas.Scale(1, -1);
                break;
            case SKEncodedOrigin.RightTop:
                canvas.Translate(w, 0);
                canvas.RotateDegrees(90);
                break;
            case SKEncodedOrigin.RightBottom:
                canvas.Translate(w, h);
                canvas.Scale(-1, -1);
                canvas.RotateDegrees(90);
                canvas.Scale(1, -1);
                break;
            case SKEncodedOrigin.LeftBottom:
                canvas.Translate(0, h);
                canvas.RotateDegrees(-90);
                break;
        }
        using var pixmap = source.PeekPixels();
        using var sourceImage = SKImage.FromPixels(pixmap);
        canvas.DrawImage(sourceImage, 0, 0, SKSamplingOptions.Default);
        return target;
    }
}
