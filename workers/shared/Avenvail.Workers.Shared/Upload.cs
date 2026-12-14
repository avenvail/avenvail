using System.Buffers;

namespace Avenvail.Workers.Shared;

public static class Upload
{
    /// <summary>Copies a request body without writing past the reserved space. Returns the number of bytes read.</summary>
    public static async Task<long> CopyAsync(Stream body, Stream destination, long limit, CancellationToken ct)
    {
        using var buffer = MemoryPool<byte>.Shared.Rent(64 * 1024);
        long total = 0;
        int read;
        while ((read = await body.ReadAsync(buffer.Memory, ct)) > 0)
        {
            total += read;
            if (total > limit)
            {
                break;
            }
            await destination.WriteAsync(buffer.Memory[..read], ct);
        }
        return total;
    }
}
