using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Avenvail.Api.ApiDocs;
using Avenvail.Api.Configuration;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Api.Workflows;

public sealed record StepDefinition(string Id, string Type, string? Name, JsonObject Settings, string OnError)
{
    public (string Id, int Version)? ParsedType => WorkflowDefinition.ParseType(Type);
}

public sealed record EdgeDefinition(string From, string Port, string To);

public sealed record WorkflowOptions(int MaxConcurrentRuns, string History, string? TimeZone, string OnFailure = OnFailurePolicies.Quarantine, string FieldWrites = FieldWriteModes.KeepUserValues);

/// <summary>The workflow-wide default for field writes; steps may choose another mode.</summary>
public static class FieldWriteModes
{
    public const string KeepUserValues = "keep-user-values";
    public const string Overwrite = "overwrite";
    public const string IfEmpty = "if-empty";
    public const string FailIfSet = "fail-if-set";

    public static readonly string[] Defaults = [KeepUserValues, Overwrite, IfEmpty, FailIfSet];

    public static Avenvail.Plugins.Workflows.FieldWriteMode Parse(string mode) => mode switch
    {
        Overwrite => Avenvail.Plugins.Workflows.FieldWriteMode.Overwrite,
        IfEmpty => Avenvail.Plugins.Workflows.FieldWriteMode.IfEmpty,
        FailIfSet => Avenvail.Plugins.Workflows.FieldWriteMode.FailIfSet,
        _ => Avenvail.Plugins.Workflows.FieldWriteMode.KeepUserValues,
    };
}

public sealed record ValidationIssue([property: ApiValues("error", "warning")] string Severity, string Code, string? StepId, string? Path, string Message)
{
    public static ValidationIssue Error(string code, string message, string? stepId = null, string? path = null) => new("error", code, stepId, path, message);

    public static ValidationIssue Warning(string code, string message, string? stepId = null, string? path = null) => new("warning", code, stepId, path, message);
}

/// <summary>A parsed workflow definition with the execution rules of its schema version. Parsing collects structural problems instead of throwing.</summary>
public sealed partial class WorkflowDefinition
{
    public const int SchemaVersion = 2;
    public const string TriggerId = "trigger";
    public const int MaxSteps = 50;
    public const int MaxEdges = 100;
    public const int MaxBytes = 256 * 1024;
    public const string StandardHistory = "standard";
    public const string MinimalHistory = "minimal";
    public static readonly string[] HistoryModes = [StandardHistory, MinimalHistory, "failures"];
    public static readonly string[] OnErrorModes = ["fail", "continue", "route"];

    public int Version { get; init; } = SchemaVersion;

    public required string Kind { get; init; }

    public required StepDefinition Trigger { get; init; }

    public required IReadOnlyList<StepDefinition> Steps { get; init; }

    public required IReadOnlyList<EdgeDefinition> Edges { get; init; }

    public required WorkflowOptions Options { get; init; }

    public StepDefinition? Step(string id) => id == TriggerId ? Trigger : Steps.FirstOrDefault(s => s.Id == id);

    public static (string Id, int Version)? ParseType(string type)
    {
        var at = type.LastIndexOf('@');
        return at > 0 && int.TryParse(type[(at + 1)..], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var v) && v > 0
            ? (type[..at], v)
            : null;
    }

    /// <summary>Pin the independent UTC defaults of a version 1 draft before enabling inheritance.</summary>
    internal static bool UpgradeDraft(JsonObject definition)
    {
        if (Int(definition["schemaVersion"]) != 1)
        {
            return false;
        }
        definition["schemaVersion"] = SchemaVersion;
        definition["options"] ??= new JsonObject();
        if (definition["options"] is JsonObject options && (options["timeZone"] is null || Str(options["timeZone"]) == ""))
        {
            options["timeZone"] = "UTC";
        }
        if (definition["trigger"] is JsonObject trigger && ParseType(Str(trigger["type"]) ?? "")?.Id == ScheduleTrigger.TypeId)
        {
            trigger["settings"] ??= new JsonObject();
            if (trigger["settings"] is JsonObject settings && (settings["timeZone"] is null || Str(settings["timeZone"]) == ""))
            {
                settings["timeZone"] = "UTC";
            }
        }
        return true;
    }

    public static WorkflowDefinition? Parse(string json, List<ValidationIssue> issues)
    {
        if (System.Text.Encoding.UTF8.GetByteCount(json) > MaxBytes)
        {
            issues.Add(ValidationIssue.Error("definition_too_large", $"A workflow definition can be at most {MaxBytes / 1024} KiB."));
            return null;
        }
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(json);
        }
        catch (JsonException)
        {
            issues.Add(ValidationIssue.Error("definition_invalid_json", "The workflow definition isn't valid JSON."));
            return null;
        }
        return Parse(root, issues);
    }

    public static WorkflowDefinition? Parse(JsonNode? root, List<ValidationIssue> issues)
    {
        if (root is not JsonObject o)
        {
            issues.Add(ValidationIssue.Error("definition_invalid", "The workflow definition must be a JSON object."));
            return null;
        }
        foreach (var (key, _) in o)
        {
            if (key is not ("schemaVersion" or "kind" or "trigger" or "steps" or "edges" or "options"))
            {
                issues.Add(ValidationIssue.Error("unknown_field", $"Unknown field '{key}'.", path: "/" + key));
            }
        }
        var version = Int(o["schemaVersion"]);
        if (version is not (1 or SchemaVersion))
        {
            issues.Add(ValidationIssue.Error("schema_version_unsupported", $"schemaVersion must be 1 or {SchemaVersion}.", path: "/schemaVersion"));
        }
        var kind = Str(o["kind"]);
        if (kind is not ("library" or "intake"))
        {
            issues.Add(ValidationIssue.Error("kind_invalid", "kind must be library or intake.", path: "/kind"));
        }

        StepDefinition? trigger = null;
        if (o["trigger"] is JsonObject t)
        {
            trigger = ParseStep(t, TriggerId, "/trigger", issues, isTrigger: true);
        }
        else
        {
            issues.Add(ValidationIssue.Error("trigger_missing", "A workflow needs exactly one trigger.", path: "/trigger"));
        }

        var steps = new List<StepDefinition>();
        if (o["steps"] is JsonArray stepArray)
        {
            for (var i = 0; i < stepArray.Count; i++)
            {
                if (stepArray[i] is JsonObject s && ParseStep(s, null, $"/steps/{i}", issues, isTrigger: false) is { } step)
                {
                    if (steps.Any(x => x.Id == step.Id))
                    {
                        issues.Add(ValidationIssue.Error("step_id_duplicate", $"Two steps use the id '{step.Id}'.", step.Id, $"/steps/{i}/id"));
                        continue;
                    }
                    steps.Add(step);
                }
                else if (stepArray[i] is not JsonObject)
                {
                    issues.Add(ValidationIssue.Error("step_invalid", "Each step must be an object.", path: $"/steps/{i}"));
                }
            }
        }
        else if (o["steps"] is not null)
        {
            issues.Add(ValidationIssue.Error("steps_invalid", "steps must be a list.", path: "/steps"));
        }
        if (steps.Count > MaxSteps)
        {
            issues.Add(ValidationIssue.Error("too_many_steps", $"A workflow can have at most {MaxSteps} steps.", path: "/steps"));
        }

        var edges = new List<EdgeDefinition>();
        if (o["edges"] is JsonArray edgeArray)
        {
            for (var i = 0; i < edgeArray.Count; i++)
            {
                if (edgeArray[i] is JsonObject e && Str(e["from"]) is { } from && Str(e["to"]) is { } to && e.Count <= 3 && e.All(kv => kv.Key is "from" or "to" or "port"))
                {
                    var port = Str(e["port"]) ?? NodeDescriptor.NextPort;
                    if (edges.Any(x => x.From == from && x.Port == port && x.To == to))
                    {
                        issues.Add(ValidationIssue.Error("edge_duplicate", $"The edge from '{from}' to '{to}' appears twice.", path: $"/edges/{i}"));
                        continue;
                    }
                    edges.Add(new EdgeDefinition(from, port, to));
                }
                else
                {
                    issues.Add(ValidationIssue.Error("edge_invalid", "Each edge needs from and to, and may have a port.", path: $"/edges/{i}"));
                }
            }
        }
        else if (o["edges"] is not null)
        {
            issues.Add(ValidationIssue.Error("edges_invalid", "edges must be a list.", path: "/edges"));
        }
        if (edges.Count > MaxEdges)
        {
            issues.Add(ValidationIssue.Error("too_many_edges", $"A workflow can have at most {MaxEdges} edges.", path: "/edges"));
        }

        var options = ParseOptions(o["options"] as JsonObject, kind, trigger, issues);
        if (trigger is null || kind is null)
        {
            return null;
        }
        return new WorkflowDefinition { Version = version ?? SchemaVersion, Kind = kind, Trigger = trigger, Steps = steps, Edges = edges, Options = options };
    }

    private static StepDefinition? ParseStep(JsonObject s, string? fixedId, string path, List<ValidationIssue> issues, bool isTrigger)
    {
        foreach (var (key, _) in s)
        {
            if (key is not ("id" or "type" or "name" or "settings" or "onError") || (isTrigger && key is "id" or "onError"))
            {
                issues.Add(ValidationIssue.Error("unknown_field", $"Unknown field '{key}'.", fixedId, $"{path}/{key}"));
            }
        }
        var id = fixedId ?? Str(s["id"]);
        if (id is null || (fixedId is null && (!StepIdPattern().IsMatch(id) || id == TriggerId)))
        {
            issues.Add(ValidationIssue.Error("step_id_invalid", "Step ids are 1 to 40 lowercase letters, digits and dashes, and can't be 'trigger'.", id, path + "/id"));
            return null;
        }
        var type = Str(s["type"]);
        if (type is null || ParseType(type) is null)
        {
            issues.Add(ValidationIssue.Error("node_type_invalid", "type must be a node id and major version, such as avenvail.core.rename@1.", id, path + "/type"));
            return null;
        }
        var name = Str(s["name"]);
        if (name is { Length: > 100 })
        {
            issues.Add(ValidationIssue.Error("step_name_too_long", "Step names can be at most 100 characters.", id, path + "/name"));
        }
        JsonObject settings;
        if (s["settings"] is null)
        {
            settings = [];
        }
        else if (s["settings"] is JsonObject so)
        {
            settings = (JsonObject)so.DeepClone();
        }
        else
        {
            issues.Add(ValidationIssue.Error("settings_invalid", "settings must be an object.", id, path + "/settings"));
            settings = [];
        }
        var onError = Str(s["onError"]) ?? "fail";
        if (!OnErrorModes.Contains(onError))
        {
            issues.Add(ValidationIssue.Error("on_error_invalid", "onError must be fail, continue or route.", id, path + "/onError"));
            onError = "fail";
        }
        return new StepDefinition(id, type, name, settings, onError);
    }

    /// <summary>The history a workflow keeps when it doesn't say: little for email, whose text would otherwise show in every step that passes it on.</summary>
    private static string DefaultHistory(string? triggerId) => triggerId == EmailReceivedTrigger.TypeId ? MinimalHistory : StandardHistory;

    private static WorkflowOptions ParseOptions(JsonObject? o, string? kind, StepDefinition? trigger, List<ValidationIssue> issues)
    {
        var max = 4;
        var history = DefaultHistory(trigger?.ParsedType?.Id);
        string? tz = null;
        var onFailure = OnFailurePolicies.Quarantine;
        var fieldWrites = FieldWriteModes.KeepUserValues;
        if (o is null)
        {
            return new WorkflowOptions(max, history, tz, onFailure, fieldWrites);
        }
        foreach (var (key, value) in o)
        {
            switch (key)
            {
                case "maxConcurrentRuns":
                    if (Int(value) is { } n and >= 1 and <= 20)
                    {
                        max = n;
                    }
                    else
                    {
                        issues.Add(ValidationIssue.Error("option_invalid", "maxConcurrentRuns must be between 1 and 20.", path: "/options/maxConcurrentRuns"));
                    }
                    break;
                case "history":
                    if (Str(value) is { } h && HistoryModes.Contains(h))
                    {
                        history = h;
                    }
                    else
                    {
                        issues.Add(ValidationIssue.Error("option_invalid", "history must be standard, minimal or failures.", path: "/options/history"));
                    }
                    break;
                case "timeZone":
                    tz = Str(value);
                    if (tz == "")
                    {
                        tz = null;
                        break;
                    }
                    if (tz is null || !TimeZoneResolver.IsSupported(tz))
                    {
                        issues.Add(ValidationIssue.Error("option_invalid", "timeZone must be an IANA time zone, such as America/Chicago.", path: "/options/timeZone"));
                    }
                    break;
                case "onFailure":
                    if (kind != "intake")
                    {
                        issues.Add(ValidationIssue.Error("option_invalid", "onFailure is only for intake workflows.", path: "/options/onFailure"));
                    }
                    else if (Str(value) is { } policy && OnFailurePolicies.All.Contains(policy))
                    {
                        onFailure = policy;
                    }
                    else
                    {
                        issues.Add(ValidationIssue.Error("option_invalid", "onFailure must be quarantine, discard or save-received.", path: "/options/onFailure"));
                    }
                    break;
                case "fieldWrites":
                    if (Str(value) is { } mode && FieldWriteModes.Defaults.Contains(mode))
                    {
                        fieldWrites = mode;
                    }
                    else
                    {
                        issues.Add(ValidationIssue.Error("option_invalid", "fieldWrites must be keep-user-values, overwrite, if-empty or fail-if-set.", path: "/options/fieldWrites"));
                    }
                    break;
                default:
                    issues.Add(ValidationIssue.Error("unknown_field", $"Unknown option '{key}'.", path: "/options/" + key));
                    break;
            }
        }
        return new WorkflowOptions(max, history, tz, onFailure, fieldWrites);
    }

    private static string? Str(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static int? Int(JsonNode? node) => node is JsonValue v && v.TryGetValue<int>(out var i) ? i : null;

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,39}$")]
    private static partial Regex StepIdPattern();
}

/// <summary>The graph a definition describes. Dependencies come only from edges; JSON order has no meaning.</summary>
public sealed class WorkflowGraph
{
    private readonly Dictionary<string, List<EdgeDefinition>> _in = [];
    private readonly Dictionary<string, List<EdgeDefinition>> _out = [];
    private readonly Dictionary<string, HashSet<string>> _ancestors = [];
    private readonly Dictionary<string, HashSet<string>> _dominators = [];

    public WorkflowGraph(WorkflowDefinition definition)
    {
        Nodes = [WorkflowDefinition.TriggerId, .. definition.Steps.Select(s => s.Id)];
        foreach (var n in Nodes)
        {
            _in[n] = [];
            _out[n] = [];
        }
        foreach (var e in definition.Edges.Where(e => _out.ContainsKey(e.From) && _in.ContainsKey(e.To)))
        {
            _out[e.From].Add(e);
            _in[e.To].Add(e);
        }
        HasCycle = !TryTopologicalOrder(out var order);
        Order = order;
        if (!HasCycle)
        {
            ComputeDepths();
            foreach (var n in Nodes)
            {
                _ancestors[n] = Ancestors(n);
            }
            Reachable = new HashSet<string>(Nodes.Where(n => n == WorkflowDefinition.TriggerId || _ancestors[n].Contains(WorkflowDefinition.TriggerId)));
            foreach (var n in Nodes)
            {
                _dominators[n] = Dominators(n);
            }
        }
    }

    public IReadOnlyList<string> Nodes { get; }

    public bool HasCycle { get; }

    public IReadOnlyList<string> Order { get; }

    public IReadOnlySet<string> Reachable { get; } = new HashSet<string>();

    public Dictionary<string, int> Depth { get; } = [];

    public IReadOnlyList<EdgeDefinition> Incoming(string node) => _in.TryGetValue(node, out var e) ? e : [];

    public IReadOnlyList<EdgeDefinition> Outgoing(string node) => _out.TryGetValue(node, out var e) ? e : [];

    /// <summary>True when <paramref name="ancestor"/> has a path of edges to <paramref name="node"/>.</summary>
    public bool IsAncestor(string ancestor, string node) => _ancestors.TryGetValue(node, out var a) && a.Contains(ancestor);

    /// <summary>True when every path from the trigger to <paramref name="node"/> passes through <paramref name="ancestor"/>.</summary>
    public bool Dominates(string ancestor, string node) => _dominators.TryGetValue(node, out var d) && d.Contains(ancestor);

    /// <summary>Steps reachable from <paramref name="node"/> through a first edge that <paramref name="first"/> accepts.</summary>
    public HashSet<string> DescendantsVia(string node, Func<EdgeDefinition, bool> first)
    {
        var seen = new HashSet<string>();
        var stack = new Stack<string>(Outgoing(node).Where(first).Select(e => e.To));
        while (stack.Count > 0)
        {
            var n = stack.Pop();
            if (seen.Add(n))
            {
                foreach (var e in Outgoing(n))
                {
                    stack.Push(e.To);
                }
            }
        }
        return seen;
    }

    private bool TryTopologicalOrder(out List<string> order)
    {
        order = [];
        var indegree = Nodes.ToDictionary(n => n, n => _in[n].Select(e => e.From).Distinct().Count());
        var ready = new SortedSet<string>(Nodes.Where(n => indegree[n] == 0), StringComparer.Ordinal);
        while (ready.Count > 0)
        {
            var n = ready.Min!;
            ready.Remove(n);
            order.Add(n);
            foreach (var next in _out[n].Select(e => e.To).Distinct())
            {
                if (--indegree[next] == 0)
                {
                    ready.Add(next);
                }
            }
        }
        return order.Count == Nodes.Count;
    }

    private void ComputeDepths()
    {
        foreach (var n in Order)
        {
            Depth[n] = _in[n].Count == 0 ? 0 : _in[n].Max(e => Depth.GetValueOrDefault(e.From)) + 1;
        }
    }

    private HashSet<string> Ancestors(string node)
    {
        var seen = new HashSet<string>();
        var stack = new Stack<string>(_in[node].Select(e => e.From));
        while (stack.Count > 0)
        {
            var n = stack.Pop();
            if (seen.Add(n))
            {
                foreach (var e in _in[n])
                {
                    stack.Push(e.From);
                }
            }
        }
        return seen;
    }

    private HashSet<string> Dominators(string node)
    {
        var result = new HashSet<string>();
        if (!Reachable.Contains(node))
        {
            return result;
        }
        foreach (var candidate in _ancestors[node])
        {
            if (!ReachableWithout(node, candidate))
            {
                result.Add(candidate);
            }
        }
        return result;
    }

    /// <summary>True when every path from the trigger to <paramref name="node"/> passes through one of <paramref name="through"/>.</summary>
    public bool AlwaysAfter(IReadOnlyCollection<string> through, string node) =>
        through.Count > 0 && !through.Contains(node) && !ReachableWithout(node, through);

    private bool ReachableWithout(string target, string removed)
    {
        if (removed == WorkflowDefinition.TriggerId)
        {
            return false;
        }
        return ReachableWithout(target, [removed]);
    }

    private bool ReachableWithout(string target, IReadOnlyCollection<string> removed)
    {
        var seen = new HashSet<string> { WorkflowDefinition.TriggerId };
        var stack = new Stack<string>([WorkflowDefinition.TriggerId]);
        while (stack.Count > 0)
        {
            var n = stack.Pop();
            if (n == target)
            {
                return true;
            }
            foreach (var e in _out[n])
            {
                if (!removed.Contains(e.To) && seen.Add(e.To))
                {
                    stack.Push(e.To);
                }
            }
        }
        return false;
    }
}
