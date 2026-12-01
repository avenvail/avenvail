# Writing a plugin

A plugin adds background work to Tessra: jobs that react to events, jobs on a schedule, and file processors that make previews or read details from uploaded files. Image thumbnails are themselves a plugin (`backend/plugins/Tessra.Plugins.Images`), and they use the same contracts described here.

Plugins are compiled into the server. They run with the server's full trust, so only add a plugin whose source you have reviewed. Tessra does not download or load plugins at runtime. External workers in other languages are planned separately (PROJECT.md §11).

## Project layout

1. Create a class library under `backend/plugins/`, for example `backend/plugins/Tessra.Plugins.Example/`, targeting the same .NET version as the server.
2. Reference only the contracts: `<ProjectReference Include="../../Tessra.Plugins/Tessra.Plugins.csproj" />`. Pin every package to an exact version.
3. Add a reference to your project in `backend/Tessra.Api/Tessra.Api.csproj`, add it to `Tessra.slnx`, and add its `.csproj` to the restore step in the `Dockerfile`.

Tessra finds every `ITessraPlugin` in the libraries that depend on `Tessra.Plugins`, so no registration code in the server is needed.

## The plugin class

```csharp
public sealed class ExamplePlugin : ITessraPlugin
{
    public string Id => "example.hello";

    public void Configure(ITessraPluginBuilder plugin)
    {
        plugin.AddJob<GreetJob>("example.hello.greet", maxAttempts: 3);
        plugin.OnEvent(TessraEvents.FileUploaded, "example.hello.greet");
        plugin.AddFileProcessor<ExampleProcessor>();
    }
}
```

- **Id** is lowercase, dot-separated and globally unique. Every job and processor id must start with it.
- **Configuration** for the plugin lives under `Tessra:Plugins:{Id}` (in Docker, `Tessra__Plugins__example.hello__Setting`). `plugin.Configuration` is that section.
- `Tessra:Plugins:{Id}:Enabled=false` turns a plugin off without rebuilding.
- `plugin.Services` is the server's service collection, for anything your handlers need.

## Jobs

A job handler implements `IJobHandler`. Handlers are resolved per run from a fresh dependency injection scope.

```csharp
public sealed class GreetJob(ILogger<GreetJob> logger) : IJobHandler
{
    public Task RunAsync(JobContext job, CancellationToken ct)
    {
        logger.LogInformation("Uploaded: {Payload}", job.Payload);
        return Task.CompletedTask;
    }
}
```

- **At least once.** A job can run again after a crash, a timeout or a lost lease. Write handlers so a second run does no harm.
- **Failures.** Any exception is retried with a growing delay until the job runs out of attempts, then it shows under Settings > Operations. Throw `PermanentJobException` when retrying can't help, such as invalid input.
- **Cancellation.** Honor the `CancellationToken`. It fires on timeout (default 10 minutes) and on shutdown. A job stopped by shutdown is requeued without using an attempt.
- **Events.** `OnEvent` queues the job with the event's JSON payload, which includes `fileId` or `folderId` and `ownerId`. See `TessraEvents` for the event names.
- **Schedules.** `AddRecurringJob(name, interval)` runs a job every interval, at most once a minute.

## File processors

A file processor turns one file into derivatives (such as a thumbnail) and facts (size, date taken). Tessra does the rest: it queues the processor after each upload, retries it, reads the original into a seekable stream, checks and stores the output, applies the file's access rules and lifecycle to derivatives, replaces older output, and processes existing files when the processor is new or its `Version` changes.

```csharp
public sealed class ExampleProcessor : IFileProcessor
{
    public string Id => "example.hello.preview";
    public int Version => 1;

    public bool Accepts(ProcessorFile file) => file.MimeType == "image/png";

    public Task<ProcessorResult> ProcessAsync(ProcessorFile file, Stream content, CancellationToken ct)
    {
        var result = new ProcessorResult { Facts = new FileFacts(Width: 640, Height: 480) };
        result.Derivatives.Add(new DerivativeOutput(DerivativeKinds.Thumbnail, "image/webp", bytes, 320, 240));
        return Task.FromResult(result);
    }
}
```

- `MimeType` is detected by Tessra from the bytes, never taken from the client.
- Derivatives are limited to `image/webp`, `image/png` and `image/jpeg`, 10 MiB each, one per kind. The `thumbnail` kind is what the library, the inspector, ShareX and share-link previews show. A thumbnail must not carry metadata from the original.
- A processor must never change the original, and must protect itself against hostile input: check pixel counts before decoding, and set limits on anything that can grow.
- Raise `Version` whenever the output changes; files made by an older version are processed again in the background.
- A failed processor never affects the file. The inspector shows that the preview couldn't be made and offers a retry.
- To read facts from content that isn't saved yet (an upload going through an intake workflow, a working file), also register an `IContentInspector` as a singleton on `plugin.Services`. It gets a seekable stream and must not dispose it.

## Workflow nodes

A workflow node is two classes: a **descriptor** (data the editor and validation read) and an **executor** (the code that runs a step). The built-in nodes are a plugin like any other, in `backend/plugins/Tessra.Plugins.Core`; read them for complete examples. The full contract is in [workflows.md](workflows.md#nodes).

```csharp
public void Configure(ITessraPluginBuilder plugin) => plugin.AddNode<UpperNode, UpperExecutor>();

public sealed class UpperNode : NodeDescriptor<UpperNode.Settings>
{
    public sealed record Settings(
        [property: Setting("Text"), Bindable, Required, MaxLength(1000)] string Text);

    public override string Id => "example.hello.upper";
    public override int Version => 1;
    public override NodeKind Kind => NodeKind.Transform;
    public override NodeCategory Category => NodeCategory.AiAndText;
    public override string Name => "Uppercase";
    public override IReadOnlyList<NodeOutput> Outputs => [new("text", WorkflowType.String)];
}

public sealed class UpperExecutor : INodeExecutor<UpperNode.Settings>
{
    public Task<NodeResult> ExecuteAsync(NodeContext<UpperNode.Settings> step, CancellationToken ct) =>
        Task.FromResult(NodeResult.Next(new { text = step.Settings.Text.ToUpperInvariant() }));
}
```

- **The settings record is the form.** Tessra derives the settings schema from it: `Required`, `MaxLength`, `Range` and `RegularExpression` from `System.ComponentModel.DataAnnotations`, and `Setting` (label, help), `Bindable`, `Advanced` and `Multiline` from the contracts. Nullable types may be `null`; constructor defaults are the defaults. Use `FileRef`, `FolderRef` and `TagRef` for library resources, `ContentRef` for a working file, and `JsonElement` for a value of any type (it tells a missing value, `Undefined`, from `null`).
- **Raise `Version`** when settings, outputs or ports change in a way saved workflows can't use. Old revisions keep the version they pinned.
- **Change files only through `step.Files`.** Each call is fenced by the step's lease and the run's cancellation, locks the file, and is recorded so a retry gets the first result instead of acting twice. Reaching the database directly is a review failure.
- **Fail with `NodeException(code, message, retryable)`.** Other exceptions are retried unless the node declares `RetrySafety.Unsafe`.
- **Content nodes** (`NodeKind.Content`) take a `ContentRef` setting (bindable) and return a new one. Read with `step.Content.OpenReadAsync` and write with `step.Content.CreateAsync(name, write)`; never change the input, and return the input's reference when there is nothing to do. Tessra detects the new file's type and enforces the run's working limits. `backend/plugins/Tessra.Plugins.Images/ImageNodes.cs` has examples.
- Return `NodeResult.Next(outputs)`, `NodeResult.ToPort(port, outputs)` for nodes with several ports (override `PortsFor`), `NodeResult.Wait(until)` or `NodeResult.Stop(reason)`. Outputs must be declared and are at most 64 KiB.

## Testing

Tests can load a plugin directly with `services.AddTessraPlugins(configuration, typeof(MyPlugin))` in `TessraFactory.ExtraServices`, and drive jobs with `JobRunner.ClaimAsync` and `RunAsync`. See `backend/Tessra.Tests/ProcessingTests.cs`, and `WorkflowTests.cs` for nodes.
