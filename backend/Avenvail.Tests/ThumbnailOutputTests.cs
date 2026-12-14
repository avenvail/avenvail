using SkiaSharp;
using Avenvail.Plugins;
using Avenvail.Plugins.Images;

namespace Avenvail.Tests;

/// <summary>The thumbnail processor makes no needless bitmap copies, and its output stays what the copying version made.</summary>
public sealed class ThumbnailOutputTests
{
    public static TheoryData<int, int, ushort> Cases()
    {
        var cases = new TheoryData<int, int, ushort>();
        foreach (var (w, h) in new[] { (300, 200), (2000, 1500), (1600, 800), (801, 3) })
        {
            for (ushort o = 1; o <= 8; o++)
            {
                cases.Add(w, h, o);
            }
        }
        return cases;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Thumbnails_match_the_copying_pipeline_byte_for_byte(int width, int height, ushort orientation)
    {
        var jpeg = ProcessingTests.JpegWithExif(width, height, orientation, "2024:05:01 10:20:30");
        using var content = new MemoryStream(jpeg);

        var result = await new ImageProcessor().ProcessAsync(new ProcessorFile(Guid.NewGuid(), "a.jpg", "image/jpeg", jpeg.Length), content, CancellationToken.None);

        var (expected, w, h) = Reference(jpeg);
        var thumbnail = Assert.Single(result.Derivatives);
        Assert.Equal((w, h), (thumbnail.Width, thumbnail.Height));
        Assert.Equal(expected, thumbnail.Content);
    }

    /// <summary>The pipeline as it was before the copies were removed: copy when no resize, copy when upright, copy into an image.</summary>
    private static (byte[] Bytes, int Width, int Height) Reference(byte[] jpeg)
    {
        using var codec = SKCodec.Create(new MemoryStream(jpeg));
        var info = codec.Info;
        var scale = Math.Min(1.0, (double)ImageProcessor.MaxEdge / Math.Max(info.Width, info.Height));
        var decodeSize = codec.GetScaledDimensions((float)scale);
        if (decodeSize.Width < 1 || decodeSize.Height < 1 || decodeSize.Width > info.Width)
        {
            decodeSize = new SKSizeI(info.Width, info.Height);
        }
        using var decoded = new SKBitmap(new SKImageInfo(decodeSize.Width, decodeSize.Height, SKColorType.Rgba8888, SKAlphaType.Premul));
        codec.GetPixels(decoded.Info, decoded.GetPixels());
        var targetW = Math.Max(1, (int)Math.Round(info.Width * scale));
        var targetH = Math.Max(1, (int)Math.Round(info.Height * scale));
        using var resized = decoded.Width == targetW && decoded.Height == targetH
            ? decoded.Copy()
            : decoded.Resize(new SKImageInfo(targetW, targetH, SKColorType.Rgba8888, SKAlphaType.Premul), new SKSamplingOptions(SKCubicResampler.Mitchell));
        using var upright = Orient(resized, codec.EncodedOrigin);
        using var image = SKImage.FromBitmap(upright);
        using var data = image.Encode(SKEncodedImageFormat.Webp, 80);
        return (data.ToArray(), upright.Width, upright.Height);
    }

    private static SKBitmap Orient(SKBitmap source, SKEncodedOrigin origin)
    {
        if (origin is SKEncodedOrigin.TopLeft or SKEncodedOrigin.Default)
        {
            return source.Copy();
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
        using var sourceImage = SKImage.FromBitmap(source);
        canvas.DrawImage(sourceImage, 0, 0, SKSamplingOptions.Default);
        return target;
    }
}
