using Avenvail.Api.Data;

namespace Avenvail.Api.Library;

/// <summary>
/// Runs each library operation as its own unit of work on a DbContext that callers such as the MCP server may reuse:
/// it starts from fresh reads and leaves nothing tracked behind when it fails.
/// </summary>
internal static class LibraryUnitOfWork
{
    public static async Task<LibraryResult<T>> UnitOfWorkAsync<T>(this AvenvailDbContext db, Func<Task<LibraryResult<T>>> work)
    {
        if (db.ChangeTracker.HasChanges())
        {
            throw new InvalidOperationException("Save or discard pending changes before calling a library service.");
        }
        db.ChangeTracker.Clear();
        try
        {
            var result = await work();
            if (result.Problem is not null)
            {
                db.ChangeTracker.Clear();
            }
            return result;
        }
        catch
        {
            db.ChangeTracker.Clear();
            throw;
        }
    }
}
