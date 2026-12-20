using System.Text.RegularExpressions;
using Avenvail.Workers.Shared;

namespace Avenvail.Transcribe.Worker;

internal static partial class TranscriptionScratch
{
    public const string Folder = "avenvail-transcribe";

    public static ScratchSpace Open(string directory)
    {
        var path = Path.Combine(directory, Folder);
        return ScratchSpace.Open(path, WorkFile().IsMatch,
            $"Another transcription worker is using {path}. Give each worker its own TRANSCRIBE_SCRATCH_DIRECTORY.");
    }

    [GeneratedRegex("^[0-9a-f]{32}\\.(in|pcm)$")]
    private static partial Regex WorkFile();
}
