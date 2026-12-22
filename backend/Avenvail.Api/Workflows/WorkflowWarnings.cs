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
        CheckUnchangedCopies(definition, steps, graph, superseded, issues);
        CheckUnusedResults(steps, graph, nodes, ReferencedSteps(steps, graph), [.. superseded.Values], issues);
    }

    /// <summary>
    /// Warns when a step reads content that content steps before it changed, directly or through a chain of them, and the
    /// last change is always there for it to read instead. A content step that makes something new from its input, such as
    /// a frame or the sound of a video (see <see cref="Changes"/>), doesn't count. Returns the steps warned about, each with
    /// the content step whose result it skips.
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
        var byId = steps.ToDictionary(s => s.Id);
        var found = new Dictionary<string, string>();
        foreach (var (step, spec, reference) in reads)
        {
            var guaranteed = changers.Where(c => graph.IsAncestor(c.Step.Id, step.Id) && !WorkflowValidator.MayNotHaveRun(graph, c.Step, step.Id, readsOutput: true)
                && Changes(c.Step, c.Spec, c.Reference, nodes, byId)).ToList();
            var derived = new HashSet<string> { reference };
            var reached = new List<StepDefinition>();
            for (var grew = true; grew;)
            {
                grew = false;
                foreach (var c in guaranteed.Where(c => derived.Contains(c.Reference) && !reached.Contains(c.Step)))
                {
                    reached.Add(c.Step);
                    derived.Add($"steps.{c.Step.Id}.content");
                    grew = true;
                }
            }
            var before = reached.Where(c => WorkflowValidator.Accepts(spec, ContentFormat(nodes[c.Id], c))).Select(c => c.Id).ToList();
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

    /// <summary>
    /// Warns when Save file saves content as it was read: a loaded library file, which is already in the library, or
    /// the upload when another save in the same run stores it unchanged too.
    /// </summary>
    private static void CheckUnchangedCopies(WorkflowDefinition definition, List<StepDefinition> steps, WorkflowGraph graph, Dictionary<string, string> superseded, List<ValidationIssue> issues)
    {
        var loads = steps.Where(s => s.ParsedType?.Id == LoadContentType).Select(s => $"steps.{s.Id}.content").ToHashSet();
        var saves = steps.Where(s => s.ParsedType?.Id == WorkflowValidator.SaveFileType)
            .Select(s => (Step: s, Reference: s.Settings.TryGetPropertyValue("content", out var value) && SettingsCheck.IsBinding(value, out var reference, out _) ? reference : null))
            .Where(s => s.Reference is not null)
            .ToList();
        foreach (var (save, reference) in saves.Where(s => !superseded.ContainsKey(s.Step.Id)))
        {
            if (save.Settings["primary"] is JsonValue p && p.TryGetValue<bool>(out var primary) && primary)
            {
                continue;
            }
            if (loads.Contains(reference!) && WorkflowValidator.ReplacesOriginal(save))
            {
                issues.Add(ValidationIssue.Warning("save_unchanged_copy", "This replaces the original file with content that hasn't been changed. To save a changed version, set Content to the step that changed it.", save.Id, "/content"));
            }
            else if (loads.Contains(reference!))
            {
                issues.Add(ValidationIssue.Warning("save_unchanged_copy", "This saves a file that's already in your library without changing it, so your library gets a duplicate. To save a changed version, set Content to the step that changed it.", save.Id, "/content"));
            }
            else if (reference == "trigger.content" && saves.FirstOrDefault(o => o.Step != save && o.Reference == reference && BothMaySucceed(definition, save.Id, o.Step.Id)).Step is { } other)
            {
                issues.Add(ValidationIssue.Warning("save_unchanged_copy", $"'{other.Id}' also saves the upload unchanged in the same run, so your library gets a duplicate. To save a changed version, set Content to the step that changed it.", save.Id, "/content"));
            }
        }
    }

    private static string? ContentFormat(NodeRegistration node, StepDefinition step) =>
        node.Descriptor.OutputsFor(step.Settings).FirstOrDefault(o => o.Type == WorkflowType.Content)?.Format;

    /// <summary>
    /// Whether a content step's result is its input changed, not something new made from it: its result has no declared
    /// kind, or the same kind as what it reads. When what it reads has no declared kind, such as the upload, the result
    /// must be the only kind the setting takes, so Extract audio, which takes video or audio, makes something new from
    /// the upload, while Compress image changes it.
    /// </summary>
    private static bool Changes(StepDefinition step, SettingSpec spec, string reference, IReadOnlyDictionary<string, NodeRegistration> nodes,
        IReadOnlyDictionary<string, StepDefinition> byId)
    {
        if (ContentFormat(nodes[step.Id], step) is not { } output)
        {
            return true;
        }
        var input = reference.Split('.') is ["steps", var from, "content"] && byId.TryGetValue(from, out var source) && nodes.TryGetValue(from, out var node)
            ? ContentFormat(node, source)
            : null;
        return input is not null ? input == output : spec.Accepts is not { } accepts || accepts.All(a => a == output);
    }

    /// <summary>
    /// Whether both steps can succeed in one run. When both succeed, neither takes its error path, so the check leaves
    /// out their error edges: a backup reached only through the other's error path can't run then, and steps on
    /// different branches of one condition can't both run.
    /// </summary>
    private static bool BothMaySucceed(WorkflowDefinition definition, string a, string b)
    {
        var graph = new WorkflowGraph(new WorkflowDefinition
        {
            Version = definition.Version,
            Kind = definition.Kind,
            Trigger = definition.Trigger,
            Steps = definition.Steps,
            Edges = [.. definition.Edges.Where(e => !(e.Port == NodeDescriptor.ErrorPort && (e.From == a || e.From == b)))],
            Options = definition.Options,
        });
        return graph.Reachable.Contains(a) && graph.Reachable.Contains(b) && !WorkflowValidator.Exclusive(graph, a, b);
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
            var outgoing = graph.Outgoing(step.Id);
            var deadEnd = outgoing.Count == 0;
            var routingIrrelevant = deadEnd || (descriptor.PortsFor(step.Settings) is [NodeDescriptor.NextPort] && !outgoing.Any(e => e.Port == NodeDescriptor.ErrorPort));
            var issue = descriptor.Kind switch
            {
                NodeKind.Content when routingIrrelevant && step.ParsedType?.Id == LoadContentType => ValidationIssue.Warning("content_unused",
                    "Nothing after this step uses the content it loads. Pass its Content to a step that changes or sends it, or remove this step.", step.Id),
                NodeKind.Content when routingIrrelevant => ValidationIssue.Warning("content_unused",
                    "Nothing after this step uses its content, so the result is thrown away when the run ends. Add a Save file step that reads this step's Content.", step.Id),
                NodeKind.Transform when routingIrrelevant => ValidationIssue.Warning("result_unused",
                    "Nothing after this step uses its values, so running it changes nothing. Use one of them in a later step, or remove this step.", step.Id),
                NodeKind.Condition when deadEnd => ValidationIssue.Warning("branches_empty",
                    "No step follows any of this step's branches, so its check changes nothing. Connect a step to a branch.", step.Id),
                NodeKind.Control when deadEnd && descriptor.PortsFor(step.Settings).Count > 0 => ValidationIssue.Warning("wait_at_end",
                    "Nothing runs after this step, so it only keeps the run open longer.", step.Id),
                _ => null,
            };
            if (issue is not null)
            {
                issues.Add(issue);
            }
        }
    }

    /// <summary>The steps whose values a setting of a later step reads, through a reference or a template.</summary>
    private static HashSet<string> ReferencedSteps(List<StepDefinition> steps, WorkflowGraph graph)
    {
        var found = new HashSet<string>();
        var reader = "";
        void Add(string reference)
        {
            if (reference.Split('.') is ["steps", var id, ..] && graph.IsAncestor(id, reader))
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
        foreach (var step in steps)
        {
            reader = step.Id;
            Walk(step.Settings);
        }
        return found;
    }
}
