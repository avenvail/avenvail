using Tessra.Plugins;

namespace Tessra.Plugins.Images;

public sealed class ImagesPlugin : ITessraPlugin
{
    public string Id => "tessra.images";

    public void Configure(ITessraPluginBuilder plugin) => plugin.AddFileProcessor<ImageProcessor>();
}
