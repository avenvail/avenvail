using Microsoft.Extensions.DependencyInjection;
using Avenvail.Plugins;

namespace Avenvail.Plugins.Images;

public sealed class ImagesPlugin : IAvenvailPlugin
{
    public string Id => "avenvail.images";

    public void Configure(IAvenvailPluginBuilder plugin)
    {
        plugin.AddFileProcessor<ImageProcessor>();
        plugin.Services.AddSingleton<IContentInspector, ImageInspector>();
        plugin.AddNode<StripMetadataNode, StripMetadataExecutor>();
        plugin.AddNode<AutoCropNode, AutoCropExecutor>();
        plugin.AddNode<ResizeNode, ResizeExecutor>();
        plugin.AddNode<ConvertNode, ConvertExecutor>();
        plugin.AddNode<CompressNode, CompressExecutor>();
    }
}
