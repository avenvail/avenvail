using System.Globalization;
using Avenvail.Api.Configuration;
using Avenvail.Api.Connections;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Documents;
using Avenvail.Plugins.Workflows;
using Microsoft.Extensions.Options;

namespace Avenvail.Api.Workflows;

/// <summary>
/// Reads a mailbox for its owner while they build a workflow: what the trigger's filters would match, and one email to
/// test with. It starts nothing and stores nothing, and knows nothing of the workflow's place in the folder.
/// </summary>
public sealed class MailboxReader(ConnectionService connections, IOptions<AvenvailOptions> options)
{
    public const int PreviewSize = 50;

    private static readonly TimeSpan PreviewTimeout = TimeSpan.FromSeconds(60);

    /// <summary>A previewed email. <paramref name="Key"/> ties it to the workflow, mailbox and folder it was listed for.</summary>
    public sealed record EmailId(InboxPosition Position, DateTime? ReceivedAt, Guid Key)
    {
        public override string ToString() => string.Create(CultureInfo.InvariantCulture,
            $"{Position.Validity}.{Position.Uid}.{(ReceivedAt is { } at ? new DateTimeOffset(at).ToUnixTimeMilliseconds() : "")}.{Key:N}");

        public static EmailId? Parse(string text)
        {
            if (text.Split('.') is not [var validity, var uid, var received, var key]
                || !uint.TryParse(validity, NumberStyles.None, CultureInfo.InvariantCulture, out var v)
                || !uint.TryParse(uid, NumberStyles.None, CultureInfo.InvariantCulture, out var u)
                || !Guid.TryParseExact(key, "N", out var k))
            {
                return null;
            }
            if (received.Length == 0)
            {
                return new EmailId(new InboxPosition(v, u), null, k);
            }
            return long.TryParse(received, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var ms)
                && ms >= DateTimeOffset.MinValue.ToUnixTimeMilliseconds() && ms <= DateTimeOffset.MaxValue.ToUnixTimeMilliseconds()
                ? new EmailId(new InboxPosition(v, u), DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime, k)
                : null;
        }
    }

    /// <param name="Message">Null when the server can't give its headers.</param>
    /// <param name="Attachments">Null when the server can't tell.</param>
    /// <param name="OwnEmail">This Avenvail server sent it, so it never starts a run.</param>
    public sealed record Previewed(
        EmailId Id, InboxHeaders? Message, IReadOnlyList<EmailAttachment>? Attachments, IReadOnlyList<(EmailFilter Filter, bool? Passes)> Filters, bool OwnEmail, bool TooLarge);

    /// <summary>The folder's most recent emails, newest first, and how each fares with the filters.</summary>
    /// <exception cref="NodeException">The mailbox or the folder can't be read.</exception>
    /// <exception cref="RetryLaterException">The connection reached one of its limits.</exception>
    public async Task<IReadOnlyList<Previewed>> PreviewAsync(Workflow workflow, EmailReceivedTrigger.Settings settings, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(PreviewTimeout);
        try
        {
            return await OpenAsync(workflow, settings, async (client, serverMark) =>
            {
                var folder = settings.Folder.Trim();
                var page = await client.ReadRecentAsync(folder, PreviewSize, limit.Token);
                EmailId Id(InboxPosition position, DateTime? receivedAt) => new(position, receivedAt, MailboxCheckJob.EventId(workflow.Id, settings.Connection.Id, client.Account, folder, position));
                return (IReadOnlyList<Previewed>)[.. page.Messages
                    .Select(m =>
                    {
                        var attachments = m.Body is { } body ? EmailReader.Attachments(body) : null;
                        return new Previewed(Id(m.Position, m.ReceivedAt?.UtcDateTime), m, attachments, EmailReceivedTrigger.Explain(settings, m, attachments),
                            m.ServerMark == serverMark, m.Size > options.Value.Workflows.EmailMaxMessageBytes);
                    })
                    .Concat(page.Unreadable.Select(p => new Previewed(Id(p, null), null, null, [], false, false)))
                    .OrderByDescending(p => p.Id.Position.Uid)];
            }, ct);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new NodeException("connection_timeout", "The mail server didn't answer in time.");
        }
    }

    /// <summary>Copies a previewed email. Fails when the trigger reads another mailbox or folder by now, where its number means something else.</summary>
    public Task CopyAsync(Workflow workflow, EmailReceivedTrigger.Settings settings, EmailId id, Stream destination, CancellationToken ct) =>
        OpenAsync(workflow, settings, (client, _) =>
        {
            var folder = settings.Folder.Trim();
            return MailboxCheckJob.EventId(workflow.Id, settings.Connection.Id, client.Account, folder, id.Position) == id.Key
                ? client.CopyMessageAsync(folder, id.Position, destination, options.Value.Workflows.EmailMaxMessageBytes, ct)
                : throw new NodeException("test_email_changed", "The trigger reads another mailbox or folder now. Choose the email from the list again.");
        }, ct);

    private async Task<T> OpenAsync<T>(Workflow workflow, EmailReceivedTrigger.Settings settings, Func<IEmailInboxClient, string, Task<T>> read, CancellationToken ct)
    {
        if (await connections.EntityAsync(workflow.OwnerId, settings.Connection.Id, ct) is not { } entity
            || await connections.ResolveAsync(entity, ct) is not { } resolved
            || !ConnectionService.Offers(resolved.Type, entity, EmailInbox.CapabilityKey))
        {
            throw new NodeException("connection_unavailable", "The connection can't be used right now.");
        }
        await using var lease = ConnectionClientLease.Create(connections, resolved, connections.Registry.Capability(EmailInbox.CapabilityKey)!);
        try
        {
            return await read((IEmailInboxClient)lease.Client, resolved.ServerMark);
        }
        catch (NodeException e)
        {
            throw new NodeException(e.Code, Redactor.Redact(e.Message, resolved.Secrets), e.Retryable);
        }
    }
}
