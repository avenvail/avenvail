namespace Avenvail.Plugins;

/// <summary>
/// Derives previews and facts from a file. Avenvail handles everything around it: queuing, retries, reading the
/// original, storing derivatives with the file's access rules and lifecycle, and replacing older output.
/// A processor never changes the original, and only sees one file at a time.
/// </summary>
public interface IFileProcessor
{
    /// <summary>Starts with the plugin id, such as <c>avenvail.images</c>.</summary>
    string Id { get; }

    /// <summary>Raise it when the output changes; files processed by an older version are processed again.</summary>
    int Version { get; }

    /// <summary>How the processor is listed on the Processing settings page, and how it runs until an administrator changes it.</summary>
    ProcessorInfo Info => new(Id, "");

    /// <summary>Whether the processor can handle the file at all. Administrators can only narrow this, never widen it.</summary>
    bool Accepts(ProcessorFile file);

    /// <param name="content">The original bytes, seekable, starting at position 0.</param>
    Task<ProcessorResult> ProcessAsync(ProcessorFile file, Stream content, CancellationToken ct);
}

/// <param name="Name">Shown to administrators, such as "PDF thumbnails".</param>
/// <param name="Description">One sentence on what the processor makes.</param>
/// <param name="EnabledByDefault">Whether it runs automatically on a new instance. Turn it off for slow or costly processors.</param>
/// <param name="MaxInputBytes">The largest file the processor takes; administrators can set a lower automatic limit. Null when it has none.</param>
public sealed record ProcessorInfo(string Name, string Description, bool EnabledByDefault = true, long? MaxInputBytes = null)
{
    /// <summary>
    /// The capability key (<c>id@version</c>) the processor needs from a connection, such as <c>media@1</c>, or null when it
    /// needs none. Until an administrator has a connection that provides it, files wait instead of failing, and they're
    /// processed once one is added. Get the client with <see cref="IProcessorConnections"/>.
    /// </summary>
    public string? Needs { get; init; }

    /// <summary>The feature of <see cref="Needs"/> the processor uses, such as <c>poster</c>, when the capability has features.</summary>
    public string? NeedsFeature { get; init; }
}

/// <summary>
/// Connections for processors, which run for the whole instance rather than for one user. Avenvail uses the oldest
/// working connection an administrator owns that provides the capability. Register nothing: inject it.
/// </summary>
public interface IProcessorConnections
{
    /// <summary>A client for <typeparamref name="TClient"/>'s capability, or null when no administrator has such a connection. Dispose it when done.</summary>
    Task<ProcessorClient<TClient>?> GetAsync<TClient>(CancellationToken ct)
        where TClient : class;
}

/// <summary>A client borrowed from a connection for one processor run.</summary>
public sealed class ProcessorClient<TClient>(TClient client, string connectionName, Func<ValueTask> dispose) : IAsyncDisposable
    where TClient : class
{
    public TClient Client { get; } = client;

    public string ConnectionName { get; } = connectionName;

    public ValueTask DisposeAsync() => dispose();
}

/// <param name="MimeType">Detected by Avenvail from the content, never the client's claim.</param>
public sealed record ProcessorFile(Guid Id, string Name, string MimeType, long Size);

public sealed class ProcessorResult
{
    public List<DerivativeOutput> Derivatives { get; } = [];

    public FileFacts? Facts { get; set; }

    /// <summary>Text read from the original. Null leaves the file's text attachment unchanged.</summary>
    public TextOutput? Text { get; set; }
}

/// <summary>
/// Text read from the original, stored as a searchable text attachment named <paramref name="Name"/> and replaced
/// when the processor runs again. Empty text removes the processor's earlier attachment. Text longer than an
/// attachment allows is cut. An attachment with the same name from somewhere else is left alone.
/// </summary>
public sealed record TextOutput(string Name, string Content);

/// <summary>
/// A file made from the original. <see cref="DerivativeKinds.Thumbnail"/> is shown in the library and share
/// previews. Content types are limited to <c>image/webp</c>, <c>image/png</c> and <c>image/jpeg</c>.
/// </summary>
public sealed record DerivativeOutput(string Kind, string ContentType, byte[] Content, int? Width = null, int? Height = null);

public static class DerivativeKinds
{
    public const string Thumbnail = "thumbnail";
}

/// <summary>Facts about the original. Null leaves a fact unchanged.</summary>
/// <param name="Width">Displayed size, after any EXIF rotation.</param>
/// <param name="TakenAt">The capture time as the camera's clock showed it, with no time zone.</param>
public sealed record FileFacts(int? Width = null, int? Height = null, DateTime? TakenAt = null)
{
    /// <summary>How long a video or audio file plays.</summary>
    public TimeSpan? Duration { get; init; }

    /// <summary>A video or audio file's details, replacing earlier ones.</summary>
    public MediaDetails? Media { get; init; }
}

/// <param name="Format">The container, such as <c>mov</c> or <c>matroska</c>.</param>
/// <param name="Bitrate">Bits per second over the whole file.</param>
/// <param name="Rotation">Clockwise degrees a player turns the picture.</param>
public sealed record MediaDetails(
    string? Format = null,
    string? VideoCodec = null,
    string? AudioCodec = null,
    double? FrameRate = null,
    long? Bitrate = null,
    int? Rotation = null,
    bool? HasAudio = null,
    int? AudioChannels = null,
    int? SampleRate = null);

/// <summary>
/// Reads facts (pixel size, date taken) from content that isn't saved yet, such as an upload going through an
/// intake workflow or a working file a step made. Register it as a singleton on the plugin's services.
/// </summary>
public interface IContentInspector
{
    bool Accepts(string mimeType);

    /// <param name="content">Seekable, starting at position 0.</param>
    FileFacts? Inspect(Stream content);
}
