using System.ComponentModel.DataAnnotations;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Plugins.S3;

public abstract class S3NodeBase<TSettings> : NodeDescriptor<TSettings>
    where TSettings : class
{
    public override int Version => 1;
    public override NodeKind Kind => NodeKind.Action;
    public override NodeCategory Category => NodeCategory.Storage;
    public override bool ExternalMutation => true;
    public override DataTransmitted DataTransmitted => DataTransmitted.FileContent;
    public override RetrySafety RetrySafety => RetrySafety.Keyed;
    public override ResourceClass ResourceClass => ResourceClass.External;
    public override TimeSpan Timeout => TimeSpan.FromMinutes(10);
    public override ConfigurationSurface Surface => ConfigurationSurface.Both;
    public override IReadOnlyList<string> Keywords => ["s3", "bucket", "r2", "cloudflare", "backblaze", "b2", "minio", "aws", "wasabi", "object storage", "backup", "upload", "cloud"];

    public override IReadOnlyList<SettingGroup> Groups =>
    [
        new("destination", "Where should it go?", Collapsible: false),
        new("source", "Which file?", EmptySummary: "The run's file", Advanced: true),
    ];

    public override IReadOnlyList<NodeOutput> Outputs =>
    [
        new("key", WorkflowType.String, Label: "Key", Description: "The object's key in the bucket.", Example: "avenvail/Screenshots/2026/12/shot.png"),
        new("bucket", WorkflowType.String, Label: "Bucket"),
        new("url", WorkflowType.String, Label: "Address", Description: "The object's link under the connection's public address, or its S3 address when there isn't one."),
        new("written", WorkflowType.Boolean, Label: "Written", Description: "False when an object with that key was already there and the step left it."),
    ];
}

public sealed class CopyToS3Node : S3NodeBase<CopyToS3Node.Settings>
{
    public sealed record Settings(
        [property: Setting("Connection", Placeholder = "Choose an S3 connection"), Required, Connection(S3Objects.CapabilityId, S3Objects.CapabilityVersion), Group("destination")] ConnectionRef Connection,
        [property: Setting("Folder", Help = "Inside the connection's folder. Part of the object's key.", Placeholder = "The connection's folder", Span = SettingSpan.Half), Bindable, Summary, MaxLength(1000), Group("destination")] string? Folder = null,
        [property: Setting("File name", Placeholder = "Keep the file's name", Span = SettingSpan.Half), Bindable, MaxLength(255), Group("destination")] string? Name = null,
        [property: Setting("If the name is taken"), Group("destination"),
            Choice(RemoteConflict.Rename, "Add a number", Help = "Stores it as “name (2)”."),
            Choice(RemoteConflict.Replace, "Replace it"),
            Choice(RemoteConflict.Skip, "Leave it", Help = "Keeps the existing object and goes on."),
            Choice(RemoteConflict.Fail, "Fail the step")] RemoteConflict OnConflict = RemoteConflict.Rename,
        [property: Setting("File", Help = "The run's file unless you choose another."), Bindable, Group("source")] FileRef? Target = null,
        [property: Setting("Content", Help = "Sends this content instead of a saved file, such as a converted image or an upload in an intake workflow."), Bindable, Group("source")] ContentRef? Content = null);

    public override string Id => "avenvail.s3.copy";
    public override string Name => "Copy to S3";
    public override string Description => "Stores a copy of the file in an S3-compatible bucket, such as Cloudflare R2, Backblaze B2 or MinIO.";
    public override string Icon => "i-lucide-database";
    public override IReadOnlyList<string> Aliases => ["Upload to R2", "Back up to B2", "Save to bucket", "Upload to S3"];
}

public sealed class MoveToS3Node : S3NodeBase<MoveToS3Node.Settings>
{
    public sealed record Settings(
        [property: Setting("Connection", Placeholder = "Choose an S3 connection"), Required, Connection(S3Objects.CapabilityId, S3Objects.CapabilityVersion), Group("destination")] ConnectionRef Connection,
        [property: Setting("Folder", Help = "Inside the connection's folder. Part of the object's key.", Placeholder = "The connection's folder", Span = SettingSpan.Half), Bindable, Summary, MaxLength(1000), Group("destination")] string? Folder = null,
        [property: Setting("File name", Placeholder = "Keep the file's name", Span = SettingSpan.Half), Bindable, MaxLength(255), Group("destination")] string? Name = null,
        [property: Setting("If the name is taken"), Group("destination"),
            Choice(RemoteConflict.Rename, "Add a number", Help = "Stores it as “name (2)”."),
            Choice(RemoteConflict.Replace, "Replace it"),
            Choice(RemoteConflict.Skip, "Leave it", Help = "Keeps the existing object, and this file stays in Avenvail."),
            Choice(RemoteConflict.Fail, "Fail the step")] RemoteConflict OnConflict = RemoteConflict.Rename,
        [property: Setting("File", Help = "The run's file unless you choose another."), Bindable, Group("source")] FileRef? Target = null);

    public override string Id => "avenvail.s3.move";
    public override string Name => "Move to S3";
    public override string Description => "Stores the file in an S3-compatible bucket, then moves it to the trash in Avenvail.";
    public override string Icon => "i-lucide-folder-output";
    public override bool InternalMutation => true;
    public override IReadOnlyList<string> WorkflowKinds => [Workflows.WorkflowKinds.Library];
    public override IReadOnlyList<string> Aliases => ["Archive to R2", "Archive to B2", "Move to bucket"];
}

public sealed class CopyToS3Executor : INodeExecutor<CopyToS3Node.Settings>
{
    public async Task<NodeResult> ExecuteAsync(NodeContext<CopyToS3Node.Settings> step, CancellationToken ct)
    {
        var s = step.Settings;
        var file = await step.SendableAsync(s.Target, s.Content, ct);
        var result = await S3Steps.PutAsync(step, s.Connection, s.Folder, s.Name, s.OnConflict, file, ct);
        return NodeResult.Next(S3Steps.Outputs(result));
    }
}

public sealed class MoveToS3Executor : INodeExecutor<MoveToS3Node.Settings>
{
    public async Task<NodeResult> ExecuteAsync(NodeContext<MoveToS3Node.Settings> step, CancellationToken ct)
    {
        var s = step.Settings;
        var file = await step.SendableAsync(s.Target, null, ct);
        var result = await S3Steps.PutAsync(step, s.Connection, s.Folder, s.Name, s.OnConflict, file, ct);
        if (result.Written)
        {
            await step.Files.TrashAsync(file.Library!, ct);
        }
        return NodeResult.Next(S3Steps.Outputs(result));
    }
}

internal static class S3Steps
{
    public static async Task<S3Result> PutAsync<T>(NodeContext<T> step, ConnectionRef connection, string? folder, string? name, RemoteConflict conflict, SendableFile file, CancellationToken ct)
        where T : class
    {
        var segments = RemotePath.Segments(folder);
        var fileName = RemotePath.FileName(string.IsNullOrWhiteSpace(name) ? file.Name : name);
        var client = await step.Connections.GetAsync<IS3Client>(connection, ct);
        await step.BeginExternalAsync(ct, keyed: conflict is RemoteConflict.Replace or RemoteConflict.Skip);
        return await client.PutAsync(segments, fileName, file.File, conflict, ct);
    }

    public static object Outputs(S3Result result) => new { key = result.Key, bucket = result.Bucket, url = result.Url.AbsoluteUri, written = result.Written };
}
