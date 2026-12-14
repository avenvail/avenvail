using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Avenvail.Api.Data;
using Avenvail.Api.Processing;

namespace Avenvail.Tests;

/// <summary>How many queries queuing processors costs, since uploads queue them while holding the write lock.</summary>
public sealed class ProcessingQueryTests : IDisposable
{
    private const string RunLookup = "FROM \"ProcessorRuns\"";
    private const string ConnectionLookup = "\"AllowPrivateNetwork\"";

    private readonly CommandLog _log = new();
    private readonly AvenvailFactory _factory;

    public ProcessingQueryTests() => _factory = new AvenvailFactory
    {
        Settings = new Dictionary<string, string>
        {
            ["Logging:LogLevel:Microsoft.EntityFrameworkCore.Database.Command"] = "Information",
            ["Avenvail:Jobs:Workers"] = "0",
        },
        ExtraServices = s => s.AddSingleton<ILoggerProvider>(_log),
    };

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task An_upload_queues_processors_without_looking_up_runs_or_connections()
    {
        await UploadAsync("first.png");
        _log.Commands.Clear();

        var id = await UploadAsync("second.png", 1);

        Assert.DoesNotContain(_log.Commands, c => c.Contains(RunLookup) && c.StartsWith("SELECT", StringComparison.Ordinal));
        Assert.DoesNotContain(_log.Commands, c => c.Contains(ConnectionLookup));
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        var processors = scope.ServiceProvider.GetRequiredService<FileProcessing>().Processors.Count();
        Assert.Equal(processors, await db.ProcessorRuns.CountAsync(r => r.FileId == id));
    }

    [Fact]
    public async Task Queuing_a_stored_file_again_reads_its_runs_once()
    {
        var id = await UploadAsync("again.png");
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        var processing = scope.ServiceProvider.GetRequiredService<FileProcessing>();
        var file = await db.Files.SingleAsync(f => f.Id == id);
        var before = await db.ProcessorRuns.AsNoTracking().Where(r => r.FileId == id).ToDictionaryAsync(r => r.Processor, r => r.Attempt);
        _log.Commands.Clear();

        await processing.QueueAsync(file, mode: ProcessingMode.Manual, ct: CancellationToken.None);
        await db.SaveChangesAsync();

        Assert.Single(_log.Commands, c => c.Contains(RunLookup) && c.StartsWith("SELECT", StringComparison.Ordinal));
        var after = await db.ProcessorRuns.AsNoTracking().Where(r => r.FileId == id).ToDictionaryAsync(r => r.Processor, r => r.Attempt);
        Assert.Equal(before.Keys.Order(), after.Keys.Order());
        Assert.Contains(after, r => r.Value != before[r.Key]);
    }

    [Fact]
    public async Task Queuing_one_processor_for_a_stored_file_tracks_only_its_run()
    {
        var id = await UploadAsync("one.png");
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        var processing = scope.ServiceProvider.GetRequiredService<FileProcessing>();
        Assert.True(processing.Processors.Count() > 1);
        var file = await db.Files.SingleAsync(f => f.Id == id);
        var processor = processing.Processors.First();

        await processing.QueueAsync(file, [processor], ProcessingMode.Manual, CancellationToken.None);

        var tracked = db.ChangeTracker.Entries<ProcessorRun>().Select(e => e.Entity.Processor).ToList();
        Assert.Equal([processor.Id], tracked);
        await db.SaveChangesAsync();
    }

    private async Task<Guid> UploadAsync(string name, byte extra = 0)
    {
        using var client = _factory.TokenClient();
        var png = ProcessingTests.Png(4, 4);
        var file = new ByteArrayContent(extra == 0 ? png : [.. png, extra]);
        file.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        var response = await client.PostAsync("/api/v1/uploads", new MultipartFormDataContent { { file, "file", name } });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using var scope = _factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<AvenvailDbContext>().Files
            .Where(f => f.DisplayName == name).Select(f => f.Id).SingleAsync();
    }

    private sealed class CommandLog : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Commands { get; } = new();

        public ILogger CreateLogger(string categoryName) =>
            categoryName == DbLoggerCategory.Database.Command.Name ? this : Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

        public void Dispose()
        {
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (eventId.Id == Microsoft.EntityFrameworkCore.Diagnostics.RelationalEventId.CommandExecuted.Id)
            {
                var message = formatter(state, exception);
                Commands.Enqueue(message[(message.IndexOf('\n') + 1)..].TrimStart());
            }
        }
    }
}
