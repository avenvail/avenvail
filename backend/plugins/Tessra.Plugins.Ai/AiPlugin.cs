using Microsoft.Extensions.DependencyInjection;

namespace Tessra.Plugins.Ai;

public sealed class AiPlugin : ITessraPlugin
{
    public string Id => "tessra.ai";

    public void Configure(ITessraPluginBuilder plugin)
    {
        plugin.Services.AddSingleton(AiLimits.From(plugin.Configuration));
        plugin.Services.AddScoped<AiRunner>();
        plugin.AddConnectionType<OpenAiCompatibleConnection, OpenAiCompatibleConnectionType>();
        plugin.AddConnectionType<AnthropicConnection, AnthropicConnectionType>();
        plugin.AddConnectionType<GeminiConnection, GeminiConnectionType>();
        plugin.AddNode<ClassifyNode, ClassifyExecutor>();
        plugin.AddNode<ExtractNode, ExtractExecutor>();
        plugin.AddNode<DescribeImageNode, DescribeImageExecutor>();
        plugin.AddNode<SummarizeNode, SummarizeExecutor>();
        plugin.AddNode<GenerateTextNode, GenerateTextExecutor>();
        plugin.AddNode<DetectNode, DetectExecutor>();
        plugin.AddNode<SuggestTagsNode, SuggestTagsExecutor>();
    }
}
