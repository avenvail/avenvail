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

    /// <param name="content">The original bytes, read-only and seekable, starting at position 0. Avenvail disposes it.</param>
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

    /// <summary>
    /// The longest one file may take, reading the original included, or null for the default of five minutes. Raise it for
    /// processors that send large files to a service.
    /// </summary>
    public TimeSpan? Timeout { get; init; }

    /// <summary>
    /// An administrator picks the connection on the Processing settings page instead of Avenvail using the oldest one. Until
    /// one is picked, files wait for a connection; another connection is never used in its place.
    /// </summary>
    public bool ConnectionChoice { get; init; }
}

/// <summary>
/// Connections for processors, which run for the whole instance rather than for one user. Avenvail uses the oldest
/// connection an administrator owns that provides the capability and whose last test didn't fail, the same rule that
/// decides whether the processor counts as connected. Register nothing: inject it.
/// </summary>
public interface IProcessorConnections
{
    /// <summary>
    /// A client for <typeparamref name="TClient"/>'s capability, from a connection that offers <paramref name="feature"/> when one
    /// is named, or null when no administrator has a usable one. Dispose it when done.
    /// </summary>
    Task<ProcessorClient<TClient>?> GetAsync<TClient>(string? feature, CancellationToken ct)
        where TClient : class;
}

/// <summary>A client borrowed from a connection for one processor run.</summary>
public sealed class ProcessorClient<TClient>(TClient client, Guid connectionId, int revision, string connectionName, Func<ValueTask> dispose) : IAsyncDisposable
    where TClient : class
{
    public TClient Client { get; } = client;

    public string ConnectionName { get; } = connectionName;

    /// <summary>
    /// The failure to throw when the service refuses the connection itself, such as a wrong key, rather than the file. The
    /// connection is marked as failing its test, and the file waits for a working connection instead of failing.
    /// </summary>
    public ProcessorConnectionException Unusable(string message, Exception? inner = null) => new(message, connectionId, revision, inner);

    public ValueTask DisposeAsync() => dispose();
}

/// <summary>
/// The processor couldn't use a connection, or had none. The file is skipped as waiting for a connection, and processed
/// again once an administrator adds or fixes one. Get one from <see cref="ProcessorClient{TClient}.Unusable"/>, or create
/// one without a connection when <see cref="IProcessorConnections.GetAsync"/> returned none.
/// </summary>
public sealed class ProcessorConnectionException(string message, Guid? connectionId = null, int revision = 0, Exception? inner = null) : Exception(message, inner)
{
    public Guid? ConnectionId { get; } = connectionId;

    public int Revision { get; } = revision;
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
/// <param name="PeakFrameRate">The most frames any one second shows; null for files read before 0.17.</param>
public sealed record MediaDetails(
    string? Format = null,
    string? VideoCodec = null,
    string? AudioCodec = null,
    double? FrameRate = null,
    long? Bitrate = null,
    int? Rotation = null,
    bool? HasAudio = null,
    int? AudioChannels = null,
    int? SampleRate = null,
    double? PeakFrameRate = null);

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
