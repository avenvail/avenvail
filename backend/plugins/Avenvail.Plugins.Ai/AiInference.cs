using System.Text.RegularExpressions;
using Avenvail.Plugins.Capabilities;

namespace Avenvail.Plugins.Ai;

/// <summary>
/// Guesses model features from well-known model names. Every guess is marked <see cref="AiFeatureSource.Inferred"/>;
/// a name that matches nothing leaves the feature unknown.
/// </summary>
internal static partial class AiInference
{
    /// <summary>The model's own name: without a gateway's <c>provider/</c> prefix or a local server's <c>:tag</c>.</summary>
    public static string BaseName(string model)
    {
        var name = model.Trim().ToLowerInvariant();
        if (name.LastIndexOf('/') is var slash and >= 0)
        {
            name = name[(slash + 1)..];
        }
        if (name.IndexOf(':') is var colon and > 0)
        {
            name = name[..colon];
        }
        return name;
    }

    public static IReadOnlyList<AiModelFeature> OpenAiCompatible(string model, bool anyModelStructuredOutput)
    {
        var name = BaseName(model);
        var features = new List<AiModelFeature>();
        if (Vision().IsMatch(name))
        {
            features.Add(new(AiChat.Images, true, AiFeatureSource.Inferred));
        }
        if (anyModelStructuredOutput)
        {
            features.Add(new(AiChat.StructuredOutput, true, AiFeatureSource.Inferred));
            features.Add(new(AiChat.JsonMode, true, AiFeatureSource.Inferred));
        }
        else if (OpenAiSchema().IsMatch(name) || name.StartsWith("gemini-2", StringComparison.Ordinal) || name.StartsWith("gemini-3", StringComparison.Ordinal))
        {
            features.Add(new(AiChat.StructuredOutput, true, AiFeatureSource.Inferred));
            features.Add(new(AiChat.JsonMode, true, AiFeatureSource.Inferred));
        }
        if (OpenAiReasoning().IsMatch(name))
        {
            features.Add(new(AiChat.Temperature, false, AiFeatureSource.Inferred));
        }
        return features;
    }

    public static IReadOnlyList<AiModelFeature> Anthropic(string model) =>
        BaseName(model).StartsWith("claude-", StringComparison.Ordinal)
            ? [new(AiChat.Images, true, AiFeatureSource.Inferred), new(AiChat.JsonMode, false, AiFeatureSource.Inferred), new(AiChat.Temperature, false, AiFeatureSource.Inferred)]
            : [new(AiChat.JsonMode, false, AiFeatureSource.Inferred), new(AiChat.Temperature, false, AiFeatureSource.Inferred)];

    public static IReadOnlyList<AiModelFeature> Gemini(string model)
    {
        var name = BaseName(model);
        if (!name.StartsWith("gemini-", StringComparison.Ordinal))
        {
            return [];
        }
        var features = new List<AiModelFeature>
        {
            new(AiChat.Images, true, AiFeatureSource.Inferred),
            new(AiChat.JsonMode, true, AiFeatureSource.Inferred),
            new(AiChat.Temperature, true, AiFeatureSource.Inferred),
        };
        if (!name.StartsWith("gemini-1.0", StringComparison.Ordinal))
        {
            features.Add(new(AiChat.StructuredOutput, true, AiFeatureSource.Inferred));
        }
        return features;
    }

    [GeneratedRegex(@"^(gpt-4o|gpt-4\.1|gpt-4-turbo|gpt-4\.5|gpt-5|chatgpt-4o|o1(?!-mini)|o3|o4|claude-|gemini-|gemma-?3|llava|bakllava|llama-?3\.2-vision|llama-?4|minicpm-v|moondream|pixtral|mistral-small-?3\.[12]|granite3\.2-vision|qwen-?2\.5-?vl|qwen-?3-?vl|qwen-vl|internvl)|vision|-vl(\b|-)")]
    private static partial Regex Vision();

    [GeneratedRegex(@"^(gpt-4o(?!-2024-05-13)|gpt-4\.1|gpt-5|o1(?!-mini|-preview)|o3|o4)")]
    private static partial Regex OpenAiSchema();

    [GeneratedRegex(@"^(o1|o3|o4|gpt-5(?!-chat))")]
    private static partial Regex OpenAiReasoning();
}
