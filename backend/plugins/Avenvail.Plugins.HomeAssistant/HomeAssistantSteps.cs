using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Plugins.HomeAssistant;

internal static class HomeAssistantSteps
{
    public const string ConnectionPlaceholder = "Choose a Home Assistant connection";

    public static readonly IReadOnlyList<string> Keywords = ["home assistant", "hass", "smart home", "home automation"];

    public static SettingGroup ConnectionGroup => new("homeassistant", "Home Assistant", Collapsible: false);

    public static string? Text(JsonObject settings, string name) =>
        settings[name] is JsonValue v && v.TryGetValue<string>(out var text) ? text.Trim() : null;

    public static string? Clean(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    /// <summary>The entity id, checked to be in <paramref name="domain"/> (or one of <paramref name="domains"/>).</summary>
    public static string Entity(string? value, string what, string example, params string[] domains)
    {
        var id = Clean(value) ?? throw new NodeException("settings_invalid", $"Choose the {what}, such as {example}.");
        if (!HomeAssistantIds.IsEntity(id) || !domains.Contains(id[..id.IndexOf('.')], StringComparer.Ordinal))
        {
            throw new NodeException("input_invalid", $"“{Outbound.Sanitize(id)}” isn't a {what}. Use an id such as {example}.");
        }
        return id;
    }

    public static IReadOnlyList<SettingProblem> CheckEntity(JsonObject settings, string name, string what, string example, params string[] domains) =>
        Text(settings, name) is { Length: > 0 } id
            && (!HomeAssistantIds.IsEntity(id) || !domains.Contains(id[..id.IndexOf('.')], StringComparer.Ordinal))
            ? [new SettingProblem($"/{name}", "setting_pattern_invalid", $"Use a {what} id, such as {example}.")]
            : [];

    public static async Task<HomeAssistantActionResult> RunAsync<T>(NodeContext<T> step, ConnectionRef connection, string action, JsonObject data, CancellationToken ct)
        where T : class
    {
        var client = await step.Connections.GetAsync<IHomeAssistantClient>(connection, ct);
        var dot = action.IndexOf('.');
        await step.BeginExternalAsync(ct);
        return await client.CallActionAsync(action[..dot], action[(dot + 1)..], data, false, ct);
    }
}

/// <summary>A date, or a date and time, as Home Assistant's calendar and to-do actions take them.</summary>
internal readonly record struct HomeAssistantWhen(bool AllDay, DateTime Value, TimeSpan? Offset)
{
    private static readonly string[] DateTimeFormats = ["yyyy-MM-dd'T'HH:mm", "yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd HH:mm", "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF"];

    private static readonly string[] OffsetFormats = ["yyyy-MM-dd'T'HH:mmzzz", "yyyy-MM-dd'T'HH:mm:sszzz", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz"];

    private static readonly string[] UtcFormats = ["yyyy-MM-dd'T'HH:mm'Z'", "yyyy-MM-dd'T'HH:mm:ss'Z'", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'"];

    public static HomeAssistantWhen Parse(string? text, string what)
    {
        var value = HomeAssistantSteps.Clean(text) ?? throw new NodeException("input_invalid", $"{what} is empty.");
        if (DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            return new(true, date.ToDateTime(TimeOnly.MinValue), null);
        }
        if (DateTime.TryParseExact(value, DateTimeFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
        {
            return new(false, local, null);
        }
        if (DateTimeOffset.TryParseExact(value, OffsetFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var zoned)
            || DateTimeOffset.TryParseExact(value, UtcFormats, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out zoned))
        {
            return new(false, zoned.DateTime, zoned.Offset);
        }
        throw new NodeException("input_invalid", $"{what} “{Outbound.Sanitize(value)}” isn't a date like 2027-01-15 or a date and time like 2027-01-15T09:00.");
    }

    public HomeAssistantWhen Add(TimeSpan by) => this with { Value = Value + by };

    /// <summary>Whether this is after <paramref name="other"/>, comparing instants when both have an offset.</summary>
    public bool IsAfter(HomeAssistantWhen other) => Offset is { } mine && other.Offset is { } theirs
        ? new DateTimeOffset(Value, mine) > new DateTimeOffset(other.Value, theirs)
        : Value > other.Value;

    public override string ToString() => AllDay
        ? Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
        : Offset is { } offset
            ? new DateTimeOffset(Value, offset).ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture)
            : Value.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
}

public sealed class SendToHomeAssistantAppNode : NodeDescriptor<SendToHomeAssistantAppNode.Settings>
{
    public sealed record Settings(
        [property: Setting("Connection", Placeholder = HomeAssistantSteps.ConnectionPlaceholder), Required, Connection(HomeAssistantApi.CapabilityId, HomeAssistantApi.CapabilityVersion), Group("homeassistant")] ConnectionRef Connection,
        [property: Setting("Phone", Help = "The phone's notify action. The Home Assistant app adds one for each phone, such as notify.mobile_app_pixel_9.", Placeholder = "notify.mobile_app_pixel_9"), Required, ConnectionOptions(HomeAssistantLists.Phones), Summary, MaxLength(200), Group("message")] string Phone,
        [property: Setting("Message"), Multiline, Required, Bindable, MaxLength(4000), Group("message")] string Message,
        [property: Setting("Title", Placeholder = "None"), Bindable, MaxLength(500), Group("message")] string? Title = null,
        [property: Setting("Attach a file", Help = "Avenvail makes a share link for it, which the notification opens when tapped. A photo also shows in the notification. Your phone must be able to reach Avenvail."), Group("file")] bool AttachFile = false,
        [property: Setting("File"), Bindable, VisibleWhen("attachFile", true), Group("file")] FileRef? File = null,
        [property: Setting("Link expires after", Placeholder = "Never expires"), VisibleWhen("attachFile", true), Group("file")] TimeSpan? LinkExpiresIn = null);

    public override string Id => "avenvail.homeassistant.notify";
    public override int Version => 1;
    public override NodeKind Kind => NodeKind.Action;
    public override NodeCategory Category => NodeCategory.ShareAndNotify;
    public override bool ExternalMutation => true;
    public override bool InternalMutation => true;
    public override DataTransmitted DataTransmitted => DataTransmitted.Metadata;
    public override RetrySafety RetrySafety => RetrySafety.Unsafe;
    public override ResourceClass ResourceClass => ResourceClass.External;
    public override TimeSpan Timeout => TimeSpan.FromMinutes(1);
    public override string Name => "Send to the Home Assistant app";
    public override string Description => "Sends a notification to a phone with the Home Assistant app, with a photo or file when you attach one.";
    public override string Icon => "i-lucide-smartphone";
    public override IReadOnlyList<string> Aliases => ["Home Assistant notification", "Notify phone", "Companion app"];
    public override IReadOnlyList<string> Keywords => [.. HomeAssistantSteps.Keywords, "notification", "phone", "push", "mobile app", "companion"];

    public override IReadOnlyList<SettingGroup> Groups =>
    [
        HomeAssistantSteps.ConnectionGroup,
        new("message", "Notification", Collapsible: false),
        new("file", "File", EmptySummary: "Not attached"),
    ];

    public override IReadOnlyList<NodeOutput> Outputs =>
    [
        new("link", WorkflowType.String, Label: "Share link", Description: "The attached file's share link.", Sensitive: true, MayBeEmpty: true),
    ];

    public const string PhoneHelp = "Phones use their notify action, such as notify.mobile_app_pixel_9.";

    public override IReadOnlyList<SettingProblem> Check(JsonObject settings) =>
        HomeAssistantSteps.Text(settings, "phone") is { Length: > 0 } phone && !IsPhone(phone)
            ? [new SettingProblem("/phone", "setting_pattern_invalid", PhoneHelp)]
            : [];

    internal static bool IsPhone(string action) => HomeAssistantIds.IsAction(action) && action.StartsWith("notify.", StringComparison.Ordinal);
}

public sealed class SendToHomeAssistantAppExecutor : INodeExecutor<SendToHomeAssistantAppNode.Settings>
{
    public async Task<NodeResult> ExecuteAsync(NodeContext<SendToHomeAssistantAppNode.Settings> step, CancellationToken ct)
    {
        var s = step.Settings;
        var phone = s.Phone?.Trim() ?? "";
        if (!SendToHomeAssistantAppNode.IsPhone(phone))
        {
            throw new NodeException("settings_invalid", SendToHomeAssistantAppNode.PhoneHelp);
        }
        var message = HomeAssistantSteps.Clean(s.Message) ?? throw new NodeException("input_invalid", "The message is empty.");
        var data = new JsonObject { ["message"] = message };
        if (HomeAssistantSteps.Clean(s.Title) is { } title)
        {
            data["title"] = title;
        }
        string? link = null;
        if (s.AttachFile)
        {
            var file = s.File ?? step.Subject ?? throw new NodeException("target_missing", "This run has no file to attach. Choose a file, or turn off Attach a file.");
            var info = await step.Files.GetAsync(file, ct);
            link = (await step.Files.CreateShareAsync(file, s.LinkExpiresIn, ct)).Url;
            var extra = new JsonObject { ["url"] = link, ["clickAction"] = link };
            if (info.Category == "image")
            {
                extra["image"] = link + "/raw";
            }
            data["data"] = extra;
        }
        await HomeAssistantSteps.RunAsync(step, s.Connection, phone, data, ct);
        return NodeResult.Next(link is null ? new JsonObject() : new JsonObject { ["link"] = link });
    }
}

public sealed class AddHomeAssistantEventNode : NodeDescriptor<AddHomeAssistantEventNode.Settings>
{
    public sealed record Settings(
        [property: Setting("Connection", Placeholder = HomeAssistantSteps.ConnectionPlaceholder), Required, Connection(HomeAssistantApi.CapabilityId, HomeAssistantApi.CapabilityVersion), Group("homeassistant")] ConnectionRef Connection,
        [property: Setting("Calendar", Help = "A calendar that takes new events, such as a Local calendar.", Placeholder = "calendar.family", Span = SettingSpan.Half), Required, ConnectionOptions(HomeAssistantLists.Calendars), Bindable, Summary, MaxLength(255), Group("event")] string Calendar,
        [property: Setting("Title", Span = SettingSpan.Half), Required, Bindable, MaxLength(500), Group("event")] string Title,
        [property: Setting("Starts", Help = "A date such as 2027-01-15 for an all-day event, or a date and time such as 2027-01-15T09:00 in Home Assistant's time zone.", Span = SettingSpan.Half), Required, Bindable, Editor(EditorAttribute.DateOrTime), MaxLength(100), Group("event")] string Starts,
        [property: Setting("Ends", Help = "Empty means an hour later, or the end of the day for an all-day event.", Placeholder = "An hour after it starts", Span = SettingSpan.Half), Bindable, Editor(EditorAttribute.DateOrTime), MaxLength(100), Group("event")] string? Ends = null,
        [property: Setting("Description", Placeholder = "None"), Multiline, Bindable, MaxLength(4000), Group("event")] string? Description = null,
        [property: Setting("Location", Help = "Where it is, such as an address.", Placeholder = "None"), Bindable, MaxLength(500), Group("event")] string? Location = null);

    public override string Id => "avenvail.homeassistant.calendar-event";
    public override int Version => 1;
    public override NodeKind Kind => NodeKind.Action;
    public override NodeCategory Category => NodeCategory.CalendarsAndTasks;
    public override bool ExternalMutation => true;
    public override DataTransmitted DataTransmitted => DataTransmitted.Metadata;
    public override RetrySafety RetrySafety => RetrySafety.Unsafe;
    public override ResourceClass ResourceClass => ResourceClass.External;
    public override TimeSpan Timeout => TimeSpan.FromMinutes(1);
    public override ConfigurationSurface Surface => ConfigurationSurface.Expanded;
    public override string Name => "Add to Home Assistant calendar";
    public override string Description => "Adds an event to a Home Assistant calendar, such as a bill's due date on the family calendar.";
    public override string Icon => "i-lucide-calendar-plus";
    public override IReadOnlyList<string> Aliases => ["Home Assistant calendar event", "Create calendar event"];
    public override IReadOnlyList<string> Keywords => [.. HomeAssistantSteps.Keywords, "calendar", "event", "due date", "reminder", "schedule"];

    public override IReadOnlyList<SettingGroup> Groups => [HomeAssistantSteps.ConnectionGroup, new("event", "Event", Collapsible: false)];

    public override IReadOnlyList<NodeOutput> Outputs =>
    [
        new("start", WorkflowType.String, Label: "Starts", Description: "When the event starts, as sent to Home Assistant.", Example: "2027-01-15"),
        new("end", WorkflowType.String, Label: "Ends", Description: "When the event ends, as sent to Home Assistant.", Example: "2027-01-16"),
        new("allDay", WorkflowType.Boolean, Label: "All day"),
    ];

    public override IReadOnlyList<SettingProblem> Check(JsonObject settings) =>
        HomeAssistantSteps.CheckEntity(settings, "calendar", "calendar", "calendar.family", "calendar");
}

public sealed class AddHomeAssistantEventExecutor : INodeExecutor<AddHomeAssistantEventNode.Settings>
{
    public async Task<NodeResult> ExecuteAsync(NodeContext<AddHomeAssistantEventNode.Settings> step, CancellationToken ct)
    {
        var s = step.Settings;
        var calendar = HomeAssistantSteps.Entity(s.Calendar, "calendar", "calendar.family", "calendar");
        var title = HomeAssistantSteps.Clean(s.Title) ?? throw new NodeException("input_invalid", "The event's title is empty.");
        var start = HomeAssistantWhen.Parse(s.Starts, "Starts");
        var end = HomeAssistantSteps.Clean(s.Ends) is { } ends ? HomeAssistantWhen.Parse(ends, "Ends") : start.Add(start.AllDay ? TimeSpan.FromDays(1) : TimeSpan.FromHours(1));
        if (end.AllDay != start.AllDay)
        {
            throw new NodeException("input_invalid", "Starts and Ends must both be dates, or both be dates and times.");
        }
        if (end.AllDay && end.Value == start.Value)
        {
            end = end.Add(TimeSpan.FromDays(1));
        }
        if (end.Offset.HasValue != start.Offset.HasValue)
        {
            throw new NodeException("input_invalid", "Starts and Ends must both have a time zone offset, or neither.");
        }
        if (!end.IsAfter(start))
        {
            throw new NodeException("input_invalid", "The event must end after it starts.");
        }
        var data = new JsonObject { ["entity_id"] = calendar, ["summary"] = title };
        data[start.AllDay ? "start_date" : "start_date_time"] = start.ToString();
        data[start.AllDay ? "end_date" : "end_date_time"] = end.ToString();
        if (HomeAssistantSteps.Clean(s.Description) is { } description)
        {
            data["description"] = description;
        }
        if (HomeAssistantSteps.Clean(s.Location) is { } location)
        {
            data["location"] = location;
        }
        await HomeAssistantSteps.RunAsync(step, s.Connection, "calendar.create_event", data, ct);
        return NodeResult.Next(new { start = start.ToString(), end = end.ToString(), allDay = start.AllDay });
    }
}

public sealed class AddHomeAssistantToDoNode : NodeDescriptor<AddHomeAssistantToDoNode.Settings>
{
    public sealed record Settings(
        [property: Setting("Connection", Placeholder = HomeAssistantSteps.ConnectionPlaceholder), Required, Connection(HomeAssistantApi.CapabilityId, HomeAssistantApi.CapabilityVersion), Group("homeassistant")] ConnectionRef Connection,
        [property: Setting("To-do list", Help = "A list that takes new items, such as a Local to-do list or Shopping list.", Placeholder = "todo.household", Span = SettingSpan.Half), Required, ConnectionOptions(HomeAssistantLists.ToDoLists), Bindable, Summary, MaxLength(255), Group("item")] string List,
        [property: Setting("Item", Help = "Leave empty when Items lists them.", Span = SettingSpan.Half), Bindable, MaxLength(MaxItemLength), Group("item")] string? Item = null,
        [property: Setting("Due", Help = "A date such as 2027-01-15, or a date and time such as 2027-01-15T09:00. Empty means no due date.", Placeholder = "No due date"), Bindable, Editor(EditorAttribute.DateOrTime), MaxLength(100), Group("item")] string? Due = null,
        [property: Setting("Description", Placeholder = "None"), Multiline, Bindable, MaxLength(4000), Group("item")] string? Description = null,
        [property: Setting("Items", Help = "Several items at once, such as the tasks an AI extract step found, instead of Item. Each gets the same due date and description. An empty list adds nothing.", Placeholder = "Only Item"), Bindable, MaxLength(MaxItems), Group("items")] IReadOnlyList<string>? Items = null);

    public const int MaxItems = 50;
    public const int MaxItemLength = 500;

    public override string Id => "avenvail.homeassistant.todo-item";
    public override int Version => 1;
    public override NodeKind Kind => NodeKind.Action;
    public override NodeCategory Category => NodeCategory.CalendarsAndTasks;
    public override bool ExternalMutation => true;
    public override DataTransmitted DataTransmitted => DataTransmitted.Metadata;
    public override RetrySafety RetrySafety => RetrySafety.Unsafe;
    public override ResourceClass ResourceClass => ResourceClass.External;
    public override TimeSpan Timeout => TimeSpan.FromMinutes(1);
    public override ConfigurationSurface Surface => ConfigurationSurface.Expanded;
    public override string Name => "Add Home Assistant to-do";
    public override string Description => "Adds an item, or a list of items, to a Home Assistant to-do list, with a due date if you give one.";
    public override string Icon => "i-lucide-list-checks";
    public override IReadOnlyList<string> Aliases => ["Home Assistant to-do item", "Add to-do item", "Add task"];
    public override IReadOnlyList<string> Keywords => [.. HomeAssistantSteps.Keywords, "todo", "to-do", "task", "list", "shopping list", "reminder", "due date"];

    public override IReadOnlyList<SettingGroup> Groups =>
        [HomeAssistantSteps.ConnectionGroup, new("item", "Item", Collapsible: false), new("items", "Several items", EmptySummary: "One item")];

    public override IReadOnlyList<NodeOutput> Outputs =>
    [
        new("item", WorkflowType.String, Label: "Item", Description: "The item that was added, or the first of several.", MayBeEmpty: true),
        new("items", WorkflowType.StringList, Label: "Items", Description: "Every item that was added."),
        new("count", WorkflowType.Number, Label: "Count", Description: "How many items were added.", Example: "3"),
        new("due", WorkflowType.String, Label: "Due", Description: "The due date sent to Home Assistant.", MayBeEmpty: true, Example: "2027-01-15"),
    ];

    public override IReadOnlyList<SettingProblem> Check(JsonObject settings)
    {
        var problems = HomeAssistantSteps.CheckEntity(settings, "list", "to-do list", "todo.household", "todo");
        var hasItem = settings["item"] switch
        {
            null => false,
            JsonValue v when v.TryGetValue<string>(out var text) => !string.IsNullOrWhiteSpace(text),
            _ => true,
        };
        var hasItems = settings["items"] is not (null or JsonArray { Count: 0 });
        return (hasItem, hasItems) switch
        {
            (true, true) => [.. problems, new SettingProblem("/items", "items_conflict", "Use Item for one item or Items for several, not both.")],
            (false, false) => [.. problems, new SettingProblem("/item", "setting_required", "Enter an item, or give a list in Items.")],
            _ => problems,
        };
    }
}

public sealed class AddHomeAssistantToDoExecutor : INodeExecutor<AddHomeAssistantToDoNode.Settings>
{
    public async Task<NodeResult> ExecuteAsync(NodeContext<AddHomeAssistantToDoNode.Settings> step, CancellationToken ct)
    {
        var s = step.Settings;
        var list = HomeAssistantSteps.Entity(s.List, "to-do list", "todo.household", "todo");
        if (s.Items is not null && HomeAssistantSteps.Clean(s.Item) is not null)
        {
            throw new NodeException("settings_invalid", "Use Item for one item or Items for several, not both.");
        }
        List<string> items = s.Items is { } many
            ? [.. many.Select(HomeAssistantSteps.Clean).OfType<string>().Distinct(StringComparer.Ordinal)]
            : [HomeAssistantSteps.Clean(s.Item) ?? throw new NodeException("input_invalid", "The item is empty, and Items has no list.")];
        if (items.FirstOrDefault(i => i.Length > AddHomeAssistantToDoNode.MaxItemLength) is { } longest)
        {
            throw new NodeException("input_invalid", $"“{Outbound.Sanitize(longest[..40])}…” is longer than {AddHomeAssistantToDoNode.MaxItemLength} characters.");
        }
        string? due = null;
        var dueKey = "due_date";
        if (HomeAssistantSteps.Clean(s.Due) is { } text)
        {
            var when = HomeAssistantWhen.Parse(text, "Due");
            due = when.ToString();
            dueKey = when.AllDay ? "due_date" : "due_datetime";
        }
        var description = HomeAssistantSteps.Clean(s.Description);
        if (items.Count == 0)
        {
            step.Log("Items is empty, so nothing was added.");
        }
        else
        {
            var client = await step.Connections.GetAsync<IHomeAssistantClient>(s.Connection, ct);
            await step.BeginExternalAsync(ct);
            var added = 0;
            foreach (var item in items)
            {
                var data = new JsonObject { ["entity_id"] = list, ["item"] = item };
                if (due is not null)
                {
                    data[dueKey] = due;
                }
                if (description is not null)
                {
                    data["description"] = description;
                }
                try
                {
                    await client.CallActionAsync("todo", "add_item", data, false, ct);
                }
                catch (NodeException e) when (added > 0 && e.Outcome != ExternalOutcome.Uncertain && (e.Retryable || e.RetryAfter is not null || e.RetryAt is not null))
                {
                    throw PartlyAdded(e.Code, e.Message, added, items.Count, e.Detail);
                }
                catch (RetryLaterException e) when (added > 0)
                {
                    throw PartlyAdded(e.Code, e.Message, added, items.Count, null);
                }
                added++;
            }
        }
        return NodeResult.Next(new JsonObject
        {
            ["item"] = items.FirstOrDefault(),
            ["items"] = new JsonArray([.. items.Select(i => JsonValue.Create(i))]),
            ["count"] = items.Count,
            ["due"] = due,
        });
    }

    /// <summary>
    /// A failure after some items were added. Trying the step again would add those again, so it stops for
    /// confirmation instead of retrying by itself.
    /// </summary>
    private static NodeException PartlyAdded(string code, string message, int added, int total, string? detail) =>
        Outbound.Classified(code, $"{added} of {total} items were added before this failed, so trying again adds those again. {message}", ExternalOutcome.Uncertain, detail: detail);
}

public sealed class SetHomeAssistantValueNode : NodeDescriptor<SetHomeAssistantValueNode.Settings>
{
    public sealed record Settings(
        [property: Setting("Connection", Placeholder = HomeAssistantSteps.ConnectionPlaceholder), Required, Connection(HomeAssistantApi.CapabilityId, HomeAssistantApi.CapabilityVersion), Group("homeassistant")] ConnectionRef Connection,
        [property: Setting("Helper", Help = "A Number, Text or Dropdown helper, such as input_number.electricity_billed_kwh.", Placeholder = "input_number.electricity_billed_kwh", Span = SettingSpan.Half), Required, ConnectionOptions(HomeAssistantLists.Helpers), Bindable, Summary, MaxLength(255), Group("value")] string Helper,
        [property: Setting("Value", Help = "A number for a Number helper, text for a Text helper, or one of a Dropdown helper's options.", Span = SettingSpan.Half), Required, Bindable, MaxLength(255), Group("value")] string Value);

    public override string Id => "avenvail.homeassistant.set-value";
    public override int Version => 1;
    public override NodeKind Kind => NodeKind.Action;
    public override NodeCategory Category => NodeCategory.SmartHome;
    public override bool ExternalMutation => true;
    public override DataTransmitted DataTransmitted => DataTransmitted.Metadata;
    public override RetrySafety RetrySafety => RetrySafety.Safe;
    public override ResourceClass ResourceClass => ResourceClass.External;
    public override TimeSpan Timeout => TimeSpan.FromMinutes(1);
    public override string Name => "Set a Home Assistant value";
    public override string Description => "Sets a Home Assistant helper, such as a number your energy dashboard shows, to a value from your files.";
    public override string Icon => "i-lucide-sliders-horizontal";
    public override IReadOnlyList<string> Aliases => ["Set Home Assistant helper", "Set input_number", "Set input_text"];
    public override IReadOnlyList<string> Keywords => [.. HomeAssistantSteps.Keywords, "helper", "input_number", "input_text", "input_select", "number", "value", "energy", "dashboard"];

    public override IReadOnlyList<SettingGroup> Groups => [HomeAssistantSteps.ConnectionGroup, new("value", "Value", Collapsible: false)];

    public override IReadOnlyList<NodeOutput> Outputs =>
    [
        new("helper", WorkflowType.String, Label: "Helper", Example: "input_number.electricity_billed_kwh"),
        new("value", WorkflowType.Any, Label: "Value", Description: "The value sent: a number for a Number helper, otherwise text."),
    ];

    internal static readonly string[] Domains = ["input_number", "input_text", "input_select"];

    public override IReadOnlyList<SettingProblem> Check(JsonObject settings) =>
        HomeAssistantSteps.CheckEntity(settings, "helper", "Number, Text or Dropdown helper", "input_number.electricity_billed_kwh", Domains);
}

public sealed partial class SetHomeAssistantValueExecutor : INodeExecutor<SetHomeAssistantValueNode.Settings>
{
    [GeneratedRegex(@"^[+-]?\d{1,3}(,\d{3})+(\.\d+)?$")]
    private static partial Regex Grouped();

    /// <summary>Reads a number, allowing commas only as thousands separators, so a decimal comma such as 12,50 isn't read as 1250.</summary>
    internal static bool TryNumber(string text, out double number)
    {
        number = 0;
        if (text.Contains(',', StringComparison.Ordinal))
        {
            if (!Grouped().IsMatch(text))
            {
                return false;
            }
            text = text.Replace(",", "", StringComparison.Ordinal);
        }
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out number) && double.IsFinite(number);
    }

    public async Task<NodeResult> ExecuteAsync(NodeContext<SetHomeAssistantValueNode.Settings> step, CancellationToken ct)
    {
        var s = step.Settings;
        var helper = HomeAssistantSteps.Entity(s.Helper, "Number, Text or Dropdown helper", "input_number.electricity_billed_kwh", SetHomeAssistantValueNode.Domains);
        var text = s.Value?.Trim() ?? "";
        var domain = helper[..helper.IndexOf('.')];
        JsonNode value;
        string action;
        switch (domain)
        {
            case "input_number":
                if (!SetHomeAssistantValueExecutor.TryNumber(text, out var number))
                {
                    throw new NodeException("input_invalid", $"“{Outbound.Sanitize(text)}” isn't a number, so {helper} can't be set to it.");
                }
                value = JsonValue.Create(number);
                action = "input_number.set_value";
                break;
            case "input_select":
                value = JsonValue.Create(text);
                action = "input_select.select_option";
                break;
            default:
                value = JsonValue.Create(text);
                action = "input_text.set_value";
                break;
        }
        var data = new JsonObject { ["entity_id"] = helper, [domain == "input_select" ? "option" : "value"] = value.DeepClone() };
        await HomeAssistantSteps.RunAsync(step, s.Connection, action, data, ct);
        return NodeResult.Next(new JsonObject { ["helper"] = helper, ["value"] = value });
    }
}

public sealed class FireHomeAssistantEventNode : NodeDescriptor<FireHomeAssistantEventNode.Settings>
{
    public const string DefaultEvent = "avenvail_event";

    public sealed record Settings(
        [property: Setting("Connection", Placeholder = HomeAssistantSteps.ConnectionPlaceholder), Required, Connection(HomeAssistantApi.CapabilityId, HomeAssistantApi.CapabilityVersion), Group("homeassistant")] ConnectionRef Connection,
        [property: Setting("Event type", Help = "Start an automation with an Event trigger of this type.", Placeholder = DefaultEvent), Summary, MaxLength(HomeAssistantIds.MaxEventLength), Group("event")] string? Event = null,
        [property: Setting("Data", Help = "A JSON object your automation reads as trigger.event.data. Use values from the trigger and earlier steps."), Bindable, TextFormat(TextFormatAttribute.Json), Group("event")] JsonElement Data = default);

    public override string Id => "avenvail.homeassistant.fire-event";
    public override int Version => 1;
    public override NodeKind Kind => NodeKind.Action;
    public override NodeCategory Category => NodeCategory.SmartHome;
    public override bool ExternalMutation => true;
    public override DataTransmitted DataTransmitted => DataTransmitted.Metadata;
    public override RetrySafety RetrySafety => RetrySafety.Unsafe;
    public override ResourceClass ResourceClass => ResourceClass.External;
    public override TimeSpan Timeout => TimeSpan.FromMinutes(1);
    public override ConfigurationSurface Surface => ConfigurationSurface.Expanded;
    public override string Name => "Fire Home Assistant event";
    public override string Description => "Fires an event your Home Assistant automations can start on, with data from the run.";
    public override string Icon => "i-lucide-radio-tower";
    public override IReadOnlyList<string> Aliases => ["Home Assistant event", "Trigger Home Assistant automation"];
    public override IReadOnlyList<string> Keywords => [.. HomeAssistantSteps.Keywords, "event", "automation", "trigger", "event bus"];

    public override IReadOnlyList<SettingGroup> Groups => [HomeAssistantSteps.ConnectionGroup, new("event", "Event", Collapsible: false)];

    public override IReadOnlyList<NodeOutput> Outputs =>
        [new("eventType", WorkflowType.String, Label: "Event type", Description: "The event that was fired.", Example: DefaultEvent)];

    public const string EventHelp = "Event types use letters, digits, _, - and dots, start with a letter, digit or _, and are at most 64 characters.";

    public override IReadOnlyList<SettingProblem> Check(JsonObject settings) =>
        HomeAssistantSteps.Text(settings, "event") is { Length: > 0 } eventType && !HomeAssistantIds.IsEvent(eventType)
            ? [new SettingProblem("/event", "setting_pattern_invalid", EventHelp)]
            : [];
}

public sealed class FireHomeAssistantEventExecutor : INodeExecutor<FireHomeAssistantEventNode.Settings>
{
    public async Task<NodeResult> ExecuteAsync(NodeContext<FireHomeAssistantEventNode.Settings> step, CancellationToken ct)
    {
        var s = step.Settings;
        var eventType = HomeAssistantSteps.Clean(s.Event) ?? FireHomeAssistantEventNode.DefaultEvent;
        if (!HomeAssistantIds.IsEvent(eventType))
        {
            throw new NodeException("settings_invalid", FireHomeAssistantEventNode.EventHelp);
        }
        var data = CallHomeAssistantExecutor.Data(s.Data);
        var client = await step.Connections.GetAsync<IHomeAssistantClient>(s.Connection, ct);
        await step.BeginExternalAsync(ct);
        await client.FireEventAsync(eventType, data, ct);
        return NodeResult.Next(new { eventType });
    }
}
