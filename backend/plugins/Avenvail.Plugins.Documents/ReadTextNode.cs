using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Plugins.Documents;

public sealed class ReadTextNode : NodeDescriptor<ReadTextNode.Settings>
{
    public const string NoTextPort = "no-text";
    public const int PreviewCharacters = 500;

    public sealed record Settings([property: Setting("Document"), Bindable, Required, Accepts(ValueFormats.Document)] ContentRef Content);

    public override string Id => "avenvail.documents.read-text";
    public override int Version => 1;
    public override NodeKind Kind => NodeKind.Transform;
    public override NodeCategory Category => NodeCategory.AiAndText;
    public override ResourceClass ResourceClass => ResourceClass.Cpu;
    public override RetrySafety RetrySafety => RetrySafety.Safe;
    public override TimeSpan Timeout => TimeSpan.FromMinutes(5);
    public override string Name => "Read document text";
    public override string Description => "Reads the text a PDF, Office file, e-book, email or web page already contains, without OCR.";
    public override IReadOnlyDictionary<string, IReadOnlyList<string>> SuggestedNext => AfterNext("avenvail.ai.extract", "avenvail.ai.summarize", "avenvail.ai.classify");
    public override string Icon => "i-lucide-file-text";
    public override IReadOnlyList<string> Aliases => ["Extract document text", "PDF text", "Document to text"];
    public override IReadOnlyList<string> Keywords => ["pdf", "docx", "word", "excel", "xlsx", "powerpoint", "pptx", "odt", "rtf", "epub", "html", "email", "eml", "text"];

    public override IReadOnlyList<NodeOutput> Outputs =>
    [
        new("text", WorkflowType.WorkingAttachment, Sensitive: true, Label: "Text", Description: "The document's text, for Add attachment or an AI step. Empty when the document has no text, such as a scanned PDF.", MayBeEmpty: true, Format: ValueFormats.Text),
        new("preview", WorkflowType.String, Sensitive: true, Label: "Preview", Description: $"The first {PreviewCharacters} characters of the text, for conditions and templates."),
        new("hasText", WorkflowType.Boolean, Label: "Has text", Description: "Whether the document has any text."),
        new("document", WorkflowType.Object, Label: "Document details", Description: "The format, the number of pages, slides, sheets or chapters where known, whether the text was cut short, and how many PDF pages could not be read."),
    ];

    public override IReadOnlyList<string> PortsFor(JsonObject settings) => [NextPort, NoTextPort];
}

public sealed class ReadTextExecutor : INodeExecutor<ReadTextNode.Settings>
{
    public async Task<NodeResult> ExecuteAsync(NodeContext<ReadTextNode.Settings> step, CancellationToken ct)
    {
        var info = await step.Content.GetAsync(step.Settings.Content, ct);
        if (!DocumentText.Supports(info.MimeType, info.Name))
        {
            throw new NodeException("document_unsupported", $"“{info.Name}” is {info.MimeType}. Read document text reads PDF, Word, Excel, PowerPoint, OpenDocument, EPUB, RTF, HTML, email and text files.");
        }
        if (info.Size > DocumentText.MaxInputBytes)
        {
            throw new NodeException("document_too_large", $"“{info.Name}” is larger than {DocumentText.MaxInputBytes / (1024 * 1024)} MiB.");
        }
        await using var content = await step.Content.OpenReadAsync(step.Settings.Content, ct);
        ExtractedText extracted;
        try
        {
            extracted = await Task.Run(() => DocumentText.Extract(content, info.MimeType, info.Name, ct), ct);
        }
        catch (DocumentTextException e)
        {
            throw new NodeException("document_unreadable", $"“{info.Name}”: {e.Message}", inner: e);
        }
        var details = new JsonObject
        {
            ["format"] = JsonNamingPolicy.CamelCase.ConvertName(extracted.Format.ToString()),
            ["pages"] = extracted.Pages,
            ["characters"] = extracted.Text.Length,
            ["truncated"] = extracted.Truncated,
            ["unreadPages"] = extracted.UnreadPages,
        };
        if (extracted.Text.Length == 0)
        {
            step.Log("The document has no text. A scanned document needs OCR.");
            return NodeResult.ToPort(ReadTextNode.NoTextPort, new JsonObject
            {
                ["text"] = null,
                ["preview"] = "",
                ["hasText"] = false,
                ["document"] = details,
            });
        }
        var attachment = await step.Content.CreateAttachmentAsync(DocumentTextProcessor.AttachmentName, AttachmentKind.Text, extracted.Text, ct);
        step.Log(extracted.Truncated ? $"Read {extracted.Text.Length} characters; the rest was cut." : $"Read {extracted.Text.Length} characters.");
        if (extracted.UnreadPages > 0)
        {
            step.Log($"{extracted.UnreadPages} of {extracted.Pages} pages could not be read.");
        }
        return NodeResult.Next(new JsonObject
        {
            ["text"] = JsonSerializer.SerializeToNode(attachment, WorkflowJson.Options),
            ["preview"] = TextLimits.Preview(extracted.Text, ReadTextNode.PreviewCharacters),
            ["hasText"] = true,
            ["document"] = details,
        });
    }
}
