using System.ComponentModel.DataAnnotations;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Tessra.Api.Data;
using Tessra.Plugins;
using Tessra.Plugins.Workflows;

namespace Tessra.Api.Workflows;

/// <summary>A trigger node: which event starts runs, and the trigger data for one event, or null when its filter rejects it.</summary>
public interface IWorkflowTrigger
{
    string WorkflowKind { get; }

    /// <summary>The outbox event type, or null for triggers started by the user.</summary>
    string? EventType { get; }

    /// <summary>The subject file of the run an event would start.</summary>
    Guid? SubjectOf(JsonObject payload);

    Task<JsonObject?> TriggerDataAsync(TessraDbContext db, Guid ownerId, JsonObject payload, JsonObject settings, CancellationToken ct);
}

public abstract class TriggerDescriptor<TSettings> : NodeDescriptor<TSettings>, IWorkflowTrigger
    where TSettings : class
{
    public override int Version => 1;

    public override NodeKind Kind => NodeKind.Trigger;

    public override NodeCategory Category => NodeCategory.Triggers;

    public virtual string WorkflowKind => WorkflowKinds.Library;

    public abstract string? EventType { get; }

    public virtual Guid? SubjectOf(JsonObject payload) => JsonIds.Read(payload["fileId"]);

    public async Task<JsonObject?> TriggerDataAsync(TessraDbContext db, Guid ownerId, JsonObject payload, JsonObject settings, CancellationToken ct)
    {
        if (SubjectOf(payload) is not { } fileId || await FileValues.LoadAsync(db, fileId, ownerId, ct) is not { } file)
        {
            return null;
        }
        var typed = settings.Deserialize<TSettings>(WorkflowJson.Options)!;
        return await DataAsync(db, file, payload, typed, ct);
    }

    protected abstract Task<JsonObject?> DataAsync(TessraDbContext db, JsonObject file, JsonObject payload, TSettings settings, CancellationToken ct);

    protected static bool MimeMatches(IReadOnlyList<string>? patterns, string mime) =>
        patterns is not { Count: > 0 } || patterns.Any(p => p.EndsWith("/*", StringComparison.Ordinal)
            ? mime.StartsWith(p[..^1], StringComparison.OrdinalIgnoreCase)
            : string.Equals(p, mime, StringComparison.OrdinalIgnoreCase));
}

public sealed class ManualTrigger : TriggerDescriptor<ManualTrigger.Settings>
{
    public sealed record Settings;

    public override string Id => "tessra.core.manual";

    public override string Name => "Run manually";

    public override string Description => "Runs when you start it on files.";

    public override string Icon => "i-lucide-play";

    public override string? EventType => null;

    public override IReadOnlyList<NodeOutput> Outputs => [new("file", WorkflowType.File)];

    protected override Task<JsonObject?> DataAsync(TessraDbContext db, JsonObject file, JsonObject payload, Settings settings, CancellationToken ct) =>
        Task.FromResult<JsonObject?>(new JsonObject { ["file"] = file });
}

public sealed class FileUploadedTrigger : TriggerDescriptor<FileUploadedTrigger.Settings>
{
    public sealed record Settings(
        [property: Setting("File types", Help = "MIME types such as image/png or image/*. Empty means every file."), MaxLength(20)] IReadOnlyList<string>? MimeTypes = null,
        [property: Setting("Folder", Help = "Only files uploaded into this folder.")] FolderRef? Folder = null);

    public override string Id => "tessra.core.file-uploaded";

    public override string Name => "File uploaded";

    public override string Description => "Runs when a file is saved, before processing.";

    public override string Icon => "i-lucide-upload";

    public override string? EventType => TessraEvents.FileUploaded;

    public override IReadOnlyList<NodeOutput> Outputs => [new("file", WorkflowType.File)];

    protected override Task<JsonObject?> DataAsync(TessraDbContext db, JsonObject file, JsonObject payload, Settings settings, CancellationToken ct)
    {
        if (!MimeMatches(settings.MimeTypes, (string)file["mimeType"]!))
        {
            return Task.FromResult<JsonObject?>(null);
        }
        if (settings.Folder is { } folder && JsonIds.Read(file["folder"]?["id"]) != folder.Id)
        {
            return Task.FromResult<JsonObject?>(null);
        }
        return Task.FromResult<JsonObject?>(new JsonObject { ["file"] = file });
    }
}

public sealed class TagAddedTrigger : TriggerDescriptor<TagAddedTrigger.Settings>
{
    public sealed record Settings(
        [property: Setting("Tags", Help = "Runs when any of these tags is added. Empty means any tag."), MaxLength(20)] IReadOnlyList<TagRef>? Tags = null);

    public override string Id => "tessra.core.tag-added";

    public override string Name => "Tag added";

    public override string Description => "Runs when a tag is added to a file.";

    public override string Icon => "i-lucide-tag";

    public override string? EventType => TessraEvents.FileTagged;

    public override IReadOnlyList<NodeOutput> Outputs => [new("file", WorkflowType.File), new("tag", WorkflowType.Tag)];

    protected override async Task<JsonObject?> DataAsync(TessraDbContext db, JsonObject file, JsonObject payload, Settings settings, CancellationToken ct)
    {
        if (JsonIds.Read(payload["tagId"]) is not { } tagId || (settings.Tags is { Count: > 0 } tags && !tags.Any(t => t.Id == tagId)))
        {
            return null;
        }
        var tag = await db.Tags.AsNoTracking().Where(t => t.Id == tagId).Select(t => new TagValue(t.Id, t.Name)).SingleOrDefaultAsync(ct);
        return tag is null ? null : new JsonObject { ["file"] = file, ["tag"] = JsonSerializer.SerializeToNode(tag, WorkflowJson.Options) };
    }
}

public static class CoreTriggers
{
    public const string PluginId = "tessra.core";

    public static IServiceCollection AddWorkflowTriggers(this IServiceCollection services)
    {
        var release = typeof(CoreTriggers).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0";
        foreach (var trigger in new NodeDescriptor[] { new ManualTrigger(), new FileUploadedTrigger(), new TagAddedTrigger() })
        {
            services.AddWorkflowNode(new NodeRegistration(PluginId, release, trigger, null));
        }
        return services;
    }
}
