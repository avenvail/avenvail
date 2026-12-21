using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Plugins.Core;

public enum RandomKind
{
    Text,
    Number,
    Uuid,
    Pick,
}

public enum RandomCharacters
{
    LettersAndDigits,
    Letters,
    Lowercase,
    Uppercase,
    Digits,
    Hex,
    Custom,
}

public enum UuidVersion
{
    Random,
    TimeOrdered,
}

public sealed class GenerateValueNode : NodeDescriptor<GenerateValueNode.Settings>
{
    public const int MaxLength = 256;
    public const int MaxDecimals = 6;
    public const double MaxMagnitude = 1_000_000_000_000;

    public sealed record Settings(
        [property: Setting("Generate")] RandomKind Kind = RandomKind.Text,
        [property: Setting("Length", Span = SettingSpan.Half), Bindable, Range(1, MaxLength), VisibleWhen("kind", RandomKind.Text)] int Length = 12,
        [property: Setting("Characters", Span = SettingSpan.Half), VisibleWhen("kind", RandomKind.Text)] RandomCharacters Characters = RandomCharacters.LettersAndDigits,
        [property: Setting("Custom characters", Help = "Each character is equally likely, so repeat one to make it likelier."), Bindable, MaxLength(MaxLength), VisibleWhen("characters", RandomCharacters.Custom)] string? CustomCharacters = null,
        [property: Setting("Minimum", Span = SettingSpan.Half), Bindable, VisibleWhen("kind", RandomKind.Number)] double Min = 1,
        [property: Setting("Maximum", Span = SettingSpan.Half), Bindable, VisibleWhen("kind", RandomKind.Number)] double Max = 100,
        [property: Setting("Decimal places"), Range(0, MaxDecimals), VisibleWhen("kind", RandomKind.Number)] int Decimals = 0,
        [property: Setting("Version"),
            Choice(UuidVersion.Random, "Random (v4)"),
            Choice(UuidVersion.TimeOrdered, "Time-ordered (v7)", Help = "Starts with the time it was made, so later ones sort after earlier ones."),
            VisibleWhen("kind", RandomKind.Uuid)] UuidVersion Version = UuidVersion.Random,
        [property: Setting("Choices", Help = "One is picked at random."), Bindable, MaxLength(100), VisibleWhen("kind", RandomKind.Pick)] IReadOnlyList<string>? Choices = null);

    public override string Id => "avenvail.core.generate-value";
    public override int Version => 1;
    public override NodeKind Kind => NodeKind.Transform;
    public override NodeCategory Category => NodeCategory.Data;
    public override string Name => "Generate value";
    public override string Description => "Makes a random text, number or UUID, or picks one of a list.";
    public override string Icon => "i-lucide-dices";
    public override IReadOnlyList<string> Aliases => ["Random", "UUID", "GUID"];
    public override IReadOnlyList<string> Keywords => ["random", "uuid", "guid", "id", "token", "code", "number", "string", "password", "nonce", "pick"];
    public override IReadOnlyList<NodeOutput> Outputs => [new("value", WorkflowType.Any)];

    public override IReadOnlyList<NodeOutput> OutputsFor(JsonObject settings) =>
        [new("value", settings["kind"] is JsonValue v && v.TryGetValue<string>(out var kind) && kind == "number" ? WorkflowType.Number : WorkflowType.String)];
}

public sealed class GenerateValueExecutor : INodeExecutor<GenerateValueNode.Settings>
{
    public Task<NodeResult> ExecuteAsync(NodeContext<GenerateValueNode.Settings> step, CancellationToken ct)
    {
        var s = step.Settings;
        JsonNode value = s.Kind switch
        {
            RandomKind.Number => RandomValues.Number(s.Min, s.Max, s.Decimals),
            RandomKind.Uuid => RandomValues.Uuid(s.Version),
            RandomKind.Pick => RandomValues.Pick(s.Choices),
            _ => RandomValues.Text(s.Length, s.Characters, s.CustomCharacters),
        };
        return Task.FromResult(NodeResult.Next(new JsonObject { ["value"] = value }));
    }
}

public static class RandomValues
{
    private const string Lower = "abcdefghijklmnopqrstuvwxyz";
    private const string Upper = "ABCDEFGHIJKLMNOPQRSTUVWXYZ";
    private const string Digits = "0123456789";

    public static string Alphabet(RandomCharacters characters, string? custom) => characters switch
    {
        RandomCharacters.Letters => Lower + Upper,
        RandomCharacters.Lowercase => Lower,
        RandomCharacters.Uppercase => Upper,
        RandomCharacters.Digits => Digits,
        RandomCharacters.Hex => "0123456789abcdef",
        RandomCharacters.Custom => custom is { Length: > 0 }
            ? custom
            : throw new NodeException("random_characters_missing", "Enter the characters to choose from."),
        _ => Lower + Upper + Digits,
    };

    public static string Text(int length, RandomCharacters characters, string? custom)
    {
        if (length is < 1 or > GenerateValueNode.MaxLength)
        {
            throw new NodeException("random_length_invalid", $"The length must be from 1 to {GenerateValueNode.MaxLength}.");
        }
        var alphabet = Alphabet(characters, custom);
        if (alphabet.Length > GenerateValueNode.MaxLength)
        {
            throw new NodeException("random_characters_invalid", $"Use at most {GenerateValueNode.MaxLength} characters.");
        }
        return RandomNumberGenerator.GetString(alphabet, length);
    }

    public static JsonNode Number(double min, double max, int decimals)
    {
        if (decimals is < 0 or > GenerateValueNode.MaxDecimals)
        {
            throw new NodeException("random_decimals_invalid", $"Use 0 to {GenerateValueNode.MaxDecimals} decimal places.");
        }
        if (!double.IsFinite(min) || !double.IsFinite(max) || Math.Abs(min) > GenerateValueNode.MaxMagnitude || Math.Abs(max) > GenerateValueNode.MaxMagnitude)
        {
            throw new NodeException("random_range_invalid", "The minimum and maximum must be between -1 trillion and 1 trillion.");
        }
        var scale = (decimal)Math.Pow(10, decimals);
        var low = (long)Math.Ceiling((decimal)min * scale);
        var high = (long)Math.Floor((decimal)max * scale);
        if (low > high)
        {
            throw new NodeException("random_range_invalid", decimals == 0
                ? "There's no whole number between the minimum and the maximum."
                : "The minimum must not be more than the maximum.");
        }
        var pick = low + Int64(high - low + 1);
        return decimals == 0 ? JsonValue.Create(pick) : JsonValue.Create(pick / scale);
    }

    public static string Uuid(UuidVersion version) =>
        (version == UuidVersion.TimeOrdered ? Guid.CreateVersion7() : Guid.NewGuid()).ToString("D");

    public static string Pick(IReadOnlyList<string>? choices)
    {
        if (choices is not { Count: > 0 })
        {
            throw new NodeException("random_choices_missing", "Add at least one choice to pick from.");
        }
        return choices[RandomNumberGenerator.GetInt32(choices.Count)];
    }

    private static long Int64(long count)
    {
        if (count <= int.MaxValue)
        {
            return RandomNumberGenerator.GetInt32((int)count);
        }
        Span<byte> bytes = stackalloc byte[8];
        var limit = ulong.MaxValue - ulong.MaxValue % (ulong)count;
        ulong sample;
        do
        {
            RandomNumberGenerator.Fill(bytes);
            sample = BitConverter.ToUInt64(bytes);
        }
        while (sample >= limit);
        return (long)(sample % (ulong)count);
    }
}
