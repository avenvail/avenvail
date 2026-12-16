namespace Avenvail.Plugins.Media;

public sealed class MediaPlugin : IAvenvailPlugin
{
    public string Id => "avenvail.media";

    public void Configure(IAvenvailPluginBuilder plugin)
    {
        plugin.AddConnectionType<AvenvailMediaConnection, AvenvailMediaConnectionType>();
        plugin.AddFileProcessor<MediaPosterProcessor>();
        plugin.AddFileProcessor<MediaFactsProcessor>();
        plugin.AddNode<ReadMediaMetadataNode, ReadMediaMetadataExecutor>();
        plugin.AddNode<CompressVideoNode, CompressVideoExecutor>();
    }
}
