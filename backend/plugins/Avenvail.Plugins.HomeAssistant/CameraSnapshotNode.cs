using System.ComponentModel.DataAnnotations;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Plugins.HomeAssistant;

public sealed class CameraSnapshotNode : NodeDescriptor<CameraSnapshotNode.Settings>
{
    public sealed record Settings(
        [property: Setting("Connection", Placeholder = "Choose a Home Assistant connection"), Required, Connection(HomeAssistantApi.CapabilityId, HomeAssistantApi.CapabilityVersion)] ConnectionRef Connection,
        [property: Setting("Camera", Help = "The camera's entity id, such as camera.front_door, or a value from the trigger.", Placeholder = "camera.front_door"), ConnectionOptions(HomeAssistantLists.Cameras), Required, Bindable, Summary, MaxLength(255)] string Camera);

    public override string Id => "avenvail.homeassistant.camera-snapshot";
    public override int Version => 1;
    public override NodeKind Kind => NodeKind.Content;
    public override NodeCategory Category => NodeCategory.Images;
    public override ResourceClass ResourceClass => ResourceClass.External;
    public override TimeSpan Timeout => TimeSpan.FromMinutes(1);
    public override string Name => "Get camera snapshot";
    public override string Description => "Takes the current image from a Home Assistant camera, ready to describe or save to your library.";
    public override string Icon => "i-lucide-cctv";
    public override IReadOnlyList<string> Aliases => ["Home Assistant camera", "Doorbell snapshot", "Camera image"];
    public override IReadOnlyList<string> Keywords => ["home assistant", "hass", "camera", "doorbell", "snapshot", "cctv", "motion", "security"];
    public override IReadOnlyDictionary<string, IReadOnlyList<string>> SuggestedNext => AfterNext("avenvail.core.save-file", "avenvail.ai.describe-image");

    public override IReadOnlyList<NodeOutput> Outputs =>
    [
        new("image", WorkflowType.Content, Label: "Snapshot", Description: "The camera's image, named after the camera.", Format: ValueFormats.Image),
        new("camera", WorkflowType.String, Label: "Camera", Description: "The camera's entity id.", Example: "camera.front_door"),
        new("cameraName", WorkflowType.String, Label: "Camera name", Description: "The camera's name in Home Assistant.", Example: "Front door"),
        new("takenAt", WorkflowType.DateTime, Label: "Taken at"),
    ];
}

public sealed class CameraSnapshotExecutor : INodeExecutor<CameraSnapshotNode.Settings>
{
    public async Task<NodeResult> ExecuteAsync(NodeContext<CameraSnapshotNode.Settings> step, CancellationToken ct)
    {
        var camera = step.Settings.Camera.Trim();
        if (!HomeAssistantIds.IsEntity(camera) || !camera.StartsWith("camera.", StringComparison.Ordinal))
        {
            throw new NodeException("input_invalid", $"“{Outbound.Sanitize(camera)}” isn't a camera. Camera entity ids look like camera.front_door.");
        }
        var client = await step.Connections.GetAsync<IHomeAssistantClient>(step.Settings.Connection, ct);
        var entity = await client.GetEntityAsync(camera, ct)
            ?? throw new NodeException("homeassistant_not_found", $"Home Assistant has no camera {camera}.");
        var takenAt = DateTime.UtcNow;
        string? type = null;
        var name = camera["camera.".Length..];
        var image = await step.Content.CreateAsync($"{name}.jpg", async (stream, token) => type = await client.SnapshotAsync(camera, stream, token), ct);
        if (Extension(type) is { } extension && extension != "jpg")
        {
            var first = new ContentRef(image.Id);
            image = await step.Content.CreateAsync($"{name}.{extension}", async (stream, token) =>
            {
                await using var read = await step.Content.OpenReadAsync(first, token);
                await read.CopyToAsync(stream, token);
            }, ct);
        }
        return NodeResult.Next(new { image = new ContentRef(image.Id), camera, cameraName = entity.Name, takenAt });
    }

    private static string? Extension(string? mediaType) => mediaType?.ToLowerInvariant() switch
    {
        "image/jpeg" or "image/jpg" => "jpg",
        "image/png" => "png",
        "image/webp" => "webp",
        "image/gif" => "gif",
        _ => null,
    };
}
