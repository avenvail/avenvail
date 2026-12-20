using System.Globalization;

namespace Avenvail.Media.Worker;

/// <summary>The scratch budget for encode jobs, kept apart from the one posters, probes and audio share.</summary>
public sealed record EncodeBudget(ScratchBudget Budget);

/// <summary>
/// Checks reservations against the scratch volume's real free space, not only the configured budgets: the volume may be
/// smaller than they add up to, or shared with something else. Room reserved but not written yet counts as used.
/// </summary>
public sealed class ScratchDisk(ScratchSpace space, ScratchBudget scratch, EncodeBudget encode, Func<string, (long Free, long Total)?> measure)
{
    public static (long Free, long Total)? Measure(string path)
    {
        try
        {
            var drive = new DriveInfo(path);
            return (drive.AvailableFreeSpace, drive.TotalSize);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    public long? FreeBytes => measure(space.Path)?.Free;

    public ScratchReservation Reserve(ScratchBudget budget, long bytes, string tooLarge)
    {
        var reservation = budget.Reserve(bytes, tooLarge);
        try
        {
            Check(bytes);
            return reservation;
        }
        catch
        {
            reservation.Dispose();
            throw;
        }
    }

    private void Check(long bytes)
    {
        if (measure(space.Path) is not { } disk)
        {
            return;
        }
        if (bytes > disk.Total - WorkerSettings.DiskMargin)
        {
            throw new WorkerException(413, "input_too_large", $"The file and its result need {Mib(bytes)} MiB, more than the scratch volume holds.");
        }
        var pending = Math.Max(0, scratch.Used + encode.Budget.Used - Written());
        if (pending > disk.Free - WorkerSettings.DiskMargin)
        {
            throw new WorkerException(507, "scratch_full", $"The scratch volume has {Mib(disk.Free)} MiB free, not enough for this file and its result. Try again shortly.", retryable: true);
        }
    }

    /// <summary>
    /// What reserved files hold so far. Reports aren't reserved, and a file another request deletes while this one adds
    /// up the folder simply doesn't count.
    /// </summary>
    private long Written()
    {
        long total = 0;
        foreach (var file in new DirectoryInfo(space.Path).EnumerateFiles())
        {
            if (!MediaScratch.WorkFile().IsMatch(file.Name) || file.Name.EndsWith(".report", StringComparison.Ordinal))
            {
                continue;
            }
            try
            {
                total += file.Length;
            }
            catch (IOException)
            {
            }
        }
        return total;
    }

    private static string Mib(long bytes) => (bytes / (1024.0 * 1024)).ToString("N0", CultureInfo.InvariantCulture);
}
