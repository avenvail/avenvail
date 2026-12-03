using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Api.Workflows;

public enum StepNext
{
    /// <summary>Try again at the time given, using an attempt.</summary>
    Retry,

    /// <summary>Resume at the time given without using an attempt: a service asked to wait and nothing was done.</summary>
    Wait,

    /// <summary>Stop and ask the owner whether the outside change happened.</summary>
    Confirm,

    Fail,
}

/// <summary>What happened in one attempt of a step that failed.</summary>
/// <param name="ExternalStarted">The step began an outside change before failing.</param>
/// <param name="Keyed">The outside change carries the idempotency key and the receiver drops repeats.</param>
public sealed record StepFailure(NodeException Error, int Attempt, bool ExternalStarted, bool Keyed);

/// <summary>
/// Decides what a failed step does next. Outbound helpers only classify what happened to a request; this is the one
/// place that turns that into a retry, a wait, a confirmation or a failure.
/// </summary>
public static class StepRetry
{
    public static (StepNext Next, DateTime? At) Decide(StepFailure failure, NodeDescriptor node, TimeSpan baseDelay, TimeSpan minDelay, TimeSpan maxRetryAfter, DateTime now, double jitter = 1)
    {
        var error = failure.Error;
        var uncertain = error.Outcome switch
        {
            ExternalOutcome.Uncertain => true,
            null => error.Code is "timeout" or "unexpected_error",
            _ => false,
        };
        if (uncertain && failure.ExternalStarted && !failure.Keyed && node.RetrySafety != RetrySafety.Safe)
        {
            return (StepNext.Confirm, null);
        }
        var canRepeat = error.Outcome != ExternalOutcome.Rejected && error.Retryable;
        var wait = error.RetryAt is { } retryAt ? retryAt.UtcDateTime - now : error.RetryAfter;
        if (wait is { } after && error.Outcome is not null)
        {
            return (StepNext.Wait, now + Clamp(after, minDelay, maxRetryAfter));
        }
        if (canRepeat && failure.Attempt < node.Retry.MaxAttempts)
        {
            var delay = baseDelay * Math.Pow(2, failure.Attempt - 1) * jitter;
            return (StepNext.Retry, now + Clamp(delay, minDelay, TimeSpan.MaxValue));
        }
        return (StepNext.Fail, null);
    }

    public static TimeSpan Clamp(TimeSpan value, TimeSpan min, TimeSpan max) => value < min ? min : value > max ? max : value;
}
