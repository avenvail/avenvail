using SkiaSharp;
using Avenvail.Plugins;

namespace Avenvail.Plugins.Images;

/// <summary>Reads the upright size and date taken of content that isn't saved yet.</summary>
public sealed class ImageInspector : IContentInspector
{
    public bool Accepts(string mimeType) => ImageProcessor.Types.Contains(mimeType);

    public FileFacts? Inspect(Stream content)
    {
        var takenAt = ImageProcessor.ReadTakenAt(content);
        content.Position = 0;
        using var managed = new SKManagedStream(content, disposeManagedStream: false);
        using var codec = SKCodec.Create(managed);
        if (codec is null || codec.Info.Width <= 0 || codec.Info.Height <= 0)
        {
            return null;
        }
        var swap = codec.EncodedOrigin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        var (width, height) = swap ? (codec.Info.Height, codec.Info.Width) : (codec.Info.Width, codec.Info.Height);
        return new FileFacts(width, height, takenAt);
    }
}
