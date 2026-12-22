using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Plugins.Core;

public enum Operator
{
    Equals,
    NotEquals,
    Contains,
    NotContains,
    StartsWith,
    EndsWith,
    Matches,
    Gt,
    Gte,
    Lt,
    Lte,
    Exists,
    NotExists,
    IsNull,
    IsNotNull,
    IsEmpty,
    IsNotEmpty,
}

public enum Match
{
    All,
    Any,
}

public sealed record Rule(
    [property: Setting("Value to check"), Bindable] JsonElement Value,
    [property: Setting("Operator"), Required] Operator Operator,
    [property: Setting("Comparison value"), Bindable] JsonElement Operand = default,
    [property: Setting("Match case"), Advanced] bool CaseSensitive = false);

public sealed class ConditionNode : NodeDescriptor<ConditionNode.Settings>
{
    public const string TruePort = "true";
    public const string FalsePort = "false";

    public sealed record Settings(
        [property: Setting("Conditions"), Required, MaxLength(20)] IReadOnlyList<Rule> Rules,
        [property: Setting("Match")] Match Match = Match.All);

    public override ConfigurationSurface Surface => ConfigurationSurface.Expanded;

    public override string Id => "avenvail.core.condition";
    public override int Version => 1;
    public override NodeKind Kind => NodeKind.Condition;
    public override NodeCategory Category => NodeCategory.Logic;
    public override string Name => "Condition";
    public override string Description => "Control which path your workflow takes based on conditions.";
    public override string Icon => "i-lucide-split";
    public override IReadOnlyList<NodeOutput> Outputs =>
    [
        new("result", WorkflowType.Boolean),
        new("conditions", WorkflowType.List, Label: "Condition results", Description: "Whether each condition was met, in order, and why one couldn't be compared."),
    ];

    public override IReadOnlyList<string> PortsFor(JsonObject settings) => [TruePort, FalsePort];
}

public sealed class ConditionExecutor : INodeExecutor<ConditionNode.Settings>
{
    /// <summary>How much of an attachment's text a rule reads, the most OCR keeps.</summary>
    public const int MaxAttachmentCharacters = 1_000_000;

    private static readonly Operator[] TextOperators = [Operator.Contains, Operator.NotContains, Operator.StartsWith, Operator.EndsWith, Operator.Matches];

    public async Task<NodeResult> ExecuteAsync(NodeContext<ConditionNode.Settings> step, CancellationToken ct)
    {
        var results = new List<bool>();
        var conditions = new JsonArray();
        foreach (var (rule, i) in step.Settings.Rules.Select((r, i) => (r, i)))
        {
            var r = TextOperators.Contains(rule.Operator) && AttachmentText(rule.Value) is { } input
                ? rule with { Value = JsonSerializer.SerializeToElement((await step.Content.ReadTextAsync(input, MaxAttachmentCharacters, ct)).Text) }
                : rule;
            var result = Rules.Evaluate(r, step.DefinitionVersion >= 2 ? step.TimeZone : null);
            step.Log($"Rule {i + 1}: {r.Operator} → {result.Matched}{(result.Note is { } note ? $" ({note})" : "")}");
            results.Add(result.Matched);
            conditions.Add(result.Reason is { } reason ? new JsonObject { ["met"] = result.Matched, ["reason"] = reason } : new JsonObject { ["met"] = result.Matched });
        }
        var matched = step.Settings.Match == Match.All ? results.All(x => x) : results.Any(x => x);
        return NodeResult.ToPort(matched ? ConditionNode.TruePort : ConditionNode.FalsePort, new JsonObject { ["result"] = matched, ["conditions"] = conditions });
    }

    /// <summary>A text attachment, such as OCR text, which text rules compare by its whole text.</summary>
    private static TextInput? AttachmentText(JsonElement value) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty("type", out var type) && type.GetString() is "attachment" or "working-attachment"
            ? value.Deserialize<TextInput>(WorkflowJson.Options)
            : null;
}

public sealed record Case(
    [property: Setting("Branch name"), Required, RegularExpression("^[a-z0-9][a-z0-9-]{0,39}$"), MaxLength(40)] string Port,
    [property: Setting("When value equals")] JsonElement Value);

public sealed class SwitchNode : NodeDescriptor<SwitchNode.Settings>
{
    public const string DefaultPort = "default";

    public sealed record Settings(
        [property: Setting("Value to evaluate"), Bindable] JsonElement Value,
        [property: Setting("Cases"), Required, MaxLength(20)] IReadOnlyList<Case> Cases,
        [property: Setting("Match case"), Advanced] bool CaseSensitive = false);

    public override ConfigurationSurface Surface => ConfigurationSurface.Expanded;

    public override string Id => "avenvail.core.switch";
    public override int Version => 1;
    public override NodeKind Kind => NodeKind.Condition;
    public override NodeCategory Category => NodeCategory.Logic;
    public override string Name => "Switch";
    public override string Description => "Route your workflow based on the value of an input.";
    public override string Icon => "i-lucide-git-fork";
    public override IReadOnlyList<NodeOutput> Outputs =>
    [
        new("case", WorkflowType.String, Label: "Branch", Description: "The branch that ran, or default when no case matched."),
        new("caseNumber", WorkflowType.Number, Label: "Matched case", Description: "The number of the case that matched, starting at 1.", MayBeEmpty: true),
    ];

    public override IReadOnlyList<string> PortsFor(JsonObject settings)
    {
        var ports = new List<string>();
        if (settings["cases"] is JsonArray cases)
        {
            foreach (var c in cases)
            {
                if (c is JsonObject item && item["port"] is JsonValue v && v.TryGetValue<string>(out var port) && port is not (DefaultPort or NodeDescriptor.ErrorPort) && !ports.Contains(port))
                {
                    ports.Add(port);
                }
            }
        }
        ports.Add(DefaultPort);
        return ports;
    }

    public override IReadOnlyList<SettingProblem> Check(JsonObject settings)
    {
        var problems = new List<SettingProblem>();
        if (settings["cases"] is JsonArray cases)
        {
            for (var i = 0; i < cases.Count; i++)
            {
                if (cases[i] is JsonObject item && item["port"] is JsonValue v && v.TryGetValue<string>(out var port) && port is DefaultPort or NodeDescriptor.ErrorPort)
                {
                    problems.Add(new($"/cases/{i}/port", "switch_branch_reserved", $"'{port}' is used by the step itself. Choose another branch name."));
                }
            }
        }
        return problems;
    }
}

public sealed class SwitchExecutor : INodeExecutor<SwitchNode.Settings>
{
    public Task<NodeResult> ExecuteAsync(NodeContext<SwitchNode.Settings> step, CancellationToken ct)
    {
        var s = step.Settings;
        for (var i = 0; i < s.Cases.Count; i++)
        {
            var c = s.Cases[i];
            if (Rules.Evaluate(new Rule(s.Value, Operator.Equals, c.Value, s.CaseSensitive), step.DefinitionVersion >= 2 ? step.TimeZone : null).Matched)
            {
                return Task.FromResult(NodeResult.ToPort(c.Port, new { @case = c.Port, caseNumber = (int?)(i + 1) }));
            }
        }
        return Task.FromResult(NodeResult.ToPort(SwitchNode.DefaultPort, new { @case = SwitchNode.DefaultPort, caseNumber = (int?)null }));
    }
}

public sealed record NamedValue(
    [property: Setting("Name"), Required, RegularExpression("^[A-Za-z][A-Za-z0-9_]{0,39}$"), MaxLength(40)] string Name,
    [property: Setting("Value"), Bindable] JsonElement Value);

public sealed class SetValuesNode : NodeDescriptor<SetValuesNode.Settings>
{
    public sealed record Settings([property: Setting("Values"), Required, MaxLength(20)] IReadOnlyList<NamedValue> Values);

    public override string Id => "avenvail.core.set-values";
    public override int Version => 1;
    public override NodeKind Kind => NodeKind.Transform;
    public override NodeCategory Category => NodeCategory.Data;
    public override string Name => "Set values";
    public override string Description => "Names values so later steps can use them.";
    public override string Icon => "i-lucide-variable";

    public override IReadOnlyList<NodeOutput> OutputsFor(JsonObject settings) =>
        settings["values"] is JsonArray values
            ? [.. values.Select(v => v?["name"] is JsonValue n && n.TryGetValue<string>(out var name) ? name : null)
                .OfType<string>().Distinct().Select(name => new NodeOutput(name, WorkflowType.Any))]
            : [];
}

public sealed class SetValuesExecutor : INodeExecutor<SetValuesNode.Settings>
{
    public Task<NodeResult> ExecuteAsync(NodeContext<SetValuesNode.Settings> step, CancellationToken ct)
    {
        var outputs = new JsonObject();
        foreach (var v in step.Settings.Values)
        {
            if (v.Value.ValueKind != JsonValueKind.Undefined)
            {
                outputs[v.Name] = JsonNode.Parse(v.Value.GetRawText());
            }
        }
        return Task.FromResult(NodeResult.Next(outputs));
    }
}

public sealed class WaitNode : NodeDescriptor<WaitNode.Settings>
{
    public static readonly TimeSpan MaxWait = TimeSpan.FromDays(30);

    public sealed record Settings(
        [property: Setting("Wait for", Help = "An ISO 8601 duration, such as PT10M or P1D."), Bindable] TimeSpan? Duration = null,
        [property: Setting("Wait until"), Bindable] DateTime? Until = null);

    public override string Id => "avenvail.core.wait";
    public override int Version => 1;
    public override NodeKind Kind => NodeKind.Control;
    public override NodeCategory Category => NodeCategory.Logic;
    public override string Name => "Wait";
    public override string Description => "Pauses the run for a while or until a time, without holding a worker.";
    public override string Icon => "i-lucide-hourglass";
}

public sealed class WaitExecutor : INodeExecutor<WaitNode.Settings>
{
    public Task<NodeResult> ExecuteAsync(NodeContext<WaitNode.Settings> step, CancellationToken ct) =>
        Task.FromResult(NodeResult.Wait(ResumeAt(step.Settings, DateTime.UtcNow, step.DefinitionVersion >= 2 ? step.TimeZone : null, step.Log)));

    public static DateTime ResumeAt(WaitNode.Settings settings, DateTime now, TimeZoneInfo? calendarZone, Action<string> log)
    {
        var until = settings switch
        {
            { Until: { } at } when calendarZone is not null => WorkflowDate.ToUtc(at, calendarZone, log),
            { Until: { } at } => at.ToUniversalTime(),
            { Duration: { } duration } => now + duration,
            _ => throw new NodeException("wait_invalid", "Choose how long to wait or until when."),
        };
        if (until - now > WaitNode.MaxWait)
        {
            throw new NodeException("wait_too_long", "A step can wait at most 30 days.");
        }
        return until < now ? now : until;
    }
}

public sealed class StopNode : NodeDescriptor<StopNode.Settings>
{
    public sealed record Settings([property: Setting("Reason"), Bindable, MaxLength(500)] string? Reason = null);

    public override string Id => "avenvail.core.stop";
    public override int Version => 1;
    public override NodeKind Kind => NodeKind.Control;
    public override NodeCategory Category => NodeCategory.Logic;
    public override string Name => "Stop";
    public override string Description => "Ends the run as succeeded; remaining steps are skipped.";
    public override string Icon => "i-lucide-octagon-x";
    public override IReadOnlyList<string> PortsFor(JsonObject settings) => [];
}

public sealed class StopExecutor : INodeExecutor<StopNode.Settings>
{
    public Task<NodeResult> ExecuteAsync(NodeContext<StopNode.Settings> step, CancellationToken ct) =>
        Task.FromResult(NodeResult.Stop(step.Settings.Reason));
}

/// <summary>Rule evaluation. Comparisons on missing or null values are false, with a note saying which.</summary>
public static class Rules
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(1);

    /// <param name="Reason">Why a comparison couldn't be made: missing, null, no-operand or incomparable.</param>
    public readonly record struct Result(bool Matched, string? Note = null, string? Reason = null);

    public static Result Evaluate(Rule rule, TimeZoneInfo? calendarZone = null)
    {
        var v = rule.Value;
        var missing = v.ValueKind == JsonValueKind.Undefined;
        var isNull = v.ValueKind == JsonValueKind.Null;
        switch (rule.Operator)
        {
            case Operator.Exists:
                return new(!missing);
            case Operator.NotExists:
                return new(missing);
            case Operator.IsNull:
                return new(isNull);
            case Operator.IsNotNull:
                return new(!missing && !isNull);
            case Operator.IsEmpty:
                return new(Empty(v));
            case Operator.IsNotEmpty:
                return new(!missing && !isNull && !Empty(v));
        }
        if (missing || isNull)
        {
            return missing ? new(false, "the value is missing", "missing") : new(false, "the value is null", "null");
        }
        var o = rule.Operand;
        if (o.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            return new(false, "nothing to compare with", "no-operand");
        }
        int? dates = null;
        if (calendarZone is not null && rule.Operator is Operator.Equals or Operator.NotEquals or Operator.Gt or Operator.Gte or Operator.Lt or Operator.Lte
            && v.ValueKind == JsonValueKind.String && o.ValueKind == JsonValueKind.String
            && WorkflowDate.TryParse(v.GetString()!, out var left) && WorkflowDate.TryParse(o.GetString()!, out var right))
        {
            dates = left.CompareTo(right, calendarZone);
        }
        var comparison = rule.CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        return rule.Operator switch
        {
            Operator.Equals => new(dates is null ? Equal(v, o, comparison) : dates == 0),
            Operator.NotEquals => new(dates is null ? !Equal(v, o, comparison) : dates != 0),
            Operator.Contains => new(Contains(v, o, comparison)),
            Operator.NotContains => new(!Contains(v, o, comparison)),
            Operator.StartsWith => new(Text(v).StartsWith(Text(o), comparison)),
            Operator.EndsWith => new(Text(v).EndsWith(Text(o), comparison)),
            Operator.Matches => new(Matches(v, o, rule.CaseSensitive)),
            _ => (dates ?? Compare(v, o)) is { } c
                ? new(rule.Operator switch
                {
                    Operator.Gt => c > 0,
                    Operator.Gte => c >= 0,
                    Operator.Lt => c < 0,
                    _ => c <= 0,
                })
                : new(false, "the values can't be compared", "incomparable"),
        };
    }

    private static bool Empty(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.String => v.GetString()!.Length == 0,
        JsonValueKind.Array => v.GetArrayLength() == 0,
        _ => false,
    };

    private static bool Equal(JsonElement a, JsonElement b, StringComparison comparison)
    {
        if (a.ValueKind == JsonValueKind.Number && b.ValueKind == JsonValueKind.Number)
        {
            return a.GetDouble() == b.GetDouble();
        }
        if (a.ValueKind is JsonValueKind.True or JsonValueKind.False || b.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return a.ValueKind == b.ValueKind;
        }
        return string.Equals(Key(a), Key(b), comparison);
    }

    private static bool Contains(JsonElement v, JsonElement o, StringComparison comparison) => v.ValueKind switch
    {
        JsonValueKind.Array => v.EnumerateArray().Any(i => Equal(i, o, comparison) || (i.ValueKind == JsonValueKind.Object && string.Equals(Text(i), Text(o), comparison))),
        _ => Text(v).Contains(Text(o), comparison),
    };

    private static bool Matches(JsonElement v, JsonElement o, bool caseSensitive)
    {
        try
        {
            var options = RegexOptions.NonBacktracking | (caseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase);
            return Regex.IsMatch(Text(v), Text(o), options, RegexTimeout);
        }
        catch (ArgumentException e)
        {
            throw new NodeException("regex_invalid", $"The pattern isn't valid: {e.Message}");
        }
        catch (RegexMatchTimeoutException)
        {
            throw new NodeException("regex_timeout", "The pattern took too long to match.");
        }
    }

    private static int? Compare(JsonElement a, JsonElement b)
    {
        if (a.ValueKind == JsonValueKind.Number && b.ValueKind == JsonValueKind.Number)
        {
            return a.GetDouble().CompareTo(b.GetDouble());
        }
        if (a.ValueKind == JsonValueKind.String && b.ValueKind == JsonValueKind.String &&
            DateTimeOffset.TryParse(a.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var da) &&
            DateTimeOffset.TryParse(b.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var db))
        {
            return da.CompareTo(db);
        }
        return null;
    }

    /// <summary>Resources compare by id; other values by their text.</summary>
    private static string Key(JsonElement v) =>
        v.ValueKind == JsonValueKind.Object && v.TryGetProperty("id", out var id) ? id.ToString() : Text(v);

    private static string Text(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.String => v.GetString()!,
        JsonValueKind.Number => v.GetRawText(),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        JsonValueKind.Object when v.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String => n.GetString()!,
        _ => v.GetRawText(),
    };
}
