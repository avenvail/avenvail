namespace Tessra.Plugins.Ocr;

public sealed class OcrPlugin : ITessraPlugin
{
    public string Id => "tessra.ocr";

    public void Configure(ITessraPluginBuilder plugin)
    {
        plugin.AddConnectionType<TessraOcrConnection, TessraOcrConnectionType>();
        plugin.AddNode<ExtractTextNode, ExtractTextExecutor>();
        using var reader = new StreamReader(typeof(OcrPlugin).Assembly.GetManifestResourceStream("templates/searchable-images.json")!);
        plugin.AddWorkflowTemplate(reader.ReadToEnd());
    }
}
