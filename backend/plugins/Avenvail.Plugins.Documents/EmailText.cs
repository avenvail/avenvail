using MimeKit;

namespace Avenvail.Plugins.Documents;

/// <summary>Reads an email's subject, people, date, body and attachment names.</summary>
internal static class EmailText
{
    public static void Read(Stream content, TextBuilder output, CancellationToken ct)
    {
        MimeMessage message;
        try
        {
            message = MimeMessage.Load(new ParserOptions { MaxMimeDepth = 16 }, content, ct);
        }
        catch (FormatException e)
        {
            throw new DocumentTextException("The email could not be read.", e);
        }
        using (message)
        {
            Header(output, "Subject", message.Subject);
            Header(output, "From", message.From.ToString());
            Header(output, "To", message.To.ToString());
            Header(output, "Cc", message.Cc.ToString());
            if (message.Date != default)
            {
                Header(output, "Date", message.Date.ToString("u", System.Globalization.CultureInfo.InvariantCulture));
            }
            output.Paragraph();
            if (message.TextBody is { Length: > 0 } text)
            {
                output.Append(text);
            }
            else if (message.HtmlBody is { Length: > 0 } html)
            {
                HtmlText.Read(html, output);
            }
            var attachments = message.Attachments.Select(a => a.ContentDisposition?.FileName ?? a.ContentType.Name).Where(n => !string.IsNullOrWhiteSpace(n)).ToList();
            if (attachments.Count > 0)
            {
                output.Paragraph();
                Header(output, "Attachments", string.Join(", ", attachments));
            }
        }
    }

    private static void Header(TextBuilder output, string label, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }
        output.Append(label);
        output.Append(": ");
        output.Append(value);
        output.Line();
    }
}
