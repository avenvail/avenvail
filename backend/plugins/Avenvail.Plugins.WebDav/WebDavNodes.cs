using System.ComponentModel.DataAnnotations;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Plugins.WebDav;

public abstract class WebDavNodeBase<TSettings> : NodeDescriptor<TSettings>
    where TSettings : class
{
    public override int Version => 1;
    public override NodeKind Kind => NodeKind.Action;
    public override NodeCategory Category => NodeCategory.ShareAndNotify;
    public override bool ExternalMutation => true;
    public override DataTransmitted DataTransmitted => DataTransmitted.FileContent;
    public override RetrySafety RetrySafety => RetrySafety.Keyed;
    public override ResourceClass ResourceClass => ResourceClass.External;
    public override TimeSpan Timeout => TimeSpan.FromMinutes(10);
    public override ConfigurationSurface Surface => ConfigurationSurface.Both;
    public override IReadOnlyList<string> Keywords => ["webdav", "nextcloud", "owncloud", "synology", "nas", "backup", "upload", "cloud"];

    public override IReadOnlyList<SettingGroup> Groups =>
    [
        new("destination", "Where should it go?", Collapsible: false),
        new("source", "Which file?", EmptySummary: "The run's file", Advanced: true),
    ];

    public override IReadOnlyList<NodeOutput> Outputs =>
    [
        new("path", WorkflowType.String, Label: "Path", Description: "Where the file was stored, under the connection's folder.", Example: "/Screenshots/2026/12/shot.png"),
        new("url", WorkflowType.String, Label: "Address", Description: "The file's WebDAV address."),
        new("written", WorkflowType.Boolean, Label: "Written", Description: "False when a file with that name was already there and the step left it."),
    ];
}

public sealed class CopyToWebDavNode : WebDavNodeBase<CopyToWebDavNode.Settings>
{
    public sealed record Settings(
        [property: Setting("Connection", Placeholder = "Choose a WebDAV connection"), Required, Connection(WebDavFiles.CapabilityId, WebDavFiles.CapabilityVersion), Group("destination")] ConnectionRef Connection,
        [property: Setting("Folder", Help = "Inside the connection's folder. Missing folders are created.", Placeholder = "The connection's folder"), Bindable, Summary, MaxLength(1000), Group("destination")] string? Folder = null,
        [property: Setting("File name", Placeholder = "Keep the file's name"), Bindable, MaxLength(255), Group("destination")] string? Name = null,
        [property: Setting("If the name is taken"), Group("destination"),
            Choice(WebDavConflict.Rename, "Add a number", Help = "Stores it as “name (2)”."),
            Choice(WebDavConflict.Replace, "Replace it"),
            Choice(WebDavConflict.Skip, "Leave it", Help = "Keeps the existing file and goes on."),
            Choice(WebDavConflict.Fail, "Fail the step")] WebDavConflict OnConflict = WebDavConflict.Rename,
        [property: Setting("File", Help = "The run's file unless you choose another."), Bindable, Group("source")] FileRef? Target = null,
        [property: Setting("Content", Help = "Sends this content instead of a saved file, such as a converted image or an upload in an intake workflow."), Bindable, Group("source")] ContentRef? Content = null);

    public override string Id => "avenvail.webdav.copy";
    public override string Name => "Copy to WebDAV";
    public override string Description => "Stores a copy of the file on a WebDAV server, such as Nextcloud or a NAS.";
    public override string Icon => "i-lucide-hard-drive-upload";
    public override IReadOnlyList<string> Aliases => ["Upload to Nextcloud", "Back up to NAS", "Save to WebDAV"];
}

public sealed class MoveToWebDavNode : WebDavNodeBase<MoveToWebDavNode.Settings>
{
    public sealed record Settings(
        [property: Setting("Connection", Placeholder = "Choose a WebDAV connection"), Required, Connection(WebDavFiles.CapabilityId, WebDavFiles.CapabilityVersion), Group("destination")] ConnectionRef Connection,
        [property: Setting("Folder", Help = "Inside the connection's folder. Missing folders are created.", Placeholder = "The connection's folder"), Bindable, Summary, MaxLength(1000), Group("destination")] string? Folder = null,
        [property: Setting("File name", Placeholder = "Keep the file's name"), Bindable, MaxLength(255), Group("destination")] string? Name = null,
        [property: Setting("If the name is taken"), Group("destination"),
            Choice(WebDavConflict.Rename, "Add a number", Help = "Stores it as “name (2)”."),
            Choice(WebDavConflict.Replace, "Replace it"),
            Choice(WebDavConflict.Skip, "Leave it", Help = "Keeps the existing file, and still moves this one to the trash."),
            Choice(WebDavConflict.Fail, "Fail the step")] WebDavConflict OnConflict = WebDavConflict.Rename,
        [property: Setting("File", Help = "The run's file unless you choose another."), Bindable, Group("source")] FileRef? Target = null);

    public override string Id => "avenvail.webdav.move";
    public override string Name => "Move to WebDAV";
    public override string Description => "Stores the file on a WebDAV server, then moves it to the trash in Avenvail.";
    public override string Icon => "i-lucide-folder-output";
    public override bool InternalMutation => true;
    public override IReadOnlyList<string> WorkflowKinds => [Workflows.WorkflowKinds.Library];
    public override IReadOnlyList<string> Aliases => ["Move to Nextcloud", "Archive to NAS"];
}

public sealed class CopyToWebDavExecutor : INodeExecutor<CopyToWebDavNode.Settings>
{
    public async Task<NodeResult> ExecuteAsync(NodeContext<CopyToWebDavNode.Settings> step, CancellationToken ct)
    {
        var s = step.Settings;
        var file = await step.SendableAsync(s.Target, s.Content, ct);
        var result = await WebDavSteps.PutAsync(step, s.Connection, s.Folder, s.Name, s.OnConflict, file, ct);
        return NodeResult.Next(WebDavSteps.Outputs(result));
    }
}

public sealed class MoveToWebDavExecutor : INodeExecutor<MoveToWebDavNode.Settings>
{
    public async Task<NodeResult> ExecuteAsync(NodeContext<MoveToWebDavNode.Settings> step, CancellationToken ct)
    {
        var s = step.Settings;
        var file = await step.SendableAsync(s.Target, null, ct);
        var result = await WebDavSteps.PutAsync(step, s.Connection, s.Folder, s.Name, s.OnConflict, file, ct);
        await step.Files.TrashAsync(file.Library!, ct);
        return NodeResult.Next(WebDavSteps.Outputs(result));
    }
}

internal static class WebDavSteps
{
    public const int MaxDepth = 32;

    public static async Task<WebDavResult> PutAsync<T>(NodeContext<T> step, ConnectionRef connection, string? folder, string? name, WebDavConflict conflict, SendableFile file, CancellationToken ct)
        where T : class
    {
        var segments = Segments(folder);
        var fileName = FileName(string.IsNullOrWhiteSpace(name) ? file.Name : name);
        var client = await step.Connections.GetAsync<IWebDavClient>(connection, ct);
        await step.BeginExternalAsync(ct, keyed: conflict is WebDavConflict.Replace or WebDavConflict.Skip);
        return await client.PutAsync(segments, fileName, file.File, conflict, ct);
    }

    public static object Outputs(WebDavResult result) => new { path = result.Path, url = result.Address.ToString(), written = result.Written };

    /// <summary>The folder's parts. Backslashes count as slashes; empty parts are dropped.</summary>
    public static IReadOnlyList<string> Segments(string? folder)
    {
        var parts = (folder ?? "").Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(p => p.Length > 0)
            .ToList();
        if (parts.Count > MaxDepth)
        {
            throw new NodeException("input_invalid", $"The folder is more than {MaxDepth} levels deep.");
        }
        foreach (var part in parts)
        {
            Check(part, "folder");
        }
        return parts;
    }

    public static string FileName(string name)
    {
        var trimmed = name.Trim();
        if (trimmed.IndexOfAny(['/', '\\']) >= 0)
        {
            throw new NodeException("input_invalid", "The file name can't contain / or \\. Put folders in Folder.");
        }
        Check(trimmed, "file name");
        return trimmed;
    }

    private static void Check(string part, string what)
    {
        if (part.Length == 0 || part is "." or ".." || part.Length > 255 || part.Any(char.IsControl))
        {
            throw new NodeException("input_invalid", $"“{part}” isn't a valid {what}.");
        }
    }
}
