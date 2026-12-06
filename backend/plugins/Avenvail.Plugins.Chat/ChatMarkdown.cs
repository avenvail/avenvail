using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Avenvail.Plugins.Chat;

/// <summary>
/// Renders a message written in Markdown in a chat service's own formatting: Telegram's HTML subset or Slack's mrkdwn.
/// Raw HTML is shown as text, and only http, https and mailto links are kept.
/// </summary>
public abstract partial class ChatMarkdown
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder().DisableHtml().UseAutoLinks().UseEmphasisExtras().UseSoftlineBreakAsHardlineBreak().Build();

    public static readonly ChatMarkdown Telegram = new TelegramHtml();
    public static readonly ChatMarkdown Slack = new SlackMrkdwn();

    public string Render(string markdown)
    {
        var output = new StringBuilder();
        Blocks(Markdown.Parse(markdown, Pipeline), output, 0, Scope.None);
        return output.ToString().Trim('\n');
    }

    /// <summary>A bold heading, linked when there's a link, then the message. Without a heading the link goes on a line of its own.</summary>
    public string Compose(string markdown, string? title, string? link)
    {
        var body = string.IsNullOrWhiteSpace(markdown) ? "" : Render(markdown);
        if (title is not null)
        {
            var heading = Bold(link is not null && Safe(link) ? Link(link, Escape(title), title, Scope.Format) : Escape(title));
            return body.Length == 0 ? heading : $"{heading}\n{body}";
        }
        if (link is null)
        {
            return body;
        }
        return body.Length == 0 ? AutoLink(link) : $"{body}\n{AutoLink(link)}";
    }

    /// <summary>What a piece of the message is inside, for services that limit how formatting nests.</summary>
    [Flags]
    protected enum Scope
    {
        None = 0,
        Format = 1,
        Link = 2,
        Quote = 4,
    }

    public abstract string Escape(string text);

    protected abstract string Bold(string inner);

    protected abstract string Italic(string inner);

    protected abstract string Strike(string inner);

    protected abstract string Code(string text, Scope scope);

    protected abstract string Pre(string text, Scope scope);

    protected abstract string Quote(string inner, Scope scope);

    /// <param name="plain">The link's text without formatting, for services whose links can't hold any.</param>
    protected abstract string Link(string url, string inner, string plain, Scope scope);

    protected abstract string AutoLink(string url);

    private void Blocks(ContainerBlock container, StringBuilder output, int depth, Scope scope)
    {
        var first = true;
        foreach (var block in container)
        {
            if (!first)
            {
                output.Append(container is ListItemBlock ? "\n" : "\n\n");
            }
            first = false;
            Block(block, output, depth, scope);
        }
    }

    private void Block(Block block, StringBuilder output, int depth, Scope scope)
    {
        switch (block)
        {
            case HeadingBlock heading:
                output.Append(Bold(Inlines(heading.Inline, scope | Scope.Format)));
                break;
            case ParagraphBlock paragraph:
                output.Append(Inlines(paragraph.Inline, scope));
                break;
            case CodeBlock code:
                output.Append(Pre(string.Join('\n', code.Lines.Lines.Take(code.Lines.Count).Select(l => l.ToString())), scope));
                break;
            case ThematicBreakBlock:
                output.Append("———");
                break;
            case QuoteBlock quote:
                var inner = new StringBuilder();
                Blocks(quote, inner, depth, scope | Scope.Quote);
                output.Append(Quote(inner.ToString(), scope));
                break;
            case ListBlock list:
                var number = list.IsOrdered && int.TryParse(list.OrderedStart, NumberStyles.Integer, CultureInfo.InvariantCulture, out var start) ? start : 1;
                var item = true;
                foreach (var child in list.OfType<ListItemBlock>())
                {
                    if (!item)
                    {
                        output.Append('\n');
                    }
                    item = false;
                    output.Append(new string(' ', depth * 3));
                    output.Append(list.IsOrdered ? string.Create(CultureInfo.InvariantCulture, $"{number++}. ") : "• ");
                    var content = new StringBuilder();
                    Blocks(child, content, depth + 1, scope);
                    output.Append(content.ToString().TrimStart(' '));
                }
                break;
            case ContainerBlock container:
                Blocks(container, output, depth, scope);
                break;
            case LeafBlock leaf when leaf.Inline is not null:
                output.Append(Inlines(leaf.Inline, scope));
                break;
        }
    }

    private string Inlines(ContainerInline? container, Scope scope)
    {
        var output = new StringBuilder();
        for (var inline = container?.FirstChild; inline is not null; inline = inline.NextSibling)
        {
            output.Append(Inline(inline, scope));
        }
        return output.ToString();
    }

    private string Inline(Inline inline, Scope scope) => inline switch
    {
        LiteralInline literal => Escape(literal.Content.ToString()),
        HtmlEntityInline entity => Escape(entity.Transcoded.ToString()),
        CodeInline code => Code(code.Content, scope),
        LineBreakInline => "\n",
        AutolinkInline auto => Safe(auto.IsEmail ? "mailto:" + auto.Url : auto.Url) && !auto.IsEmail ? AutoLink(auto.Url) : Escape(auto.Url),
        LinkInline { IsImage: true } image => Safe(image.Url) ? Link(image.Url!, Escape(PlainOf(image) is { Length: > 0 } alt ? alt : image.Url!), PlainOf(image), scope) : Escape(PlainOf(image)),
        LinkInline link => Safe(link.Url) ? Link(link.Url!, Inlines(link, scope | Scope.Link), PlainOf(link), scope) : Inlines(link, scope),
        EmphasisInline { DelimiterChar: '~' } strike => Strike(Inlines(strike, scope | Scope.Format)),
        EmphasisInline { DelimiterCount: >= 2 } bold => Bold(Inlines(bold, scope | Scope.Format)),
        EmphasisInline italic => Italic(Inlines(italic, scope | Scope.Format)),
        ContainerInline container => Inlines(container, scope),
        _ => "",
    };

    private static string PlainOf(ContainerInline container)
    {
        var output = new StringBuilder();
        foreach (var inline in container.Descendants<Inline>())
        {
            output.Append(inline switch
            {
                LiteralInline literal => literal.Content.ToString(),
                CodeInline code => code.Content,
                HtmlEntityInline entity => entity.Transcoded.ToString(),
                AutolinkInline auto => auto.Url,
                LineBreakInline => " ",
                _ => "",
            });
        }
        return output.ToString();
    }

    private static bool Safe(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" or "mailto";

    /// <summary>The text Telegram counts against its limits: the message without its tags, entities decoded.</summary>
    public static int VisibleLength(string html) => WebUtility.HtmlDecode(Tag().Replace(html, "")).Length;

    [GeneratedRegex("<[^>]*>")]
    private static partial Regex Tag();

    private sealed class TelegramHtml : ChatMarkdown
    {
        public override string Escape(string text) => text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

        protected override string Bold(string inner) => $"<b>{inner}</b>";

        protected override string Italic(string inner) => $"<i>{inner}</i>";

        protected override string Strike(string inner) => $"<s>{inner}</s>";

        /// <remarks>Telegram's code can't be inside other formatting, a link or a quote, so there it's plain text.</remarks>
        protected override string Code(string text, Scope scope) => scope == Scope.None ? $"<code>{Escape(text)}</code>" : Escape(text);

        protected override string Pre(string text, Scope scope) => scope == Scope.None ? $"<pre>{Escape(text)}</pre>" : Escape(text);

        /// <remarks>Telegram's quotes can't be nested, so an inner quote keeps only its text.</remarks>
        protected override string Quote(string inner, Scope scope) => scope.HasFlag(Scope.Quote) ? inner : $"<blockquote>{inner}</blockquote>";

        /// <remarks>Telegram's links can't be inside a quote or another link: in a quote the address follows the text, in a link only the text is kept.</remarks>
        protected override string Link(string url, string inner, string plain, Scope scope) =>
            scope.HasFlag(Scope.Link) ? inner
            : scope.HasFlag(Scope.Quote) ? plain == url ? Escape(url) : $"{inner} ({Escape(url)})"
            : $"<a href=\"{Escape(url).Replace("\"", "&quot;")}\">{inner}</a>";

        protected override string AutoLink(string url) => Escape(url);
    }

    private sealed class SlackMrkdwn : ChatMarkdown
    {
        public override string Escape(string text) => text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

        protected override string Bold(string inner) => $"*{inner}*";

        protected override string Italic(string inner) => $"_{inner}_";

        protected override string Strike(string inner) => $"~{inner}~";

        protected override string Code(string text, Scope scope) => $"`{Escape(text)}`";

        protected override string Pre(string text, Scope scope) => $"```\n{Escape(text)}\n```";

        protected override string Quote(string inner, Scope scope) => string.Join('\n', inner.Split('\n').Select(line => "> " + line));

        protected override string Link(string url, string inner, string plain, Scope scope) => $"<{Target(url)}|{Escape(plain).Replace("|", "¦")}>";

        protected override string AutoLink(string url) => $"<{Target(url)}>";

        private static string Target(string url) => url.Replace("|", "%7C").Replace("<", "%3C").Replace(">", "%3E").Replace("&", "&amp;");
    }
}
