using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Data;
using Avenvail.Api.Files;
using Avenvail.Api.Workflows;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Api.Transcription;

/// <summary>
/// The Transcribe and Save subtitles steps' way into transcription. A step's request is a consumer of a shared job, found again
/// by run and step each time the step runs, so waiting never asks twice. Only requests made since the step started count: a
/// cancelled one ends the step, while one that failed is replaced when the step is retried.
/// </summary>
public sealed class WorkflowTranscription(AvenvailDbContext db, TranscriptionService transcription, TranscriptionProcessing processing, TranscriptStore store)
    : IWorkflowTranscription
{
    public const string TextName = "Transcript";
    public const string SegmentsName = "Transcript segments";

    /// <summary>How long a step waits before looking at its transcription again.</summary>
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(10);

    public async Task<StepTranscript> TranscribeAsync(StepTranscriptionRequest request, IWorkflowContent content, CancellationToken ct)
    {
        var working = content as WorkflowContentStore ?? throw new InvalidOperationException("Transcription needs the run's own content store.");
        var started = await db.WorkflowStepRuns.AsNoTracking().Where(s => s.RunId == request.RunId && s.StepId == request.StepId)
            .Select(s => s.StartedAt).FirstOrDefaultAsync(ct);
        var consumer = await db.Set<TranscriptionJobConsumer>().AsNoTracking()
            .Where(c => c.RunId == request.RunId && c.StepId == request.StepId && (started == null || c.CreatedAt >= started))
            .OrderByDescending(c => c.Id)
            .FirstOrDefaultAsync(ct);
        if (consumer is { DetachedAt: null })
        {
            return await FinishAsync(consumer, working, ct);
        }
        if (consumer is { Outcome: TranscriptionConsumerOutcomes.Cancelled })
        {
            throw Cancelled();
        }

        var language = string.IsNullOrWhiteSpace(request.Language) ? null : request.Language.Trim();
        var translate = request.Translate;
        Guid connectionId;
        if (request.Connection is { } chosen)
        {
            connectionId = chosen.Id;
        }
        else
        {
            var instance = await processing.InstanceAsync(ct)
                ?? throw new NodeException("transcription_connection_missing", "Choose a transcription connection, or set one for the instance in Processing settings.");
            connectionId = instance.Connection.Id;
            if (language is null && !translate)
            {
                language = instance.Options.Language;
                translate = instance.Options.Translate;
            }
        }
        Guid? fileId = null;
        Guid? itemId = null;
        if (request.Content is { } item)
        {
            itemId = item.Id;
        }
        else
        {
            fileId = (request.File ?? throw new NodeException("target_missing", "This step has no recording to transcribe. Choose a file.")).Id;
            if (!await db.Files.AnyAsync(f => f.Id == fileId && f.OwnerId == request.OwnerId && f.State == FileState.Active, ct))
            {
                throw new NodeException("file_unavailable", "The file isn't available.");
            }
        }

        if (fileId is { } id && request.ReuseCurrent && await transcription.FindCurrentAsync(id, connectionId, language, translate, ct) is { } current)
        {
            if (current.NoSpeech)
            {
                return NoSpeech(reused: true);
            }
            return await OutputsAsync(await store.ReadAsync(db, current.Transcript!, ct), reused: true, working, ct);
        }

        var ask = new TranscriptionAsk(request.OwnerId, connectionId, TranscriptionOrigin.Workflow, RequestedBy: request.OwnerId,
            FileId: fileId, RunId: request.RunId, WorkingItemId: itemId, StepId: request.StepId, Language: language, Translate: translate,
            SaveToFile: fileId is not null && request.SaveToFile && !await TranscriptionService.IsTestRunAsync(db, request.RunId, ct));
        TranscriptionTicket ticket;
        try
        {
            try
            {
                ticket = await transcription.RequestAsync(ask, ct);
            }
            catch (TranscriptionRequestException e) when (e.Code == "transcript_edited")
            {
                ticket = await transcription.RequestAsync(ask with { SaveToFile = false }, ct);
            }
        }
        catch (TranscriptionRequestException e)
        {
            throw new NodeException(e.Code, e.Message);
        }
        throw Waiting(ticket.Joined ? "Joined a transcription of the same recording that was already running." : "Transcribing.", PollInterval / 2);
    }

    private async Task<StepTranscript> FinishAsync(TranscriptionJobConsumer consumer, WorkflowContentStore working, CancellationToken ct)
    {
        var status = await transcription.StatusAsync(consumer.Id, ct) ?? throw new NodeException("transcription_interrupted", "The transcription is gone.");
        switch (status.Outcome)
        {
            case null:
                throw Waiting(status.Progress is { } progress ? "Transcribing." : "Waiting for the transcription.", PollInterval, status.Progress);
            case TranscriptionConsumerOutcomes.NoSpeech:
                return NoSpeech(reused: false);
            case TranscriptionConsumerOutcomes.Result or TranscriptionConsumerOutcomes.Saved
                or TranscriptionConsumerOutcomes.KeptEdited or TranscriptionConsumerOutcomes.Superseded:
                if (await transcription.ResultAsync(consumer.Id, ct) is not { } document)
                {
                    await transcription.DetachAsync(consumer.Id, ct);
                    throw new NodeException("transcription_interrupted", "The transcription finished, but its result is gone. Run the step again.", retryable: true);
                }
                return await OutputsAsync(document, reused: false, working, ct);
        }
        await transcription.DetachAsync(consumer.Id, ct);
        throw status.Outcome switch
        {
            TranscriptionConsumerOutcomes.SourceChanged => new NodeException("transcription_source_changed", "The file changed while it was being transcribed."),
            TranscriptionConsumerOutcomes.Cancelled or TranscriptionConsumerOutcomes.Detached => Cancelled(),
            _ => new NodeException(status.ErrorCode ?? "transcription_failed", status.Error ?? "The transcription failed."),
        };
    }

    private static NodeException Cancelled() => new("transcription_cancelled", "The transcription was cancelled.");

    private static RetryLaterException Waiting(string message, TimeSpan after, double? progress = null) =>
        new("transcription_running", message, DateTime.UtcNow + after) { Progress = progress };

    private static StepTranscript NoSpeech(bool reused) => new(true, reused, null, null, null, 0, 0, false, null, null);

    private static async Task<StepTranscript> OutputsAsync(TranscriptDocument document, bool reused, WorkflowContentStore working, CancellationToken ct)
    {
        if (document.NoSpeech)
        {
            return NoSpeech(reused);
        }
        var text = await working.CreateSystemAttachmentAsync(TextName, AttachmentKind.Text, document.Text, ct);
        var segments = await working.CreateSystemAttachmentAsync(SegmentsName, AttachmentKind.Json, System.Text.Encoding.UTF8.GetString(document.ToBytes()), ct);
        return new StepTranscript(false, reused, document.Language, document.OutputLanguage ?? document.Language, document.Duration, document.Segments.Count,
            document.Text.Length, document.HasTimings, text, segments);
    }

    public async Task<string> SubtitlesAsync(SubtitleRequest request, IWorkflowContent content, CancellationToken ct)
    {
        TranscriptDocument document;
        if (request.Segments is { } segments)
        {
            var working = content as WorkflowContentStore ?? throw new InvalidOperationException("Subtitles need the run's own content store.");
            await using var stream = await working.OpenAttachmentAsync(segments.Id, ct);
            try
            {
                document = await TranscriptDocument.ParseAsync(stream, ct);
            }
            catch (Exception e) when (e is System.Text.Json.JsonException or InvalidDataException)
            {
                throw new NodeException("transcript_invalid", "That attachment isn't a Transcribe step's Segments output.");
            }
        }
        else
        {
            var fileId = (request.File ?? throw new NodeException("target_missing", "This step has no transcript to read. Choose a file.")).Id;
            var transcript = await db.Set<Transcript>().AsNoTracking()
                .SingleOrDefaultAsync(t => t.FileId == fileId && db.Files.Any(f => f.Id == fileId && f.OwnerId == request.OwnerId && f.State == FileState.Active), ct)
                ?? throw new NodeException("transcript_missing", "The file has no transcript. Transcribe it first.");
            if (transcript.State != TranscriptState.Current)
            {
                throw new NodeException("transcript_outdated", "The file changed after its transcript was edited. Transcribe it again first.");
            }
            document = await store.ReadAsync(db, transcript, ct);
        }
        if (!document.HasTimings)
        {
            throw new NodeException("transcript_no_timings", "This transcript has no timings, so it can't be made into subtitles. Use a connection that returns timestamps.");
        }
        return request.Format == SubtitleFormat.Srt ? Subtitles.Srt(document) : Subtitles.WebVtt(document);
    }
}
