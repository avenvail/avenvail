using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Tessra.Api.Data;
using Tessra.Plugins.Workflows;

namespace Tessra.Api.Workflows;

/// <summary>A step's outputs and ports for its current settings, so editors can offer them.</summary>
public sealed record StepShape(string StepId, IReadOnlyList<string> Ports, IReadOnlyList<NodeOutput> Outputs);

public sealed record ValidationResult(WorkflowDefinition? Definition, IReadOnlyList<ValidationIssue> Issues, IReadOnlyList<StepShape>? Shapes = null)
{
    public bool IsValid => Definition is not null && Issues.All(i => i.Severity != "error");
}

/// <summary>Checks a definition against the registered nodes, the graph rules and the owner's resources.</summary>
public sealed class WorkflowValidator(NodeRegistry registry, TessraDbContext db)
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

        var resources = new List<(WorkflowType Type, Guid Id, string? StepId, string Path)>();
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
        }
        await CheckResourcesAsync(resources, ownerId, issues, ct);
        return new ValidationResult(definition, issues, shapes);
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
            CheckReference(definition, graph, nodes, step, spec with { Type = WorkflowType.Any }, path, p.Path, lenient, issues);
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
                var conditional = !graph.Dominates(source, step.Id) || sourceStep.OnError switch
                {
                    "continue" => segments.Length > 2,
                    "route" when segments.Length > 2 && segments[2] == "error" => graph.DescendantsVia(source, e => e.Port != NodeDescriptor.ErrorPort).Contains(step.Id),
                    "route" => graph.DescendantsVia(source, e => e.Port == NodeDescriptor.ErrorPort).Contains(step.Id),
                    _ => false,
                };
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
        if (exact && output is not null && spec.Type != WorkflowType.Any && output.Type != WorkflowType.Any && spec.Type != output.Type)
        {
            issues.Add(ValidationIssue.Error("reference_type_mismatch", $"'{reference}' is a {output.Type.ToString().ToLowerInvariant()}, but this setting needs a {spec.Type.ToString().ToLowerInvariant()}.", step.Id, path));
        }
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
                case WorkflowType.File or WorkflowType.Folder or WorkflowType.Tag:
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

    private async Task CheckResourcesAsync(List<(WorkflowType Type, Guid Id, string? StepId, string Path)> resources, Guid ownerId, List<ValidationIssue> issues, CancellationToken ct)
    {
        var folderIds = resources.Where(r => r.Type == WorkflowType.Folder).Select(r => r.Id).Distinct().ToList();
        var tagIds = resources.Where(r => r.Type == WorkflowType.Tag).Select(r => r.Id).Distinct().ToList();
        var fileIds = resources.Where(r => r.Type == WorkflowType.File).Select(r => r.Id).Distinct().ToList();
        var folders = await db.Folders.Where(f => folderIds.Contains(f.Id) && f.OwnerId == ownerId && f.State == FolderState.Active).Select(f => f.Id).ToListAsync(ct);
        var tags = await db.Tags.Where(t => tagIds.Contains(t.Id) && t.OwnerId == ownerId).Select(t => t.Id).ToListAsync(ct);
        var files = await db.Files.Where(f => fileIds.Contains(f.Id) && f.OwnerId == ownerId && f.State == FileState.Active).Select(f => f.Id).ToListAsync(ct);
        foreach (var r in resources)
        {
            var exists = r.Type switch
            {
                WorkflowType.Folder => folders.Contains(r.Id),
                WorkflowType.Tag => tags.Contains(r.Id),
                _ => files.Contains(r.Id),
            };
            if (!exists)
            {
                issues.Add(ValidationIssue.Error("resource_unavailable", $"That {r.Type.ToString().ToLowerInvariant()} no longer exists.", r.StepId, r.Path));
            }
        }
    }
}
