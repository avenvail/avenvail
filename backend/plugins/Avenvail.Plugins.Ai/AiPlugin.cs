using Microsoft.Extensions.DependencyInjection;

namespace Avenvail.Plugins.Ai;

public sealed class AiPlugin : IAvenvailPlugin
{
    public string Id => "avenvail.ai";

    public void Configure(IAvenvailPluginBuilder plugin)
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
        foreach (var template in (string[])["screenshots", "receipts", "describe-images", "upload-summaries"])
        {
            using var reader = new StreamReader(typeof(AiPlugin).Assembly.GetManifestResourceStream($"templates/{template}.json")!);
            plugin.AddWorkflowTemplate(reader.ReadToEnd());
        }
    }
}
