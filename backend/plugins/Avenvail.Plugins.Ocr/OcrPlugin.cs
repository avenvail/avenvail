namespace Avenvail.Plugins.Ocr;

public sealed class OcrPlugin : IAvenvailPlugin
{
    public string Id => "avenvail.ocr";

    public void Configure(IAvenvailPluginBuilder plugin)
    {
        plugin.AddConnectionType<AvenvailOcrConnection, AvenvailOcrConnectionType>();
        plugin.AddConnectionType<GoogleVisionConnection, GoogleVisionConnectionType>();
        plugin.AddConnectionType<AzureDocumentIntelligenceConnection, AzureDocumentIntelligenceConnectionType>();
        plugin.AddConnectionType<TextractConnection, TextractConnectionType>();
        plugin.AddConnectionType<MistralOcrConnection, MistralOcrConnectionType>();
        plugin.AddConnectionType<LlamaParseConnection, LlamaParseConnectionType>();
        plugin.AddNode<ExtractTextNode, ExtractTextExecutor>();
        using var reader = new StreamReader(typeof(OcrPlugin).Assembly.GetManifestResourceStream("templates/searchable-images.json")!);
        plugin.AddWorkflowTemplate(reader.ReadToEnd());
    }
}
