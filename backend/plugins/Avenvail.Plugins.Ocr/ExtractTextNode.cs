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

    public sealed record Settings(
        [property: Setting("Connection", Placeholder = "Choose an OCR connection"), Required, Connection(TextRecognition.CapabilityId, TextRecognition.CapabilityVersion), Group("engine")] ConnectionRef Connection,
        [property: Setting("Image"), Required, Bindable, Editor(EditorAttribute.AiImage), Group("inputs")] ContentRef Image,
        [property: Setting("Language", Placeholder = "Connection default"), MaxLength(100), RegularExpression(AvenvailOcrConnection.LanguagesPattern), Editor(LanguagesEditor), Group("engine")] string? Language = null,
        [property: Setting("Preset"), Group("recognition"), Summary,
            Choice(OcrPreset.Auto, "Automatic", Help = "Finds the layout by itself. A good start for most images."),
            Choice(OcrPreset.Screenshot, "Screenshot", Help = "Enlarges small interface text, light or dark."),
            Choice(OcrPreset.Document, "Document", Help = "Receipts, forms and single-column pages, read line by line so amounts stay with their labels."),
            Choice(OcrPreset.Sparse, "Sparse text", Help = "Scattered words in photos, signs and busy images.")] OcrPreset Preset = OcrPreset.Auto,
        [property: Setting("Page segmentation"), Group("advanced")] SegmentationOverride Segmentation = SegmentationOverride.Preset,
        [property: Setting("Scale", Help = "Enlarges the image 1 to 4 times before reading. Larger reads small text better, but takes longer.", Placeholder = "Preset default"), Range(1, 4), Group("advanced")] int? Scale = null,
        [property: Setting("Invert colors", Help = "For light text on a dark background.")
            , Group("advanced")] PresetOverride Invert = PresetOverride.Preset,
        [property: Setting("Black and white", Help = "Turns the image into black and white first, which can help with uneven backgrounds."), Group("advanced")] PresetOverride Threshold = PresetOverride.Preset);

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
    public override string Description => "Reads the text in an image with OCR.";
    public override string Icon => "i-lucide-scan-text";
    public override IReadOnlyList<string> Aliases => ["OCR", "Read text", "Recognize text"];
    public override IReadOnlyList<string> Keywords => ["ocr", "tesseract", "text recognition", "scan", "screenshot", "receipt"];
    public override ConfigurationSurface Surface => ConfigurationSurface.Both;

    public override IReadOnlyList<SettingGroup> Groups =>
    [
        new("engine", "OCR", Collapsible: false, Columns: 2),
        new("inputs", "Which image should be read?", Collapsible: false),
        new("recognition", "What kind of image is it?", Collapsible: false,
            Help: "This step only reads text. Add an Add attachment step to store it with the file, where search finds it."),
        new("advanced", "Preprocessing", EmptySummary: "Preset defaults", Advanced: true, Columns: 2,
            Help: "Overrides how the preset prepares the image. Leave these alone unless text is being missed."),
    ];

    public override IReadOnlyList<NodeOutput> Outputs =>
    [
        new("text", WorkflowType.WorkingAttachment, Sensitive: true, Label: "Text", Description: "The recognized text, line by line, for Add attachment or an AI step. Empty when the image has no text.", MayBeEmpty: true),
        new("preview", WorkflowType.String, Sensitive: true, Label: "Preview", Description: $"The first {PreviewCharacters} characters of the text, for conditions and templates."),
        new("hasText", WorkflowType.Boolean, Label: "Has text", Description: "Whether any text was found."),
        new("confidence", WorkflowType.Number, Label: "Confidence", Description: "How sure the engine is of the text, from 0 to 1, weighted by word length.", MayBeEmpty: true, Example: "0.92"),
        new("words", WorkflowType.List, Sensitive: true, Label: "Words", Description: $"Each word with its confidence and position in the image, up to {MaxWords}."),
        new("ocr", WorkflowType.Object, Label: "OCR details", Description: "The languages, preset and image size used, and how long it took."),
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
    public static readonly HashSet<string> ImageTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "image/png", "image/jpeg", "image/webp", "image/gif", "image/bmp",
    };

    public async Task<NodeResult> ExecuteAsync(NodeContext<ExtractTextNode.Settings> step, CancellationToken ct)
    {
        var s = step.Settings;
        var info = await step.Content.GetAsync(s.Image, ct);
        if (!ImageTypes.Contains(info.MimeType))
        {
            throw new NodeException("ocr_input_unsupported", $"“{info.Name}” is {info.MimeType}. Extract text reads PNG, JPEG, WebP, GIF and BMP images.");
        }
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
        if (client.MediaTypes is { } types && !types.Contains(info.MimeType, StringComparer.OrdinalIgnoreCase))
        {
            throw new NodeException("ocr_input_unsupported", $"“{info.Name}” is {info.MimeType}, which this OCR service doesn't read. It reads {CloudOcr.Describe(types)}. Convert the image first.");
        }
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
        var text = result.Text.Trim();
        var wordCount = result.Words.Count > 0 ? result.Words.Count : text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
        var details = new JsonObject
        {
            ["languages"] = new JsonArray([.. result.Languages.Select(l => JsonValue.Create(l))]),
            ["preset"] = s.Preset.ToString().ToLowerInvariant(),
            ["width"] = result.Width,
            ["height"] = result.Height,
            ["durationMs"] = (long)result.Duration.TotalMilliseconds,
            ["wordCount"] = wordCount,
            ["wordsTruncated"] = result.Words.Count > ExtractTextNode.MaxWords,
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
        if (text.Length == 0)
        {
            step.Log("The image has no text the engine could read.");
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
        step.Log($"Read {wordCount} words in {result.Duration.TotalSeconds:0.#} s.");
        return NodeResult.Next(new JsonObject
        {
            ["text"] = System.Text.Json.JsonSerializer.SerializeToNode(attachment, WorkflowJson.Options),
            ["preview"] = text.Length > ExtractTextNode.PreviewCharacters ? text[..ExtractTextNode.PreviewCharacters] : text,
            ["hasText"] = true,
            ["confidence"] = result.Confidence,
            ["words"] = words,
            ["ocr"] = details,
        });
    }

    private static bool? Toggle(PresetOverride value) => value switch
    {
        PresetOverride.On => true,
        PresetOverride.Off => false,
        _ => null,
    };
}
