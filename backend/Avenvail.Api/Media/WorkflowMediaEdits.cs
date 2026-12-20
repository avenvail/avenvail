using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Data;
using Avenvail.Api.Files;
using Avenvail.Api.Workflows;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Api.Media;

/// <summary>
/// Media edits on workflow content. An edit step's content is a working item that names the item it starts from and the
/// edits waiting on it, with no bytes. They're applied in one encode on the media service when a step that reads bytes is
/// about to run, or folded into an encode step's own pass.
/// </summary>
public sealed class WorkflowMediaEdits(AvenvailDbContext db, WorkflowMediaEncoding encoding) : IWorkflowMediaEdits
{
    /// <summary>The quality edits are applied at when the picture has to be encoded again: close to the original.</summary>
    public const int ApplyCrf = 18;

    private static readonly ConcurrentDictionary<Type, PropertyInfo[]> ContentSettings = new();

    public async Task<MediaEditSource> SourceAsync(ContentRef? content, FileRef? file, IWorkflowContent store, CancellationToken ct)
    {
        var working = Store(store);
        if (content is not null)
        {
            var item = await working.ItemAsync(content.Id, ct);
            var edits = item.Edits is { } json ? MediaEditsJson.Parse(json) : MediaEdits.None;
            var root = item.SourceId is { } sourceId ? await working.ItemAsync(sourceId, ct) : item;
            Check(root.Name, root.MimeType);
            var media = root.BlobId is { } blob ? await BlobMediaAsync(working.Run.OwnerId, blob, ct) : null;
            return new MediaEditSource(new ContentRef(root.Id), null, root.Name, root.MimeType, edits, media is null ? null : edits.Project(media));
        }
        var target = file ?? throw new NodeException("target_missing", "This step has no video. Choose a file.");
        var stored = await db.Files.AsNoTracking()
            .Where(f => f.Id == target.Id && f.OwnerId == working.Run.OwnerId && f.State == FileState.Active)
            .Select(f => new { f.DisplayName, f.MimeType })
            .SingleOrDefaultAsync(ct) ?? throw new NodeException("resource_unavailable", "The file isn't available: it was deleted, trashed or belongs to someone else.");
        Check(stored.DisplayName, stored.MimeType);
        return new MediaEditSource(null, target, stored.DisplayName, stored.MimeType, MediaEdits.None, await WorkflowFiles.MediaAsync(db, working.Run.OwnerId, target.Id, ct));
    }

    public async Task<WorkflowContent> AddAsync(MediaEditSource source, MediaEdits edit, IWorkflowContent store, CancellationToken ct)
    {
        var working = Store(store);
        var edits = source.Edits.Then(edit);
        var root = source.Content ?? new ContentRef((await working.LoadAsync(source.File!, ct)).Id);
        if (edits.IsEmpty)
        {
            return await working.GetAsync(root, ct);
        }
        return await working.AddEditedAsync(await working.ItemAsync(root.Id, ct), edits, ct);
    }

    /// <summary>
    /// Applies the edits waiting on any content in <paramref name="settings"/>, before a step that reads bytes runs. Throws
    /// <see cref="RetryLaterException"/> while the media service encodes. True when this call applied edits, so the step
    /// should start again with time of its own.
    /// </summary>
    internal async Task<bool> ApplyPendingAsync(object settings, IReadOnlyCollection<Guid> referenced, WorkflowContentStore store, CancellationToken ct)
    {
        var pending = await PendingAsync(settings, referenced, store, ct);
        foreach (var id in pending)
        {
            await ApplyAsync(store, id, ct);
        }
        return pending.Count > 0;
    }

    /// <summary>
    /// Whether any content the step reads still has media edits waiting to be applied: content its settings take, or
    /// <paramref name="referenced"/>, content whose details its settings read, such as a size in a condition.
    /// </summary>
    internal async Task<bool> HasPendingAsync(object settings, IReadOnlyCollection<Guid> referenced, WorkflowContentStore store, CancellationToken ct) =>
        (await PendingAsync(settings, referenced, store, ct)).Count > 0;

    private async Task<List<Guid>> PendingAsync(object settings, IReadOnlyCollection<Guid> referenced, WorkflowContentStore store, CancellationToken ct)
    {
        var ids = ContentIds(settings).Union(referenced).ToList();
        if (ids.Count == 0)
        {
            return [];
        }
        var runId = store.Run.RunId;
        return await db.WorkingItems.AsNoTracking()
            .Where(i => ids.Contains(i.Id) && i.RunId == runId && i.Edits != null && i.AppliedAt == null)
            .Select(i => i.Id)
            .ToListAsync(ct);
    }

    internal async Task ApplyAsync(WorkflowContentStore store, Guid itemId, CancellationToken ct)
    {
        var item = await store.ItemAsync(itemId, ct);
        if (!item.Pending)
        {
            return;
        }
        var root = await store.ItemAsync(item.SourceId!.Value, ct);
        var edits = MediaEditsJson.Parse(item.Edits!);
        var recipe = Recipe(edits, root.MimeType, root.Name);
        var run = store.Run;
        StepEncode result;
        try
        {
            result = await encoding.EncodeAsync(new StepEncodeRequest(run.OwnerId, run.RunId, StepKey(itemId), null, null, new ContentRef(root.Id), recipe,
                Name(root.Name, root.MimeType, recipe)), store, itemId, ct);
        }
        catch (RetryLaterException e)
        {
            throw new RetryLaterException(e.Code, $"Applying the edits to {root.Name}. {e.Message}", e.RetryAt) { Progress = e.Progress };
        }
        if (result.Skipped)
        {
            await store.FillAsync(itemId, root.Name, async (stream, token) =>
            {
                await using var original = await store.OpenReadAsync(new ContentRef(root.Id), token);
                await original.CopyToAsync(stream, token);
            }, null, ct);
        }
    }

    /// <summary>What every <see cref="StepKey"/> starts with.</summary>
    public const string StepKeyPrefix = "edits:";

    /// <summary>The job key of applying an item's edits, in place of a step id.</summary>
    public static string StepKey(Guid itemId) => $"{StepKeyPrefix}{itemId:N}";

    /// <summary>
    /// The encode that applies edits on their own: the streams copied when every edit allows it, otherwise the picture
    /// encoded again with H.264 at <see cref="ApplyCrf"/>. Copies keep the original's container, or use Matroska for one the worker doesn't write (sound re-encoded in WebM is Opus), and sound-only files
    /// always keep their format, so a WAV stays lossless. Every sound track the edits don't change is kept. Removing
    /// metadata always makes a new file, since the worker can't tell every tag a file might hold.
    /// </summary>
    public static MediaEncodeRecipe Recipe(MediaEdits edits, string mimeType, string name)
    {
        var audioOnly = mimeType.StartsWith("audio/", StringComparison.Ordinal);
        var copy = !edits.EncodesVideo;
        MediaVideoRecipe? video = audioOnly ? null
            : copy ? new MediaVideoRecipe("copy")
            : new MediaVideoRecipe("h264", "higher", ApplyCrf, "medium", edits.MaxWidth, edits.MaxHeight, edits.Enlarge, edits.MaxFrameRate);
        var extension = Path.GetExtension(name).ToLowerInvariant();
        var container = audioOnly ? SoundContainer(extension)
            : copy ? CopyContainer(extension, mimeType)
            : "mp4";
        var goal = edits.Metadata != MediaMetadataEdit.None ? "transform" : "smaller";
        var audio = edits.AudioRecipe() ?? new MediaAudioRecipe(AllTracks: true);
        if (container == "webm" && audio.Mode == "encode")
        {
            audio = audio with { Codec = "opus" };
        }
        return new MediaEncodeRecipe(goal, long.MaxValue, container, video, audio, edits.TrimRecipe(exact: false),
            StripLocation: edits.Metadata != MediaMetadataEdit.None, RemoveAllMetadata: edits.Metadata == MediaMetadataEdit.All);
    }

    /// <summary>
    /// The container a video whose streams are copied keeps: its own when the worker writes it, otherwise Matroska, which
    /// holds any picture and sound the worker reads, such as an AVI's, a WMV's or an Ogg video's.
    /// </summary>
    private static string CopyContainer(string extension, string mimeType) => extension switch
    {
        ".mp4" or ".m4v" => "mp4",
        ".mov" => "mov",
        ".mkv" => "mkv",
        ".webm" => "webm",
        "" => mimeType switch
        {
            "video/mp4" => "mp4",
            "video/quicktime" => "mov",
            "video/webm" => "webm",
            _ => "mkv",
        },
        _ => "mkv",
    };

    /// <summary>The container a sound-only file keeps: its own, or Matroska, which copies any sound, for formats the worker doesn't write.</summary>
    private static string SoundContainer(string extension) => extension switch
    {
        ".mp3" => "mp3",
        ".flac" => "flac",
        ".wav" => "wav",
        ".ogg" or ".oga" or ".opus" => "ogg",
        ".m4a" or ".m4b" or ".mp4" or ".aac" => "mp4",
        _ => "mkv",
    };

    /// <summary>The applied content's name: the original's when its format was kept, otherwise with the new extension.</summary>
    public static string Name(string original, string mimeType, MediaEncodeRecipe recipe)
    {
        var audioOnly = mimeType.StartsWith("audio/", StringComparison.Ordinal);
        var extension = Path.GetExtension(original).ToLowerInvariant();
        string[] kept = (audioOnly, recipe.Container) switch
        {
            (true, "mp4") => [".m4a", ".m4b", ".mp4"],
            (true, "ogg") => [".ogg", ".oga", ".opus"],
            (true, "mkv") => [".mka"],
            (false, "mp4") => [".mp4", ".m4v"],
            _ => ["." + recipe.Container],
        };
        if (kept.Contains(extension))
        {
            return original;
        }
        var stem = Path.GetFileNameWithoutExtension(original);
        return $"{(stem.Length > 0 ? stem : audioOnly ? "audio" : "video")}{kept[0]}";
    }

    private static List<Guid> ContentIds(object settings)
    {
        var properties = ContentSettings.GetOrAdd(settings.GetType(), type => type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.PropertyType == typeof(ContentRef) && p.GetIndexParameters().Length == 0)
            .ToArray());
        return properties.Select(p => p.GetValue(settings)).OfType<ContentRef>().Select(c => c.Id).Distinct().ToList();
    }

    private async Task<FileMedia?> BlobMediaAsync(Guid ownerId, Guid blobId, CancellationToken ct)
    {
        var fileId = await db.Files.AsNoTracking()
            .Where(f => f.OwnerId == ownerId && f.BlobId == blobId && f.State == FileState.Active)
            .Select(f => (Guid?)f.Id)
            .FirstOrDefaultAsync(ct);
        return fileId is { } id ? await WorkflowFiles.MediaAsync(db, ownerId, id, ct) : null;
    }

    private static void Check(string name, string mimeType)
    {
        if (!mimeType.StartsWith("video/", StringComparison.Ordinal) && !mimeType.StartsWith("audio/", StringComparison.Ordinal))
        {
            throw new NodeException("input_invalid", $"{name} isn't a video or audio file.");
        }
    }

    private static WorkflowContentStore Store(IWorkflowContent store) =>
        store as WorkflowContentStore ?? throw new InvalidOperationException("Media edits need the run's own content store.");
}
