namespace Avenvail.Workers.Shared;

public sealed record ErrorBody(ErrorDetail Error);

public sealed record ErrorDetail(string Code, string Message, bool Retryable);

public sealed class WorkerException(int status, string code, string message, bool retryable = false) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
    public bool Retryable { get; } = retryable;

    public ErrorDetail Detail => new(Code, Message, Retryable);
}
