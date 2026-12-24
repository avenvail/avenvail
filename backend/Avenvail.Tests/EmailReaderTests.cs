using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avenvail.Api.Workflows;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Documents;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Tests;

public sealed class EmailReaderTests
{
    private const long MaxBytes = 1024 * 1024;

    private static EmailContent Read(string raw, int maxText = 1024, Encoding? encoding = null) =>
        EmailReader.Read(new MemoryStream((encoding ?? Encoding.UTF8).GetBytes(raw.ReplaceLineEndings("\r\n"))), MaxBytes, maxText, CancellationToken.None);

    private static NodeException Fails(Stream content, long maxBytes = 64 * 1024 * 1024) =>
        Assert.Throws<NodeException>(() => EmailReader.Read(content, maxBytes, 1024, CancellationToken.None));

    private static MemoryStream Bytes(string text) => new(Encoding.UTF8.GetBytes(text));

    private static string Mixed(string parts) => $"""
        From: Ana <ana@example.com>
        Subject: Hi
        Content-Type: multipart/mixed; boundary=m

        {parts}
        --m--

        """;

    [Fact]
    public void Reads_people_dates_and_encoded_headers()
    {
        var email = Read("""
            From: =?utf-8?Q?J=C3=BCrgen?= <jurgen@example.com>, second@example.com
            To: You <you@example.net>, Team: a@example.org, b@example.org;
            Cc: undisclosed-recipients:;
            Subject: =?windows-1252?Q?=93Invoice=94?=
            Date: Thu, 15 Oct 2026 09:30:00 +0200
            Message-ID: <id-1@example.com>

            Hello
            """);

        Assert.Equal([new EmailAddress("jurgen@example.com", "Jürgen"), new EmailAddress("second@example.com")], email.From);
        Assert.Equal(["you@example.net", "a@example.org", "b@example.org"], email.To.Select(a => a.Address));
        Assert.Empty(email.Cc);
        Assert.Equal("“Invoice”", email.Subject);
        Assert.Equal(new DateTime(2026, 10, 15, 7, 30, 0), email.Date!.Value.UtcDateTime);
        Assert.Equal("id-1@example.com", email.MessageId);
        Assert.Equal("Hello", email.Text);
        Assert.False(email.TextTruncated);
    }

    [Fact]
    public void An_html_only_email_becomes_readable_text_without_its_images_links_or_scripts()
    {
        var email = Read("""
            From: ana@example.com
            Content-Type: text/html; charset=utf-8

            <html><head><title>T</title><style>p { color: red }</style></head><body><h1>Invoice</h1>
            <p>Total: <b>42&nbsp;EUR</b></p><img src="https://tracker.example/pixel.gif" width=1><script>track()</script>
            <a href="https://tracker.example/click?id=1">Pay now</a></body></html>
            """);

        Assert.Contains("Invoice\nTotal: 42 EUR", email.Text);
        Assert.Contains("Pay now", email.Text);
        Assert.DoesNotContain("tracker", email.Text);
        Assert.DoesNotContain("color", email.Text);
        Assert.Empty(email.Attachments);
    }

    [Theory]
    [InlineData("Plain words", "Plain words")]
    [InlineData("   ", "Rich words")]
    public void Plain_text_wins_unless_it_is_empty_whichever_order_the_versions_come_in(string plain, string expected)
    {
        var email = Read($"""
            From: ana@example.com
            Content-Type: multipart/alternative; boundary=a

            --a
            Content-Type: text/html

            <p>Rich words</p>
            --a
            Content-Type: text/plain

            {plain}
            --a--
            """);

        Assert.Equal(expected, email.Text);
    }

    [Fact]
    public void Charsets_other_than_utf8_are_read()
    {
        var email = Read("From: ana@example.com\nContent-Type: text/plain; charset=windows-1252\n\n\u0093caf\u00e9\u0094", encoding: Encoding.Latin1);

        Assert.Equal("“café”", email.Text);
    }

    [Fact]
    public void Attachments_are_listed_in_order_without_images_shown_in_the_text()
    {
        var email = Read(Mixed("""
            --m
            Content-Type: multipart/related; boundary=r

            --r
            Content-Type: text/html

            <p>Hi <img src="cid:logo"></p>
            --r
            Content-Type: image/png; name=logo.png
            Content-ID: <logo>
            Content-Disposition: inline; filename=logo.png

            x
            --r--
            --m
            Content-Type: application/pdf
            Content-Transfer-Encoding: base64
            Content-Disposition: attachment; filename="../../etc/bill.pdf"

            aGVsbG8=
            --m
            Content-Type: text/plain; name=notes.txt

            Not the body
            --m
            Content-Type: message/rfc822

            From: bo@example.com
            Subject: Older

            Not the body either
            """));

        Assert.Equal("Hi", email.Text);
        Assert.Equal(["../../etc/bill.pdf", "notes.txt", "Older.eml"], email.Attachments.Select(a => a.Name));
        Assert.Equal(["application/pdf", "text/plain", "message/rfc822"], email.Attachments.Select(a => a.MimeType));
        Assert.Equal(5, email.Attachments[0].Size);
    }

    [Fact]
    public async Task Files_have_the_same_places_every_time_in_nested_and_forwarded_messages()
    {
        var raw = Mixed("""
            --m
            Content-Type: multipart/related; boundary=r

            --r
            Content-Type: text/html

            <p>Hi</p>
            --r
            Content-Type: image/png; name=logo.png
            Content-ID: <logo>

            logo
            --r--
            --m
            Content-Type: multipart/mixed; boundary=n

            --n
            Content-Type: application/pdf; name=same.pdf

            first
            --n
            Content-Type: message/rfc822

            Subject: Fwd 10/2026
            Content-Type: multipart/mixed; boundary=f

            --f
            Content-Type: application/pdf; name=inner.pdf

            inner
            --f--
            --n--
            --m
            Content-Type: application/pdf; name=same.pdf

            second
            """).ReplaceLineEndings("\r\n");

        async Task<List<(int, string?, bool, string)>> FilesAsync()
        {
            using var email = EmailReader.Open(Bytes(raw), MaxBytes, CancellationToken.None);
            var files = new List<(int, string?, bool, string)>();
            foreach (var file in email.Files.Reverse())
            {
                using var output = new MemoryStream();
                await file.CopyToAsync(output, CancellationToken.None);
                Assert.Equal(output.Length, file.Size(CancellationToken.None));
                files.Insert(0, (file.Position, file.Name, file.Embedded, Encoding.UTF8.GetString(output.ToArray())));
            }
            return files;
        }

        var files = await FilesAsync();

        Assert.Equal([(0, "logo.png", true), (1, "same.pdf", false), (2, "Fwd 10-2026.eml", false), (3, "same.pdf", false)], files.Select(f => (f.Item1, f.Item2!, f.Item3)));
        Assert.Equal(["logo", "first", "second"], files.Where(f => f.Item1 != 2).Select(f => f.Item4.Trim()));
        Assert.Contains("inner.pdf", files[2].Item4);
        Assert.Equal(files, await FilesAsync());
    }

    [Theory]
    [InlineData("Content-Disposition: attachment; filename=\"\"", "Report", "Report.eml")]
    [InlineData("Content-Disposition: attachment; filename=\"  \"", "10/2026", "10-2026.eml")]
    [InlineData("Content-Disposition: attachment; filename=\"mail.EML\"", "Report", "mail.EML")]
    [InlineData("Content-Disposition: attachment; filename=\"folder/\"", "Report", "Report.eml")]
    [InlineData("Content-Disposition: attachment", "=?utf-8?q?=09=E2=80=AE?=", null)]
    public void An_attached_email_without_a_usable_name_gets_its_subject(string disposition, string subject, string? expected)
    {
        using var email = EmailReader.Open(Bytes($"Content-Type: message/rfc822\r\n{disposition}\r\n\r\nSubject: {subject}\r\n\r\nHi\r\n"), null, CancellationToken.None);

        Assert.Equal(expected, Assert.Single(email.Files).Name);
    }

    [Fact]
    public void Text_is_cut_between_characters_at_the_byte_limit()
    {
        var email = Read("From: ana@example.com\nContent-Type: text/plain; charset=utf-8\n\nab😀cd", maxText: 5);

        Assert.Equal("ab", email.Text);
        Assert.True(email.TextTruncated);
    }

    [Theory]
    [InlineData("utf-8", "é")]
    [InlineData("shift_jis", "あ")]
    public void A_body_cut_inside_a_character_leaves_that_character_out(string charset, string character)
    {
        var header = Encoding.ASCII.GetBytes($"From: ana@example.com\r\nContent-Type: text/html; charset={charset}\r\n\r\nHello<!--{new string('x', EmailReader.MaxBodyBytes - 13)}-->");
        var message = new MemoryStream([.. header, .. Encoding.GetEncoding(charset).GetBytes(string.Concat(Enumerable.Repeat(character, 20)))]);

        var email = EmailReader.Read(message, MaxBytes * 4, 1024, CancellationToken.None);

        Assert.True(email.TextTruncated);
        Assert.Equal("Hello", email.Text);
    }

    [Fact]
    public void A_body_past_what_is_decoded_counts_as_cut()
    {
        var email = EmailReader.Read(Bytes("From: ana@example.com\r\n\r\n" + new string(' ', EmailReader.MaxBodyBytes) + "end"), MaxBytes * 4, 1024, CancellationToken.None);

        Assert.True(email.TextTruncated);
    }

    [Fact]
    public void Oversized_nested_crowded_and_damaged_messages_fail_with_a_reason()
    {
        var nested = new StringBuilder("From: secret@example.com\r\n");
        for (var i = 0; i < 500; i++)
        {
            nested.Append($"Content-Type: multipart/mixed; boundary=\"b{i}\"\r\n\r\n--b{i}\r\n");
        }
        var forwarded = string.Concat(Enumerable.Repeat("From: secret@example.com\r\nContent-Type: message/rfc822\r\n\r\n", 500));
        var crowded = "Content-Type: multipart/mixed; boundary=m\r\n\r\n" + string.Concat(Enumerable.Repeat("--m\r\n\r\nx\r\n", EmailReader.MaxParts + 1));
        var headers = string.Concat(Enumerable.Repeat($"X-Secret: {new string('x', 100_000)}\r\n", 30)) + "\r\nx";
        var preamble = $"Content-Type: multipart/mixed; boundary=m\r\n\r\n{string.Concat(Enumerable.Repeat("secret words\r\n", 200_000))}--m\r\n\r\nx\r\n--m--\r\n";

        Assert.Equal("email_too_large", Fails(Bytes("From: secret@example.com\r\n\r\nx"), maxBytes: 10).Code);
        foreach (var message in new[] { nested.ToString(), forwarded, crowded, headers, preamble })
        {
            var error = Fails(Bytes(message));
            Assert.Equal("email_too_complex", error.Code);
            Assert.DoesNotContain("secret", error.ToString());
        }
        foreach (var message in new[] { "", "secret words, not an email", "\0\0secret\0", $"X-Secret: {new string('x', EmailReader.MaxHeaderLength + 1)}\r\n\r\nx" })
        {
            var error = Fails(Bytes(message));
            Assert.Equal("email_unreadable", error.Code);
            Assert.DoesNotContain("secret", error.ToString());
        }
    }

    [Fact]
    public void Reading_a_large_message_keeps_its_attachments_out_of_memory()
    {
        var path = Path.GetTempFileName();
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite);
            file.Write(Encoding.ASCII.GetBytes(Mixed("--m\nContent-Type: text/plain\n\nHello\n--m\nContent-Type: application/zip; name=big.zip\nContent-Transfer-Encoding: base64\n\n").ReplaceLineEndings("\r\n").Replace("--m--\r\n", "")));
            var line = Encoding.ASCII.GetBytes(new string('A', 76) + "\r\n");
            for (var i = 0; i < 400_000; i++)
            {
                file.Write(line);
            }
            file.Write("--m--\r\n"u8);
            file.Flush();
            var before = GC.GetAllocatedBytesForCurrentThread();

            var email = EmailReader.Read(file, 64 * 1024 * 1024, 1024, CancellationToken.None);

            Assert.Equal(400_000 * 57, Assert.Single(email.Attachments).Size);
            Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 8 * 1024 * 1024);
        }
        finally
        {
            File.Delete(path);
        }
    }
}

public sealed class EmailReceivedFilterTests
{
    private static EmailReceivedTrigger.Settings Settings(string json) => EmailReceivedTrigger.Read(Filled(json));

    private static async Task<List<(string Code, string? Path)>> IssuesAsync(string json) =>
        [.. (await new EmailReceivedTrigger().CheckAsync(null!, Guid.NewGuid(), Filled(json), CancellationToken.None)).Select(i => (i.Code, i.Path))];

    private static JsonObject Filled(string json)
    {
        var settings = JsonNode.Parse(json)!.AsObject();
        settings["connection"] = new JsonObject { ["id"] = Guid.NewGuid() };
        settings["folder"] = "Bills";
        return settings;
    }

    private static EmailContent Email(string from = "billing@example.com", string? name = null, string to = "me@home.example", string cc = "team@work.example", string subject = "Your Invoice", params EmailAttachment[] attachments) =>
        new([new(from, name)], [new(to)], [new(cc)], subject, null, null, "", false, attachments);

    [Theory]
    [InlineData("example.com", "a@example.com", true)]
    [InlineData("@Example.COM", "A@EXAMPLE.com", true)]
    [InlineData("example.com", "a@badexample.com", false)]
    [InlineData("example.com", "a@example.com.evil.net", false)]
    [InlineData("example.com", "a@mail.example.com", false)]
    [InlineData("example.com", "example.com@evil.net", false)]
    [InlineData("example.com", "\"x@example.com\"@evil.net", false)]
    [InlineData("a@example.com", "a@example.com", true)]
    [InlineData("a@example.com", "ba@example.com", false)]
    [InlineData("example.com", "\"john doe\"@example.com", true)]
    [InlineData("\"john doe\"@example.com", "\"John Doe\"@example.com", true)]
    [InlineData("münchen.example", "a@xn--mnchen-3ya.example", true)]
    public void Senders_match_a_whole_address_or_a_whole_domain(string filter, string from, bool matches)
    {
        var settings = Settings($$"""{ "from": ["other.example", "{{JsonEncodedText.Encode(filter)}}"] }""");

        Assert.Equal(matches, EmailReceivedTrigger.Matches(settings, Email(from)));
        Assert.False(EmailReceivedTrigger.Matches(settings, Email("evil@evil.net", name: "a@example.com")));
    }

    [Theory]
    [InlineData("@com")]
    [InlineData("@localhost")]
    [InlineData("https://example.com")]
    [InlineData("example.com:993")]
    [InlineData("example.com/mail")]
    [InlineData("john doe@example.com")]
    public async Task Entries_that_are_no_address_or_domain_are_errors(string entry) =>
        Assert.Contains(("trigger_address_invalid", "/to"), await IssuesAsync($$"""{ "to": ["{{entry}}"] }"""));

    [Theory]
    [InlineData("multipart/mixed", true)]
    [InlineData("multipart/*", true)]
    [InlineData("application/pgp-signature", true)]
    [InlineData("message/rfc822", false)]
    [InlineData("application/*", false)]
    public async Task Types_that_are_never_attachments_are_errors(string type, bool refused) =>
        Assert.Equal(refused, (await IssuesAsync($$"""{ "attachments": "types", "attachmentTypes": ["{{type}}"] }""")).Contains(("trigger_file_types_invalid", "/attachmentTypes")));

    [Fact]
    public void Every_filled_in_setting_must_match_and_any_value_in_it_is_enough()
    {
        var settings = Settings("""{ "from": ["example.com"], "to": ["nobody@home.example", "work.example"], "subject": ["receipt", "INVOICE"], "attachments": "with" }""");
        var pdf = new EmailAttachment("a.pdf", "application/pdf", 1, 0);

        Assert.True(EmailReceivedTrigger.Matches(settings, Email(attachments: pdf)));
        Assert.False(EmailReceivedTrigger.Matches(settings, Email()));
        Assert.False(EmailReceivedTrigger.Matches(settings, Email(subject: "Hello", attachments: pdf)));
        Assert.False(EmailReceivedTrigger.Matches(settings, Email(cc: "x@y.example", attachments: pdf)));
        Assert.False(EmailReceivedTrigger.Matches(settings, Email(from: "x@y.example", attachments: pdf)));
    }

    [Fact]
    public void Attachment_types_use_the_name_when_the_sender_gave_no_real_type()
    {
        var settings = Settings("""{ "attachments": "types", "attachmentTypes": ["application/pdf"] }""");

        Assert.True(EmailReceivedTrigger.Matches(settings, Email(attachments: [new("a.png", "image/png", 1, 0), new("b.pdf", "application/octet-stream", 1, 1)])));
        Assert.False(EmailReceivedTrigger.Matches(settings, Email(attachments: new EmailAttachment("a.png", "image/png", 1, 0))));
        Assert.True(EmailReceivedTrigger.Matches(Settings("""{ "attachments": "without" }"""), Email()));
        Assert.False(EmailReceivedTrigger.Matches(Settings("""{ "attachments": "without" }"""), Email(attachments: new EmailAttachment("a.png", "image/png", 1, 0))));
    }

    [Fact]
    public void Names_from_the_message_are_made_safe()
    {
        var data = EmailReceivedTrigger.Data(Email(attachments: [new("../../etc/pass\u0000wd", "text/plain", 1, 0), new("invoice\u202Efdp.exe", "application/pdf", 1, 1), new(null, "application/pdf", 1, 2)]), DateTime.UtcNow);

        Assert.Equal(["passwd", "invoicefdp.exe", "attachment-3.pdf"], data["attachments"]!.AsArray().Select(a => (string?)a!["name"]));
        Assert.Equal("Invoice 10-2026.eml", EmailReceivedTrigger.FileName(Email(subject: "Invoice\n10/2026")));
        Assert.Equal("Email.eml", EmailReceivedTrigger.FileName(Email(subject: "  ")));
        Assert.InRange(EmailReceivedTrigger.FileName(Email(subject: new string('x', 5000))).Length, 1, 255);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{ "attachments": "types", "attachmentTypes": ["message/rfc822"] }""")]
    [InlineData("""{ "attachments": "types", "attachmentTypes": ["text/*"] }""")]
    [InlineData("""{ "attachments": "types", "attachmentTypes": ["application/x-anything"] }""")]
    [InlineData("""{ "from": ["@shop.example"], "to": ["bills@home.example"], "subject": ["Order"], "attachments": "types", "attachmentTypes": ["image"] }""")]
    [InlineData("""{ "from": ["ana@shop.example"], "attachments": "with" }""")]
    public void The_sample_email_passes_the_filters(string json)
    {
        var settings = Settings(json);
        using var sample = EmailReceivedTrigger.Sample(settings, DateTime.UtcNow);
        using var file = new MemoryStream();
        sample.WriteTo(file);

        var email = EmailReader.Read(file, 1024 * 1024, 1024, CancellationToken.None);

        Assert.True(EmailReceivedTrigger.Matches(settings, email));
        Assert.Contains("sample email", email.Text);
    }

    [Fact]
    public void A_structure_is_read_whatever_the_case_of_its_types()
    {
        var found = EmailReader.Attachments(new("Multipart/Mixed", null, false, null, 0,
            [new("Text/Plain", null, false, null, 1, []), new("Message/RFC822", null, false, null, 1, []), new("Application/PDF", "a.pdf", true, null, 1, [])]));

        Assert.Equal(["message/rfc822", "application/pdf"], found.Select(a => a.MimeType));
    }
}
