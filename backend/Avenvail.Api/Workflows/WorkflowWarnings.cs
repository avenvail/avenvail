using System.Text.Json.Nodes;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Api.Workflows;

/// <summary>Warnings about workflows that are valid but probably don't do what was meant. None of them blocks publishing.</summary>
public static class WorkflowWarnings
{
    public const string LoadContentType = "avenvail.core.load-content";

    /// <summary>Adds the warnings for a definition without cycles.</summary>
    public static void Check(WorkflowDefinition definition, WorkflowGraph graph, IReadOnlyDictionary<string, NodeRegistration> nodes, NodeRegistry registry, List<ValidationIssue> issues)
    {
        var steps = definition.Steps.Where(s => graph.Reachable.Contains(s.Id) && nodes.ContainsKey(s.Id)).ToList();
        var superseded = CheckSupersededContent(steps, graph, nodes, registry, issues);
        CheckUnchangedCopies(steps, nodes, superseded, issues);
        CheckUnusedResults(steps, graph, nodes, ReferencedSteps(definition), [.. superseded.Values], issues);
    }

    /// <summary>
    /// Warns when a step reads content that a content step before it also read and changed. Returns the steps warned
    /// about, each with the content step whose result it skips.
    /// </summary>
    private static Dictionary<string, string> CheckSupersededContent(List<StepDefinition> steps, WorkflowGraph graph, IReadOnlyDictionary<string, NodeRegistration> nodes, NodeRegistry registry, List<ValidationIssue> issues)
    {
        var reads = new List<(StepDefinition Step, SettingSpec Spec, string Reference)>();
        foreach (var step in steps)
        {
            foreach (var spec in registry.Settings(nodes[step.Id]).Where(s => s.Type == WorkflowType.Content))
            {
                if (step.Settings.TryGetPropertyValue(spec.Name, out var value) && SettingsCheck.IsBinding(value, out var reference, out _) && reference is not null)
                {
                    reads.Add((step, spec, reference));
                }
            }
        }
        var changers = reads.Where(r => nodes[r.Step.Id].Descriptor.Kind == NodeKind.Content).ToList();
        var found = new Dictionary<string, string>();
        foreach (var (step, spec, reference) in reads)
        {
            var before = changers.Where(c => c.Reference == reference && graph.IsAncestor(c.Step.Id, step.Id)).Select(c => c.Step.Id).Distinct().ToList();
            var last = before.FirstOrDefault(c => !before.Any(o => o != c && graph.IsAncestor(c, o)));
            if (last is null || !found.TryAdd(step.Id, last))
            {
                continue;
            }
            issues.Add(ValidationIssue.Warning("content_superseded", step.ParsedType?.Id == WorkflowValidator.SaveFileType
                ? $"This saves the content from before '{last}' changed it. To save the changed version, set Content to '{last}' › Content."
                : $"This uses the content from before '{last}' changed it. To use the changed version, set {spec.Label ?? spec.Name} to '{last}' › Content.", step.Id, $"/{spec.Name}"));
        }
        return found;
    }

    /// <summary>Warns when Save file saves the run's file, or a loaded file, as it is: the library gets a second copy.</summary>
    private static void CheckUnchangedCopies(List<StepDefinition> steps, IReadOnlyDictionary<string, NodeRegistration> nodes, Dictionary<string, string> superseded, List<ValidationIssue> issues)
    {
        var loads = steps.Where(s => s.ParsedType?.Id == LoadContentType).Select(s => $"steps.{s.Id}.content").ToHashSet();
        foreach (var save in steps.Where(s => s.ParsedType?.Id == WorkflowValidator.SaveFileType && !superseded.ContainsKey(s.Id)))
        {
            if (save.Settings["primary"] is JsonValue p && p.TryGetValue<bool>(out var primary) && primary)
            {
                continue;
            }
            if (save.Settings.TryGetPropertyValue("content", out var value) && SettingsCheck.IsBinding(value, out var reference, out _) &&
                (reference == "trigger.content" || (reference is not null && loads.Contains(reference))))
            {
                issues.Add(ValidationIssue.Warning("save_unchanged_copy", "This saves an unchanged copy of the file, so your library gets a duplicate. To save a changed version, set Content to the step that changed it.", save.Id, "/content"));
            }
        }
    }

    /// <summary>Warns about steps that change nothing themselves and whose results no later step uses.</summary>
    private static void CheckUnusedResults(List<StepDefinition> steps, WorkflowGraph graph, IReadOnlyDictionary<string, NodeRegistration> nodes, HashSet<string> referenced, HashSet<string> warned, List<ValidationIssue> issues)
    {
        foreach (var step in steps)
        {
            var descriptor = nodes[step.Id].Descriptor;
            if (referenced.Contains(step.Id) || warned.Contains(step.Id) || descriptor.HasEffect(step.Settings))
            {
                continue;
            }
            var ports = descriptor.PortsFor(step.Settings);
            var deadEnd = graph.Outgoing(step.Id).Count == 0;
            var issue = descriptor.Kind switch
            {
                NodeKind.Content when deadEnd || ports is [NodeDescriptor.NextPort] => ValidationIssue.Warning("content_unused",
                    "Nothing after this step uses its content, so the result is thrown away when the run ends. Add a Save file step that reads this step's Content.", step.Id),
                NodeKind.Transform when deadEnd || ports is [NodeDescriptor.NextPort] => ValidationIssue.Warning("result_unused",
                    "Nothing after this step uses its values, so running it changes nothing. Use one of them in a later step, or remove this step.", step.Id),
                NodeKind.Condition when deadEnd => ValidationIssue.Warning("branches_empty",
                    "No step follows any of this step's branches, so its check changes nothing. Connect a step to a branch.", step.Id),
                NodeKind.Control when deadEnd && ports.Count > 0 => ValidationIssue.Warning("wait_at_end",
                    "Nothing runs after this step, so it only keeps the run open longer.", step.Id),
                _ => null,
            };
            if (issue is not null)
            {
                issues.Add(issue);
            }
        }
    }

    /// <summary>The steps whose values any setting reads, through a reference or a template.</summary>
    private static HashSet<string> ReferencedSteps(WorkflowDefinition definition)
    {
        var found = new HashSet<string>();
        void Add(string reference)
        {
            var segments = reference.Split('.');
            if (segments is ["steps", var id, ..])
            {
                found.Add(id);
            }
        }
        void Walk(JsonNode? node)
        {
            if (SettingsCheck.IsBinding(node, out var reference, out var template))
            {
                if (reference is not null)
                {
                    Add(reference);
                }
                foreach (var placeholder in template is null ? [] : Templates.Parse(template, out _) ?? [])
                {
                    Add(placeholder.Path);
                }
                return;
            }
            switch (node)
            {
                case JsonObject o:
                    foreach (var (_, child) in o)
                    {
                        Walk(child);
                    }
                    break;
                case JsonArray a:
                    foreach (var child in a)
                    {
                        Walk(child);
                    }
                    break;
            }
        }
        foreach (var step in definition.Steps)
        {
            Walk(step.Settings);
        }
        return found;
    }
}
