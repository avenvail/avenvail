namespace Avenvail.Media.Worker;

/// <param name="Processing">Files being worked on at once.</param>
/// <param name="Uploads">Files being received at once.</param>
public sealed record Slots(SemaphoreSlim Processing, SemaphoreSlim Uploads);

/// <summary>
/// One request's file on scratch space. Admission happens in order: the declared size must fit the input limit, the
/// scratch budget must have room for it and the output, an upload slot must be free right away, and then a processing
/// slot within the queue time. Anything refused is refused before the body is read. Disposing deletes the files.
/// </summary>
internal sealed class Work : IAsyncDisposable
{
    private readonly IDisposable _reservation;
    private readonly CancellationTokenSource _deadline;
    private readonly SemaphoreSlim? _processing;

    private Work(string input, string output, long length, IDisposable reservation, CancellationTokenSource deadline, SemaphoreSlim? processing)
    {
        Input = input;
        Output = output;
        Length = length;
        _reservation = reservation;
        _deadline = deadline;
        _processing = processing;
    }

    public string Input { get; }

    public string Output { get; }

    public long Length { get; }

    /// <summary>Cancelled when the caller goes away or the worker's time limit passes.</summary>
    public CancellationToken Token => _deadline.Token;

    public static async Task<Work> StartAsync(HttpContext context, WorkerSettings settings, ScratchBudget scratch, Slots slots, long outputBytes)
    {
        var aborted = context.RequestAborted;
        var length = context.Request.ContentLength ?? throw new MediaException(411, "length_required", "Send the file's size as Content-Length.");
        if (length <= 0)
        {
            throw new MediaException(400, "request_invalid", "Send the file as the request body.");
        }
        if (length > settings.MaxInputBytes)
        {
            throw new MediaException(413, "input_too_large", $"The file is larger than this worker's limit of {settings.MaxInputBytes / (1024.0 * 1024):0.#} MiB.");
        }
        var reservation = scratch.Reserve(length + outputBytes);
        var id = Guid.NewGuid().ToString("N");
        var input = Path.Combine(settings.ScratchDirectory, id + ".in");
        var output = Path.Combine(settings.ScratchDirectory, id + ".out");
        CancellationTokenSource? deadline = null;
        try
        {
            if (!slots.Uploads.Wait(0, aborted))
            {
                throw new MediaException(429, "busy", "The worker is receiving as many files as it takes at once. Try again shortly.", retryable: true);
            }
            try
            {
                await ReceiveAsync(context.Request.Body, input, length, aborted);
            }
            finally
            {
                slots.Uploads.Release();
            }
            var acquired = await slots.Processing.WaitAsync(settings.QueueTimeout, aborted);
            if (!acquired)
            {
                throw new MediaException(429, "busy", "The worker is busy. Try again shortly.", retryable: true);
            }
            deadline = CancellationTokenSource.CreateLinkedTokenSource(aborted);
            deadline.CancelAfter(settings.Timeout);
            return new Work(input, output, length, reservation, deadline, slots.Processing);
        }
        catch
        {
            deadline?.Dispose();
            Delete(input);
            reservation.Dispose();
            throw;
        }
    }

    /// <summary>Writes the body to scratch space, never more than it declared.</summary>
    internal static async Task ReceiveAsync(Stream body, string path, long length, CancellationToken ct)
    {
        await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous);
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await body.ReadAsync(buffer, ct)) > 0)
        {
            total += read;
            if (total > length)
            {
                throw new MediaException(413, "input_too_large", "The body is longer than its Content-Length.");
            }
            await file.WriteAsync(buffer.AsMemory(0, read), ct);
        }
        if (total != length)
        {
            throw new MediaException(400, "request_invalid", "The body is shorter than its Content-Length.");
        }
    }

    public ValueTask DisposeAsync()
    {
        Delete(Input);
        Delete(Output);
        _deadline.Dispose();
        _processing?.Release();
        _reservation.Dispose();
        return ValueTask.CompletedTask;
    }

    private static void Delete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
    }
}
