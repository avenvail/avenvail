namespace Avenvail.Workers.Shared;

public static class BodyReceiver
{
    /// <summary>Writes the body to scratch space, never more than it declared.</summary>
    public static async Task ReceiveAsync(Stream body, string path, long length, CancellationToken ct)
    {
        await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous);
        var total = await Upload.CopyAsync(body, file, length, ct);
        if (total > length)
        {
            throw new WorkerException(413, "input_too_large", "The body is longer than its Content-Length.");
        }
        if (total != length)
        {
            throw new WorkerException(400, "request_invalid", "The body is shorter than its Content-Length.");
        }
    }
}
