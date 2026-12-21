using System.ComponentModel.DataAnnotations;
using SkiaSharp;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Plugins.Images;

public enum ImageFormat
{
    Png,
    Jpeg,
    Webp,
}

public abstract class ImageNode<TSettings> : NodeDescriptor<TSettings>
    where TSettings : class
{
    public override int Version => 1;
    public override NodeKind Kind => NodeKind.Content;
    public override NodeCategory Category => NodeCategory.Images;
    public override ResourceClass ResourceClass => ResourceClass.Cpu;
    public override IReadOnlyList<NodeOutput> Outputs => [new("content", WorkflowType.Content, Format: ValueFormats.Image)];
    public override IReadOnlyDictionary<string, IReadOnlyList<string>> SuggestedNext => AfterNext("avenvail.core.save-file");
}

public sealed class StripMetadataNode : ImageNode<StripMetadataNode.Settings>
{
    public sealed record Settings([property: Setting("Content"), Bindable, Required, Accepts(ValueFormats.Image)] ContentRef Content);

    public override string Id => "avenvail.images.strip-metadata";
    public override string Name => "Remove image metadata";
    public override string Description => "Removes EXIF, location and other metadata from an image.";
    public override string Details => "The image is turned upright first, so it still shows the right way up without its orientation tag.";
    public override string Icon => "i-lucide-eraser";
}

public sealed class AutoCropNode : ImageNode<AutoCropNode.Settings>
{
    public sealed record Settings(
        [property: Setting("Content"), Bindable, Required, Accepts(ValueFormats.Image)] ContentRef Content,
        [property: Setting("Tolerance", Help = "How far a pixel may differ from the border color and still be trimmed."), Range(0, 255), Advanced] int Tolerance = 8);

    public override string Id => "avenvail.images.auto-crop";
    public override string Name => "Auto-crop image";
    public override string Description => "Trims a solid border, such as the empty space around a screenshot.";
    public override string Icon => "i-lucide-crop";
}

public sealed class ResizeNode : ImageNode<ResizeNode.Settings>
{
    public sealed record Settings(
        [property: Setting("Content"), Bindable, Required, Accepts(ValueFormats.Image)] ContentRef Content,
        [property: Setting("Max width", Span = SettingSpan.Half), Bindable, Range(1, 20000)] int? MaxWidth = null,
        [property: Setting("Max height", Span = SettingSpan.Half), Bindable, Range(1, 20000)] int? MaxHeight = null,
        [property: Setting("Enlarge smaller images"), Advanced] bool Enlarge = false);

    public override string Id => "avenvail.images.resize";
    public override string Name => "Resize image";
    public override string Description => "Scales an image to fit within a width and height, keeping its proportions.";
    public override string Icon => "i-lucide-scaling";
}

public sealed class ConvertNode : ImageNode<ConvertNode.Settings>
{
    public sealed record Settings(
        [property: Setting("Content"), Bindable, Required, Accepts(ValueFormats.Image)] ContentRef Content,
        [property: Setting("Format", Span = SettingSpan.Half)] ImageFormat Format = ImageFormat.Webp,
        [property: Setting("Quality", Help = "For JPEG and WebP.", Span = SettingSpan.Half), Range(1, 100)] int Quality = 90);

    public override string Id => "avenvail.images.convert";
    public override string Name => "Convert image";
    public override string Description => "Saves an image as PNG, JPEG or WebP.";
    public override string Icon => "i-lucide-file-image";
}

public sealed class CompressNode : ImageNode<CompressNode.Settings>
{
    public sealed record Settings(
        [property: Setting("Content"), Bindable, Required, Accepts(ValueFormats.Image)] ContentRef Content,
        [property: Setting("Quality", Help = "For JPEG and WebP. PNG is compressed without loss."), Range(1, 100)] int Quality = 80);

    public override string Id => "avenvail.images.compress";
    public override string Name => "Compress image";
    public override string Description => "Makes an image smaller in the same format.";
    public override string Details => "Keeps the original when compressing doesn't make it smaller.";
    public override string Icon => "i-lucide-file-archive";
}

public sealed class StripMetadataExecutor : INodeExecutor<StripMetadataNode.Settings>
{
    public async Task<NodeResult> ExecuteAsync(NodeContext<StripMetadataNode.Settings> step, CancellationToken ct)
    {
        var (content, format, bitmap) = await ImageContent.DecodeAsync(step, step.Settings.Content, ct);
        using (bitmap)
        {
            return await ImageContent.SaveAsync(step, content, bitmap, format, ImageContent.DefaultQuality, ct);
        }
    }
}

public sealed class AutoCropExecutor : INodeExecutor<AutoCropNode.Settings>
{
    public async Task<NodeResult> ExecuteAsync(NodeContext<AutoCropNode.Settings> step, CancellationToken ct)
    {
        var (content, format, bitmap) = await ImageContent.DecodeAsync(step, step.Settings.Content, ct);
        using (bitmap)
        {
            var bounds = ImageContent.ContentBounds(bitmap, step.Settings.Tolerance);
            if (bounds.Width == bitmap.Width && bounds.Height == bitmap.Height)
            {
                step.Log("Nothing to trim.");
                return NodeResult.Next(new { content });
            }
            using var cropped = new SKBitmap(new SKImageInfo(bounds.Width, bounds.Height, bitmap.ColorType, bitmap.AlphaType));
            if (!bitmap.ExtractSubset(cropped, bounds))
            {
                throw new NodeException("image_invalid", "The image could not be cropped.");
            }
            step.Log($"Trimmed to {bounds.Width}×{bounds.Height}.");
            return await ImageContent.SaveAsync(step, content, cropped, format, ImageContent.DefaultQuality, ct);
        }
    }
}

public sealed class ResizeExecutor : INodeExecutor<ResizeNode.Settings>
{
    public async Task<NodeResult> ExecuteAsync(NodeContext<ResizeNode.Settings> step, CancellationToken ct)
    {
        var s = step.Settings;
        if (s.MaxWidth is null && s.MaxHeight is null)
        {
            throw new NodeException("settings_invalid", "Set a max width, a max height or both.");
        }
        var (content, format, bitmap) = await ImageContent.DecodeAsync(step, s.Content, ct);
        using (bitmap)
        {
            var scale = Math.Min((double)(s.MaxWidth ?? int.MaxValue) / bitmap.Width, (double)(s.MaxHeight ?? int.MaxValue) / bitmap.Height);
            if (scale >= 1 && (!s.Enlarge || scale == 1))
            {
                return NodeResult.Next(new { content });
            }
            var width = Math.Max(1, (int)Math.Round(bitmap.Width * scale));
            var height = Math.Max(1, (int)Math.Round(bitmap.Height * scale));
            if ((long)width * height > ImageProcessor.MaxPixels)
            {
                throw new NodeException("image_too_large", $"The result would be larger than {ImageProcessor.MaxPixels / 1_000_000} megapixels.");
            }
            using var resized = bitmap.Resize(new SKImageInfo(width, height, bitmap.ColorType, bitmap.AlphaType), new SKSamplingOptions(SKCubicResampler.Mitchell))
                ?? throw new NodeException("image_invalid", "The image could not be resized.");
            return await ImageContent.SaveAsync(step, content, resized, format, ImageContent.DefaultQuality, ct);
        }
    }
}

public sealed class ConvertExecutor : INodeExecutor<ConvertNode.Settings>
{
    public async Task<NodeResult> ExecuteAsync(NodeContext<ConvertNode.Settings> step, CancellationToken ct)
    {
        var (content, _, bitmap) = await ImageContent.DecodeAsync(step, step.Settings.Content, ct);
        using (bitmap)
        {
            return await ImageContent.SaveAsync(step, content, bitmap, step.Settings.Format, step.Settings.Quality, ct);
        }
    }
}

public sealed class CompressExecutor : INodeExecutor<CompressNode.Settings>
{
    public async Task<NodeResult> ExecuteAsync(NodeContext<CompressNode.Settings> step, CancellationToken ct)
    {
        var (content, format, bitmap) = await ImageContent.DecodeAsync(step, step.Settings.Content, ct);
        using (bitmap)
        {
            using var data = ImageContent.Encode(bitmap, format, step.Settings.Quality);
            if (data.Size >= content.Size)
            {
                step.Log("Compressing didn't make the image smaller, so it was kept as it was.");
                return NodeResult.Next(new { content });
            }
            return await ImageContent.WriteAsync(step, content, data, format, ct);
        }
    }
}

/// <summary>Decoding and encoding shared by the image content nodes. Encoding never writes metadata.</summary>
public static class ImageContent
{
    public const int DefaultQuality = 92;

    private static readonly Dictionary<string, ImageFormat> Formats = new()
    {
        ["image/png"] = ImageFormat.Png,
        ["image/jpeg"] = ImageFormat.Jpeg,
        ["image/webp"] = ImageFormat.Webp,
        ["image/gif"] = ImageFormat.Png,
    };

    public static async Task<(WorkflowContent Content, ImageFormat Format, SKBitmap Bitmap)> DecodeAsync<T>(NodeContext<T> step, ContentRef reference, CancellationToken ct)
        where T : class
    {
        var content = await step.Content.GetAsync(reference, ct);
        if (!Formats.TryGetValue(content.MimeType, out var format))
        {
            throw new NodeException("unsupported_type", $"This step works on PNG, JPEG, WebP and GIF images, not {content.MimeType}.");
        }
        await using var stream = await step.Content.OpenReadAsync(reference, ct);
        using var codec = SKCodec.Create(stream) ?? throw new NodeException("image_invalid", "The image could not be read.");
        var info = codec.Info;
        if (info.Width <= 0 || info.Height <= 0)
        {
            throw new NodeException("image_invalid", "The image has no pixels.");
        }
        if ((long)info.Width * info.Height > ImageProcessor.MaxPixels)
        {
            throw new NodeException("image_too_large", $"The image is larger than {ImageProcessor.MaxPixels / 1_000_000} megapixels.");
        }
        using var decoded = new SKBitmap(new SKImageInfo(info.Width, info.Height, SKColorType.Rgba8888, SKAlphaType.Premul));
        var status = codec.GetPixels(decoded.Info, decoded.GetPixels());
        if (status is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
        {
            throw new NodeException("image_invalid", $"The image could not be decoded ({status}).");
        }
        ct.ThrowIfCancellationRequested();
        return (content, format, ImageProcessor.Orient(decoded, codec.EncodedOrigin));
    }

    public static SKData Encode(SKBitmap bitmap, ImageFormat format, int quality)
    {
        using var image = SKImage.FromBitmap(bitmap);
        var skFormat = format switch
        {
            ImageFormat.Jpeg => SKEncodedImageFormat.Jpeg,
            ImageFormat.Webp => SKEncodedImageFormat.Webp,
            _ => SKEncodedImageFormat.Png,
        };
        return image.Encode(skFormat, format == ImageFormat.Png ? 100 : quality) ?? throw new NodeException("image_invalid", "The image could not be encoded.");
    }

    public static async Task<NodeResult> SaveAsync<T>(NodeContext<T> step, WorkflowContent source, SKBitmap bitmap, ImageFormat format, int quality, CancellationToken ct)
        where T : class
    {
        using var data = Encode(bitmap, format, quality);
        return await WriteAsync(step, source, data, format, ct);
    }

    public static async Task<NodeResult> WriteAsync<T>(NodeContext<T> step, WorkflowContent source, SKData data, ImageFormat format, CancellationToken ct)
        where T : class
    {
        var extension = format switch
        {
            ImageFormat.Jpeg => ".jpg",
            ImageFormat.Webp => ".webp",
            _ => ".png",
        };
        var name = Path.GetFileNameWithoutExtension(source.Name) + extension;
        var made = await step.Content.CreateAsync(name, async (target, token) =>
        {
            using var input = data.AsStream();
            await input.CopyToAsync(target, token);
        }, ct);
        return NodeResult.Next(new { content = made });
    }

    /// <summary>The smallest rectangle holding every pixel that differs from the top-left corner's color by more than the tolerance.</summary>
    public static SKRectI ContentBounds(SKBitmap bitmap, int tolerance)
    {
        ReadOnlySpan<byte> px = bitmap.GetPixelSpan();
        var stride = bitmap.RowBytes;
        int w = bitmap.Width, h = bitmap.Height;
        var top = 0;
        while (top < h && !Differs(px, stride, tolerance, 0, w, top, top + 1))
        {
            top++;
        }
        if (top == h)
        {
            return new SKRectI(0, 0, w, h);
        }
        var bottom = h;
        while (bottom > top + 1 && !Differs(px, stride, tolerance, 0, w, bottom - 1, bottom))
        {
            bottom--;
        }
        var left = 0;
        while (left < w - 1 && !Differs(px, stride, tolerance, left, left + 1, top, bottom))
        {
            left++;
        }
        var right = w;
        while (right > left + 1 && !Differs(px, stride, tolerance, right - 1, right, top, bottom))
        {
            right--;
        }
        return new SKRectI(left, top, right, bottom);
    }

    private static bool Differs(ReadOnlySpan<byte> px, int stride, int tolerance, int x0, int x1, int y0, int y1)
    {
        for (var y = y0; y < y1; y++)
        {
            for (var x = x0; x < x1; x++)
            {
                var i = y * stride + x * 4;
                for (var c = 0; c < 4; c++)
                {
                    if (Math.Abs(px[i + c] - px[c]) > tolerance)
                    {
                        return true;
                    }
                }
            }
        }
        return false;
    }
}
