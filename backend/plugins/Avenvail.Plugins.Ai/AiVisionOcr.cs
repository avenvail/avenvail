using System.Diagnostics;
using System.Globalization;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Plugins.Ai;

/// <summary>
/// Text recognition with a vision model: the connection's default model transcribes the image. Lets the Extract text
/// step use any AI connection as an OCR connection.
/// </summary>
internal sealed class AiVisionOcrClient(IAiChatClient chat, IReadOnlyDictionary<string, IReadOnlyList<string>> features, AiLimits limits) : IOcrClient
{
    public const string NoText = "[no text]";

    public const string Instructions =
        "Transcribe all text in the image exactly as written, in reading order, one line of text per line. " +
        "Keep the original language, spelling, numbers and punctuation. Don't translate, correct, summarize, explain or describe anything, and don't add formatting. " +
        "Write only the transcription. If the image has no readable text, write exactly: " + NoText;

    private static readonly string[] Types = ["image/png", "image/jpeg", "image/webp"];

    public IReadOnlyList<string> DefaultLanguages => [];

    public IReadOnlyCollection<string>? MediaTypes => Types;

    public Task<IReadOnlyList<OcrLanguage>> ListLanguagesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<OcrLanguage>>([]);

    public AiChatRequest Request(OcrRequest request, byte[] image)
    {
        var model = chat.Defaults.Model
            ?? throw new NodeException("ai_model_missing", "Set a default model on this connection. Extract text reads images with it.");
        var maxOutput = Math.Min(chat.Defaults.MaxOutputTokens ?? limits.MaxOutputTokens, limits.MaxOutputTokens);
        var temperature = features.TryGetValue(AiChat.CapabilityKey, out var f) && f.Contains(AiChat.Temperature) ? 0 : (double?)null;
        return new AiChatRequest(model, Instructions, [new AiPart.Image(request.MediaType, image)], new AiGeneration(maxOutput, temperature));
    }

    public async Task<OcrResult> RecognizeAsync(OcrRequest request, CancellationToken ct)
    {
        var elapsed = Stopwatch.StartNew();
        if (request.Length > limits.MaxImageBytes)
        {
            throw new NodeException("ocr_image_too_large", string.Create(CultureInfo.InvariantCulture,
                $"AI connections read images up to {limits.MaxImageBytes / (1024.0 * 1024):0.#} MiB. Resize or compress the image first."));
        }
        using var buffer = new MemoryStream();
        await request.Content.CopyToAsync(buffer, ct);
        var response = await chat.CompleteAsync(Request(request, buffer.ToArray()), ct);
        var text = response.Finish switch
        {
            AiFinish.Length => throw new NodeException("ai_output_truncated", "The transcription reached the connection's output token limit before it was finished. Raise Max output tokens on the connection."),
            AiFinish.Refused => throw new NodeException("ai_refused", "The model declined to read the image.") { Detail = response.Refusal },
            AiFinish.Filtered => throw new NodeException("ai_refused", "The provider's safety filters stopped the answer.") { Detail = response.Refusal },
            _ => Clean(response.Text),
        };
        return new OcrResult(text, null, [], [], request.Width ?? 0, request.Height ?? 0, elapsed.Elapsed);
    }

    /// <summary>The transcription without a code fence some models wrap it in, and empty for the no-text answer.</summary>
    internal static string Clean(string answer)
    {
        var text = answer.Trim();
        if (text.StartsWith("```", StringComparison.Ordinal) && text.EndsWith("```", StringComparison.Ordinal) && text.Length >= 6)
        {
            var firstLine = text.IndexOf('\n');
            text = firstLine < 0 ? "" : text[(firstLine + 1)..^3].Trim();
        }
        return text.Equals(NoText, StringComparison.OrdinalIgnoreCase) ? "" : text;
    }
}
