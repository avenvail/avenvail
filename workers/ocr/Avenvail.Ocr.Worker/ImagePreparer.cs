using SkiaSharp;

namespace Avenvail.Ocr.Worker;

public sealed record PreparedImage(int Width, int Height, int Scale, bool Inverted);

/// <summary>Checks an image's size before decoding it, then applies the preset and writes a PNG for Tesseract.</summary>
public static class ImagePreparer
{
    public static (int Width, int Height) Measure(SKCodec codec, WorkerSettings settings)
    {
        var (width, height) = (codec.Info.Width, codec.Info.Height);
        if (width <= 0 || height <= 0)
        {
            throw new WorkerException(422, "image_invalid", "The image has no pixels.");
        }
        if ((long)width * height > settings.MaxPixels)
        {
            throw new WorkerException(413, "image_too_large", $"The image is {width}×{height} pixels. This worker reads images of up to {settings.MaxPixels / 1_000_000.0:0.#} megapixels.");
        }
        return (width, height);
    }

    public static int ScaleFor(int width, int height, OcrOptions options, WorkerSettings settings)
    {
        var scale = options.Scale ?? (Math.Max(width, height) < options.SmallSide ? 2 : 1);
        while (scale > 1 && (long)width * height * scale * scale > settings.MaxScaledPixels)
        {
            scale--;
        }
        return scale;
    }

    public static PreparedImage Prepare(SKCodec codec, OcrOptions options, int scale, string path)
    {
        var (width, height) = (codec.Info.Width, codec.Info.Height);
        using var prepared = new SKBitmap(new SKImageInfo(width, height, SKColorType.Gray8, SKAlphaType.Opaque));
        var gray = prepared.GetPixelSpan();
        using (var decoded = SKBitmap.Decode(codec, new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul))
            ?? throw new WorkerException(422, "image_invalid", "The image can't be decoded."))
        {
            Gray(decoded, gray);
        }
        if (options.Stretch)
        {
            Stretch(gray);
        }
        var inverted = options.EffectiveInvert switch
        {
            Toggle.On => true,
            Toggle.Auto => Mean(gray) < 110,
            _ => false,
        };
        if (inverted)
        {
            for (var i = 0; i < gray.Length; i++)
            {
                gray[i] = (byte)(255 - gray[i]);
            }
        }
        if (options.EffectiveThreshold)
        {
            Threshold(gray);
        }
        using var scaled = scale > 1 ? prepared.Resize(new SKImageInfo(width * scale, height * scale, prepared.ColorType, SKAlphaType.Opaque), new SKSamplingOptions(SKCubicResampler.Mitchell)) : null;
        using var encoded = (scaled ?? prepared).Encode(SKEncodedImageFormat.Png, 100);
        using var file = File.Create(path);
        encoded.SaveTo(file);
        return new PreparedImage(width, height, scale, inverted);
    }

    private static void Gray(SKBitmap source, Span<byte> gray)
    {
        var pixels = source.GetPixelSpan();
        for (var i = 0; i < gray.Length; i++)
        {
            var p = i * 4;
            var luminance = (pixels[p] * 2126 + pixels[p + 1] * 7152 + pixels[p + 2] * 722) / 10000;
            var alpha = pixels[p + 3];
            gray[i] = (byte)((luminance * alpha + 255 * (255 - alpha)) / 255);
        }
    }

    private static double Mean(Span<byte> gray)
    {
        long sum = 0;
        foreach (var value in gray)
        {
            sum += value;
        }
        return (double)sum / gray.Length;
    }

    private static int[] Histogram(Span<byte> gray)
    {
        var histogram = new int[256];
        foreach (var value in gray)
        {
            histogram[value]++;
        }
        return histogram;
    }

    /// <summary>Spreads the middle 98% of brightness over the full range, for photos with weak contrast.</summary>
    private static void Stretch(Span<byte> gray)
    {
        var histogram = Histogram(gray);
        var cut = gray.Length / 100;
        int low = 0, high = 255, seen = 0;
        while (low < 255 && (seen += histogram[low]) <= cut)
        {
            low++;
        }
        seen = 0;
        while (high > 0 && (seen += histogram[high]) <= cut)
        {
            high--;
        }
        if (high - low < 16)
        {
            return;
        }
        for (var i = 0; i < gray.Length; i++)
        {
            gray[i] = (byte)Math.Clamp((gray[i] - low) * 255 / (high - low), 0, 255);
        }
    }

    /// <summary>Otsu's threshold: black text on white.</summary>
    private static void Threshold(Span<byte> gray)
    {
        var histogram = Histogram(gray);
        long total = gray.Length, sum = 0, sumBackground = 0, weightBackground = 0;
        for (var i = 0; i < 256; i++)
        {
            sum += (long)i * histogram[i];
        }
        double best = -1;
        var threshold = 127;
        for (var t = 0; t < 256; t++)
        {
            weightBackground += histogram[t];
            if (weightBackground == 0)
            {
                continue;
            }
            var weightForeground = total - weightBackground;
            if (weightForeground == 0)
            {
                break;
            }
            sumBackground += (long)t * histogram[t];
            var meanBackground = (double)sumBackground / weightBackground;
            var meanForeground = (double)(sum - sumBackground) / weightForeground;
            var between = (double)weightBackground * weightForeground * (meanBackground - meanForeground) * (meanBackground - meanForeground);
            if (between > best)
            {
                best = between;
                threshold = t;
            }
        }
        for (var i = 0; i < gray.Length; i++)
        {
            gray[i] = gray[i] > threshold ? (byte)255 : (byte)0;
        }
    }
}
