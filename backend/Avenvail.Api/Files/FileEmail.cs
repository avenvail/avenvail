using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Data;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Api.Files;

/// <summary>
/// The email a file came from. Only for the file's owner: never return it from share pages, share links or any endpoint
/// someone else can reach. It's deleted with the file.
/// </summary>
public sealed class FileEmail
{
    /// <summary>Longest text kept per value. Senders decide how long theirs are.</summary>
    public const int MaxTextLength = 1000;

    public Guid FileId { get; init; }
    public Guid OwnerId { get; init; }

    /// <summary>
    /// The hash of the original message. Files from one email share it, and the saved original is the owner's file whose
    /// content has this hash, whether it was saved before or after them.
    /// </summary>
    public required byte[] Sha256 { get; init; }

    /// <summary>The sender's address, which can be faked.</summary>
    public string? From { get; init; }
    public string? FromName { get; init; }
    public required string Subject { get; init; }

    /// <summary>When the mailbox received the email, or the date the sender wrote when it didn't come from a mailbox.</summary>
    public DateTime? Date { get; init; }
    public string? MessageId { get; init; }

    public FileEmail For(Guid fileId) => new()
    {
        FileId = fileId,
        OwnerId = OwnerId,
        Sha256 = Sha256,
        From = From,
        FromName = FromName,
        Subject = Subject,
        Date = Date,
        MessageId = MessageId,
    };

    public SourceEmail ToValue() => new(From, FromName, Subject, Date, MessageId);

    public static void Configure(ModelBuilder model) => model.Entity<FileEmail>(e =>
    {
        e.ToTable("FileEmails");
        e.HasKey(x => x.FileId);
        e.HasOne<StoredFile>().WithOne().HasForeignKey<FileEmail>(x => x.FileId).OnDelete(DeleteBehavior.Cascade);
        e.Property(x => x.From).HasMaxLength(MaxTextLength);
        e.Property(x => x.FromName).HasMaxLength(MaxTextLength);
        e.Property(x => x.Subject).HasMaxLength(MaxTextLength);
        e.Property(x => x.MessageId).HasMaxLength(MaxTextLength);
        e.HasIndex(x => new { x.OwnerId, x.Sha256 });
    });
}
