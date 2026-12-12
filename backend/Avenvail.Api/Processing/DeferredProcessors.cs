using Avenvail.Api.Data;
using Avenvail.Plugins;

namespace Avenvail.Api.Processing;

/// <summary>
/// A processor whose work runs somewhere else and finishes later, such as transcription. Its job starts the work, then checks
/// back without holding a worker slot until the work ends, so the file counts as processing until then.
/// </summary>
public interface IDeferredFileProcessor : IFileProcessor
{
    /// <summary>Starts the work for the run's attempt, or reports how the work it started is doing.</summary>
    Task<DeferredStep> AdvanceAsync(DeferredRun run, CancellationToken ct);

    /// <summary>The attempt no longer counts, such as after new content or the file going to Trash: stop what it started.</summary>
    Task AbandonAsync(Guid fileId, Guid attempt, IServiceProvider services, CancellationToken ct);
}

/// <param name="Services">The job's scoped services.</param>
public sealed record DeferredRun(StoredFile File, Guid Attempt, ProcessingMode Mode, EffectiveProcessorSetting Setting, IServiceProvider Services);

public abstract record DeferredStep
{
    /// <summary>Not finished: check again after <paramref name="After"/>.</summary>
    public sealed record Wait(TimeSpan After, string Reason) : DeferredStep;

    public sealed record Succeeded : DeferredStep;

    public sealed record Skipped(string Reason) : DeferredStep;

    /// <param name="Kind">One of <see cref="ProcessorErrorKinds"/>.</param>
    public sealed record Failed(string Error, string Kind) : DeferredStep;
}
