using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Plugins.HomeAssistant;

public enum HomeAssistantCall
{
    Action,
    Event,
}

public sealed class CallHomeAssistantNode : NodeDescriptor<CallHomeAssistantNode.Settings>
{
    public const string DefaultEvent = "avenvail_event";
    public const int MaxEntities = 50;

    public sealed record Settings(
        [property: Setting("Connection", Placeholder = "Choose a Home Assistant connection"), Required, Connection(HomeAssistantApi.CapabilityId, HomeAssistantApi.CapabilityVersion), Group("homeassistant")] ConnectionRef Connection,
        [property: Setting("Call"), Group("call"),
            Choice(HomeAssistantCall.Action, "Run an action", Help = "Such as turning on a light or playing a message on a speaker."),
            Choice(HomeAssistantCall.Event, "Fire an event", Help = "Your Home Assistant automations can start when it arrives.")] HomeAssistantCall Call = HomeAssistantCall.Action,
        [property: Setting("Action", Help = "The action's id, as Developer tools › Actions in Home Assistant shows it.", Placeholder = "light.turn_on"), ConnectionOptions(HomeAssistantLists.Actions), Summary, MaxLength(200), VisibleWhen("call", HomeAssistantCall.Action), Group("call")] string? Action = null,
        [property: Setting("Entities", Help = "Entity ids the action targets, such as light.kitchen. Sent as entity_id.", Placeholder = "None"), ConnectionOptions(HomeAssistantLists.Entities, FilterBy = "action"), Bindable, MaxLength(MaxEntities), VisibleWhen("call", HomeAssistantCall.Action), Group("call")] IReadOnlyList<string>? Entities = null,
        [property: Setting("Event type", Help = "Start an automation with an Event trigger of this type.", Placeholder = DefaultEvent), Summary, MaxLength(HomeAssistantIds.MaxEventLength), VisibleWhen("call", HomeAssistantCall.Event), Group("call")] string? Event = null,
        [property: Setting("Data", Help = "A JSON object sent with the action or event. Use values from the trigger and earlier steps."), Bindable, TextFormat(TextFormatAttribute.Json), Group("call")] JsonElement Data = default,
        [property: Setting("Return the action's response", Help = "For actions that answer, such as weather.get_forecasts. Home Assistant refuses this for actions that don't."), VisibleWhen("call", HomeAssistantCall.Action), Group("response")] bool ReturnResponse = false);

    public override string Id => "avenvail.homeassistant.call";
    public override int Version => 1;
    public override NodeKind Kind => NodeKind.Action;
    public override NodeCategory Category => NodeCategory.ShareAndNotify;
    public override bool ExternalMutation => true;
    public override DataTransmitted DataTransmitted => DataTransmitted.Metadata;
    public override RetrySafety RetrySafety => RetrySafety.Unsafe;
    public override ResourceClass ResourceClass => ResourceClass.External;
    public override TimeSpan Timeout => TimeSpan.FromMinutes(1);
    public override string Name => "Call Home Assistant";
    public override string Description => "Runs a Home Assistant action, such as turning on a light, or fires an event your automations can start on.";
    public override string Icon => "i-lucide-house";
    public override IReadOnlyList<string> Aliases => ["Home Assistant action", "Fire Home Assistant event", "Call service"];
    public override IReadOnlyList<string> Keywords => ["home assistant", "hass", "smart home", "home automation", "service", "action", "event", "light", "speaker", "announce"];

    public override IReadOnlyList<SettingGroup> Groups =>
    [
        new("homeassistant", "Home Assistant", Collapsible: false),
        new("call", "What should Home Assistant do?", Collapsible: false),
        new("response", "Response", EmptySummary: "Not returned"),
    ];

    public override IReadOnlyList<NodeOutput> Outputs =>
    [
        new("changed", WorkflowType.StringList, Label: "Changed entities", Description: "Entities whose state the action changed, such as light.kitchen."),
        new("response", WorkflowType.Any, Label: "Response", Description: "The action's response, when you asked for it.", MayBeEmpty: true),
        new("eventType", WorkflowType.String, Label: "Event type", Description: "The event that was fired.", Example: DefaultEvent),
    ];

    public override IReadOnlyList<NodeOutput> OutputsFor(JsonObject settings) =>
        IsEvent(settings) ? [.. Outputs.Where(o => o.Name == "eventType")] : [.. Outputs.Where(o => o.Name != "eventType")];

    public const string ActionHelp = "Action ids look like light.turn_on.";
    public const string EventHelp = "Event types use letters, digits, _, - and dots, start with a letter, digit or _, and are at most 64 characters.";

    public override IReadOnlyList<SettingProblem> Check(JsonObject settings)
    {
        if (IsEvent(settings))
        {
            return Text(settings, "event") is { Length: > 0 } eventType && !HomeAssistantIds.IsEvent(eventType)
                ? [new SettingProblem("/event", "setting_pattern_invalid", EventHelp)]
                : [];
        }
        return Text(settings, "action") switch
        {
            null or "" => [new SettingProblem("/action", "required", "Choose the action to run, such as light.turn_on.")],
            var action when !HomeAssistantIds.IsAction(action) => [new SettingProblem("/action", "setting_pattern_invalid", ActionHelp)],
            _ => [],
        };
    }

    private static string? Text(JsonObject settings, string name) =>
        settings[name] is JsonValue v && v.TryGetValue<string>(out var text) ? text.Trim() : null;

    private static bool IsEvent(JsonObject settings) =>
        settings["call"] is JsonValue v && v.TryGetValue<string>(out var call) && string.Equals(call, "event", StringComparison.OrdinalIgnoreCase);
}

public sealed class CallHomeAssistantExecutor : INodeExecutor<CallHomeAssistantNode.Settings>
{
    public async Task<NodeResult> ExecuteAsync(NodeContext<CallHomeAssistantNode.Settings> step, CancellationToken ct)
    {
        var s = step.Settings;
        var data = Data(s.Data);
        var client = await step.Connections.GetAsync<IHomeAssistantClient>(s.Connection, ct);
        if (s.Call == HomeAssistantCall.Event)
        {
            var eventType = string.IsNullOrWhiteSpace(s.Event) ? CallHomeAssistantNode.DefaultEvent : s.Event.Trim();
            if (!HomeAssistantIds.IsEvent(eventType))
            {
                throw new NodeException("settings_invalid", CallHomeAssistantNode.EventHelp);
            }
            await step.BeginExternalAsync(ct);
            await client.FireEventAsync(eventType, data, ct);
            return NodeResult.Next(new { eventType });
        }

        var action = s.Action?.Trim() ?? "";
        if (!HomeAssistantIds.IsAction(action))
        {
            throw new NodeException("settings_invalid", action.Length == 0 ? "Choose the action to run, such as light.turn_on." : CallHomeAssistantNode.ActionHelp);
        }
        var entities = (s.Entities ?? []).Select(e => e.Trim()).Where(e => e.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        if (entities.FirstOrDefault(e => !HomeAssistantIds.IsEntity(e)) is { } invalid)
        {
            throw new NodeException("input_invalid", $"“{Outbound.Sanitize(invalid)}” isn't an entity id. Entity ids look like light.kitchen.");
        }
        if (entities.Count > 0)
        {
            if (data.ContainsKey("entity_id"))
            {
                throw new NodeException("settings_invalid", "Set the entities either in Entities or as entity_id in the data, not both.");
            }
            data["entity_id"] = new JsonArray([.. entities.Select(e => JsonValue.Create(e))]);
        }
        var dot = action.IndexOf('.');
        await step.BeginExternalAsync(ct);
        var result = await client.CallActionAsync(action[..dot], action[(dot + 1)..], data, s.ReturnResponse, ct);
        return NodeResult.Next(new JsonObject
        {
            ["changed"] = new JsonArray([.. result.Changed.Select(c => JsonValue.Create(c))]),
            ["response"] = result.Response,
        });
    }

    /// <summary>The data as a JSON object. Text that is a JSON object, such as a rendered template, is read as that object.</summary>
    internal static JsonObject Data(JsonElement value)
    {
        if (value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            return [];
        }
        if (value.ValueKind == JsonValueKind.String)
        {
            var text = value.GetString()!.Trim();
            if (text.Length == 0)
            {
                return [];
            }
            try
            {
                return JsonNode.Parse(text) as JsonObject ?? throw NotAnObject();
            }
            catch (JsonException)
            {
                throw NotAnObject();
            }
        }
        return JsonNode.Parse(value.GetRawText()) as JsonObject ?? throw NotAnObject();
    }

    private static NodeException NotAnObject() =>
        new("input_invalid", "The data must be a JSON object, such as { \"brightness_pct\": 50 }.");
}
