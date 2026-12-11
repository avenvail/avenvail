using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Plugins.Ai;

/// <summary>
/// Server-wide limits on what AI steps may send and ask for, from <c>Avenvail:Plugins:avenvail.ai</c>. Steps and
/// connections may set lower values; a higher one fails the step rather than being lowered quietly.
/// </summary>
public sealed record AiLimits
{
    /// <summary>The most output tokens any request may ask for. Null leaves it to each model's own limit.</summary>
    public int? MaxOutputTokens { get; init; }

    public int MaxInputCharacters { get; init; } = 16_000;

    public int MaxImageBytes { get; init; } = 10 * 1024 * 1024;

    /// <summary>The output limit for steps and connections that don't set one. Null uses the model's own limit.</summary>
    public int? DefaultOutputTokens { get; init; }

    public static AiLimits From(IConfiguration configuration)
    {
        var defaults = new AiLimits();
        var limits = new AiLimits
        {
            MaxOutputTokens = configuration.GetValue<int?>("MaxOutputTokens"),
            MaxInputCharacters = configuration.GetValue("MaxInputCharacters", defaults.MaxInputCharacters),
            MaxImageBytes = configuration.GetValue("MaxImageBytes", defaults.MaxImageBytes),
            DefaultOutputTokens = configuration.GetValue<int?>("DefaultOutputTokens"),
        };
        if (limits.MaxOutputTokens < 1 || limits.MaxInputCharacters < 1 || limits.MaxImageBytes < 1 || limits.DefaultOutputTokens < 1)
        {
            throw new InvalidOperationException("Avenvail:Plugins:avenvail.ai limits must be whole numbers above zero.");
        }
        return limits;
    }

    /// <summary>The output limit sent and reserved on connections with a daily token budget when nothing else sets one.</summary>
    public const int BudgetOutputTokens = 1_024;

    /// <summary>
    /// The output limit a request sends: the step's, then the connection's, then the server default. Without one, the
    /// limit is left to the provider, except on connections with a daily token budget (<see cref="BudgetOutputTokens"/>,
    /// so the reservation matches what is sent) and for providers that require one (the model's own limit, else the
    /// connection type's fallback). A value above the model's limit is lowered to it, since the provider would refuse
    /// it; one the step or connection chose above <see cref="MaxOutputTokens"/> fails, and anything else is lowered to it.
    /// </summary>
    /// <param name="modelLimit">The model's own limit from its connection's model list, when known.</param>
    /// <param name="budgetTokens">The limit for budgeted connections, when the caller needs more than <see cref="BudgetOutputTokens"/>.</param>
    public AiOutputLimit OutputLimit(int? step, AiDefaults defaults, string model, int? modelLimit, Action<string> log, int budgetTokens = BudgetOutputTokens)
    {
        var (tokens, source) = step is { } s ? (s, "step")
            : defaults.MaxOutputTokens is { } c ? (c, "connection")
            : DefaultOutputTokens is { } d ? (d, "server")
            : defaults.TokenBudget ? (budgetTokens, "budget")
            : defaults.FallbackOutputTokens is { } f ? (modelLimit ?? f, modelLimit is null ? "connection type" : "model")
            : ((int?)null, "provider");
        if (source is "step" or "connection" && tokens > MaxOutputTokens)
        {
            throw new NodeException("ai_limit_exceeded", string.Create(CultureInfo.InvariantCulture,
                $"The step asks for answers of up to {tokens:N0} tokens, but this server allows {MaxOutputTokens:N0}. Lower Max output tokens on the step or its connection."));
        }
        if (tokens is { } chosen && modelLimit is { } limit && chosen > limit)
        {
            if (source is "step" or "connection" or "server")
            {
                log(string.Create(CultureInfo.InvariantCulture, $"“{model}” answers with at most {limit:N0} tokens, so Avenvail asked for {limit:N0} instead of {chosen:N0}."));
            }
            (tokens, source) = (limit, "model");
        }
        if (MaxOutputTokens is { } cap && (tokens is null || tokens > cap))
        {
            (tokens, source) = modelLimit < cap ? (modelLimit, "model") : (cap, "server limit");
        }
        return new AiOutputLimit(tokens, source);
    }
}

/// <summary>The output limit a request sends, or null to leave it to the provider, and where it came from.</summary>
/// <param name="Source">
/// <c>step</c>, <c>connection</c>, <c>server</c> (default), <c>server limit</c>, <c>budget</c>, <c>model</c>,
/// <c>connection type</c> or <c>provider</c> (not sent).
/// </param>
public sealed record AiOutputLimit(int? Tokens, string Source)
{
    /// <summary>Why an answer was cut off, and what would let it finish.</summary>
    /// <param name="answer">What was cut off, such as “The answer”.</param>
    /// <param name="raise">Where Max output tokens can be raised, such as “on the step or its connection”.</param>
    public string Truncated(string answer, string raise) => Source switch
    {
        "model" or "provider" => FormattableString.Invariant($"{answer} reached the model's output limit{(Tokens is { } t ? FormattableString.Invariant($" of {t:N0} tokens") : "")} before it was finished. Ask for a shorter answer, or choose a model that can write more."),
        "server limit" => FormattableString.Invariant($"{answer} reached this server's limit of {Tokens:N0} output tokens before it was finished. An administrator can raise MaxOutputTokens."),
        "server" => FormattableString.Invariant($"{answer} reached the server's default of {Tokens:N0} output tokens before it was finished. Set Max output tokens {raise}."),
        "budget" => FormattableString.Invariant($"{answer} reached {Tokens:N0} tokens, the limit used on connections with a daily token budget, before it was finished. Set Max output tokens {raise}."),
        _ => FormattableString.Invariant($"{answer} reached the {Tokens:N0}-token limit before it was finished. Raise Max output tokens {raise}."),
    };
}

public enum OversizedInput
{
    /// <summary>The step fails and says how to fit the text.</summary>
    Fail,

    /// <summary>Only the start of the text is sent, and the step records that it was cut.</summary>
    UseStart,
}

/// <summary>The settings every AI step shares, whatever kind of model it uses.</summary>
public interface IAiInputSettings
{
    ConnectionRef Connection { get; }

    /// <summary>Null uses the connection's default model of the kind the step uses.</summary>
    string? Model { get; }

    int? MaxInputCharacters { get; }

    OversizedInput WhenTooLong { get; }
}

/// <summary>The settings of an AI step that uses a language model. Generation settings left null come from the connection, then the server.</summary>
public interface IAiStepSettings : IAiInputSettings
{
    double? Temperature { get; }

    int? MaxOutputTokens { get; }

    /// <summary>Fails instead of falling back to JSON mode or prompted JSON when the model can't enforce the schema.</summary>
    bool RequireStructuredOutput { get; }
}

/// <summary>What is known about one feature of the step's model: adapter and model both have to support it.</summary>
/// <param name="Supported">Null when unknown.</param>
/// <param name="Source"><c>connection</c> when the connection type lacks it, otherwise the model's <see cref="AiFeatureSource"/>, or <c>unknown</c>.</param>
public sealed record AiFeatureState(bool? Supported, string Source);

/// <summary>Resolves an AI step's connection, model and settings, then sends and checks its requests.</summary>
public sealed class AiRunner(IAiModels models, AiLimits limits)
{
    public static readonly IReadOnlyList<string> ImageTypes = ["image/png", "image/jpeg", "image/webp"];

    /// <param name="temperature">The step type's own default, used when neither the step nor the connection sets one.</param>
    public async Task<AiSession> StartAsync<TSettings>(NodeContext<TSettings> step, IAiStepSettings settings, CancellationToken ct, double? temperature = null)
        where TSettings : class
    {
        var client = await step.Connections.GetAsync<IAiChatClient>(settings.Connection, ct);
        var defaults = client.Defaults;
        var chosen = string.IsNullOrWhiteSpace(settings.Model) ? null : settings.Model.Trim();
        var model = chosen ?? defaults.Model
            ?? throw new NodeException("ai_model_missing", "Choose a model for this step, or set a default model on its connection.");
        var adapter = await step.Connections.FeaturesAsync<IAiChatClient>(settings.Connection, ct);
        var catalog = await models.FindAsync(settings.Connection, model, ct);
        var known = client.Infer(model).ToDictionary(f => f.Id);
        foreach (var feature in catalog?.Features ?? [])
        {
            known[feature.Id] = feature;
        }
        var features = AiChat.ModelFeatures.ToDictionary(
            f => f,
            f => !adapter.Contains(f) ? new AiFeatureState(false, "connection")
                : known.TryGetValue(f, out var k) ? new AiFeatureState(k.Supported, k.Source.ToString().ToLowerInvariant())
                : new AiFeatureState(null, "unknown"));
        if (catalog is { CatalogLoaded: true, Model: null })
        {
            step.Log($"The connection's model list doesn't include “{model}”. Avenvail sends it as chosen; refresh the list if the model is new.");
        }

        var maxOutput = limits.OutputLimit(settings.MaxOutputTokens, defaults, model, catalog?.Model?.MaxOutputTokens, step.Log);
        var maxInput = settings.MaxInputCharacters ?? defaults.MaxInputCharacters ?? limits.MaxInputCharacters;
        if (maxInput > limits.MaxInputCharacters)
        {
            throw new NodeException("ai_limit_exceeded", Format($"The step may send up to {maxInput:N0} characters, but this server allows {limits.MaxInputCharacters:N0}. Lower Max input characters on the step or its connection."));
        }
        temperature = settings.Temperature ?? defaults.Temperature ?? temperature;
        if (temperature is not null && features[AiChat.Temperature].Supported == false)
        {
            step.Log($"“{model}” doesn't take a temperature, so none was sent.");
            temperature = null;
        }
        return new AiSession(step.Log, client, limits, settings, model, chosen is null ? "connection" : "step", defaults.Revision, features, maxOutput, maxInput, temperature);
    }

    /// <summary>Resolves a step that asks a decision model, through the connection's <c>ai.decide@1</c>.</summary>
    public async Task<AiDecisionSession> StartDecisionAsync<TSettings>(NodeContext<TSettings> step, IAiInputSettings settings, CancellationToken ct)
        where TSettings : class
    {
        var client = await step.Connections.GetAsync<IAiDecisionClient>(settings.Connection, ct);
        var adapter = await step.Connections.FeaturesAsync<IAiDecisionClient>(settings.Connection, ct);
        var start = await PrepareAsync(step, settings, client.Defaults, adapter, client.Infer, AiDecide.ModelFeatures, AiModelKind.Decision, "decision", ct);
        return new AiDecisionSession(step.Log, client, limits, settings, start.Model, start.Source, client.Defaults.Revision, start.Features, start.MaxInput);
    }

    /// <summary>Picks the extraction model and checks it, like <see cref="StartDecisionAsync"/>.</summary>
    public async Task<AiExtractionSession> StartExtractionAsync<TSettings>(NodeContext<TSettings> step, IAiInputSettings settings, CancellationToken ct)
        where TSettings : class
    {
        var client = await step.Connections.GetAsync<IAiExtractionClient>(settings.Connection, ct);
        var adapter = await step.Connections.FeaturesAsync<IAiExtractionClient>(settings.Connection, ct);
        var start = await PrepareAsync(step, settings, client.Defaults, adapter, client.Infer, AiExtract.ModelFeatures, AiModelKind.Extraction, "extraction", ct);
        return new AiExtractionSession(step.Log, client, limits, settings, start.Model, start.Source, client.Defaults.Revision, start.Features, start.MaxInput, adapter);
    }

    private sealed record Start(string Model, string Source, IReadOnlyDictionary<string, AiFeatureState> Features, int MaxInput);

    /// <summary>The model a decision or extraction step asks, checked against the catalog, with what it supports.</summary>
    private async Task<Start> PrepareAsync<TSettings>(
        NodeContext<TSettings> step, IAiInputSettings settings, AiDefaults defaults, IReadOnlyList<string> adapter, Func<string, IReadOnlyList<AiModelFeature>> infer,
        IReadOnlyList<string> modelFeatures, AiModelKind kind, string kindName, CancellationToken ct)
        where TSettings : class
    {
        var chosen = string.IsNullOrWhiteSpace(settings.Model) ? null : settings.Model.Trim();
        var model = chosen ?? defaults.Model
            ?? throw new NodeException("ai_model_missing", $"Choose a {kindName} model for this step, or set a default {kindName} model on its connection.");
        var catalog = await models.FindAsync(settings.Connection, model, ct);
        if (catalog?.Model?.Kind is { } found && found != kind)
        {
            throw new NodeException("ai_model_wrong_kind", $"“{model}” isn't a {kindName} model. Choose a {kindName} model, or set the step's Method to Language model.");
        }
        var known = infer(model).ToDictionary(f => f.Id);
        foreach (var feature in catalog?.Features ?? [])
        {
            known[feature.Id] = feature;
        }
        var features = modelFeatures.ToDictionary(
            f => f,
            f => !adapter.Contains(f) ? new AiFeatureState(false, "connection")
                : known.TryGetValue(f, out var k) ? new AiFeatureState(k.Supported, k.Source.ToString().ToLowerInvariant())
                : new AiFeatureState(null, "unknown"));
        if (catalog is { CatalogLoaded: true, Model: null })
        {
            step.Log($"The connection's model list doesn't include “{model}”. Avenvail sends it as chosen; refresh the list if the model is new.");
        }
        var maxInput = settings.MaxInputCharacters ?? defaults.MaxInputCharacters ?? limits.MaxInputCharacters;
        if (maxInput > limits.MaxInputCharacters)
        {
            throw new NodeException("ai_limit_exceeded", Format($"The step may send up to {maxInput:N0} characters, but this server allows {limits.MaxInputCharacters:N0}. Lower Max input characters on the step or its connection."));
        }
        return new Start(model, chosen is null ? "connection" : "step", features, maxInput);
    }

    private static string Format(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}

/// <summary>What every AI step reads and records, whatever kind of model it asks.</summary>
public abstract class AiStepSession
{
    private readonly AiLimits _limits;
    private readonly IAiInputSettings _settings;
    private readonly string _modelSource;
    private readonly int _revision;
    private int _inputUsed;
    private bool _truncated;
    private int _requests;
    private long? _inputTokens;
    private long? _outputTokens;
    private bool _unknownUsage;
    private string? _answeredBy;
    private string? _servedBy;

    private protected AiStepSession(
        Action<string> log, AiLimits limits, IAiInputSettings settings, string model, string modelSource, int revision,
        IReadOnlyDictionary<string, AiFeatureState> features, int maxInputCharacters)
    {
        Log = log;
        _limits = limits;
        _settings = settings;
        Model = model;
        _modelSource = modelSource;
        _revision = revision;
        Features = features;
        MaxInputCharacters = maxInputCharacters;
    }

    public string Model { get; }

    public IReadOnlyDictionary<string, AiFeatureState> Features { get; }

    public int MaxInputCharacters { get; }

    private protected Action<string> Log { get; }

    /// <summary>
    /// The text, within the step's remaining input allowance. Longer text fails with <c>ai_input_too_large</c>, or
    /// with <see cref="OversizedInput.UseStart"/> is cut and recorded as cut.
    /// </summary>
    public async Task<string> ReadTextAsync(IWorkflowContent content, TextInput input, string what, CancellationToken ct)
    {
        var allowance = MaxInputCharacters - _inputUsed;
        var read = await content.ReadTextAsync(input, Math.Max(0, allowance), ct);
        if (read.Truncated)
        {
            if (_settings.WhenTooLong == OversizedInput.Fail)
            {
                throw new NodeException("ai_input_too_large", string.Create(CultureInfo.InvariantCulture,
                    $"The {what} is longer than the {MaxInputCharacters:N0} characters this step may send. Raise Max input characters, or set “When text is too long” to send only the start."));
            }
            _truncated = true;
            Log(string.Create(CultureInfo.InvariantCulture, $"The {what} was cut to its first {read.Text.Length:N0} characters."));
        }
        _inputUsed += read.Text.Length;
        return read.Text;
    }

    /// <summary>A PNG, JPEG or WebP working file within the server's image limit, for a model that may take images.</summary>
    public async Task<AiPart.Image> ReadImageAsync(IWorkflowContent content, ContentRef image, CancellationToken ct)
    {
        var info = await content.GetAsync(image, ct);
        if (!AiRunner.ImageTypes.Contains(info.MimeType))
        {
            throw new NodeException("ai_input_unsupported", $"“{info.Name}” is {info.MimeType}. AI steps take PNG, JPEG or WebP images.");
        }
        if (info.Size > _limits.MaxImageBytes)
        {
            throw new NodeException("ai_input_too_large", string.Create(CultureInfo.InvariantCulture,
                $"“{info.Name}” is {info.Size / (1024.0 * 1024):0.#} MiB, but this server sends images of up to {_limits.MaxImageBytes / (1024.0 * 1024):0.#} MiB. Resize it first."));
        }
        switch (Features[AiChat.Images])
        {
            case { Supported: false, Source: "connection" }:
                throw new NodeException("ai_model_missing_feature", "This connection can't send images.");
            case { Supported: false }:
                throw new NodeException("ai_model_missing_feature", $"“{Model}” doesn't take images. Choose a model that does, or mark it as taking images in the connection's model list.");
            case { Supported: null }:
                Log($"It isn't known whether “{Model}” takes images. Sending the image anyway.");
                break;
        }
        await using var stream = await content.OpenReadAsync(image, ct);
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, ct);
        return new AiPart.Image(info.MimeType, buffer.ToArray());
    }

    /// <summary>What the step chose and what the provider reported, for the step's history.</summary>
    public virtual JsonObject Record() => new()
    {
        ["model"] = Model,
        ["modelSource"] = _modelSource,
        ["answeredBy"] = _answeredBy,
        ["servedBy"] = _servedBy,
        ["connectionRevision"] = _revision,
        ["maxInputCharacters"] = MaxInputCharacters,
        ["inputTruncated"] = _truncated,
        ["requests"] = _requests,
        ["inputTokens"] = _unknownUsage ? null : _inputTokens,
        ["outputTokens"] = _unknownUsage ? null : _outputTokens,
    };

    private protected void Count(AiUsage usage, string? answeredBy, string? servedBy)
    {
        _requests++;
        _answeredBy = answeredBy ?? _answeredBy;
        _servedBy = servedBy ?? _servedBy;
        if (usage.InputTokens is { } i && usage.OutputTokens is { } o)
        {
            _inputTokens = (_inputTokens ?? 0) + i;
            _outputTokens = (_outputTokens ?? 0) + o;
        }
        else
        {
            _unknownUsage = true;
        }
    }
}

/// <summary>One step's request to a decision model.</summary>
public sealed class AiDecisionSession : AiStepSession
{
    private readonly IAiDecisionClient _client;

    internal AiDecisionSession(
        Action<string> log, IAiDecisionClient client, AiLimits limits, IAiInputSettings settings, string model, string modelSource, int revision,
        IReadOnlyDictionary<string, AiFeatureState> features, int maxInputCharacters)
        : base(log, limits, settings, model, modelSource, revision, features, maxInputCharacters)
    {
        _client = client;
    }

    /// <summary>
    /// Asks the questions in one request and checks that each is answered, by name and type, with probabilities
    /// from 0 to 1 and choices among the options asked. A refused question fails with <c>ai_refused</c>.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, AiAnswer>> DecideAsync(IReadOnlyList<AiPart> input, IReadOnlyList<AiQuestion> questions, CancellationToken ct)
    {
        var response = await _client.DecideAsync(new AiDecisionRequest(Model, input, questions), ct);
        Count(response.Usage, response.Model, response.ServedBy);
        var answers = new Dictionary<string, AiAnswer>();
        foreach (var question in questions)
        {
            var answer = response.Answers.FirstOrDefault(a => a.Name == question.Name)
                ?? throw new NodeException("ai_invalid_output", $"The decision model didn't answer “{question.Name}”.");
            answers[question.Name] = Checked(question, answer);
        }
        return answers;
    }

    public override JsonObject Record()
    {
        var record = base.Record();
        record["method"] = "decision";
        return record;
    }

    private static AiAnswer Checked(AiQuestion question, AiAnswer answer) => (question, answer) switch
    {
        (_, AiAnswer.Refusal) => throw new NodeException("ai_refused", $"The decision model declined to answer “{question.Name}”."),
        (AiQuestion.Predicate, AiAnswer.Predicate p) when Probability(p.Probability) => p,
        (AiQuestion.Choice c, AiAnswer.Choice a) when c.Options.Any(o => o.Value == a.Value) && Probabilities(a.Probabilities) && (a.Confidence is null || Probability(a.Confidence.Value)) => a,
        (AiQuestion.Score s, AiAnswer.Score a) when a.Value >= 0 && a.Value <= s.Levels.Count - 1 && Probabilities(a.Probabilities) && (a.Confidence is null || Probability(a.Confidence.Value)) => a,
        _ => throw new NodeException("ai_invalid_output", $"The decision model's answer to “{question.Name}” doesn't fit the question."),
    };

    private static bool Probability(double value) => value is >= 0 and <= 1;

    private static bool Probabilities(IReadOnlyDictionary<string, double>? values) => values is null || values.Values.All(Probability);
}

/// <summary>One step's request to an extraction model.</summary>
public sealed class AiExtractionSession : AiStepSession
{
    private readonly IAiExtractionClient _client;
    private readonly IReadOnlyList<string> _adapter;

    internal AiExtractionSession(
        Action<string> log, IAiExtractionClient client, AiLimits limits, IAiInputSettings settings, string model, string modelSource, int revision,
        IReadOnlyDictionary<string, AiFeatureState> features, int maxInputCharacters, IReadOnlyList<string> adapter)
        : base(log, limits, settings, model, modelSource, revision, features, maxInputCharacters)
    {
        _client = client;
        _adapter = adapter;
    }

    /// <summary>
    /// Reads the fields in one request. A field the model leaves out comes back empty. A value of another type fails
    /// with <c>ai_invalid_output</c>.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, AiExtractedValue>> ExtractAsync(IReadOnlyList<AiPart> input, IReadOnlyList<AiField> fields, DateOnly? referenceDate, CancellationToken ct)
    {
        if (fields.FirstOrDefault(f => f.Kind == AiValueKind.Boolean) is { } yesNo && !_adapter.Contains(AiExtract.Booleans))
        {
            throw new NodeException("ai_model_missing_feature", $"This connection's extraction models don't read yes-or-no values, such as “{yesNo.Name}”.");
        }
        var response = await _client.ExtractAsync(new AiExtractionRequest(Model, input, fields, referenceDate), ct);
        Count(response.Usage, response.Model, null);
        if (response.Truncated)
        {
            Log("The extraction model stopped before reading every value, so some may be empty.");
        }
        var values = new Dictionary<string, AiExtractedValue>();
        foreach (var field in fields)
        {
            values[field.Name] = response.Values.FirstOrDefault(v => v.Name == field.Name) ?? new AiExtractedValue(field.Name, null, null);
            if (values[field.Name].Confidence is { } c && c is < 0 or > 1)
            {
                throw new NodeException("ai_invalid_output", $"The extraction model's confidence for “{field.Name}” isn't between 0 and 1.");
            }
        }
        return values;
    }

    public override JsonObject Record()
    {
        var record = base.Record();
        record["method"] = "extraction";
        return record;
    }
}

/// <summary>One AI step's requests to a language model, with what it chose and what happened, for its history.</summary>
public sealed class AiSession : AiStepSession
{
    private const int MaxRepairOutputCharacters = 4_000;

    private readonly IAiChatClient _client;
    private readonly IAiStepSettings _settings;
    private AiOutputMode? _mode;
    private bool _text;

    internal AiSession(
        Action<string> log, IAiChatClient client, AiLimits limits, IAiStepSettings settings, string model, string modelSource, int revision,
        IReadOnlyDictionary<string, AiFeatureState> features, AiOutputLimit maxOutput, int maxInputCharacters, double? temperature)
        : base(log, limits, settings, model, modelSource, revision, features, maxInputCharacters)
    {
        _client = client;
        _settings = settings;
        MaxOutput = maxOutput;
        Temperature = temperature;
    }

    public AiOutputLimit MaxOutput { get; }

    public double? Temperature { get; }

    /// <summary>
    /// Asks for an answer matching <paramref name="schema"/>, held to it as strictly as the model allows, then
    /// validates it. An invalid answer gets one repair request with the problems; a second fails with
    /// <c>ai_invalid_output</c>.
    /// </summary>
    public async Task<JsonObject> CompleteJsonAsync(string instructions, IReadOnlyList<AiPart> input, string name, JsonObject schema, CancellationToken ct)
    {
        var mode = Mode();
        _mode = mode;
        var system = mode == AiOutputMode.Native
            ? instructions
            : $"{instructions}\n\nAnswer with only a JSON object matching this JSON Schema, with no other text:\n{schema.ToJsonString()}";
        var format = new AiOutputFormat(name, schema, mode);
        var response = await SendAsync(new AiChatRequest(Model, system, input, Generation(), format), ct);
        var problems = Problems(response.Text, schema, out var answer);
        if (problems.Count == 0)
        {
            return answer!;
        }
        Log($"The answer didn't match the expected format ({problems[0]}). Asking once more.");
        var previous = response.Text.Length > MaxRepairOutputCharacters ? response.Text[..MaxRepairOutputCharacters] + "…" : response.Text;
        var repair = new List<AiPart>(input)
        {
            new AiPart.Text($"Your previous answer was:\n{previous}\n\nIt doesn't match the required format: {string.Join(" ", problems)}\nAnswer again with only the corrected JSON object."),
        };
        response = await SendAsync(new AiChatRequest(Model, system, repair, Generation(), format), ct);
        problems = Problems(response.Text, schema, out answer);
        if (problems.Count > 0)
        {
            throw new NodeException("ai_invalid_output", $"The model's answer didn't match the expected format, twice: {string.Join(" ", problems)}");
        }
        return answer!;
    }

    /// <summary>Asks for free text. An empty answer fails with <c>ai_invalid_output</c>.</summary>
    public async Task<string> CompleteTextAsync(string instructions, IReadOnlyList<AiPart> input, CancellationToken ct)
    {
        _text = true;
        var response = await SendAsync(new AiChatRequest(Model, instructions, input, Generation(), null), ct);
        var text = response.Text.Trim();
        return text.Length > 0 ? text : throw new NodeException("ai_invalid_output", "The model's answer was empty.");
    }

    public override JsonObject Record()
    {
        var record = base.Record();
        record["method"] = "language";
        record["outputMode"] = _mode is { } mode ? mode switch
        {
            AiOutputMode.Native => "native",
            AiOutputMode.JsonMode => "json-mode",
            _ => "prompted",
        } : _text ? "text" : null;
        record["temperature"] = Temperature;
        record["maxOutputTokens"] = MaxOutput.Tokens;
        record["maxOutputSource"] = MaxOutput.Source;
        return record;
    }

    private AiOutputMode Mode()
    {
        var structured = Features[AiChat.StructuredOutput];
        if (structured.Supported == true)
        {
            return AiOutputMode.Native;
        }
        if (_settings.RequireStructuredOutput)
        {
            if (structured.Supported == false)
            {
                throw new NodeException("ai_model_missing_feature", structured.Source == "connection"
                    ? "This step requires structured output, which this connection can't enforce."
                    : $"This step requires structured output, which “{Model}” doesn't support. Choose another model or turn off Require structured output.");
            }
            Log($"It isn't known whether “{Model}” supports structured output. Asking for it, as the step requires.");
            return AiOutputMode.Native;
        }
        return Features[AiChat.JsonMode].Supported == true ? AiOutputMode.JsonMode : AiOutputMode.Prompted;
    }

    private AiGeneration Generation() => new(MaxOutput.Tokens, Temperature);

    private async Task<AiChatResponse> SendAsync(AiChatRequest request, CancellationToken ct)
    {
        var response = await _client.CompleteAsync(request, ct);
        Count(response.Usage, response.Model, response.ServedBy);
        return response.Finish switch
        {
            AiFinish.Complete => response,
            AiFinish.Length => throw new NodeException("ai_output_truncated", MaxOutput.Truncated("The answer", "on the step or its connection")),
            AiFinish.Refused => throw new NodeException("ai_refused", "The model declined to answer.") { Detail = response.Refusal },
            AiFinish.Filtered => throw new NodeException("ai_refused", "The provider's safety filters stopped the answer.") { Detail = response.Refusal },
            _ when response.Text.Length > 0 => response,
            _ => throw new NodeException("ai_invalid_output", "The provider ended the answer without saying why, and it was empty.", retryable: true),
        };
    }

    private static List<string> Problems(string text, JsonObject schema, out JsonObject? answer)
    {
        var json = AiJson.Parse(text);
        answer = json as JsonObject;
        if (answer is null)
        {
            return [json is null ? "The answer isn't JSON." : "The answer isn't a JSON object."];
        }
        return AiJson.Validate(answer, schema);
    }
}
