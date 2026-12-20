using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Plugins.Media;

/// <summary>What the media processors share: which files they take, and how worker failures become processing outcomes.</summary>
public static class MediaProcessors
{
    public const long MaxInputBytes = 4L * 1024 * 1024 * 1024;

    /// <summary>
    /// Everything for one file: reading the original, sending the largest file at the slowest rate the connection allows,
    /// and the connection's five minutes for the worker's answer.
    /// </summary>
    public static readonly TimeSpan JobTimeout = TimeSpan.FromSeconds(MaxInputBytes / Outbound.MinUploadBytesPerSecond) + TimeSpan.FromHours(1);

    public static bool Accepts(ProcessorFile file) =>
        file.Size is > 0 and <= MaxInputBytes && (file.MimeType.StartsWith("video/", StringComparison.Ordinal) || file.MimeType.StartsWith("audio/", StringComparison.Ordinal));

    /// <summary>
    /// Runs <paramref name="call"/> with the instance's media connection. A file the worker can't read fails for good;
    /// a busy or unreachable worker is retried, no sooner than it asked. Without a usable connection, or when the worker
    /// refuses the key, the file waits for one.
    /// </summary>
    public static async Task<T> RunAsync<T>(IProcessorConnections connections, string feature, ProcessorFile file, Stream content, Func<IMediaClient, OutboundFile, CancellationToken, Task<T>> call, CancellationToken ct)
    {
        await using var lease = await connections.GetAsync<IMediaClient>(feature, ct)
            ?? throw new ProcessorConnectionException("There's no media connection. Add one under Connections.");
        var outbound = new OutboundFile(file.Name, file.MimeType, content.Length, _ =>
        {
            content.Position = 0;
            return Task.FromResult<Stream>(new Borrowed(content));
        });
        try
        {
            return await call(lease.Client, outbound, ct);
        }
        catch (NodeException e) when (!ct.IsCancellationRequested)
        {
            var message = $"{e.Message} ({lease.ConnectionName})";
            if (e.Code == "connection_auth_failed")
            {
                throw lease.Unusable(message, e);
            }
            if (!e.Retryable || e.Code == "response_too_large")
            {
                throw new PermanentJobException(message, e);
            }
            throw e.RetryAfter is { } after ? new RetryJobLaterException(message, after, e) : new InvalidOperationException(message, e);
        }
    }

    /// <summary>The processor's content, lent to a request body that disposes what it opens.</summary>
    private sealed class Borrowed(Stream inner) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => inner.ReadAsync(buffer, cancellationToken);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => inner.ReadAsync(buffer, offset, count, cancellationToken);
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

/// <summary>Makes a thumbnail for videos from a frame a little way in, and for songs from their cover.</summary>
public sealed class MediaPosterProcessor(IProcessorConnections connections) : IFileProcessor
{
    public const int MaxSide = 1280;

    public string Id => "avenvail.media.poster";

    public int Version => 1;

    public ProcessorInfo Info => new("Video thumbnails", "Makes a thumbnail from a frame of each video, or from a song's cover art.", MaxInputBytes: MediaProcessors.MaxInputBytes)
    {
        Needs = MediaProcessing.CapabilityKey,
        NeedsFeature = MediaProcessing.Poster,
        Timeout = MediaProcessors.JobTimeout,
    };

    public bool Accepts(ProcessorFile file) => MediaProcessors.Accepts(file);

    public async Task<ProcessorResult> ProcessAsync(ProcessorFile file, Stream content, CancellationToken ct)
    {
        var result = new ProcessorResult();
        MediaPoster poster;
        try
        {
            poster = await MediaProcessors.RunAsync(connections, MediaProcessing.Poster, file, content, (client, outbound, token) => client.PosterAsync(outbound, MaxSide, token), ct);
        }
        catch (PermanentJobException e) when (e.InnerException is NodeException { Code: "media_no_picture" })
        {
            // Audio without a cover keeps its icon; that's an outcome, not a failure.
            return result;
        }
        result.Derivatives.Add(new DerivativeOutput(DerivativeKinds.Thumbnail, poster.ContentType, poster.Content, poster.Width, poster.Height));
        return result;
    }
}

/// <summary>Reads how long a video or audio file plays, its size, frame rate, codecs and recording time.</summary>
public sealed class MediaFactsProcessor(IProcessorConnections connections) : IFileProcessor
{
    public string Id => "avenvail.media.facts";

    public int Version => 1;

    public ProcessorInfo Info => new("Media details", "Reads the duration, size, frame rate, codecs and recording time of video and audio files.", MaxInputBytes: MediaProcessors.MaxInputBytes)
    {
        Needs = MediaProcessing.CapabilityKey,
        NeedsFeature = MediaProcessing.Probe,
        Timeout = MediaProcessors.JobTimeout,
    };

    public bool Accepts(ProcessorFile file) => MediaProcessors.Accepts(file);

    public async Task<ProcessorResult> ProcessAsync(ProcessorFile file, Stream content, CancellationToken ct)
    {
        var facts = await MediaProcessors.RunAsync(connections, MediaProcessing.Probe, file, content, (client, outbound, token) => client.ProbeAsync(outbound, token), ct);
        return new ProcessorResult { Facts = FactsOf(facts) };
    }

    internal static FileFacts FactsOf(MediaFacts facts)
    {
        var moving = facts.Video is { CoverArt: false } ? facts.Video : null;
        return new FileFacts(moving?.Width, moving?.Height, facts.CreatedAt)
        {
            Duration = facts.Duration,
            Media = new MediaDetails(facts.Format, moving?.Codec, facts.Audio?.Codec, moving?.FrameRate, facts.Bitrate, moving?.Rotation, facts.Audio is not null,
                facts.Audio?.Channels, facts.Audio?.SampleRate, moving?.PeakFrameRate),
        };
    }
}
