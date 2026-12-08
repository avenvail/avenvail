namespace Avenvail.Api.Library;

public static class LibraryServices
{
    /// <summary>The services every way into a person's library goes through: the REST endpoints and the assistant tools.</summary>
    public static IServiceCollection AddLibrary(this IServiceCollection services) => services
        .AddScoped<LibraryFiles>()
        .AddScoped<LibraryFolders>()
        .AddScoped<LibraryTags>()
        .AddScoped<LibraryFields>()
        .AddScoped<LibraryShares>()
        .AddScoped<LibraryContent>()
        .AddScoped<LibraryUploads>()
        .AddScoped<WorkflowRuns>();
}
