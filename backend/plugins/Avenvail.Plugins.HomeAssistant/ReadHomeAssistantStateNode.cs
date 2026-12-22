using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Plugins.HomeAssistant;

public sealed class ReadHomeAssistantStateNode : NodeDescriptor<ReadHomeAssistantStateNode.Settings>
{
    public sealed record Settings(
        [property: Setting("Connection", Placeholder = HomeAssistantSteps.ConnectionPlaceholder), Required, Connection(HomeAssistantApi.CapabilityId, HomeAssistantApi.CapabilityVersion)] ConnectionRef Connection,
        [property: Setting("Entity", Help = "The entity id, such as person.alex, zone.home or input_boolean.vacation_mode, or a value from the trigger.", Placeholder = "zone.home"), ConnectionOptions(HomeAssistantLists.Entities), Required, Bindable, Summary, MaxLength(255)] string Entity);

    public override string Id => "avenvail.homeassistant.state";
    public override int Version => 1;
    public override NodeKind Kind => NodeKind.Transform;
    public override NodeCategory Category => NodeCategory.SmartHome;
    public override ResourceClass ResourceClass => ResourceClass.External;
    public override TimeSpan Timeout => TimeSpan.FromMinutes(1);
    public override string Name => "Read Home Assistant state";
    public override string Description => "Reads an entity's current state from Home Assistant, such as whether anyone is home, for a Condition to check.";
    public override string Icon => "i-lucide-house";
    public override IReadOnlyList<string> Aliases => ["Home Assistant state", "Get Home Assistant entity", "Is anyone home"];
    public override IReadOnlyList<string> Keywords => [.. HomeAssistantSteps.Keywords, "state", "entity", "sensor", "presence", "home", "away", "zone", "attribute"];
    public override IReadOnlyDictionary<string, IReadOnlyList<string>> SuggestedNext => AfterNext("avenvail.core.condition", "avenvail.core.switch");

    public override IReadOnlyList<NodeOutput> Outputs =>
    [
        new("state", WorkflowType.String, Label: "State", Description: "The entity's state as Home Assistant shows it in Developer tools, such as on, home, 21.5 or unavailable.", Example: "home"),
        new("number", WorkflowType.Number, Label: "State as a number", Description: "The state as a number, for a sensor such as a temperature. Missing when the state isn't a number.", MayBeEmpty: true, Example: "21.5"),
        new("name", WorkflowType.String, Label: "Name", Description: "The entity's name in Home Assistant.", Example: "Home"),
        new("entity", WorkflowType.String, Label: "Entity", Description: "The entity id that was read.", Example: "zone.home"),
        new("attributes", WorkflowType.Object, Label: "Attributes", Description: "The entity's attributes, such as persons on zone.home or unit_of_measurement on a sensor. Past 48 KiB, the largest are left out."),
        new("lastChanged", WorkflowType.DateTime, Label: "Last changed", Description: "When the state last changed.", MayBeEmpty: true),
    ];

    public override IReadOnlyList<SettingProblem> Check(JsonObject settings) =>
        HomeAssistantSteps.Text(settings, "entity") is { Length: > 0 } id && !HomeAssistantIds.IsEntity(id)
            ? [new SettingProblem("/entity", "setting_pattern_invalid", "Use an entity id, such as zone.home.")]
            : [];
}

public sealed class ReadHomeAssistantStateExecutor : INodeExecutor<ReadHomeAssistantStateNode.Settings>
{
    public async Task<NodeResult> ExecuteAsync(NodeContext<ReadHomeAssistantStateNode.Settings> step, CancellationToken ct)
    {
        var id = HomeAssistantSteps.Clean(step.Settings.Entity) ?? throw new NodeException("settings_invalid", "Choose the entity, such as zone.home.");
        if (!HomeAssistantIds.IsEntity(id))
        {
            throw new NodeException("input_invalid", $"“{Outbound.Sanitize(id)}” isn't an entity id. Entity ids look like zone.home.");
        }
        var client = await step.Connections.GetAsync<IHomeAssistantClient>(step.Settings.Connection, ct);
        var entity = await client.GetEntityAsync(id, ct)
            ?? throw new NodeException("homeassistant_not_found", $"Home Assistant has no entity {id}.");
        var outputs = new JsonObject
        {
            ["state"] = entity.State,
            ["name"] = entity.Name,
            ["entity"] = entity.Id,
            ["attributes"] = Fit(entity.Attributes ?? []),
        };
        if (double.TryParse(entity.State, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number))
        {
            outputs["number"] = number;
        }
        if (entity.LastChanged is { } changed)
        {
            outputs["lastChanged"] = changed.UtcDateTime;
        }
        return NodeResult.Next(outputs);
    }

    /// <summary>Most bytes of attributes kept, so a large entity still fits a step's 64 KiB of outputs.</summary>
    public const int MaxAttributeBytes = 48 * 1024;

    /// <summary>Drops the largest attributes until the rest fit <see cref="MaxAttributeBytes"/>.</summary>
    private static JsonObject Fit(JsonObject attributes)
    {
        var sizes = attributes.ToDictionary(a => a.Key, a => Encoding.UTF8.GetByteCount(a.Key) + Encoding.UTF8.GetByteCount(a.Value?.ToJsonString() ?? "null") + 4);
        var total = sizes.Values.Sum() + 2;
        foreach (var (key, size) in sizes.OrderByDescending(s => s.Value))
        {
            if (total <= MaxAttributeBytes)
            {
                break;
            }
            attributes.Remove(key);
            total -= size;
        }
        return attributes;
    }
}
