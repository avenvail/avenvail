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
public sealed record EmailAttachment(string? Name, string MimeType, long Size);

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
        if (content.Length > maxBytes)
        {
            throw TooLarge(maxBytes);
        }
        var options = new ParserOptions { MaxMimeDepth = MaxDepth + 1, MaxHeaderLength = MaxHeaderLength };
        try
        {
            content.Position = 0;
            new Structure(options, content).ReadMessage(ct);
            content.Position = 0;
            using var message = MimeMessage.Load(options, content, MimeContentStorage.Source, ct);
            var (text, truncated) = new Body(maxTextBytes, ct).Read(message.Body);
            var attachments = new List<EmailAttachment>();
            AddAttachments(message.Body, null, attachments, ct);
            return new EmailContent(
                Addresses(message.From), Addresses(message.To), Addresses(message.Cc), message.Subject ?? "",
                message.Date == default ? null : message.Date, message.MessageId, text, truncated, attachments);
        }
        catch (FormatException)
        {
            throw new NodeException("email_unreadable", "This isn't an email Avenvail can read. It may be damaged or cut off.");
        }
    }

    public static NodeException TooLarge(long maxBytes) =>
        new("email_too_large", $"The email is larger than {maxBytes / (1024 * 1024)} MiB.");

    private static NodeException TooComplex(string reason) => new("email_too_complex", reason);

    private static List<EmailAddress> Addresses(InternetAddressList list) =>
        [.. list.Mailboxes.Where(m => !string.IsNullOrWhiteSpace(m.Address)).Select(m => new EmailAddress(m.Address, string.IsNullOrWhiteSpace(m.Name) ? null : m.Name))];

    private static void AddAttachments(MimeEntity? entity, Multipart? parent, List<EmailAttachment> attachments, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (entity is Multipart multipart)
        {
            foreach (var child in multipart)
            {
                AddAttachments(child, multipart, attachments, ct);
            }
        }
        else if (entity is not null && IsAttachment(entity, parent))
        {
            using var size = new LimitedStream(null);
            switch (entity)
            {
                case MessagePart { Message: { } attached }:
                    attached.WriteTo(size, ct);
                    break;
                case MimePart part:
                    part.Content?.DecodeTo(size, ct);
                    break;
            }
            var name = entity.ContentDisposition?.FileName ?? entity.ContentType.Name ?? (entity is MessagePart { Message.Subject: { Length: > 0 } subject } ? $"{subject}.eml" : null);
            attachments.Add(new EmailAttachment(name, entity.ContentType.MimeType.ToLowerInvariant(), size.Length));
        }
    }

    /// <summary>Whether a part of this type can be in <see cref="EmailContent.Attachments"/>.</summary>
    public static bool CanBeAttachment(string mimeType) =>
        !NotFiles.Contains(mimeType) && !mimeType.StartsWith("multipart/", StringComparison.OrdinalIgnoreCase);

    private static bool IsAttachment(MimeEntity entity, Multipart? parent)
    {
        if (NotFiles.Contains(entity.ContentType.MimeType))
        {
            return false;
        }
        if (entity.IsAttachment || entity is MessagePart)
        {
            return true;
        }
        var named = !string.IsNullOrWhiteSpace(entity.ContentDisposition?.FileName ?? entity.ContentType.Name);
        return entity switch
        {
            TextPart text when text.IsPlain || text.IsHtml => named,
            _ when parent is MultipartRelated => entity.ContentId is null,
            _ when parent is MultipartAlternative => named,
            _ => true,
        };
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
    private sealed class LimitedStream(Stream? target, long limit = long.MaxValue) : Stream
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
