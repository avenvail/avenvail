using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Avenvail.Workers.Shared.Tests;

public sealed class WorkerInfrastructureTests
{
    [Theory]
    [InlineData("/health", null, "secret", 200)]
    [InlineData("/v1/jobs", null, null, 200)]
    [InlineData("/v1/jobs", "Bearer secret", "secret", 200)]
    [InlineData("/v1/jobs", "Bearer wrong", "secret", 401)]
    [InlineData("/v1/jobs", null, "secret", 401)]
    public async Task BearerAuthProtectsVersionedEndpoints(string path, string? header, string? secret, int status)
    {
        using var services = new ServiceCollection().AddOptions().BuildServiceProvider();
        var app = new ApplicationBuilder(services);
        app.UseWorkerProtocol(secret, "TEST_TOKEN");
        app.Run(context => context.Response.WriteAsync("ok"));
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Path = path;
        context.Request.Headers.Authorization = header;
        using var body = new MemoryStream();
        context.Response.Body = body;

        await app.Build()(context);

        Assert.Equal(status, context.Response.StatusCode);
        Assert.False(context.Response.Headers.ContainsKey("Retry-After"));
        if (status == 401)
        {
            using var json = JsonDocument.Parse(body.ToArray());
            var error = json.RootElement.GetProperty("error");
            Assert.Equal("unauthorized", error.GetProperty("code").GetString());
            Assert.Contains("TEST_TOKEN", error.GetProperty("message").GetString());
            Assert.False(error.GetProperty("retryable").GetBoolean());
        }
    }

    [Fact]
    public async Task RetryableFailuresKeepTheirStatusAndRetryHeader()
    {
        using var services = new ServiceCollection().AddOptions().BuildServiceProvider();
        var app = new ApplicationBuilder(services);
        app.UseWorkerProtocol(null, "TEST_TOKEN");
        app.Run(_ => throw new WorkerException(507, "scratch_full", "Full", retryable: true));
        var context = new DefaultHttpContext { RequestServices = services };
        using var body = new MemoryStream();
        context.Response.Body = body;

        await app.Build()(context);

        Assert.Equal(507, context.Response.StatusCode);
        Assert.Equal("10", context.Response.Headers.RetryAfter.ToString());
        Assert.Equal(new ErrorBody(new ErrorDetail("scratch_full", "Full", true)),
            JsonSerializer.Deserialize<ErrorBody>(body.ToArray(), JsonSerializerOptions.Web));
    }

    [Fact]
    public void ReservationsDistinguishPermanentAndTemporaryLimitsAndReleaseOnce()
    {
        var budget = new ScratchBudget(10);
        var tooLarge = Assert.Throws<WorkerException>(() => budget.Reserve(11, "Too large"));
        Assert.Equal(413, tooLarge.Status);
        Assert.False(tooLarge.Retryable);
        var first = budget.Reserve(6, "Too large");
        using var second = budget.Reserve(4, "Too large");
        var full = Assert.Throws<WorkerException>(() => budget.Reserve(1, "Too large"));
        Assert.Equal(507, full.Status);
        Assert.True(full.Retryable);
        Assert.Equal(10, budget.Used);
        first.Dispose();
        first.Dispose();
        Assert.Equal(4, budget.Used);
    }

    [Fact]
    public void ReservationsShrinkButNeverGrow()
    {
        var budget = new ScratchBudget(10);
        var reservation = budget.Reserve(8, "Too large");

        reservation.ShrinkTo(3);
        reservation.ShrinkTo(5);
        Assert.Equal((3, 3), (reservation.Bytes, budget.Used));
        reservation.Dispose();
        reservation.ShrinkTo(0);
        Assert.Equal(0, budget.Used);
    }

    [Theory]
    [InlineData(81919, 400, "request_invalid")]
    [InlineData(81921, 413, "input_too_large")]
    public async Task UploadMustMatchDeclaredLength(int size, int status, string code)
    {
        var path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        try
        {
            using var body = new MemoryStream(new byte[size]);
            var error = await Assert.ThrowsAsync<WorkerException>(() => BodyReceiver.ReceiveAsync(body, path, 81920, default));
            Assert.Equal(status, error.Status);
            Assert.Equal(code, error.Code);
            Assert.True(new FileInfo(path).Length <= 81920);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
