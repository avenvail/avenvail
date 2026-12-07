namespace Avenvail.Plugins.Documents;

/// <summary>Stores the text a document already contains as its "Document text" attachment, so search finds it.</summary>
public sealed class DocumentTextProcessor : IFileProcessor
{
    public const string AttachmentName = "Document text";

    public string Id => "avenvail.documents.text";

    public int Version => 1;

    public ProcessorInfo Info => new("Document text", "Reads the text inside PDF, Office, OpenDocument, EPUB, RTF, HTML, email and text files so search finds it.", MaxInputBytes: DocumentText.MaxInputBytes);

    public bool Accepts(ProcessorFile file) => file.Size <= DocumentText.MaxInputBytes && DocumentText.Supports(file.MimeType, file.Name);

    public Task<ProcessorResult> ProcessAsync(ProcessorFile file, Stream content, CancellationToken ct)
    {
        ExtractedText extracted;
        try
        {
            extracted = DocumentText.Extract(content, file.MimeType, file.Name, ct);
        }
        catch (DocumentTextException e)
        {
            throw new PermanentJobException(e.Message, e);
        }
        return Task.FromResult(new ProcessorResult { Text = new TextOutput(AttachmentName, extracted.Text) });
    }
}
