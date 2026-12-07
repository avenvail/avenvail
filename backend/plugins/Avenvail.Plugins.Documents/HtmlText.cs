using MimeKit.Text;

namespace Avenvail.Plugins.Documents;

/// <summary>Reads the visible text of an HTML page, with line breaks at block elements and no scripts or styles.</summary>
internal static class HtmlText
{
    private static readonly HashSet<string> Hidden = ["script", "style", "template", "noscript", "svg", "math", "object", "iframe", "head"];

    private static readonly HashSet<string> Blocks =
    [
        "p", "div", "br", "li", "tr", "h1", "h2", "h3", "h4", "h5", "h6", "title", "section", "article", "header", "footer",
        "blockquote", "pre", "ul", "ol", "dl", "dt", "dd", "table", "hr", "figure", "figcaption", "main", "nav", "aside", "address",
    ];

    public static void Read(string html, TextBuilder output)
    {
        using var reader = new StringReader(html);
        var tokenizer = new HtmlTokenizer(reader);
        var hidden = 0;
        var title = false;
        var pre = 0;
        while (tokenizer.ReadNextToken(out var token))
        {
            output.Tick();
            switch (token)
            {
                case HtmlTagToken tag:
                    var name = tag.Name.ToLowerInvariant();
                    if (name == "title")
                    {
                        title = !tag.IsEndTag && !tag.IsEmptyElement;
                        if (!title)
                        {
                            output.Line();
                        }
                        break;
                    }
                    if (Hidden.Contains(name))
                    {
                        if (!tag.IsEmptyElement)
                        {
                            hidden = Math.Max(0, hidden + (tag.IsEndTag ? -1 : 1));
                        }
                        break;
                    }
                    if (name == "pre" && !tag.IsEmptyElement)
                    {
                        pre = Math.Max(0, pre + (tag.IsEndTag ? -1 : 1));
                    }
                    if (hidden == 0)
                    {
                        if (name is "td" or "th" && !tag.IsEndTag)
                        {
                            output.Append('\t');
                        }
                        else if (Blocks.Contains(name))
                        {
                            output.Line();
                        }
                    }
                    break;
                case HtmlDataToken data when data.Kind == HtmlTokenKind.Data || data.Kind == HtmlTokenKind.CData:
                    if (hidden == 0 || title)
                    {
                        output.Append(pre > 0 ? data.Data : Collapse(data.Data));
                    }
                    break;
            }
        }
    }

    private static string Collapse(string text) => text.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
}
