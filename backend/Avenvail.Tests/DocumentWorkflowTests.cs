using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.FileData;

namespace Avenvail.Tests;

/// <summary>The Read document text step.</summary>
public sealed partial class AiWorkflowTests
{
    private async Task<Guid> UploadDocumentAsync(byte[] bytes, string name, Guid? folder = null, bool drain = true)
    {
        var upload = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        upload.Add(file, "file", name);
        using var tokenClient = _factory.TokenClient();
        var uploaded = await (await tokenClient.PostAsync(folder is null ? "/api/v1/uploads" : $"/api/v1/uploads?folderId={folder}", upload)).Content.ReadFromJsonAsync<JsonElement>();
        if (drain)
        {
            await DrainAsync();
        }
        return uploaded.GetProperty("id").GetGuid();
    }

    private async Task<JsonElement> ReadTextRunAsync(Guid file)
    {
        var steps = new JsonArray(
            new JsonObject { ["id"] = "load", ["type"] = "avenvail.core.load-content@1", ["settings"] = new JsonObject() },
            new JsonObject { ["id"] = "ai", ["type"] = "avenvail.documents.read-text@1", ["settings"] = new JsonObject { ["content"] = new JsonObject { ["ref"] = "steps.load.content" } } },
            new JsonObject { ["id"] = "store", ["type"] = "avenvail.core.add-attachment@1", ["settings"] = new JsonObject { ["name"] = "Contract text", ["content"] = new JsonObject { ["ref"] = "steps.ai.text" } } });
        var workflow = await WorkflowAsync($"Docs {Guid.NewGuid():N}"[..12], steps, new JsonArray(new JsonObject { ["from"] = "load", ["to"] = "ai" }, new JsonObject { ["from"] = "ai", ["to"] = "store" }));
        return await StartAsync(workflow, file);
    }

    [Fact]
    public async Task Read_document_text_gives_the_text_to_later_steps()
    {
        var file = await UploadDocumentAsync(TestDocuments.Word("Contract between Ada and Brendan", "Signed in Berlin"), "contract.docx");

        var run = await ReadTextRunAsync(file);

        Assert.Equal("succeeded", run.GetProperty("run").GetProperty("state").GetString());
        var outputs = Outputs(run);
        Assert.True(outputs.GetProperty("hasText").GetBoolean());
        Assert.Equal("Contract between Ada and Brendan\nSigned in Berlin", outputs.GetProperty("preview").GetString());
        Assert.Equal("word", outputs.GetProperty("document").GetProperty("format").GetString());
        Assert.False(outputs.GetProperty("document").GetProperty("truncated").GetBoolean());
        var stored = await WithDbAsync(db => db.Set<Attachment>().SingleAsync(a => a.FileId == file && a.Name == "Contract text"));
        Assert.Equal("avenvail.documents.read-text", SearchIndex.ContentFrom(stored.Provenance));
    }

    [Fact]
    public async Task Read_document_text_takes_the_no_text_path_for_a_scanned_pdf()
    {
        var file = await UploadDocumentAsync(TestDocuments.Pdf(""), "scan.pdf");

        var run = await ReadTextRunAsync(file);

        Assert.Equal("succeeded", run.GetProperty("run").GetProperty("state").GetString());
        Assert.Equal("no-text", Step(run).GetProperty("port").GetString());
        Assert.False(Outputs(run).GetProperty("hasText").GetBoolean());
        Assert.False(await WithDbAsync(db => db.Set<Attachment>().AnyAsync(a => a.FileId == file)));
    }

    [Fact]
    public async Task Read_document_text_refuses_images()
    {
        var file = await UploadAsync(png: true);

        var run = await ReadTextRunAsync(file);

        Assert.Equal("document_unsupported", Step(run).GetProperty("errorCode").GetString());
    }
}
