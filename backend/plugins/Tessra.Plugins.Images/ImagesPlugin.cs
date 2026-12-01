using Microsoft.Extensions.DependencyInjection;
using Tessra.Plugins;

namespace Tessra.Plugins.Images;

public sealed class ImagesPlugin : ITessraPlugin
{
    public string Id => "tessra.images";

    public void Configure(ITessraPluginBuilder plugin)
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
