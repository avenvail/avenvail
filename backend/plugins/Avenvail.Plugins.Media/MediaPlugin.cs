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
        plugin.AddNode<TrimVideoNode, TrimVideoExecutor>();
        plugin.AddNode<ResizeVideoNode, ResizeVideoExecutor>();
        plugin.AddNode<ChangeFrameRateNode, ChangeFrameRateExecutor>();
        plugin.AddNode<ModifyAudioNode, ModifyAudioExecutor>();
        plugin.AddNode<RemoveMetadataNode, RemoveMetadataExecutor>();
    }
}
