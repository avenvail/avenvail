using System.ComponentModel.DataAnnotations;
using System.Text.Json.Nodes;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Plugins.Ocr;

public enum PresetOverride
{
    Preset,
    On,
    Off,
}

public enum SegmentationOverride
{
    Preset,
    Auto,
    Block,
    Sparse,
    Line,
}

public sealed class ExtractTextNode : NodeDescriptor<ExtractTextNode.Settings>
{
    public const string NoTextPort = "no-text";
    public const string LanguagesEditor = "ocr-languages";
    public const int MaxWords = 2_000;
    public const int PreviewCharacters = 500;
    public const string AttachmentName = "OCR text";
    public const int MaxTextBytes = 1024 * 1024;

    public sealed record Settings(
        [property: Setting("Connection", Placeholder = "Choose an OCR connection"), Required, Connection(TextRecognition.CapabilityId, TextRecognition.CapabilityVersion), Group("engine")] ConnectionRef Connection,
        [property: Setting("File"), Required, Bindable, Editor(EditorAttribute.AiImage), Accepts(ValueFormats.Image, ValueFormats.Document), Group("inputs")] ContentRef Image,
        [property: Setting("Language", Placeholder = "Connection default"), MaxLength(100), RegularExpression(AvenvailOcrConnection.LanguagesPattern), Editor(LanguagesEditor), Group("engine")] string? Language = null,
        [property: Setting("Preset"), Group("recognition"), Summary,
            Choice(OcrPreset.Auto, "Automatic", Help = "Finds the layout by itself. A good start for most images."),
            Choice(OcrPreset.Screenshot, "Screenshot", Help = "Enlarges small interface text, light or dark."),
            Choice(OcrPreset.Document, "Document", Help = "Receipts, forms and single-column pages, read line by line so amounts stay with their labels."),
            Choice(OcrPreset.Sparse, "Sparse text", Help = "Scattered words in photos, signs and busy images.")] OcrPreset Preset = OcrPreset.Auto,
        [property: Setting("Page segmentation", Span = SettingSpan.Half), Group("advanced")] SegmentationOverride Segmentation = SegmentationOverride.Preset,
        [property: Setting("Scale", Help = "Enlarges the image 1 to 4 times before reading. Larger reads small text better, but takes longer.", Placeholder = "Preset default", Span = SettingSpan.Half), Range(1, 4), Group("advanced")] int? Scale = null,
        [property: Setting("Invert colors", Help = "For light text on a dark background.", Span = SettingSpan.Half)
            , Group("advanced")] PresetOverride Invert = PresetOverride.Preset,
        [property: Setting("Black and white", Help = "Turns the image into black and white first, which can help with uneven backgrounds.", Span = SettingSpan.Half), Group("advanced")] PresetOverride Threshold = PresetOverride.Preset);

    public override string Id => "avenvail.ocr.extract-text";
    public override int Version => 1;
    public override NodeKind Kind => NodeKind.Transform;
    public override NodeCategory Category => NodeCategory.AiAndText;
    public override bool ExternalProcessing => true;
    public override DataTransmitted DataTransmitted => DataTransmitted.FileContent;
    public override RetrySafety RetrySafety => RetrySafety.Safe;
    public override ResourceClass ResourceClass => ResourceClass.External;
    public override TimeSpan Timeout => TimeSpan.FromMinutes(5);
    public override string Name => "Extract text";
    public override string Description => "Reads the text in an image or a scanned document with OCR.";
    public override IReadOnlyDictionary<string, IReadOnlyList<string>> SuggestedNext => AfterNext("avenvail.core.add-attachment", "avenvail.ai.extract", "avenvail.ai.summarize");
    public override string Icon => "i-lucide-scan-text";
    public override IReadOnlyList<string> Aliases => ["OCR", "Read text", "Recognize text"];
    public override IReadOnlyList<string> Keywords => ["ocr", "tesseract", "text recognition", "scan", "screenshot", "receipt", "pdf", "scanned pdf", "document"];
    public override ConfigurationSurface Surface => ConfigurationSurface.Both;

    public override IReadOnlyList<SettingGroup> Groups =>
    [
        new("engine", "OCR", Collapsible: false),
        new("inputs", "Which file should be read?", Collapsible: false,
            Help: "Every connection reads images. Hosted services also read PDFs, and some read Office files."),
        new("recognition", "What kind of image is it?", Collapsible: false,
            Help: "This step only reads text. Add an Add attachment step to store it with the file, where search finds it."),
        new("advanced", "Preprocessing", EmptySummary: "Preset defaults", Advanced: true,
            Help: "Overrides how the preset prepares the image. Leave these alone unless text is being missed."),
    ];

    /// <summary>Words in text that came without word boxes, skipping Markdown such as table pipes and rules.</summary>
    internal static int CountWords(string text) =>
        text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Count(t => t.Any(char.IsLetterOrDigit));

    public override IReadOnlyList<NodeOutput> Outputs =>
    [
        new("text", WorkflowType.WorkingAttachment, Sensitive: true, Label: "Text", Description: "The recognized text, line by line, for Add attachment or an AI step, cut at 1 MiB. Empty when the file has no text.", MayBeEmpty: true, Format: ValueFormats.Text),
        new("preview", WorkflowType.String, Sensitive: true, Label: "Preview", Description: $"The first {PreviewCharacters} characters of the text, for conditions and templates."),
        new("hasText", WorkflowType.Boolean, Label: "Has text", Description: "Whether any text was found."),
        new("confidence", WorkflowType.Number, Label: "Confidence", Description: "How sure the engine is of the text, from 0 to 1, weighted by word length.", MayBeEmpty: true, Example: "0.92"),
        new("words", WorkflowType.List, Sensitive: true, Label: "Words", Description: $"Each word with its confidence and position in the image, up to {MaxWords}. Empty for documents, and for engines that return text without word positions, such as Mistral OCR, LlamaParse and AI vision models."),
        new("ocr", WorkflowType.Object, Label: "OCR details", Description: "The languages, preset, image size or page count, and how long it took."),
    ];

    public override IReadOnlyList<string> PortsFor(JsonObject settings) => [NextPort, NoTextPort];

    public override IReadOnlyList<string> ConnectionFeaturesFor(string setting, JsonObject settings)
    {
        if (setting != "connection")
        {
            return [];
        }
        var features = new List<string>();
        if (HasOverrides(settings))
        {
            features.Add(TextRecognition.Preprocessing);
        }
        if (settings["language"] is JsonValue value && value.TryGetValue<string>(out var language) && !string.IsNullOrWhiteSpace(language))
        {
            features.Add(TextRecognition.Languages);
        }
        return features;
    }

    private static bool HasOverrides(JsonObject settings) =>
        settings["scale"] is not null
        || ((string?)settings["segmentation"] ?? "preset") != "preset"
        || ((string?)settings["invert"] ?? "preset") != "preset"
        || ((string?)settings["threshold"] ?? "preset") != "preset";
}

public sealed class ExtractTextExecutor : INodeExecutor<ExtractTextNode.Settings>
{
    public async Task<NodeResult> ExecuteAsync(NodeContext<ExtractTextNode.Settings> step, CancellationToken ct)
    {
        var s = step.Settings;
        var info = await step.Content.GetAsync(s.Image, ct);
        var advanced = new OcrPreprocessing(
            s.Segmentation switch
            {
                SegmentationOverride.Auto => OcrSegmentation.Auto,
                SegmentationOverride.Block => OcrSegmentation.Block,
                SegmentationOverride.Sparse => OcrSegmentation.Sparse,
                SegmentationOverride.Line => OcrSegmentation.Line,
                _ => null,
            },
            s.Scale,
            Toggle(s.Invert),
            Toggle(s.Threshold));
        var client = await step.Connections.GetAsync<IOcrClient>(s.Connection, ct);
        var types = client.MediaTypes ?? OcrMediaTypes.Images;
        if (!types.Contains(info.MimeType, StringComparer.OrdinalIgnoreCase))
        {
            throw new NodeException("ocr_input_unsupported", Unsupported(info.Name, info.MimeType, types));
        }
        var document = !OcrMediaTypes.IsImage(info.MimeType);
        await using var image = await step.Content.OpenReadAsync(s.Image, ct);
        var remaining = step.Deadline - DateTime.UtcNow;
        var result = await client.RecognizeAsync(new OcrRequest(image, info.MimeType, info.Size,
            s.Language is null ? [] : AvenvailOcrConnection.LanguagesOf(s.Language), s.Preset, step.IdempotencyKey)
        {
            Advanced = advanced.IsEmpty ? null : advanced,
            Timeout = remaining > TimeSpan.FromSeconds(5) ? remaining - TimeSpan.FromSeconds(2) : null,
            RunId = step.RunId,
            StepId = step.StepId,
            Width = info.Width,
            Height = info.Height,
        }, ct);
        var pageCount = result.PageCount ?? (document && result.Pages is not null && info.MimeType.Equals(OcrMediaTypes.Pdf, StringComparison.OrdinalIgnoreCase)
            ? await PdfPagesAsync(step, s.Image, ct)
            : null);
        var read = result.Text.Trim();
        var text = TextLimits.CutUtf8(read, ExtractTextNode.MaxTextBytes);
        var wordCount = result.Words.Count > 0 ? result.Words.Count : ExtractTextNode.CountWords(text);
        var details = new JsonObject
        {
            ["languages"] = new JsonArray([.. result.Languages.Select(l => JsonValue.Create(l))]),
            ["preset"] = s.Preset.ToString().ToLowerInvariant(),
            ["mediaType"] = info.MimeType,
            ["pages"] = result.Pages ?? (document ? null : 1),
            ["pageCount"] = pageCount,
            ["pagesTruncated"] = document ? (result.Pages is { } pages && pageCount is { } count ? count > pages : null) : false,
            ["textTruncated"] = text.Length < read.Length,
            ["width"] = result.Width,
            ["height"] = result.Height,
            ["durationMs"] = (long)result.Duration.TotalMilliseconds,
            ["wordCount"] = wordCount,
            ["wordsTruncated"] = result.Words.Count > ExtractTextNode.MaxWords,
            ["wordBoxes"] = result.Words.Count > 0,
        };
        var words = new JsonArray([.. result.Words.Take(ExtractTextNode.MaxWords).Select(w => (JsonNode)new JsonObject
        {
            ["text"] = w.Text,
            ["confidence"] = w.Confidence,
            ["left"] = w.Left,
            ["top"] = w.Top,
            ["width"] = w.Width,
            ["height"] = w.Height,
            ["line"] = w.Line,
        })]);
        if (text.Length < read.Length)
        {
            step.Log("The text was cut at 1 MiB, the most an attachment holds.");
        }
        if (pageCount > result.Pages)
        {
            step.Log(CloudOcr.Invariant($"The engine read {result.Pages} of the document's {pageCount} pages."));
        }
        else if (document && (result.Pages is null || pageCount is null))
        {
            step.Log("The engine doesn't say whether it read every page.");
        }
        if (!document && text.Length > 0 && result.Words.Count == 0)
        {
            step.Log("No word positions were returned for this image. Words is empty, and the word count comes from the recognized text.");
        }
        if (text.Length == 0)
        {
            step.Log(document ? "The document has no text the engine could read." : "The image has no text the engine could read.");
            return NodeResult.ToPort(ExtractTextNode.NoTextPort, new JsonObject
            {
                ["text"] = null,
                ["preview"] = "",
                ["hasText"] = false,
                ["confidence"] = null,
                ["words"] = words,
                ["ocr"] = details,
            });
        }
        var attachment = await step.Content.CreateAttachmentAsync(ExtractTextNode.AttachmentName, AttachmentKind.Text, text, ct);
        step.Log(result.Pages is > 1 ? $"Read {wordCount} words on {result.Pages} pages in {result.Duration.TotalSeconds:0.#} s." : $"Read {wordCount} words in {result.Duration.TotalSeconds:0.#} s.");
        return NodeResult.Next(new JsonObject
        {
            ["text"] = System.Text.Json.JsonSerializer.SerializeToNode(attachment, WorkflowJson.Options),
            ["preview"] = TextLimits.Preview(text, ExtractTextNode.PreviewCharacters),
            ["hasText"] = true,
            ["confidence"] = result.Confidence,
            ["words"] = words,
            ["ocr"] = details,
        });
    }

    /// <summary>The PDF's page count, so an engine that stopped early can be told apart from one that read it all; null when the PDF can't be opened.</summary>
    private static async Task<int?> PdfPagesAsync(NodeContext<ExtractTextNode.Settings> step, ContentRef content, CancellationToken ct)
    {
        try
        {
            await using var stream = await step.Content.OpenReadAsync(content, ct);
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, ct);
            buffer.Position = 0;
            using var pdf = UglyToad.PdfPig.PdfDocument.Open(buffer, new UglyToad.PdfPig.ParsingOptions { UseLenientParsing = true, SkipMissingFonts = true });
            return pdf.NumberOfPages;
        }
        catch (Exception e) when (e is not OperationCanceledException and not OutOfMemoryException)
        {
            return null;
        }
    }

    internal static string Unsupported(string name, string mediaType, IReadOnlyCollection<string> types)
    {
        var message = $"“{name}” is {CloudOcr.Describe(mediaType)}, which this OCR connection doesn't read. It reads {CloudOcr.Describe(types)}.";
        if (OcrMediaTypes.IsImage(mediaType))
        {
            return message + " Convert the image first.";
        }
        return message + " Read document text reads the text a document already holds without OCR. For scanned documents, use a connection that reads them, such as Azure Document Intelligence, Mistral OCR or LlamaParse.";
    }

    private static bool? Toggle(PresetOverride value) => value switch
    {
        PresetOverride.On => true,
        PresetOverride.Off => false,
        _ => null,
    };
}
