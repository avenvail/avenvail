using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Avenvail.Api.Data;
using Avenvail.Api.FileData;
using Avenvail.Api.Library;
using Avenvail.Api.Security;

namespace Avenvail.Tests;

public sealed class LibraryServiceTests : IDisposable
{
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52, 1, 2, 3, 4];

    private readonly AvenvailFactory _factory = new();
    private readonly IServiceScope _scope;
    private readonly LibraryActor _owner;
    private string? _cookie;

    public LibraryServiceTests()
    {
        _scope = _factory.Services.CreateScope();
        _owner = new LibraryActor(_factory.AdminId(), null);
    }

    public void Dispose()
    {
        _scope.Dispose();
        _factory.Dispose();
    }

    private T Service<T>() where T : notnull => _scope.ServiceProvider.GetRequiredService<T>();

    private async Task<JsonElement> SessionAsync(HttpMethod method, string path, object? body = null, HttpStatusCode expected = HttpStatusCode.OK)
    {
        _cookie ??= await _factory.LoginAsync();
        using var client = _factory.AnonymousClient();
        var response = await client.SendAsync(AvenvailFactory.SameOrigin(method, path, body is null ? null : JsonContent.Create(body), _cookie));
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"{method} {path}: {(int)response.StatusCode} {text}");
        return text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone();
    }

    private async Task<Guid> UploadAsync(string fileName = "capture.png")
    {
        using var client = _factory.TokenClient(_factory.IssueToken(AvenvailClaims.UploadCreate));
        var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(Png);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        content.Add(file, "file", fileName);
        var response = await client.PostAsync("/api/v1/uploads", content);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    [Fact]
    public async Task Files_are_renamed_moved_and_trashed_with_revision_checks()
    {
        var id = await UploadAsync();
        var files = Service<LibraryFiles>();
        var detail = (await files.GetAsync(_owner, id, default)).Value!;

        var stale = await files.RenameAsync(_owner, id, "renamed.png", detail.Revision + 1, default);
        Assert.Equal("revision_conflict", stale.Problem?.Code);
        Assert.Equal(StatusCodes.Status409Conflict, stale.Problem?.Status);
        Assert.Equal("revision_required", (await files.RenameAsync(_owner, id, "renamed.png", null, default)).Problem?.Code);

        var renamed = await files.RenameAsync(_owner, id, "renamed.png", detail.Revision, default);
        Assert.Null(renamed.Problem);
        Assert.Equal("renamed.png", renamed.Value!.Name);

        var folder = (await Service<LibraryFolders>().CreateAsync(_owner, "Receipts", null, default)).Value!;
        var moved = await files.MoveAsync(_owner, id, folder.Id, renamed.Value.Revision, default);
        Assert.Equal(folder.Id, moved.Value!.FolderId);
        Assert.Equal("folder_not_found", (await files.MoveAsync(_owner, id, Guid.NewGuid(), moved.Value.Revision, default)).Problem?.Code);

        var listed = await files.ListAsync(_owner, new FileListQuery(Folder: folder.Id.ToString()), default);
        Assert.Equal([id], listed.Value!.Items.Select(i => i.Id));

        Assert.True((await files.TrashAsync(_owner, id, default)).Value);
        Assert.Equal("not_found", (await files.GetAsync(_owner, id, default)).Problem?.Code);
    }

    [Fact]
    public async Task Another_persons_files_are_not_found()
    {
        var id = await UploadAsync();
        var other = new LibraryActor(_factory.CreateUser("someone"), null);

        Assert.Equal("not_found", (await Service<LibraryFiles>().GetAsync(other, id, default)).Problem?.Code);
        Assert.Equal("not_found", (await Service<LibraryTags>().AddToFileAsync(other, id, "mine", default)).Problem?.Code);
        Assert.Equal("not_found", (await Service<LibraryShares>().CreateAsync(other, new NewShare([id]), default)).Problem?.Code);
        Assert.Empty((await Service<LibraryFiles>().ListAsync(other, new FileListQuery(), default)).Value!.Items);
    }

    [Fact]
    public async Task List_reports_invalid_queries_as_problems()
    {
        var files = Service<LibraryFiles>();

        Assert.Equal("invalid_sort", (await files.ListAsync(_owner, new FileListQuery(Sort: "random"), default)).Problem?.Code);
        Assert.Equal("invalid_type", (await files.ListAsync(_owner, new FileListQuery(Types: ["spreadsheet"]), default)).Problem?.Code);
        Assert.Equal("tag_not_found", (await files.ListAsync(_owner, new FileListQuery(Tags: [Guid.NewGuid()]), default)).Problem?.Code);
        Assert.Equal("field_filter_invalid", (await files.ListAsync(_owner, new FileListQuery(Fields: [KeyValuePair.Create("field.nope", "x")]), default)).Problem?.Code);
    }

    [Fact]
    public async Task Tags_are_added_by_name_and_removed()
    {
        var id = await UploadAsync();
        var tags = Service<LibraryTags>();

        var added = await tags.AddToFileAsync(_owner, id, "Receipts", default);
        Assert.Equal(["Receipts"], added.Value!.Tags.Select(t => t.Name));
        Assert.Equal(added.Value.Tags, (await tags.AddToFileAsync(_owner, id, "receipts", default)).Value!.Tags);
        Assert.Equal("tag_name_invalid", (await tags.AddToFileAsync(_owner, id, "a,b", default)).Problem?.Code);

        var list = await tags.ListAsync(_owner, default);
        Assert.Equal(1, Assert.Single(list.Items).FileCount);

        var removed = await tags.RemoveFromFileAsync(_owner, id, added.Value.Tags[0].Id, default);
        Assert.Empty(removed.Value!.Tags);
    }

    [Fact]
    public async Task Field_values_record_the_token_that_wrote_them()
    {
        var id = await UploadAsync();
        var fieldId = Guid.NewGuid();
        using (var db = _factory.Services.CreateScope())
        {
            var context = db.ServiceProvider.GetRequiredService<AvenvailDbContext>();
            context.Add(new FieldDefinition { Id = fieldId, OwnerId = _owner.OwnerId, Key = "amount", Label = "Amount", Type = FieldTypes.Number });
            await context.SaveChangesAsync();
        }
        var tokenId = Guid.NewGuid();
        var fields = Service<LibraryFields>();

        Assert.Equal("field_not_found", (await fields.SetAsync(_owner, id, Guid.NewGuid(), JsonValue.Create(1), default)).Problem?.Code);
        Assert.NotNull((await fields.SetAsync(_owner, id, fieldId, JsonValue.Create("lots"), default)).Problem);

        var set = await fields.SetAsync(_owner with { TokenId = tokenId }, id, fieldId, JsonValue.Create(12.5), default);
        var value = Assert.Single(set.Value!);
        Assert.Equal(12.5, value.Value!.GetValue<double>());
        Assert.Equal(ProvenanceSources.Api, value.Provenance.Source);
        Assert.Equal(tokenId, value.Provenance.TokenId);
        Assert.Equal(1, Assert.Single(await fields.ListAsync(_owner, default)).FileCount);

        Assert.Empty((await fields.SetAsync(_owner, id, fieldId, null, default)).Value!);
    }

    [Fact]
    public async Task Shares_are_created_for_files_and_listed()
    {
        var first = await UploadAsync("a.png");
        var second = await UploadAsync("b.png");
        var shares = Service<LibraryShares>();

        Assert.Equal("share_invalid", (await shares.CreateAsync(_owner, new NewShare(), default)).Problem?.Code);
        Assert.Equal("expiry_in_past", (await shares.CreateAsync(_owner, new NewShare([first], ExpiresAt: DateTime.UtcNow.AddDays(-1)), default)).Problem?.Code);

        var single = (await shares.CreateAsync(_owner, new NewShare([first], Name: "Client"), default)).Value!;
        Assert.Equal("file", single.Kind);
        Assert.Equal("Client", single.Name);
        var both = (await shares.CreateAsync(_owner, new NewShare([first, second], Password: "correct horse"), default)).Value!;
        Assert.Equal("files", both.Kind);
        Assert.True(both.HasPassword);

        Assert.Equal([single.Id], (await shares.ForFileAsync(_owner, first, default)).Value!.Select(s => s.Id));
        var page = (await shares.ListAsync(_owner, new ShareListQueryRequest(File: first), default)).Value!;
        Assert.Equal(2, page.Counts.Active);
        Assert.Equal("invalid_sort", (await shares.ListAsync(_owner, new ShareListQueryRequest(Sort: "random"), default)).Problem?.Code);
    }

    [Fact]
    public async Task Running_a_missing_workflow_is_not_found()
    {
        var result = await Service<WorkflowRuns>().RunOnFilesAsync(_owner, Guid.NewGuid(), [Guid.NewGuid()], default);
        Assert.Equal("workflow_not_found", result.Problem?.Code);
        Assert.Equal(StatusCodes.Status404NotFound, result.Problem?.Status);
    }

    private async Task<Guid> FieldAsync(string label)
    {
        var fieldId = Guid.NewGuid();
        using var scope = _factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        context.Add(new FieldDefinition { Id = fieldId, OwnerId = _owner.OwnerId, Key = $"k{fieldId:N}", Label = label, Type = FieldTypes.Number });
        await context.SaveChangesAsync();
        return fieldId;
    }

    [Fact]
    public async Task Library_calls_leave_the_callers_context_alone()
    {
        var id = await UploadAsync();
        var fieldId = await FieldAsync("Amount");
        var db = Service<AvenvailDbContext>();
        var field = await db.Set<FieldDefinition>().SingleAsync(f => f.Id == fieldId);
        db.OutboxEvents.Add(new OutboxEvent { Type = "test.pending", Payload = "{}" });

        Assert.Null((await Service<LibraryFiles>().GetAsync(_owner, id, default)).Problem);
        Assert.NotNull((await Service<LibraryFields>().SetAsync(_owner, id, fieldId, JsonValue.Create("lots"), default)).Problem);
        Assert.Null((await Service<LibraryFolders>().CreateAsync(_owner, "Receipts", null, default)).Problem);

        field.Label = "Total";
        Assert.Equal(2, await db.SaveChangesAsync());
        using var check = _factory.Services.CreateScope();
        Assert.Equal("Total", (await check.ServiceProvider.GetRequiredService<AvenvailDbContext>().Set<FieldDefinition>().SingleAsync(f => f.Id == fieldId)).Label);
    }

    [Fact]
    public async Task A_reused_service_lists_fields_renamed_elsewhere()
    {
        var fieldId = await FieldAsync("Amount");
        var fields = Service<LibraryFields>();
        Assert.Equal("Amount", Assert.Single(await fields.ListAsync(_owner, default)).Label);

        using (var other = _factory.Services.CreateScope())
        {
            var context = other.ServiceProvider.GetRequiredService<AvenvailDbContext>();
            (await context.Set<FieldDefinition>().SingleAsync(f => f.Id == fieldId)).Label = "Total";
            await context.SaveChangesAsync();
        }

        Assert.Equal("Total", Assert.Single(await fields.ListAsync(_owner, default)).Label);
    }

    [Fact]
    public async Task A_reused_service_sees_a_workflow_disabled_elsewhere()
    {
        var file = await UploadAsync();
        var definition = new JsonObject
        {
            ["schemaVersion"] = 1,
            ["kind"] = "library",
            ["trigger"] = new JsonObject { ["type"] = "avenvail.core.manual@1" },
            ["steps"] = new JsonArray(new JsonObject
            {
                ["id"] = "tag",
                ["type"] = "avenvail.core.add-tags@1",
                ["settings"] = new JsonObject { ["names"] = new JsonArray("checked") },
            }),
            ["edges"] = new JsonArray(new JsonObject { ["from"] = "trigger", ["to"] = "tag" }),
        };
        var workflow = (await SessionAsync(HttpMethod.Post, "/api/v1/workflows", new { name = "Check", definition }, HttpStatusCode.Created)).GetProperty("id").GetGuid();
        await SessionAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/publish");
        await SessionAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/enable");

        var runs = Service<WorkflowRuns>();
        Assert.Single((await runs.RunOnFilesAsync(_owner, workflow, [file], default)).Value!.Runs);

        await SessionAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/disable", new { });
        Assert.Equal("workflow_disabled", (await runs.RunOnFilesAsync(_owner, workflow, [file], default)).Problem?.Code);
    }

    [Fact]
    public async Task A_reused_service_reads_the_latest_file()
    {
        var id = await UploadAsync();
        var files = Service<LibraryFiles>();
        var before = (await files.GetAsync(_owner, id, default)).Value!;

        using (var other = _factory.Services.CreateScope())
        {
            var renamed = await other.ServiceProvider.GetRequiredService<LibraryFiles>().RenameAsync(_owner, id, "elsewhere.png", before.Revision, default);
            Assert.Null(renamed.Problem);
        }

        var after = (await files.GetAsync(_owner, id, default)).Value!;
        Assert.Equal("elsewhere.png", after.Name);
        Assert.Equal(before.Revision + 1, after.Revision);
        Assert.Null((await files.RenameAsync(_owner, id, "again.png", after.Revision, default)).Problem);
    }

    [Fact]
    public void Results_become_problem_responses_or_values()
    {
        LibraryResult<string> ok = "value";
        LibraryResult<string> failed = LibraryProblems.TagNotFound;

        Assert.Equal("value", ok.Value);
        Assert.Null(ok.Problem);
        Assert.Equal("tag_not_found", failed.Problem?.Code);
        Assert.IsType<Ok<string>>(ok.ToHttp(Results.Ok));
        Assert.IsType<ProblemHttpResult>(failed.ToHttp(Results.Ok));
    }
}
