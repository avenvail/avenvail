using System.ComponentModel.DataAnnotations;
using System.Text;
using System.Text.Json.Nodes;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Plugins.Transcription;

public sealed class TranscribeNode : NodeDescriptor<TranscribeNode.Settings>
{
    public const string NoSpeechPort = "no-speech";

    public sealed record Settings(
        [property: Setting("Connection", Placeholder = "Instance default", Help = "Leave empty to use the connection set for the instance in Processing settings."),
            Connection(SpeechTranscription.CapabilityId, SpeechTranscription.CapabilityVersion), Group("engine")] ConnectionRef? Connection = null,
        [property: Setting("Recording", Help = "The run's file unless you choose another."), Bindable, Advanced, Group("inputs")] FileRef? Target = null,
        [property: Setting("Workflow content", Help = "Transcribe content from an earlier step instead of a library file. It isn't saved as a transcript."), Bindable, Advanced, Accepts(ValueFormats.Audio, ValueFormats.Video), Group("inputs")] ContentRef? Content = null,
        [property: Setting("Language", Placeholder = "Detect it", Help = "The spoken language as a code such as en or de, when detection gets it wrong."), MaxLength(35), RegularExpression(LanguagePattern), Group("engine")] string? Language = null,
        [property: Setting("Translate to English"), Group("engine")] bool Translate = false,
        [property: Setting("Use the existing transcript", Help = "When the file already has a transcript made the same way, use it instead of transcribing again. Corrections made to it are kept.")] bool ReuseCurrent = true,
        [property: Setting("Save as the file's transcript", Help = "Keep the result with the file, where search, captions and the Transcript section find it. A transcript with corrections is never replaced.")] bool SaveToFile = true);

    /// <summary>A one-segment transcript in the stored format, so Save subtitles works in a test that doesn't transcribe.</summary>
    public const string PlaceholderSegments =
        """{"schema":1,"engine":"placeholder","language":"en","outputLanguage":"en","duration":4,"text":"Placeholder transcript.","segments":[{"id":0,"start":0,"end":4,"text":"Placeholder transcript."}]}""";

    public const string LanguagePattern = "^[A-Za-z]{2,3}(-[A-Za-z0-9]{2,8})*$";

    public override string Id => "avenvail.transcription.transcribe";
    public override int Version => 1;
    public override NodeKind Kind => NodeKind.Transform;
    public override NodeCategory Category => NodeCategory.VideoAndAudio;
    public override bool ExternalProcessing => true;
    public override DataTransmitted DataTransmitted => DataTransmitted.FileContent;
    public override RetrySafety RetrySafety => RetrySafety.Safe;
    public override ResourceClass ResourceClass => ResourceClass.Io;
    public override string Name => "Transcribe";
    public override string Description => "Turns speech in audio or video into timestamped text.";
    public override IReadOnlyDictionary<string, IReadOnlyList<string>> SuggestedNext => AfterNext("avenvail.transcription.save-subtitles", "avenvail.ai.summarize", "avenvail.core.add-attachment");
    public override string Icon => "i-lucide-audio-lines";
    public override IReadOnlyList<string> Aliases => ["Speech to text", "Transcription", "Whisper"];
    public override IReadOnlyList<string> Keywords => ["speech", "audio", "video", "voice", "meeting", "recording", "podcast", "whisper", "subtitles", "captions", "dictation"];

    public override IReadOnlyList<SettingGroup> Groups =>
    [
        new("engine", "Transcription", Collapsible: false),
        new("inputs", "Which recording?", EmptySummary: "The run's file"),
    ];

    public override IReadOnlyList<NodeOutput> Outputs =>
    [
        new("text", WorkflowType.WorkingAttachment, Sensitive: true, Label: "Text", Description: "The whole transcript as plain paragraphs, for an AI step or Add attachment. Up to 16 MiB.", MayBeEmpty: true, Format: ValueFormats.Text),
        new("segments", WorkflowType.WorkingAttachment, Sensitive: true, Label: "Segments", Description: "The transcript with its timestamps, for Save subtitles.", MayBeEmpty: true,
            Placeholder: new(PlaceholderSegments, AttachmentKind.Json), Format: ValueFormats.TranscriptSegments),
        new("language", WorkflowType.String, Description: "The spoken language, such as en.", MayBeEmpty: true, Example: "en"),
        new("outputLanguage", WorkflowType.String, Label: "Output language", Description: "The transcript's language: the spoken one, or en when translated.", MayBeEmpty: true, Example: "en"),
        new("duration", WorkflowType.Number, Label: "Duration", Description: "The recording's length in seconds.", MayBeEmpty: true, Example: "1832.5"),
        new("segmentCount", WorkflowType.Number, Label: "Segment count", Description: "How many timed parts the transcript has. 0 when the engine gives no timestamps.", Example: "412"),
        new("characters", WorkflowType.Number, Label: "Length", Description: "How many characters the text has, to compare with an AI step's input limit.", Example: "24310"),
        new("reused", WorkflowType.Boolean, Label: "Reused existing transcript", Description: "The file's transcript was used instead of transcribing again."),
    ];

    public override IReadOnlyList<string> PortsFor(JsonObject settings) => [NextPort, NoSpeechPort];

    public override bool HasEffect(JsonObject settings) =>
        settings["content"] is null && (settings["saveToFile"] is not JsonValue save || !save.TryGetValue<bool>(out var saves) || saves);

    public override IReadOnlyList<string> ConnectionFeaturesFor(string setting, JsonObject settings) =>
        setting == "connection" && settings["translate"] is JsonValue value && value.TryGetValue<bool>(out var translate) && translate ? [SpeechTranscription.Translate] : [];
}

public sealed class TranscribeExecutor(IWorkflowTranscription transcription) : INodeExecutor<TranscribeNode.Settings>
{
    public async Task<NodeResult> ExecuteAsync(NodeContext<TranscribeNode.Settings> step, CancellationToken ct)
    {
        var s = step.Settings;
        var result = await transcription.TranscribeAsync(new StepTranscriptionRequest(step.OwnerId, step.RunId, step.StepId, s.Connection,
            s.Content is null ? s.Target ?? step.Subject : null, s.Content, s.Language, s.Translate, s.ReuseCurrent, s.SaveToFile && !step.DryRun), step.Content, ct);
        var outputs = new JsonObject
        {
            ["text"] = result.Text is null ? null : System.Text.Json.JsonSerializer.SerializeToNode(result.Text, WorkflowJson.Options),
            ["segments"] = result.Segments is null ? null : System.Text.Json.JsonSerializer.SerializeToNode(result.Segments, WorkflowJson.Options),
            ["language"] = result.Language,
            ["outputLanguage"] = result.OutputLanguage,
            ["duration"] = result.Duration,
            ["segmentCount"] = result.SegmentCount,
            ["characters"] = result.Characters,
            ["reused"] = result.Reused,
        };
        if (result.NoSpeech)
        {
            step.Log(result.Reused ? "The recording was already found to have no speech." : "The recording has no speech.");
            return NodeResult.ToPort(TranscribeNode.NoSpeechPort, outputs);
        }
        step.Log(result.Reused
            ? "Used the file's existing transcript."
            : $"Transcribed {result.Characters:N0} characters{(result.HasTimings ? $" in {result.SegmentCount:N0} segments" : ", without timestamps")}.");
        return NodeResult.Next(outputs);
    }
}

public sealed class SaveSubtitlesNode : NodeDescriptor<SaveSubtitlesNode.Settings>
{
    public sealed record Settings(
        [property: Setting("Format"), Summary,
            Choice(SubtitleFormat.Srt, "SRT", Help = "Works with most players and video editors."),
            Choice(SubtitleFormat.WebVtt, "WebVTT", Help = "For web players.")] SubtitleFormat Format = SubtitleFormat.Srt,
        [property: Setting("Transcript", Help = "A Transcribe step's Segments. Leave empty to use the file's saved transcript."), Bindable, Accepts(ValueFormats.TranscriptSegments), Group("inputs")] WorkingAttachmentRef? Segments = null,
        [property: Setting("File", Help = "The run's file unless you choose another."), Bindable, Advanced, Group("inputs")] FileRef? Target = null,
        [property: Setting("Name", Placeholder = "The recording's name", Span = SettingSpan.Half), Bindable, MaxLength(255), Group("destination")] string? Name = null,
        [property: Setting("Folder", Placeholder = "The recording's folder", Span = SettingSpan.Half), Group("destination")] FolderRef? Folder = null);

    public override string Id => "avenvail.transcription.save-subtitles";
    public override int Version => 1;
    public override NodeKind Kind => NodeKind.Action;
    public override NodeCategory Category => NodeCategory.VideoAndAudio;
    public override bool InternalMutation => true;
    public override ResourceClass ResourceClass => ResourceClass.Io;
    public override string Name => "Save subtitles";
    public override string Description => "Saves a transcript as an SRT or WebVTT file.";
    public override string Details => "The subtitle file is saved next to the recording.";
    public override string Icon => "i-lucide-captions";
    public override IReadOnlyList<string> Aliases => ["Export subtitles", "Captions file"];
    public override IReadOnlyList<string> Keywords => ["srt", "vtt", "webvtt", "subtitles", "captions", "transcript"];

    public override IReadOnlyList<SettingGroup> Groups =>
    [
        new("inputs", "Which transcript?", Collapsible: false),
        new("destination", "Destination", Collapsible: false),
    ];

    public override IReadOnlyList<NodeOutput> Outputs => [new("file", WorkflowType.File, Label: "Subtitle file")];
}

public sealed class SaveSubtitlesExecutor(IWorkflowTranscription transcription) : INodeExecutor<SaveSubtitlesNode.Settings>
{
    public async Task<NodeResult> ExecuteAsync(NodeContext<SaveSubtitlesNode.Settings> step, CancellationToken ct)
    {
        var s = step.Settings;
        var target = s.Target ?? step.Subject;
        if (s.Segments is null && target is null)
        {
            throw new NodeException("target_missing", "This step has no transcript to save. Choose a Transcribe step's Segments or a file.");
        }
        var subtitles = await transcription.SubtitlesAsync(new SubtitleRequest(step.OwnerId, step.RunId, target, s.Segments, s.Format), step.Content, ct);
        var original = target is null ? null : await step.Files.GetAsync(target, ct);
        var extension = s.Format == SubtitleFormat.Srt ? "srt" : "vtt";
        var baseName = original is null ? "Transcript" : Path.GetFileNameWithoutExtension(original.Name);
        var content = await step.Content.CreateAsync($"{(baseName.Length == 0 ? "Transcript" : baseName)}.{extension}",
            async (stream, token) => await stream.WriteAsync(Encoding.UTF8.GetBytes(subtitles), token), ct);
        var folder = s.Folder ?? (original?.Folder is { } f ? new FolderRef(f.Id) : null);
        var saved = await step.Files.SaveAsync(new SaveFileRequest(new ContentRef(content.Id), s.Name, KeepExtension: true, Folder: folder), ct);
        step.Log($"Saved {saved.File.Name}.");
        return NodeResult.Next(new { file = saved.File });
    }
}
