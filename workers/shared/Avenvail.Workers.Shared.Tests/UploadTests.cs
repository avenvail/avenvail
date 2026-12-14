namespace Avenvail.Workers.Shared.Tests;

public sealed class UploadTests
{
    [Fact]
    public async Task Copies_the_last_partial_buffer_without_writing_stale_bytes()
    {
        var bytes = new byte[200_003];
        new Random(42).NextBytes(bytes);
        using var output = new MemoryStream();
        Assert.Equal(bytes.Length, await Upload.CopyAsync(new MemoryStream(bytes), output, bytes.Length, default));
        Assert.Equal(bytes, output.ToArray());
    }

    [Fact]
    public async Task Stops_reading_on_overflow_and_never_writes_past_the_limit()
    {
        using var input = new MemoryStream(new byte[1_000_000]);
        using var output = new MemoryStream();
        const int limit = 100_000;
        var read = await Upload.CopyAsync(input, output, limit, default);
        Assert.InRange(read, limit + 1, input.Length - 1);
        Assert.True(output.Length <= limit);
    }
}
