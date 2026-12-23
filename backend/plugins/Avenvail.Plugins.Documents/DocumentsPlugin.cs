using System.Text;

namespace Avenvail.Plugins.Documents;

public sealed class DocumentsPlugin : IAvenvailPlugin
{
    public string Id => "avenvail.documents";

    public void Configure(IAvenvailPluginBuilder plugin)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        plugin.AddFileProcessor<DocumentTextProcessor>();
        plugin.AddFileProcessor<PdfThumbnailProcessor>();
        plugin.AddNode<ReadTextNode, ReadTextExecutor>();
        plugin.AddNode<SaveAttachmentsNode, SaveAttachmentsExecutor>();
    }
}
