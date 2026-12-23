using System.Diagnostics;
using System.Security.Claims;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Avenvail.Api.Security;
using Avenvail.Plugins.Assistant;

namespace Avenvail.Api.Assistant;

/// <summary>
/// Turns Avenvail assistant tools into MCP tools. The only code that knows the MCP SDK's tool types, so an SDK
/// upgrade never reaches a tool. Scopes are checked when listing and again on every call.
/// </summary>
public sealed class McpToolAdapter(AssistantToolRegistry registry, ILogger<McpToolAdapter> logger)
{
    public ListToolsResult List(ClaimsPrincipal? user)
    {
        var scopes = Scopes(user);
        return new ListToolsResult { Tools = [.. registry.Tools.Where(t => scopes.Contains(t.Scope)).Select(ToMcp)] };
    }

    public async ValueTask<CallToolResult> CallAsync(RequestContext<CallToolRequestParams> request, CancellationToken ct)
    {
        var name = request.Params?.Name ?? "";
        var tool = registry.Find(name) ?? throw new McpProtocolException($"Unknown tool: {name}", McpErrorCode.InvalidParams);
        var user = request.User;
        if (user is null || !Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var userId)
            || !Guid.TryParse(user.FindFirstValue(AvenvailClaims.TokenId), out var tokenId))
        {
            throw new McpProtocolException("Not signed in.", McpErrorCode.InvalidRequest);
        }

        var started = Stopwatch.StartNew();
        var outcome = "error";
        try
        {
            if (!Scopes(user).Contains(tool.Scope))
            {
                outcome = "scope_missing";
                return Error("token_scope_missing", $"This assistant token doesn't grant {tool.Scope}, which {tool.Name} needs.");
            }
            object input;
            try
            {
                var arguments = JsonSerializer.SerializeToElement(request.Params?.Arguments ?? new Dictionary<string, JsonElement>(), AssistantToolRegistry.Json);
                input = arguments.Deserialize(tool.InputType, AssistantToolRegistry.Json)
                    ?? throw new JsonException("The arguments are empty.");
            }
            catch (JsonException e)
            {
                outcome = "invalid_arguments";
                return Error("invalid_arguments", $"The arguments don't match {tool.Name}'s input schema: {e.Message}");
            }

            var instance = (IAssistantTool)request.Services!.GetRequiredService(tool.ToolType);
            object output;
            try
            {
                using (AssistantOrigin.Begin(new AssistantCause(tokenId, Scopes(user).Contains(AssistantScopes.WorkflowsRun))))
                {
                    var library = new AssistantLibrary(request.Services!, new Library.LibraryActor(userId, tokenId, Assistant: true), Scopes(user), tool);
                    output = await instance.InvokeAsync(input, new AssistantContext(userId, tokenId, request.Server.ClientInfo?.Name, library), ct);
                }
            }
            catch (AssistantToolException e)
            {
                outcome = e.Code;
                return Error(e.Code, e.Message);
            }

            var structured = JsonSerializer.SerializeToElement(output, output.GetType(), AssistantToolRegistry.Json);
            List<ContentBlock> content = [new TextContentBlock { Text = structured.GetRawText() }];
            if (output is IAssistantImageOutput { Image: { } image })
            {
                content.Add(ImageContentBlock.FromBytes(image.Data, image.MimeType));
            }
            outcome = "ok";
            return new CallToolResult { Content = content, StructuredContent = structured };
        }
        finally
        {
            logger.LogInformation("Assistant tool {Tool} called with token {TokenId}: {Outcome} in {ElapsedMs} ms",
                tool.Name, tokenId, outcome, started.ElapsedMilliseconds);
        }
    }

    private static HashSet<string> Scopes(ClaimsPrincipal? user) =>
        user?.FindAll(AvenvailClaims.Scope).Select(c => c.Value).ToHashSet(StringComparer.Ordinal) ?? [];

    private static CallToolResult Error(string code, string message) => new()
    {
        IsError = true,
        Content = [new TextContentBlock { Text = $"{code}: {message}" }],
    };

    private static Tool ToMcp(AssistantToolDescriptor t) => new()
    {
        Name = t.Name,
        Description = t.Description,
        InputSchema = t.InputSchema,
        OutputSchema = t.OutputSchema,
        Annotations = new ToolAnnotations
        {
            ReadOnlyHint = t.Effect == ToolEffect.Read,
            DestructiveHint = t.Effect == ToolEffect.Destructive,
            OpenWorldHint = t.ReachesOutside,
        },
    };
}
