namespace Avenvail.Api.Maintenance;

/// <summary>
/// Exclusive lock on the data directory, held by the server for its lifetime and by restore.
/// Two processes cannot both hold it, so a restore cannot run under a live server and two
/// servers cannot share one SQLite database.
/// </summary>
public sealed class DataDirectoryLock : IDisposable
{
    public const string FileName = "avenvail.lock";

    private readonly FileStream _stream;

    private DataDirectoryLock(FileStream stream) => _stream = stream;

    public static DataDirectoryLock Acquire(string dataDir, string heldMessage)
    {
        try
        {
            return new DataDirectoryLock(new FileStream(Path.Combine(dataDir, FileName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
        }
        catch (IOException e)
        {
            throw new DataDirectoryLockedException(heldMessage, e);
        }
    }

    public void Dispose() => _stream.Dispose();
}

public sealed class DataDirectoryLockedException(string message, Exception inner) : Exception(message, inner);
