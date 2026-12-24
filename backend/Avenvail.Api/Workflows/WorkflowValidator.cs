using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Configuration;
using Avenvail.Api.Data;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Api.Workflows;

/// <summary>A step's outputs and ports for its current settings, so editors can offer them.</summary>
public sealed record StepShape(string StepId, IReadOnlyList<string> Ports, IReadOnlyList<NodeOutput> Outputs);

public sealed record ValidationResult(WorkflowDefinition? Definition, IReadOnlyList<ValidationIssue> Issues, IReadOnlyList<StepShape>? Shapes = null)
{
    /// <summary>The connections the steps use.</summary>
    public IReadOnlyList<Guid> Connections { get; init; } = [];

    public bool IsValid => Definition is not null && Issues.All(i => i.Severity != "error");
}

/// <summary>Checks a definition against the registered nodes, the graph rules and the owner's resources.</summary>
public sealed class WorkflowValidator(NodeRegistry registry, AvenvailDbContext db, Connections.ConnectionRegistry connections, TimeZoneResolver zones)
{
    private static readonly string[] RunFields = ["id", "startedAt", "workflowId", "test"];
    private static readonly string[] OwnerFields = ["id", "username"];

    public async Task<ValidationResult> ValidateAsync(string json, string workflowKind, Guid ownerId, bool ownerIsAdmin, CancellationToken ct)
    {
        var issues = new List<ValidationIssue>();
        var definition = WorkflowDefinition.Parse(json, issues);
        if (definition is null)
        {
            return new ValidationResult(null, issues);
        }
        if (definition.Kind != workflowKind)
        {
            issues.Add(ValidationIssue.Error("kind_mismatch", $"This is a {workflowKind} workflow.", path: "/kind"));
        }

        var nodes = new Dictionary<string, NodeRegistration>();
        CheckNode(definition.Trigger, true, workflowKind, ownerIsAdmin, nodes, issues);
        foreach (var step in definition.Steps)
        {
            CheckNode(step, false, workflowKind, ownerIsAdmin, nodes, issues);
        }

        var graph = new WorkflowGraph(definition);
        var ports = new Dictionary<string, IReadOnlyList<string>>();
        var shapes = new List<StepShape>();
        foreach (var step in definition.Steps.Prepend(definition.Trigger))
        {
            if (nodes.TryGetValue(step.Id, out var node))
            {
                foreach (var problem in node.Descriptor.Check(step.Settings))
                {
                    issues.Add(ValidationIssue.Error(problem.Code, problem.Message, step.Id, problem.Path));
                }
                if (step.Id != WorkflowDefinition.TriggerId)
                {
                    CheckFileTypes(step, node, issues);
                }
                var declared = node.Descriptor.PortsFor(step.Settings);
                ports[step.Id] = step.OnError == "route" ? [.. declared, NodeDescriptor.ErrorPort] : declared;
                shapes.Add(new StepShape(step.Id, ports[step.Id], node.Descriptor.OutputsFor(step.Settings)));
                if (step.OnError == "continue" && declared is not [NodeDescriptor.NextPort])
                {
                    issues.Add(ValidationIssue.Error("on_error_continue_not_allowed", "Continue on error is only for steps with one next step. Use route or fail here.", step.Id, "/onError"));
                }
            }
        }
        for (var i = 0; i < definition.Edges.Count; i++)
        {
            var e = definition.Edges[i];
            if (definition.Step(e.From) is null || definition.Step(e.To) is null)
            {
                issues.Add(ValidationIssue.Error("edge_unknown_step", $"The edge from '{e.From}' to '{e.To}' names a step that doesn't exist.", path: $"/edges/{i}"));
                continue;
            }
            if (e.To == WorkflowDefinition.TriggerId)
            {
                issues.Add(ValidationIssue.Error("edge_into_trigger", "Nothing can lead into the trigger.", path: $"/edges/{i}"));
            }
            if (ports.TryGetValue(e.From, out var p) && !p.Contains(e.Port))
            {
                issues.Add(ValidationIssue.Error("edge_port_unknown", $"'{e.From}' has no '{e.Port}' output.", e.From, $"/edges/{i}"));
            }
        }
        if (graph.HasCycle)
        {
            issues.Add(ValidationIssue.Error("graph_cycle", "Steps can't lead back to an earlier step.", path: "/edges"));
        }
        else
        {
            foreach (var step in definition.Steps.Where(s => !graph.Reachable.Contains(s.Id)))
            {
                issues.Add(ValidationIssue.Error("step_unreachable", "Nothing leads to this step.", step.Id));
            }
        }

        if (!graph.HasCycle)
        {
            CheckPrimarySaves(definition, graph, nodes, workflowKind, issues);
            if (!HasFile(nodes))
            {
                CheckFileless(definition, nodes, issues);
            }
        }

        var resources = new List<(WorkflowType Type, Guid Id, string? StepId, string Path)>();
        var connectionUses = new List<(Avenvail.Plugins.Connections.ConnectionAttribute Requirement, IReadOnlyList<string> Features, Guid Id, string StepId, string Path)>();
        foreach (var step in definition.Steps.Prepend(definition.Trigger))
        {
            if (!nodes.TryGetValue(step.Id, out var node))
            {
                continue;
            }
            var specs = registry.Settings(node);
            SettingsCheck.Object(specs, step.Settings, "", step.Id, issues, (spec, path, binding) =>
            {
                if (step.Id == WorkflowDefinition.TriggerId)
                {
                    issues.Add(ValidationIssue.Error("setting_not_bindable", "Trigger settings only take fixed values.", step.Id, path));
                    return;
                }
                if (!graph.HasCycle)
                {
                    CheckBinding(definition, graph, nodes, step, spec, path, binding, issues);
                }
            });
            CollectResources(specs, step.Settings, "", step.Id, resources);
            foreach (var spec in specs.Where(s => s.Type == WorkflowType.Connection))
            {
                if (step.Settings[spec.Name] is JsonObject value && JsonIds.Read(value["id"]) is { } connectionId)
                {
                    var requirement = spec.ConnectionFor(specs, step.Settings);
                    connectionUses.Add((requirement, [.. requirement.Features.Union(node.Descriptor.ConnectionFeaturesFor(spec.Name, step.Settings))], connectionId, step.Id, $"/{spec.Name}/id"));
                }
            }
        }
        if (definition.Version >= 2)
        {
            await CheckWaitTimesAsync(definition, ownerId, issues, ct);
        }
        await CheckResourcesAsync(resources, ownerId, issues, ct);
        await CheckConnectionsAsync(connectionUses, ownerId, issues, ct);
        if (nodes.TryGetValue(WorkflowDefinition.TriggerId, out var triggerNode) && triggerNode.Descriptor is IWorkflowTrigger trigger &&
            !issues.Any(i => i.StepId == WorkflowDefinition.TriggerId && i.Severity == "error"))
        {
            issues.AddRange(await trigger.CheckAsync(db, ownerId, definition.Trigger.Settings, ct));
        }
        if (!graph.HasCycle)
        {
            WorkflowWarnings.Check(definition, graph, nodes, registry, issues);
        }
        return new ValidationResult(definition, issues, shapes) { Connections = [.. connectionUses.Select(c => c.Id).Distinct()] };
    }

    private void CheckFileTypes(StepDefinition step, NodeRegistration node, List<ValidationIssue> issues)
    {
        foreach (var spec in registry.Settings(node).Where(s => s.Presentation?.Editor == EditorAttribute.FileTypes))
        {
            if (step.Settings[spec.Name] is JsonArray types && types.All(t => t is JsonValue v && v.TryGetValue<string>(out _))
                && Files.FileTypes.Problem([.. types.Select(t => (string)t!)]) is { } problem)
            {
                issues.Add(ValidationIssue.Error("file_types_invalid", problem, step.Id, $"/{spec.Name}"));
            }
        }
    }

    private async Task CheckWaitTimesAsync(WorkflowDefinition definition, Guid ownerId, List<ValidationIssue> issues, CancellationToken ct)
    {
        TimeZoneInfo? zone = null;
        foreach (var step in definition.Steps)
        {
            // Bindings are resolved at run time. A literal with Z or an offset already specifies an instant.
            if (step.ParsedType?.Id != "avenvail.core.wait" || step.Settings["until"] is not JsonValue literal ||
                !literal.TryGetValue<DateTime>(out var time) || time.Kind != DateTimeKind.Unspecified)
            {
                continue;
            }
            if (zone is null)
            {
                var accountZone = definition.Options.TimeZone is { Length: > 0 } ? null
                    : await db.Users.Where(u => u.Id == ownerId).Select(u => u.TimeZone).SingleAsync(ct);
                zone = zones.Resolve(definition, accountZone).Zone;
            }
            if (zone.IsInvalidTime(time))
            {
                issues.Add(ValidationIssue.Error("wait_time_invalid",
                    $"{literal} does not exist in {zone.Id} due to daylight saving time. Choose another time.", step.Id, "/until"));
            }
        }
    }

    private void CheckNode(StepDefinition step, bool isTrigger, string workflowKind, bool ownerIsAdmin, Dictionary<string, NodeRegistration> nodes, List<ValidationIssue> issues)
    {
        var (id, version) = step.ParsedType!.Value;
        var node = registry.Find(id, version);
        if (node is null)
        {
            issues.Add(registry.LatestVersion(id) is null
                ? ValidationIssue.Error("node_unavailable", $"No node '{id}' is installed.", step.Id, "/type")
                : ValidationIssue.Error("node_version_unavailable", $"Version {version} of '{id}' isn't installed.", step.Id, "/type"));
            return;
        }
        var trigger = node.Descriptor as IWorkflowTrigger;
        if (isTrigger && (node.Descriptor.Kind != NodeKind.Trigger || trigger is null))
        {
            issues.Add(ValidationIssue.Error("trigger_invalid", "The trigger must be a trigger node.", step.Id, "/type"));
            return;
        }
        if (isTrigger && trigger!.WorkflowKind != workflowKind)
        {
            issues.Add(ValidationIssue.Error("trigger_kind_mismatch", $"This trigger is for {trigger.WorkflowKind} workflows.", step.Id, "/type"));
        }
        if (!isTrigger && node.Descriptor.Kind == NodeKind.Trigger)
        {
            issues.Add(ValidationIssue.Error("trigger_not_allowed", "A workflow has exactly one trigger.", step.Id, "/type"));
            return;
        }
        if (!isTrigger && node.Descriptor.WorkflowKinds is { } kinds && !kinds.Contains(workflowKind))
        {
            issues.Add(ValidationIssue.Error("node_kind_not_allowed", $"This step can't be used in {workflowKind} workflows.", step.Id, "/type"));
        }
        if (node.Descriptor.AdminOnly && !ownerIsAdmin)
        {
            issues.Add(ValidationIssue.Error("node_admin_only", "Only administrators can use this node.", step.Id, "/type"));
        }
        nodes[step.Id] = node;
    }

    private static void CheckBinding(
        WorkflowDefinition definition,
        WorkflowGraph graph,
        Dictionary<string, NodeRegistration> nodes,
        StepDefinition step,
        SettingSpec spec,
        string path,
        JsonObject binding,
        List<ValidationIssue> issues)
    {
        SettingsCheck.IsBinding(binding, out var reference, out var template);
        if (reference is not null)
        {
            CheckReference(definition, graph, nodes, step, spec, path, reference, lenient: false, issues);
            return;
        }
        var placeholders = Templates.Parse(template!, out var error);
        if (placeholders is null)
        {
            issues.Add(ValidationIssue.Error("template_invalid", error!, step.Id, path));
            return;
        }
        foreach (var p in placeholders)
        {
            var lenient = p.Filters.Any(f => f.Name is "default" or "optional");
            CheckReference(definition, graph, nodes, step, spec with { Type = WorkflowType.Any, Accepts = null }, path, p.Path, lenient, issues);
        }
    }

    private static void CheckReference(
        WorkflowDefinition definition,
        WorkflowGraph graph,
        Dictionary<string, NodeRegistration> nodes,
        StepDefinition step,
        SettingSpec spec,
        string path,
        string reference,
        bool lenient,
        List<ValidationIssue> issues)
    {
        if (!RunValues.PathPattern().IsMatch(reference))
        {
            issues.Add(ValidationIssue.Error("reference_invalid", $"'{reference}' isn't a value path.", step.Id, path));
            return;
        }
        var segments = reference.Split('.');
        NodeOutput? output = null;
        switch (segments[0])
        {
            case "trigger":
                if (segments.Length > 1 && nodes.TryGetValue(WorkflowDefinition.TriggerId, out var trigger))
                {
                    output = trigger.Descriptor.OutputsFor(definition.Trigger.Settings).FirstOrDefault(o => o.Name == segments[1]);
                    if (output is null)
                    {
                        issues.Add(ValidationIssue.Error("reference_unknown_output", $"The trigger has no '{segments[1]}' value.", step.Id, path));
                        return;
                    }
                }
                break;
            case "subject":
                output = segments.Length == 1 ? new NodeOutput("subject", WorkflowType.File) : null;
                if (!HasFile(nodes))
                {
                    issues.Add(ValidationIssue.Error("subject_missing", NoFile, step.Id, path));
                    return;
                }
                if (definition.Kind == WorkflowKinds.Intake && !graph.AlwaysAfter([.. PrimarySaves(definition)], step.Id))
                {
                    issues.Add(ValidationIssue.Error("target_pending", "The upload isn't saved yet at this step. Put it after the Save file step that saves the upload.", step.Id, path));
                    return;
                }
                break;
            case "run" when segments.Length != 2 || !RunFields.Contains(segments[1]):
            case "owner" when segments.Length != 2 || !OwnerFields.Contains(segments[1]):
                issues.Add(ValidationIssue.Error("reference_invalid", $"'{reference}' isn't a value path.", step.Id, path));
                return;
            case "steps":
                var source = segments[1];
                var sourceStep = definition.Step(source);
                if (sourceStep is null || source == WorkflowDefinition.TriggerId)
                {
                    issues.Add(ValidationIssue.Error("reference_unknown_step", $"There's no step '{source}'.", step.Id, path));
                    return;
                }
                if (!graph.IsAncestor(source, step.Id))
                {
                    issues.Add(ValidationIssue.Error("reference_not_ancestor", $"'{source}' doesn't run before this step on every path to it, so its values can't be used here.", step.Id, path));
                    return;
                }
                if (segments.Length > 2 && nodes.TryGetValue(source, out var sourceNode))
                {
                    if (segments[2] == "error" && sourceStep.OnError == "route")
                    {
                        output = null;
                    }
                    else
                    {
                        output = sourceNode.Descriptor.OutputsFor(sourceStep.Settings).FirstOrDefault(o => o.Name == segments[2]);
                        if (output is null)
                        {
                            issues.Add(ValidationIssue.Error("reference_unknown_output", $"'{source}' has no '{segments[2]}' value.", step.Id, path));
                            return;
                        }
                    }
                }
                var conditional = segments.Length > 2 && segments[2] == "error" && sourceStep.OnError == "route"
                    ? !graph.Dominates(source, step.Id) || graph.DescendantsVia(source, e => e.Port != NodeDescriptor.ErrorPort).Contains(step.Id)
                    : MayNotHaveRun(graph, sourceStep, step.Id, readsOutput: segments.Length > 2);
                if (conditional)
                {
                    if (spec.Required && !lenient)
                    {
                        issues.Add(ValidationIssue.Error("reference_conditional", $"'{source}' may not run before this step, and this setting is required. Add a default or change the flow.", step.Id, path));
                    }
                    else if (!lenient)
                    {
                        issues.Add(ValidationIssue.Warning("reference_conditional", $"'{source}' may not run before this step; the default is used then.", step.Id, path));
                    }
                }
                break;
        }
        var exact = segments.Length == segments[0] switch { "trigger" => 2, "steps" => 3, _ => 1 };
        if (exact && output is not null && !Compatible(spec.Type, output.Type))
        {
            issues.Add(ValidationIssue.Error("reference_type_mismatch", $"'{reference}' is a {output.Type.ToString().ToLowerInvariant()}, but this setting needs a {spec.Type.ToString().ToLowerInvariant()}.", step.Id, path));
        }
        else if (exact && output?.Format is { } format)
        {
            CheckFormat(spec, path, reference, format, step.Id, issues);
        }
    }

    private static void CheckFormat(SettingSpec spec, string path, string reference, string format, string stepId, List<ValidationIssue> issues)
    {
        if (spec.Accepts is { } accepts)
        {
            if (!Accepts(spec, format))
            {
                var wanted = string.Join(" or ", accepts.Select(ValueFormats.Describe));
                issues.Add(ValidationIssue.Error("reference_format_mismatch",
                    $"'{reference}' is {ValueFormats.Describe(format)}, but this setting reads {wanted}.{FormatHint(accepts)}", stepId, path));
            }
        }
        else if (spec.Type == WorkflowType.Text && ValueFormats.IsStructured(format))
        {
            issues.Add(ValidationIssue.Warning("reference_format_structured",
                $"'{reference}' is {ValueFormats.Describe(format)} as JSON, so this setting gets the JSON rather than just the words.{(format == ValueFormats.TranscriptSegments ? " For the words, choose the Transcribe step's Text." : "")}", stepId, path));
        }
    }

    /// <summary>
    /// Whether <paramref name="source"/> may not have run, or may have failed, by the time <paramref name="stepId"/> runs,
    /// so its outputs (when <paramref name="readsOutput"/>) can be missing there.
    /// </summary>
    public static bool MayNotHaveRun(WorkflowGraph graph, StepDefinition source, string stepId, bool readsOutput) =>
        !graph.Dominates(source.Id, stepId) || source.OnError switch
        {
            "continue" => readsOutput,
            "route" => graph.DescendantsVia(source.Id, e => e.Port == NodeDescriptor.ErrorPort).Contains(stepId),
            _ => false,
        };

    /// <summary>Whether a setting can read a value of <paramref name="format"/>: it accepts any format, or that one, or the format depends on the run.</summary>
    public static bool Accepts(SettingSpec spec, string? format) =>
        spec.Accepts is not { } accepts || format is null || accepts.Contains(format);

    private static string FormatHint(IReadOnlyList<string> accepts) =>
        accepts.Contains(ValueFormats.TranscriptSegments) ? " Choose a Transcribe step's Segments." : "";

    /// <summary>Whether a value of type <paramref name="value"/> can be given to a setting of type <paramref name="setting"/>.</summary>
    public static bool Compatible(WorkflowType setting, WorkflowType value) =>
        setting == WorkflowType.Any || value == WorkflowType.Any || setting == value
        || (setting == WorkflowType.Text && value is WorkflowType.String or WorkflowType.Attachment or WorkflowType.WorkingAttachment or WorkflowType.File);

    public const string SaveFileType = "avenvail.core.save-file";

    /// <summary>Steps that save the upload itself: Save file with <c>primary</c> on.</summary>
    public static IEnumerable<string> PrimarySaves(WorkflowDefinition definition) =>
        definition.Steps.Where(s => s.ParsedType?.Id == SaveFileType && IsOn(s, "primary")).Select(s => s.Id);

    /// <summary>Whether a Save file step replaces the run's file instead of saving a new one.</summary>
    public static bool ReplacesOriginal(StepDefinition step) => step.ParsedType?.Id == SaveFileType && IsOn(step, "replace");

    private static bool IsOn(StepDefinition step, string setting) =>
        step.Settings[setting] is JsonValue v && v.TryGetValue<bool>(out var on) && on;

    private static void CheckPrimarySaves(WorkflowDefinition definition, WorkflowGraph graph, Dictionary<string, NodeRegistration> nodes, string workflowKind, List<ValidationIssue> issues)
    {
        var primaries = PrimarySaves(definition).ToList();
        if (workflowKind != WorkflowKinds.Intake)
        {
            foreach (var id in primaries)
            {
                issues.Add(ValidationIssue.Error("primary_not_allowed", "Only intake workflows save the upload itself.", id, "/primary"));
            }
            return;
        }
        foreach (var step in definition.Steps.Where(ReplacesOriginal))
        {
            issues.Add(ValidationIssue.Error("replace_not_allowed", "Only library workflows replace the original file. Here, save the upload itself instead.", step.Id, "/replace"));
        }
        if (primaries.Count == 0)
        {
            issues.Add(ValidationIssue.Error("primary_save_missing", "Add a Save file step with \"Save as the upload\" on. Without it, every upload ends up in quarantine."));
        }
        for (var i = 0; i < primaries.Count; i++)
        {
            for (var j = i + 1; j < primaries.Count; j++)
            {
                if (!Exclusive(graph, primaries[i], primaries[j]))
                {
                    issues.Add(ValidationIssue.Error("primary_save_conflict", $"'{primaries[i]}' and '{primaries[j]}' could both save the upload in one run. Put them on different branches of one condition.", primaries[j], "/primary"));
                }
            }
        }
        foreach (var step in definition.Steps)
        {
            if (!nodes.TryGetValue(step.Id, out var node) || primaries.Contains(step.Id) || graph.AlwaysAfter(primaries, step.Id))
            {
                continue;
            }
            if (UsesSubjectAsTarget(node, step))
            {
                issues.Add(ValidationIssue.Error("target_pending", "The upload isn't saved yet at this step. Put it after the Save file step that saves the upload, or choose another file.", step.Id, "/target"));
            }
        }
    }

    private const string NoFile = "This trigger has no file. Save one with a Save file step before this one, and use that step's File here.";

    /// <summary>Whether the trigger may give runs a file. A trigger that isn't installed has its own error.</summary>
    private static bool HasFile(Dictionary<string, NodeRegistration> nodes) =>
        !nodes.TryGetValue(WorkflowDefinition.TriggerId, out var node) || node.Descriptor is not IWorkflowTrigger { HasFile: false };

    private static void CheckFileless(WorkflowDefinition definition, Dictionary<string, NodeRegistration> nodes, List<ValidationIssue> issues)
    {
        foreach (var step in definition.Steps)
        {
            if (!nodes.TryGetValue(step.Id, out var node))
            {
                continue;
            }
            if (step.Settings["target"] is null && UsesSubjectAsTarget(node, step))
            {
                issues.Add(ValidationIssue.Error("subject_missing", NoFile, step.Id, "/target"));
            }
            if (IsOn(step, "attachFile") && step.Settings["file"] is null)
            {
                issues.Add(ValidationIssue.Error("subject_missing", NoFile, step.Id, "/file"));
            }
            if (IsOn(step, "originalFolder"))
            {
                issues.Add(ValidationIssue.Error("subject_missing", "This trigger has no file, so there's no original folder. Choose a folder instead.", step.Id, "/originalFolder"));
            }
            if (ReplacesOriginal(step))
            {
                issues.Add(ValidationIssue.Error("subject_missing", "This trigger has no file to replace. Save a new file instead.", step.Id, "/replace"));
            }
        }
    }

    private static bool UsesSubjectAsTarget(NodeRegistration node, StepDefinition step) =>
        HasTarget(node) && !ReadsContent(node, step) &&
        (!step.Settings.TryGetPropertyValue("target", out var value) || value is null || (SettingsCheck.IsBinding(value, out var reference, out _) && reference == "subject"));

    private static bool HasTarget(NodeRegistration node) =>
        node.Descriptor.SettingsType.GetProperty("Target") is { } p && p.PropertyType == typeof(FileRef);

    /// <summary>Steps that send a file or content read the content instead of the target when it is set.</summary>
    private static bool ReadsContent(NodeRegistration node, StepDefinition step) =>
        node.Descriptor.SettingsType.GetProperty("Content") is { } p && p.PropertyType == typeof(ContentRef) &&
        step.Settings.TryGetPropertyValue("content", out var value) && value is not null;

    /// <summary>True when no run can execute both steps: a step that runs before both sends them down different ports.</summary>
    public static bool Exclusive(WorkflowGraph graph, string a, string b)
    {
        if (graph.IsAncestor(a, b) || graph.IsAncestor(b, a))
        {
            return false;
        }
        foreach (var c in graph.Nodes.Where(n => graph.Dominates(n, a) && graph.Dominates(n, b)))
        {
            var ports = graph.Outgoing(c).Select(e => e.Port).Distinct().ToList();
            var toA = ports.Where(p => graph.DescendantsVia(c, e => e.Port == p).Contains(a)).ToHashSet();
            var toB = ports.Where(p => graph.DescendantsVia(c, e => e.Port == p).Contains(b)).ToHashSet();
            if (!toA.Overlaps(toB))
            {
                return true;
            }
        }
        return false;
    }

    private static void CollectResources(IReadOnlyList<SettingSpec> specs, JsonObject settings, string path, string stepId, List<(WorkflowType, Guid, string?, string)> resources)
    {
        foreach (var spec in specs)
        {
            if (!settings.TryGetPropertyValue(spec.Name, out var value) || value is null || SettingsCheck.IsBinding(value, out _, out _))
            {
                continue;
            }
            var p = $"{path}/{spec.Name}";
            switch (spec.Type)
            {
                case WorkflowType.File or WorkflowType.Folder or WorkflowType.Tag or WorkflowType.Field:
                    if (JsonIds.Read(value["id"]) is { } id)
                    {
                        resources.Add((spec.Type, id, stepId, p + "/id"));
                    }
                    break;
                case WorkflowType.Object when value is JsonObject o:
                    CollectResources(spec.Fields ?? [], o, p, stepId, resources);
                    break;
                case WorkflowType.List when value is JsonArray a:
                    for (var i = 0; i < a.Count; i++)
                    {
                        if (spec.Fields is [{ Name: "item" } item])
                        {
                            CollectResources([item], new JsonObject { ["item"] = a[i]?.DeepClone() }, $"{p}/{i}", stepId, resources);
                        }
                        else if (a[i] is JsonObject itemObject)
                        {
                            CollectResources(spec.Fields ?? [], itemObject, $"{p}/{i}", stepId, resources);
                        }
                    }
                    break;
            }
        }
    }

    private async Task CheckConnectionsAsync(List<(Avenvail.Plugins.Connections.ConnectionAttribute Requirement, IReadOnlyList<string> Features, Guid Id, string StepId, string Path)> uses, Guid ownerId, List<ValidationIssue> issues, CancellationToken ct)
    {
        var ids = uses.Select(u => u.Id).Distinct().ToList();
        var found = await db.Set<Connections.Connection>().AsNoTracking().Where(c => ids.Contains(c.Id) && c.OwnerId == ownerId).ToDictionaryAsync(c => c.Id, ct);
        foreach (var (requirement, features, id, stepId, path) in uses)
        {
            if (!found.TryGetValue(id, out var connection) || connections.Type(connection.TypeId) is not { } type)
            {
                issues.Add(ValidationIssue.Error("connection_unavailable", "That connection was deleted, or its kind of connection isn't installed.", stepId, path));
                continue;
            }
            var capability = connections.Capability(requirement.Capability, requirement.Version);
            if (capability is null || !Connections.ConnectionService.Offers(type, connection, requirement.Key))
            {
                issues.Add(ValidationIssue.Error("connection_wrong_capability", $"“{connection.Name}” can't be used here. Choose a connection that provides {capability?.Name ?? requirement.Capability}.", stepId, path));
                continue;
            }
            var offered = Connections.ConnectionService.FeaturesOf(connection).GetValueOrDefault(requirement.Key) ?? [];
            if (features.FirstOrDefault(f => !offered.Contains(f)) is { } missing)
            {
                var feature = capability.Features.FirstOrDefault(f => f.Id == missing)?.Name ?? missing;
                issues.Add(ValidationIssue.Error("connection_missing_feature", $"“{connection.Name}” doesn't offer “{feature}”, which this step needs.", stepId, path));
            }
        }
    }

    private async Task CheckResourcesAsync(List<(WorkflowType Type, Guid Id, string? StepId, string Path)> resources, Guid ownerId, List<ValidationIssue> issues, CancellationToken ct)
    {
        var folderIds = resources.Where(r => r.Type == WorkflowType.Folder).Select(r => r.Id).Distinct().ToList();
        var tagIds = resources.Where(r => r.Type == WorkflowType.Tag).Select(r => r.Id).Distinct().ToList();
        var fileIds = resources.Where(r => r.Type == WorkflowType.File).Select(r => r.Id).Distinct().ToList();
        var folders = await db.Folders.Where(f => folderIds.Contains(f.Id) && f.OwnerId == ownerId && f.State == FolderState.Active).Select(f => f.Id).ToListAsync(ct);
        var tags = await db.Tags.Where(t => tagIds.Contains(t.Id) && t.OwnerId == ownerId).Select(t => t.Id).ToListAsync(ct);
        var files = await db.Files.Where(f => fileIds.Contains(f.Id) && f.OwnerId == ownerId && f.State == FileState.Active).Select(f => f.Id).ToListAsync(ct);
        var fieldIds = resources.Where(r => r.Type == WorkflowType.Field).Select(r => r.Id).Distinct().ToList();
        var fields = await db.Set<FileData.FieldDefinition>().Where(f => fieldIds.Contains(f.Id) && f.OwnerId == ownerId).Select(f => f.Id).ToListAsync(ct);
        foreach (var r in resources)
        {
            var exists = r.Type switch
            {
                WorkflowType.Folder => folders.Contains(r.Id),
                WorkflowType.Tag => tags.Contains(r.Id),
                WorkflowType.Field => fields.Contains(r.Id),
                _ => files.Contains(r.Id),
            };
            if (!exists)
            {
                issues.Add(ValidationIssue.Error("resource_unavailable", $"That {r.Type.ToString().ToLowerInvariant()} no longer exists.", r.StepId, r.Path));
            }
        }
    }
}
