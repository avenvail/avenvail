using System.Text.RegularExpressions;

namespace Avenvail.Media.Worker;

/// <summary>The media worker's subdirectory of <c>MEDIA_SCRATCH_DIRECTORY</c>. Only files <see cref="Work"/> writes are cleaned up.</summary>
internal static partial class MediaScratch
{
    public const string Folder = "avenvail-media";

    public static ScratchSpace Open(string directory)
    {
        var path = Path.Combine(directory, Folder);
        return ScratchSpace.Open(path, WorkFile().IsMatch,
            $"Another media worker is using {path}. Give each worker its own MEDIA_SCRATCH_DIRECTORY.");
    }

    [GeneratedRegex("^[0-9a-f]{32}\\.(in|out|in\\.report|out\\.palette)$")]
    internal static partial Regex WorkFile();
}
