using System.Text;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Workflows;
using MimeKit;

namespace Avenvail.Plugins.Documents;

/// <param name="From">The senders' addresses, in the order the message lists them.</param>
/// <param name="Date">The date the sender wrote, if any.</param>
/// <param name="Text">The body as plain text. HTML is only used when there's no plain text, and nothing it links to is loaded.</param>
/// <param name="TextTruncated">The message has more text than <paramref name="Text"/> holds.</param>
/// <param name="Attachments">In the order they appear in the message. Images shown inside the text aren't attachments.</param>
public sealed record EmailContent(
    IReadOnlyList<EmailAddress> From,
    IReadOnlyList<EmailAddress> To,
    IReadOnlyList<EmailAddress> Cc,
    string Subject,
    DateTimeOffset? Date,
    string? MessageId,
    string Text,
    bool TextTruncated,
    IReadOnlyList<EmailAttachment> Attachments);

/// <param name="Name">The name the sender gave it, or null. It's untrusted: it may hold paths or control characters.</param>
/// <param name="Size">Decoded size in bytes.</param>
/// <param name="Position">Its <see cref="EmailFile.Position"/>.</param>
public sealed record EmailAttachment(string? Name, string MimeType, long Size, int Position);

/// <summary>A parsed email whose files are read from its content when asked for.</summary>
public sealed class OpenEmail(MimeMessage message, IReadOnlyList<EmailAddress> from, IReadOnlyList<EmailFile> files) : IDisposable
{
    internal MimeMessage Message { get; } = message;

    public IReadOnlyList<EmailAddress> From { get; } = from;

    public string Subject => Message.Subject ?? "";

    /// <summary>The date the sender wrote, if any.</summary>
    public DateTimeOffset? Date => Message.Date == default ? null : Message.Date;

    public string? MessageId => Message.MessageId;

    /// <summary>Attachments and images shown inside the text, in the order the message has them.</summary>
    public IReadOnlyList<EmailFile> Files { get; } = files;

    public void Dispose() => Message.Dispose();
}

/// <summary>A file inside an email.</summary>
public sealed class EmailFile
{
    private readonly MimeEntity _entity;

    internal EmailFile(MimeEntity entity, int position, bool embedded)
    {
        _entity = entity;
        Position = position;
        Embedded = embedded;
        Name = EmailReader.GivenName(entity);
        if (entity is MessagePart attached)
        {
            var name = EmailReader.Clean(Name) ?? EmailReader.Clean(attached.Message?.Subject?.Replace('/', '-').Replace('\\', '-'));
            Name = name is null || name.EndsWith(".eml", StringComparison.OrdinalIgnoreCase) ? name : $"{name}.eml";
        }
    }

    /// <summary>The file's place among all files in the message. The same message always gives the same places.</summary>
    public int Position { get; }

    /// <summary>An image shown inside the text rather than an attachment.</summary>
    public bool Embedded { get; }

    /// <summary>The name the sender gave it, or null. It's untrusted: it may hold paths or control characters.</summary>
    public string? Name { get; }

    /// <summary>The type the sender gave it.</summary>
    public string MimeType => _entity.ContentType.MimeType.ToLowerInvariant();

    /// <summary>Decoded size in bytes, counted without keeping the content.</summary>
    public long Size(CancellationToken ct)
    {
        using var size = new EmailReader.LimitedStream(null);
        switch (_entity)
        {
            case MessagePart { Message: { } attached }:
                attached.WriteTo(size, ct);
                break;
            case MimePart part:
                part.Content?.DecodeTo(size, ct);
                break;
        }
        return size.Length;
    }

    public Task CopyToAsync(Stream output, CancellationToken ct) => _entity switch
    {
        MessagePart { Message: { } attached } => attached.WriteToAsync(output, ct),
        MimePart { Content: { } content } => content.DecodeToAsync(output, ct),
        _ => Task.CompletedTask,
    };
}

/// <summary>
/// Reads one email from a file with bounded memory: its structure is checked before anything is kept, and parts are
/// decoded from the file as they're needed. Errors never contain anything from the message.
/// </summary>
public static class EmailReader
{
    public const int MaxParts = 1000;
    public const int MaxDepth = 32;

    /// <summary>Headers, and the text between parts that mail apps don't show, of the whole message.</summary>
    public const int MaxHeaderBytes = 2 * 1024 * 1024;

    public const int MaxHeaderLength = 256 * 1024;

    /// <summary>How much of the body is decoded to find its text.</summary>
    public const int MaxBodyBytes = 2 * 1024 * 1024;

    private static readonly HashSet<string> NotFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "application/pgp-signature", "application/pkcs7-signature", "application/x-pkcs7-signature", "message/delivery-status", "message/disposition-notification",
    };

    static EmailReader() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    /// <param name="content">Seekable, and open until this returns.</param>
    /// <param name="maxTextBytes">Where to cut the text, in UTF-8 bytes.</param>
    /// <exception cref="NodeException"><c>email_too_large</c>, <c>email_too_complex</c> or <c>email_unreadable</c>.</exception>
    public static EmailContent Read(Stream content, long maxBytes, int maxTextBytes, CancellationToken ct)
    {
        using var email = Open(content, maxBytes, ct);
        try
        {
            var (text, truncated) = new Body(maxTextBytes, ct).Read(email.Message.Body);
            return new EmailContent(
                email.From, Addresses(email.Message.To), Addresses(email.Message.Cc), email.Subject, email.Date, email.MessageId, text, truncated,
                [.. email.Files.Where(f => !f.Embedded).Select(f => new EmailAttachment(f.Name, f.MimeType, f.Size(ct), f.Position))]);
        }
        catch (FormatException)
        {
            throw Unreadable();
        }
    }

    /// <summary>Checks and parses an email, so its files can be read one at a time.</summary>
    /// <param name="content">Seekable, and open until the result is disposed.</param>
    /// <param name="maxBytes">The largest email to read, or null for any size. Memory is bounded either way.</param>
    /// <exception cref="NodeException"><c>email_too_large</c>, <c>email_too_complex</c> or <c>email_unreadable</c>.</exception>
    public static OpenEmail Open(Stream content, long? maxBytes, CancellationToken ct)
    {
        if (content.Length > maxBytes)
        {
            throw TooLarge(maxBytes.Value);
        }
        var options = new ParserOptions { MaxMimeDepth = MaxDepth + 1, MaxHeaderLength = MaxHeaderLength };
        try
        {
            content.Position = 0;
            new Structure(options, content).ReadMessage(ct);
            content.Position = 0;
            var message = MimeMessage.Load(options, content, MimeContentStorage.Source, ct);
            var files = new List<EmailFile>();
            AddFiles(message.Body, null, files);
            return new OpenEmail(message, Addresses(message.From), files);
        }
        catch (FormatException)
        {
            throw Unreadable();
        }
    }

    /// <summary>Reads who sent an email, when and about what, from its first <see cref="MaxHeaderBytes"/> at most. It lists no files.</summary>
    public static async Task<OpenEmail> OpenHeadersAsync(Stream content, CancellationToken ct)
    {
        content.Position = 0;
        var bytes = new byte[Math.Min(content.Length, MaxHeaderBytes)];
        await content.ReadExactlyAsync(bytes, ct);
        try
        {
            var message = new MimeMessage();
            message.Headers.Clear();
            foreach (var header in HeaderList.Load(new ParserOptions { MaxHeaderLength = MaxHeaderLength }, new MemoryStream(bytes), ct))
            {
                message.Headers.Add(header);
            }
            return new OpenEmail(message, Addresses(message.From), []);
        }
        catch (FormatException)
        {
            throw Unreadable();
        }
    }

    private static NodeException Unreadable() => new("email_unreadable", "This isn't an email Avenvail can read. It may be damaged or cut off.");

    /// <summary>A name to save an attachment under: the sender's made safe, or a numbered one when there's none.</summary>
    /// <param name="position">The attachment's <see cref="EmailFile.Position"/>.</param>
    public static string FileName(string? name, string mimeType, int position) =>
        Clean(name) ?? $"attachment-{position + 1}{(MimeTypes.TryGetExtension(mimeType, out var extension) ? extension : "")}";

    internal static string? Clean(string? name) => name is null ? null : FileNames.Clean(Visible(name));

    /// <summary>The first name the part's headers give that isn't blank.</summary>
    internal static string? GivenName(MimeEntity entity) =>
        new[] { entity.ContentDisposition?.FileName, entity.ContentType.Name }.FirstOrDefault(n => n is not null && !string.IsNullOrWhiteSpace(Visible(n)));

    /// <summary>Text without control characters or the ones that reverse its direction, which can make exe.pdf out of fdp.exe.</summary>
    public static string Visible(string text) =>
        string.Concat(text.Select(c => c is '\r' or '\n' or '\t' ? ' ' : c).Where(c => !char.IsControl(c) && c is not (>= '\u202A' and <= '\u202E') and not (>= '\u2066' and <= '\u2069') and not ('\u200E' or '\u200F')));

    public static NodeException TooLarge(long maxBytes) =>
        new("email_too_large", $"The email is larger than {maxBytes / (1024 * 1024)} MiB.");

    private static NodeException TooComplex(string reason) => new("email_too_complex", reason);

    private static List<EmailAddress> Addresses(InternetAddressList list) =>
        [.. list.Mailboxes.Where(m => !string.IsNullOrWhiteSpace(m.Address)).Select(m => new EmailAddress(m.Address, string.IsNullOrWhiteSpace(m.Name) ? null : m.Name))];

    /// <summary>Adds the parts that are files, depth first in the order the message has them. An attached email is one file; its own attachments aren't listed.</summary>
    private static void AddFiles(MimeEntity? entity, Multipart? parent, List<EmailFile> files)
    {
        if (entity is Multipart multipart)
        {
            foreach (var child in multipart)
            {
                AddFiles(child, multipart, files);
            }
        }
        else if (entity is not null)
        {
            var attachment = IsAttachment(entity, parent);
            if (attachment || (entity.ContentType.IsMimeType("image", "*") && !NotFiles.Contains(entity.ContentType.MimeType)))
            {
                files.Add(new EmailFile(entity, files.Count, !attachment));
            }
        }
    }

    /// <summary>Whether a part of this type can be in <see cref="EmailContent.Attachments"/>.</summary>
    public static bool CanBeAttachment(string mimeType) =>
        !NotFiles.Contains(mimeType) && !mimeType.StartsWith("multipart/", StringComparison.OrdinalIgnoreCase);

    private static bool IsAttachment(MimeEntity entity, Multipart? parent) =>
        IsAttachment(entity.ContentType.MimeType, parent?.ContentType.MimeType, entity.IsAttachment || entity is MessagePart, GivenName(entity) is not null, entity.ContentId is not null);

    private static bool IsAttachment(string mimeType, string? parent, bool marked, bool named, bool hasContentId)
    {
        if (NotFiles.Contains(mimeType))
        {
            return false;
        }
        if (marked)
        {
            return true;
        }
        return mimeType.ToLowerInvariant() is "text/plain" or "text/html" ? named : parent?.ToLowerInvariant() switch
        {
            "multipart/related" => !hasContentId,
            "multipart/alternative" => named,
            _ => true,
        };
    }

    /// <summary>
    /// The attachments of a message still in its mailbox, going by how the server describes it. They're the ones
    /// <see cref="Read"/> finds in the message itself, except that sizes are encoded ones.
    /// </summary>
    public static IReadOnlyList<EmailAttachment> Attachments(InboxPart body)
    {
        var found = new List<EmailAttachment>();
        var files = 0;
        Add(body, null);
        return found;

        void Add(InboxPart part, string? parent)
        {
            if (part.MimeType.StartsWith("multipart/", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var child in part.Parts)
                {
                    Add(child, part.MimeType);
                }
                return;
            }
            var type = part.MimeType.ToLowerInvariant();
            var named = part.Name is { } name && !string.IsNullOrWhiteSpace(Visible(name));
            if (IsAttachment(type, parent, part.Attachment || type is "message/rfc822" or "message/global", named, part.ContentId is not null))
            {
                found.Add(new EmailAttachment(named ? part.Name : null, type, part.Size, files++));
            }
            else if (type.StartsWith("image/", StringComparison.Ordinal))
            {
                files++;
            }
        }
    }

    /// <summary>Counts the message's parts and nesting as it's read, keeping none of it, and stops at the first limit it passes.</summary>
    private sealed class Structure(ParserOptions options, Stream stream) : MimeReader(options, stream, MimeFormat.Entity)
    {
        private int _parts;
        private int _depth;
        private long _headers;

        private void Enter()
        {
            Count();
            if (++_depth > MaxDepth)
            {
                throw TooComplex($"The email has parts nested more than {MaxDepth} levels deep.");
            }
        }

        private void Count()
        {
            if (++_parts > MaxParts)
            {
                throw TooComplex($"The email has more than {MaxParts} parts.");
            }
        }

        private void Add(int bytes)
        {
            _headers += bytes;
            if (_headers > MaxHeaderBytes)
            {
                throw TooComplex($"The email's headers are larger than {MaxHeaderBytes / (1024 * 1024)} MiB.");
            }
        }

        protected override void OnMultipartBegin(ContentType contentType, long beginOffset, int beginLineNumber, CancellationToken cancellationToken) => Enter();

        protected override void OnMultipartEnd(ContentType contentType, long beginOffset, int beginLineNumber, long headersEndOffset, long endOffset, int lines, CancellationToken cancellationToken) => _depth--;

        protected override void OnMessagePartBegin(ContentType contentType, long beginOffset, int beginLineNumber, CancellationToken cancellationToken) => Enter();

        protected override void OnMessagePartEnd(ContentType contentType, long beginOffset, int beginLineNumber, long headersEndOffset, long endOffset, int lines, CancellationToken cancellationToken) => _depth--;

        protected override void OnMimePartBegin(ContentType contentType, long beginOffset, int beginLineNumber, CancellationToken cancellationToken) => Count();

        protected override void OnHeaderRead(Header header, int beginLineNumber, CancellationToken cancellationToken) => Add(header.RawField.Length + header.RawValue.Length + 1);

        protected override void OnMultipartPreambleRead(byte[] buffer, int startIndex, int count, CancellationToken cancellationToken) => Add(count);

        protected override void OnMultipartEpilogueRead(byte[] buffer, int startIndex, int count, CancellationToken cancellationToken) => Add(count);
    }

    /// <summary>Finds the text a person would read, decoding at most <see cref="MaxBodyBytes"/> of the message.</summary>
    private sealed class Body(int maxTextBytes, CancellationToken ct)
    {
        private int _left = MaxBodyBytes;
        private bool _truncated;

        public (string Text, bool Truncated) Read(MimeEntity? body)
        {
            var text = body is null ? "" : Find(body, null);
            var cut = Cut(text);
            return (cut, _truncated || cut.Length < text.Length);
        }

        private string Find(MimeEntity entity, Multipart? parent)
        {
            switch (entity)
            {
                case MultipartAlternative alternative:
                    foreach (var child in alternative.OrderBy(HasPlainText))
                    {
                        if (Find(child, alternative) is { Length: > 0 } found)
                        {
                            return found;
                        }
                    }
                    return "";
                case Multipart multipart:
                    return string.Join("\n\n", multipart.Select(c => Find(c, multipart)).Where(t => t.Length > 0));
                case TextPart part when (part.IsPlain || part.IsHtml) && !IsAttachment(part, parent):
                    return Decode(part);
                default:
                    return "";
            }
        }

        private static int HasPlainText(MimeEntity entity) => entity switch
        {
            TextPart { IsPlain: true } => 0,
            Multipart multipart when multipart.Any(c => HasPlainText(c) == 0) => 0,
            _ => 1,
        };

        private string Decode(TextPart part)
        {
            if (part.Content is null || _left == 0)
            {
                _truncated |= part.Content is not null;
                return "";
            }
            using var bytes = new MemoryStream();
            using var limited = new LimitedStream(bytes, _left);
            var cut = false;
            try
            {
                part.Content.DecodeTo(limited, ct);
            }
            catch (LimitedStream.FullException)
            {
                _truncated = cut = true;
            }
            _left -= (int)bytes.Length;
            var raw = bytes.GetBuffer().AsSpan(0, (int)bytes.Length);
            var text = part.ContentType.CharsetEncoding is { } encoding && encoding is not ASCIIEncoding
                ? Decode(raw, encoding, cut).TrimStart('\uFEFF')
                : PlainText.Decode(raw, cut: true);
            if (!part.IsHtml)
            {
                return Clean(text);
            }
            var output = new TextBuilder(ct);
            try
            {
                HtmlText.Read(text, output);
            }
            catch (TextBuilder.FullException)
            {
                _truncated = true;
            }
            return output.ToString();
        }

        /// <summary>Leaves out a character the cut went through, which would otherwise show as a replacement character.</summary>
        private static string Decode(ReadOnlySpan<byte> bytes, Encoding encoding, bool cut)
        {
            var decoder = encoding.GetDecoder();
            var chars = new char[encoding.GetMaxCharCount(bytes.Length)];
            return new string(chars, 0, decoder.GetChars(bytes, chars, flush: !cut));
        }

        private static string Clean(string text)
        {
            var result = new StringBuilder(text.Length);
            foreach (var c in text)
            {
                if (c is '\n' or '\t' || !char.IsControl(c))
                {
                    result.Append(c);
                }
            }
            return result.ToString().Trim();
        }

        private string Cut(string text)
        {
            if (Encoding.UTF8.GetByteCount(text) <= maxTextBytes)
            {
                return text;
            }
            var bytes = 0;
            var length = 0;
            foreach (var rune in text.EnumerateRunes())
            {
                bytes += rune.Utf8SequenceLength;
                if (bytes > maxTextBytes)
                {
                    break;
                }
                length += rune.Utf16SequenceLength;
            }
            return text[..length];
        }
    }

    /// <summary>Counts what's written, passing it on when there's a target and stopping once the limit is reached.</summary>
    internal sealed class LimitedStream(Stream? target, long limit = long.MaxValue) : Stream
    {
        public sealed class FullException : Exception;

        private long _length;

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => _length;

        public override long Position { get => _length; set => throw new NotSupportedException(); }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            var fits = (int)Math.Min(buffer.Length, limit - _length);
            target?.Write(buffer[..fits]);
            _length += fits;
            if (fits < buffer.Length)
            {
                throw new FullException();
            }
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
