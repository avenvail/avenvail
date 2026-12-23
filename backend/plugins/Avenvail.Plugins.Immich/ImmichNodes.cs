using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Plugins.Immich;

public enum ImmichAfterUpload
{
    Keep,
    Trash,
}

public sealed class UploadToImmichNode : NodeDescriptor<UploadToImmichNode.Settings>
{
    public const int MaxAlbum = 200;

    public sealed record Settings(
        [property: Setting("Connection", Placeholder = "Choose an Immich connection"), Required, Connection(ImmichPhotos.CapabilityId, ImmichPhotos.CapabilityVersion), Group("immich")] ConnectionRef Connection,
        [property: Setting("Album", Help = "An album name, matched ignoring case.", Placeholder = "No album"), ConnectionOptions(ImmichLists.Albums, IgnoreCase = true), Bindable, Summary, MaxLength(MaxAlbum), Group("immich")] string? Album = null,
        [property: Setting("Create the album if it's missing"), Group("immich")] bool CreateAlbum = true,
        [property: Setting("Mark as favorite"), Group("immich")] bool Favorite = false,
        [property: Setting("Then"), Group("after"),
            Choice(ImmichAfterUpload.Keep, "Keep it in Avenvail"),
            Choice(ImmichAfterUpload.Trash, "Move it to the trash in Avenvail", Help = "Once Immich has it. Library workflows only.", WorkflowKind = Workflows.WorkflowKinds.Library)] ImmichAfterUpload After = ImmichAfterUpload.Keep,
        [property: Setting("Save the link in a field", Help = "A link field on the file, so its details open the photo in Immich."), Group("after")] FieldRef? LinkField = null,
        [property: Setting("File", Help = "The run's file unless you choose another."), Bindable, Group("source")] FileRef? Target = null,
        [property: Setting("Content", Help = "Sends this content instead of a saved file, such as an upload in an intake workflow."), Bindable, Group("source")] ContentRef? Content = null);

    public override string Id => "avenvail.immich.upload";
    public override int Version => 1;
    public override NodeKind Kind => NodeKind.Action;
    public override NodeCategory Category => NodeCategory.Storage;
    public override bool ExternalMutation => true;
    public override bool InternalMutation => true;
    public override DataTransmitted DataTransmitted => DataTransmitted.FileContent;
    public override RetrySafety RetrySafety => RetrySafety.Keyed;
    public override ResourceClass ResourceClass => ResourceClass.External;
    public override TimeSpan Timeout => TimeSpan.FromMinutes(10);
    public override ConfigurationSurface Surface => ConfigurationSurface.Both;
    public override string Name => "Upload to Immich";
    public override string Description => "Adds the photo or video to Immich, optionally in an album.";
    public override string Icon => "i-lucide-images";
    public override IReadOnlyList<string> Aliases => ["Send to Immich", "Add to photo library"];
    public override IReadOnlyList<string> Keywords => ["immich", "photos", "videos", "album", "gallery", "backup"];

    public override IReadOnlyList<SettingGroup> Groups =>
    [
        new("immich", "Immich", Collapsible: false),
        new("after", "After uploading", EmptySummary: "Keep it in Avenvail"),
        new("source", "Which file?", EmptySummary: "The run's file", Advanced: true),
    ];

    public override IReadOnlyList<NodeOutput> Outputs =>
    [
        new("assetId", WorkflowType.String, Label: "Asset ID", Description: "Immich's id for the photo or video. Use it in Add to Immich album."),
        new("duplicate", WorkflowType.Boolean, Label: "Already in Immich", Description: "Immich already had this file, and the step used the existing one."),
        new("url", WorkflowType.String, Label: "Link", Description: "The photo's page in Immich."),
        new("albumId", WorkflowType.String, Label: "Album ID", MayBeEmpty: true),
    ];
}

public sealed class UploadToImmichExecutor : INodeExecutor<UploadToImmichNode.Settings>
{
    public async Task<NodeResult> ExecuteAsync(NodeContext<UploadToImmichNode.Settings> step, CancellationToken ct)
    {
        var s = step.Settings;
        var file = await step.SendableAsync(s.Target, s.Content, ct);
        if (s.After == ImmichAfterUpload.Trash && file.Library is null)
        {
            throw new NodeException("settings_invalid", "Only a saved file can be moved to the trash. Choose Keep it in Avenvail when sending content.");
        }
        var client = await step.Connections.GetAsync<IImmichClient>(s.Connection, ct);
        var album = string.IsNullOrWhiteSpace(s.Album) ? null : s.Album.Trim();
        await step.BeginExternalAsync(ct, keyed: album is null || !s.CreateAlbum);
        var deviceAssetId = file.Library is { } library ? $"avenvail-{library.Id:N}" : $"avenvail-{step.RunId:N}-{step.StepId}";
        var asset = await client.UploadAsync(new ImmichUpload(file.File, deviceAssetId, file.TakenAt ?? file.AddedAt, file.AddedAt, s.Favorite), ct);
        var added = album is null ? null : await client.AddToAlbumAsync(asset.Id, album, s.CreateAlbum, ct);
        var url = client.AssetUrl(asset.Id).ToString();
        if (s.LinkField is { } field && file.Library is { } target && s.After == ImmichAfterUpload.Keep)
        {
            await step.Files.SetFieldAsync(target, field, JsonSerializer.SerializeToElement(url), FieldWriteMode.Overwrite, ct);
        }
        if (s.After == ImmichAfterUpload.Trash)
        {
            await step.Files.TrashAsync(file.Library!, ct);
        }
        return NodeResult.Next(new { assetId = asset.Id, duplicate = asset.Duplicate, url, albumId = added?.Id });
    }
}

public sealed class AddToImmichAlbumNode : NodeDescriptor<AddToImmichAlbumNode.Settings>
{
    public sealed record Settings(
        [property: Setting("Connection", Placeholder = "Choose an Immich connection"), Required, Connection(ImmichPhotos.CapabilityId, ImmichPhotos.CapabilityVersion)] ConnectionRef Connection,
        [property: Setting("Asset ID", Help = "Usually Upload to Immich › Asset ID. A UUID, like the end of a photo's address in Immich."), Required, Bindable, MaxLength(100)] string AssetId,
        [property: Setting("Album", Help = "An album name, matched ignoring case, such as a category from AI classify."), Required, ConnectionOptions(ImmichLists.Albums, IgnoreCase = true), Bindable, Summary, MaxLength(UploadToImmichNode.MaxAlbum)] string Album,
        [property: Setting("Create the album if it's missing")] bool CreateAlbum = true);

    public override string Id => "avenvail.immich.add-to-album";
    public override int Version => 1;
    public override NodeKind Kind => NodeKind.Action;
    public override NodeCategory Category => NodeCategory.Storage;
    public override bool ExternalMutation => true;
    public override DataTransmitted DataTransmitted => DataTransmitted.Metadata;
    public override RetrySafety RetrySafety => RetrySafety.Keyed;
    public override ResourceClass ResourceClass => ResourceClass.External;
    public override TimeSpan Timeout => TimeSpan.FromMinutes(1);
    public override string Name => "Add to Immich album";
    public override string Description => "Adds a photo or video that's already in Immich to an album.";
    public override string Icon => "i-lucide-album";
    public override IReadOnlyList<string> Keywords => ["immich", "album", "photos", "collection"];

    public override IReadOnlyList<NodeOutput> Outputs =>
    [
        new("albumId", WorkflowType.String, Label: "Album ID"),
        new("created", WorkflowType.Boolean, Label: "Album created", Description: "The album didn't exist and the step created it."),
    ];
}

public sealed class AddToImmichAlbumExecutor : INodeExecutor<AddToImmichAlbumNode.Settings>
{
    public async Task<NodeResult> ExecuteAsync(NodeContext<AddToImmichAlbumNode.Settings> step, CancellationToken ct)
    {
        var s = step.Settings;
        var album = s.Album.Trim();
        if (album.Length == 0 || string.IsNullOrWhiteSpace(s.AssetId))
        {
            throw new NodeException("input_null", "The asset ID and album can't be empty.");
        }
        var assetId = s.AssetId.Trim();
        if (!Guid.TryParse(assetId, out _))
        {
            throw new NodeException("immich_asset_invalid", $"“{assetId}” isn't an Immich asset ID. Use Upload to Immich › Asset ID, or copy the ID from the photo's address in Immich.");
        }
        var client = await step.Connections.GetAsync<IImmichClient>(s.Connection, ct);
        await step.BeginExternalAsync(ct, keyed: !s.CreateAlbum);
        var result = await client.AddToAlbumAsync(assetId, album, s.CreateAlbum, ct);
        return NodeResult.Next(new { albumId = result.Id, created = result.Created });
    }
}
