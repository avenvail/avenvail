using Microsoft.Extensions.DependencyInjection;

namespace Avenvail.Api.Library;

/// <summary>
/// Runs each library operation in a scope of its own, so it reads fresh data, leaves nothing tracked behind when it fails
/// and never touches the caller's DbContext, even when the caller reuses one scope for several calls.
/// </summary>
internal static class LibraryUnitOfWork
{
    public static async Task<T> InOwnScopeAsync<TService, T>(this IServiceScopeFactory scopes, Func<TService, Task<T>> work) where TService : notnull
    {
        await using var scope = scopes.CreateAsyncScope();
        return await work(scope.ServiceProvider.GetRequiredService<TService>());
    }
}
