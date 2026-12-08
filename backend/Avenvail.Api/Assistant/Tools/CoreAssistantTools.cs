namespace Avenvail.Api.Assistant.Tools;

public static class CoreAssistantTools
{
    public static IServiceCollection AddCoreAssistantTools(this IServiceCollection services) => services
        .AddAssistantTool<SearchFilesTool>()
        .AddAssistantTool<GetFileTool>()
        .AddAssistantTool<ReadFileTextTool>()
        .AddAssistantTool<ViewFileTool>()
        .AddAssistantTool<ListFolderTool>()
        .AddAssistantTool<ListTagsTool>()
        .AddAssistantTool<ListFieldsTool>()
        .AddAssistantTool<ListSharesTool>()
        .AddAssistantTool<FindDuplicatesTool>()
        .AddAssistantTool<RenameFileTool>()
        .AddAssistantTool<MoveFilesTool>()
        .AddAssistantTool<TagFilesTool>()
        .AddAssistantTool<SetFieldTool>()
        .AddAssistantTool<TrashFilesTool>()
        .AddAssistantTool<CreateShareLinkTool>()
        .AddAssistantTool<SaveTextTool>()
        .AddAssistantTool<UploadFromUrlTool>()
        .AddAssistantTool<ListWorkflowsTool>()
        .AddAssistantTool<RunWorkflowTool>()
        .AddAssistantTool<GetWorkflowRunTool>();

    /// <summary>The core tools' registry without the rest of the app, for writing the published tool reference.</summary>
    public static AssistantToolRegistry Registry()
    {
        var services = new ServiceCollection().AddCoreAssistantTools().BuildServiceProvider();
        return new AssistantToolRegistry(services.GetServices<AssistantToolType>());
    }
}
