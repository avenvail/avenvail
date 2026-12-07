namespace Avenvail.Plugins.Documents;

public sealed class DocumentsPlugin : IAvenvailPlugin
{
    public string Id => "avenvail.documents";

    public void Configure(IAvenvailPluginBuilder plugin)
    {
        plugin.AddFileProcessor<DocumentTextProcessor>();
        plugin.AddFileProcessor<PdfThumbnailProcessor>();
        plugin.AddNode<ReadTextNode, ReadTextExecutor>();
    }
}
