using Avenvail.Plugins.Connections;

namespace Avenvail.Plugins.Capabilities;

// Experimental version 1 of the ocr contract (https://docs.avenvail.dev/development/plugins#ocr). It may change before 1.0.

/// <summary>Reads the text in an image or a scanned document. Any engine can provide it; Avenvail OCR is the first-party one.</summary>
public sealed class TextRecognition : Capability<IOcrClient>
{
    public const string CapabilityId = "ocr";
    public const int CapabilityVersion = 1;
    public static readonly string CapabilityKey = KeyOf(CapabilityId, CapabilityVersion);

    /// <summary>The engine takes <see cref="OcrRequest.Advanced"/> preprocessing settings.</summary>
    public const string Preprocessing = "preprocessing";

    /// <summary>The engine reads the languages in <see cref="OcrRequest.Languages"/>. Engines without it find the language themselves.</summary>
    public const string Languages = "languages";

    public override string Id => CapabilityId;

    public override int Version => CapabilityVersion;

    public override string Name => "Text recognition (OCR)";

    public override IReadOnlyList<CapabilityFeature> Features =>
        [
            new(Preprocessing, "Preprocessing settings", "Steps can override how images are prepared, such as their scale or segmentation."),
            new(Languages, "Language choice", "Steps can choose which languages to read."),
        ];
}

public interface IOcrClient
{
    /// <summary>The language codes used when a step names none.</summary>
    IReadOnlyList<string> DefaultLanguages { get; }

    /// <summary>The languages the engine has, as it lists them.</summary>
    Task<IReadOnlyList<OcrLanguage>> ListLanguagesAsync(CancellationToken ct);

    /// <summary>
    /// The media types the engine reads, images and documents such as <c>application/pdf</c>, or null for the images
    /// in <see cref="OcrMediaTypes.Images"/>.
    /// </summary>
    IReadOnlyCollection<string>? MediaTypes => null;

    /// <summary>
    /// Reads one image or document, every page of it the engine can. A file with no text succeeds with empty <see cref="OcrResult.Text"/>; only a failure to
    /// read throws. Engine errors are <see cref="Workflows.NodeException"/>s with codes starting <c>ocr_</c>, or
    /// classified by <see cref="Outbound"/>.
    /// </summary>
    Task<OcrResult> RecognizeAsync(OcrRequest request, CancellationToken ct);
}

public sealed record OcrLanguage(string Code, string Name);

public enum OcrPreset
{
    /// <summary>Lets the engine find the text's layout.</summary>
    Auto,

    /// <summary>Small interface text, light or dark.</summary>
    Screenshot,

    /// <summary>Receipts, forms and single-column pages, read line by line.</summary>
    Document,

    /// <summary>Scattered text in photos, signs and busy images.</summary>
    Sparse,
}

public enum OcrSegmentation
{
    Auto,
    Block,
    Sparse,
    Line,
}

/// <summary>Overrides for the preset. Null keeps the preset's choice.</summary>
/// <param name="Scale">How much to enlarge the image, from 1 to 4.</param>
/// <param name="Invert">Whether to swap light and dark, for light text on a dark background.</param>
/// <param name="Threshold">Whether to turn the image into black and white first.</param>
public sealed record OcrPreprocessing(OcrSegmentation? Segmentation = null, int? Scale = null, bool? Invert = null, bool? Threshold = null)
{
    public bool IsEmpty => Segmentation is null && Scale is null && Invert is null && Threshold is null;
}

/// <param name="Content">The file's bytes. The caller owns the stream.</param>
/// <param name="Languages">Language codes, or empty for <see cref="IOcrClient.DefaultLanguages"/>.</param>
/// <param name="IdempotencyKey">The same for every attempt of one step.</param>
/// <param name="Timeout">How long the engine may take, when the step limits it.</param>
public sealed record OcrRequest(Stream Content, string MediaType, long Length, IReadOnlyList<string> Languages, OcrPreset Preset, string IdempotencyKey)
{
    public OcrPreprocessing? Advanced { get; init; }

    public TimeSpan? Timeout { get; init; }

    public Guid? RunId { get; init; }

    public string? StepId { get; init; }

    /// <summary>The image's size in pixels, when known.</summary>
    public int? Width { get; init; }

    public int? Height { get; init; }
}

/// <param name="Confidence">From 0 to 1, or null when no text was found.</param>
/// <param name="Words">For images; engines may leave it empty for documents, whose pages have no pixels.</param>
/// <param name="Width">The image's width in pixels, or 0 for a document.</param>
public sealed record OcrResult(string Text, double? Confidence, IReadOnlyList<OcrWord> Words, IReadOnlyList<string> Languages, int Width, int Height, TimeSpan Duration)
{
    /// <summary>How many pages were read, when the engine says.</summary>
    public int? Pages { get; init; }

    /// <summary>How many pages the document has, when the engine read fewer than all of them.</summary>
    public int? PageCount { get; init; }
}

public static class OcrMediaTypes
{
    public const string Pdf = "application/pdf";
    public const string Docx = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";
    public const string Xlsx = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
    public const string Pptx = "application/vnd.openxmlformats-officedocument.presentationml.presentation";

    /// <summary>The images an engine reads when it names no <see cref="IOcrClient.MediaTypes"/>.</summary>
    public static readonly IReadOnlyCollection<string> Images = ["image/png", "image/jpeg", "image/webp", "image/gif", "image/bmp"];

    public static bool IsImage(string mediaType) => mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase);
}

/// <summary>A recognized word and its box, in the original image's pixels. Words on one line share <see cref="Line"/>.</summary>
public sealed record OcrWord(string Text, double Confidence, int Left, int Top, int Width, int Height, int Line);
