using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Avenvail.Api.Files;
using Avenvail.Api.Security;
using Avenvail.Api.Sharing;

namespace Avenvail.Tests;

/// <summary>Text and code previews on share pages: highlighting, decoding and the page itself.</summary>
public sealed class TextPreviewTests
{
    private static string Html(string text, string fileName) => CodeHighlighter.Render(text, CodeLanguages.ForFileName(fileName), out _);

    [Theory]
    [InlineData("paste.py", "python")]
    [InlineData("App.TSX", "typescript")]
    [InlineData("deploy.yml", "yaml")]
    [InlineData("Dockerfile", "dockerfile")]
    [InlineData("Dockerfile.dev", "dockerfile")]
    [InlineData("fix.patch", "diff")]
    [InlineData("page.html", "html")]
    [InlineData("notes.txt", null)]
    [InlineData("server.log", null)]
    [InlineData("no-extension", null)]
    public void Languages_follow_the_file_name(string fileName, string? language) =>
        Assert.Equal(language, CodeLanguages.ForFileName(fileName)?.Id);

    private static string FrontendFile(params string[] path) =>
        File.ReadAllText(Path.Combine([DocsStepCatalogTests.RepositoryRoot(), "frontend", .. path]));

    [Fact]
    public void Paste_dialog_languages_match_share_page_highlighting()
    {
        var source = FrontendFile("app", "utils", "pastes.ts");
        var entries = System.Text.RegularExpressions.Regex.Matches(source, @"\{ value: '(\w+)', label: [^,]+, extension: '([^']+)'(?:, aliases: \[([^\]]*)\])? \}");
        Assert.True(entries.Count > 20);
        var frontend = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Text.RegularExpressions.Match entry in entries)
        {
            var value = entry.Groups[1].Value;
            var extensions = new[] { entry.Groups[2].Value }.Concat(System.Text.RegularExpressions.Regex.Matches(entry.Groups[3].Value, "'([^']+)'").Select(m => m.Groups[1].Value));
            foreach (var extension in extensions)
            {
                Assert.Equal(value, CodeLanguages.ForFileName("paste" + extension)?.Id ?? "text");
                if (value != "text")
                {
                    frontend.Add(extension);
                }
            }
        }
        var names = source[source.IndexOf("pasteFileNames", StringComparison.Ordinal)..];
        names = names[..names.IndexOf('}', StringComparison.Ordinal)];
        foreach (System.Text.RegularExpressions.Match entry in System.Text.RegularExpressions.Regex.Matches(names, "'([^']+)': '(\\w+)'"))
        {
            Assert.Equal(entry.Groups[2].Value, CodeLanguages.ForFileName(entry.Groups[1].Value)?.Id);
            frontend.Add(entry.Groups[1].Value);
        }
        Assert.Equal(CodeLanguages.Known.Select(k => k.Key.ToLowerInvariant()).Order(), frontend.Select(k => k.ToLowerInvariant()).Order());
    }

    [Fact]
    public void Paste_names_pick_the_same_language_as_the_paste_dialog()
    {
        var cases = JsonSerializer.Deserialize<JsonElement>(FrontendFile("test", "fixtures", "paste-names.json"));
        Assert.All(cases.EnumerateArray(), c => Assert.Equal(c.GetProperty("language").GetString(), CodeLanguages.ForFileName(c.GetProperty("name").GetString()!)?.Id ?? "text"));
    }

    [Theory]
    [InlineData("", "notes.txt")]
    [InlineData("no newline at the end", "notes.txt")]
    [InlineData("one newline\n", "notes.txt")]
    [InlineData("two newlines\n\n", "notes.txt")]
    [InlineData("\n\nstarts blank", "notes.txt")]
    [InlineData("def f(x):\n\treturn x  # tab & <b>\"q\"</b>", "a.py")]
    [InlineData("<a href=\"x\">&amp; ' \"</a>", "page.html")]
    [InlineData("# Title\n\n```js\nlet a = '<x>'\n```", "readme.md")]
    [InlineData("--- a\n+++ b\n@@ -1 +1 @@\n-old\n+new", "change.diff")]
    [InlineData("s = \"\"\"open string", "a.py")]
    [InlineData("/* open comment", "a.c")]
    public void Rendered_text_reads_back_exactly_as_the_source(string text, string fileName)
    {
        var html = Html(text, fileName);
        var textContent = System.Net.WebUtility.HtmlDecode(System.Text.RegularExpressions.Regex.Replace(html, "<[^>]+>", ""));
        Assert.Equal(text, textContent);
    }

    [Fact]
    public void Plain_text_is_encoded_one_line_per_span()
    {
        var html = CodeHighlighter.Render("a < b & c\n\nlast\n", null, out var lines);
        Assert.Equal(3, lines);
        Assert.Equal("<span class=\"line\">a &lt; b &amp; c\n</span><span class=\"line\">\n</span><span class=\"line\">last\n</span>", html);

        Assert.Equal("<span class=\"line\"></span>", CodeHighlighter.Render("", null, out lines));
        Assert.Equal(1, lines);
        Assert.Equal("<span class=\"line\">é ✓ 日本</span>", CodeHighlighter.Render("é ✓ 日本", null, out _));
    }

    [Fact]
    public void Code_gets_keywords_strings_comments_and_numbers()
    {
        var html = Html("def greet(name):\n    return f\"hi {name}\" # say hi\nx = 42\n", "greet.py");
        Assert.Contains("<span class=\"kw\">def</span> <span class=\"fn\">greet</span>(name):", html, StringComparison.Ordinal);
        Assert.Contains("<span class=\"kw\">return</span> f<span class=\"st\">&quot;hi {name}&quot;</span> <span class=\"cm\"># say hi</span>", html, StringComparison.Ordinal);
        Assert.Contains("x = <span class=\"nu\">42</span>", html, StringComparison.Ordinal);
    }

    [Fact]
    public void Tokens_that_span_lines_are_split_per_line()
    {
        var html = Html("s = \"\"\"one\ntwo\"\"\"\n/* not a comment in Python */", "a.py");
        Assert.Contains("<span class=\"line\">s = <span class=\"st\">&quot;&quot;&quot;one</span>\n</span><span class=\"line\"><span class=\"st\">two&quot;&quot;&quot;</span>\n</span>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("cm", html, StringComparison.Ordinal);

        var c = Html("/* one\ntwo */ int x;", "a.c");
        Assert.Contains("<span class=\"cm\">/* one</span>\n</span><span class=\"line\"><span class=\"cm\">two */</span> <span class=\"kw\">int</span>", c, StringComparison.Ordinal);
    }

    [Fact]
    public void Hash_starts_a_comment_only_after_whitespace()
    {
        var html = Html("echo ${#items} http://x/#top # note", "run.sh");
        Assert.Contains("<span class=\"va\">${#items}</span>", html, StringComparison.Ordinal);
        Assert.Contains("http://x/#top <span class=\"cm\"># note</span>", html, StringComparison.Ordinal);
    }

    [Fact]
    public void Json_and_yaml_keys_differ_from_values()
    {
        var json = Html("{\"name\": \"x\", \"on\": true, \"n\": 1.5}", "a.json");
        Assert.Contains("<span class=\"ke\">&quot;name&quot;</span>: <span class=\"st\">&quot;x&quot;</span>", json, StringComparison.Ordinal);
        Assert.Contains("<span class=\"co\">true</span>", json, StringComparison.Ordinal);
        Assert.Contains("<span class=\"nu\">1.5</span>", json, StringComparison.Ordinal);

        var yaml = Html("services:\n  web-app:\n    - image: nginx:1.27 # pinned\n    enabled: true\n", "compose.yaml");
        Assert.Contains("<span class=\"ke\">services</span>:", yaml, StringComparison.Ordinal);
        Assert.Contains("<span class=\"ke\">web-app</span>:", yaml, StringComparison.Ordinal);
        Assert.Contains("- <span class=\"ke\">image</span>: nginx:<span class=\"nu\">1.27</span> <span class=\"cm\"># pinned</span>", yaml, StringComparison.Ordinal);
        Assert.Contains("<span class=\"ke\">enabled</span>: <span class=\"co\">true</span>", yaml, StringComparison.Ordinal);
    }

    [Fact]
    public void Markup_is_shown_as_source_and_never_as_markup()
    {
        var html = Html("<!-- c --><a href=\"x\" onclick='y'>&amp; <script>alert(1)</script></a>", "page.html");
        Assert.DoesNotContain("<script", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<a ", html, StringComparison.Ordinal);
        Assert.Contains("<span class=\"cm\">&lt;!-- c --&gt;</span>", html, StringComparison.Ordinal);
        Assert.Contains("&lt;<span class=\"tg\">a</span> <span class=\"at\">href</span>=<span class=\"st\">&quot;x&quot;</span>", html, StringComparison.Ordinal);
        Assert.Contains("<span class=\"co\">&amp;amp;</span>", html, StringComparison.Ordinal);
        Assert.Contains("&lt;/<span class=\"tg\">script</span>&gt;", html, StringComparison.Ordinal);
    }

    [Fact]
    public void Markdown_highlights_headings_and_fenced_code_in_its_language()
    {
        var html = Html("# Title\n\nUse `npm i`.\n\n```python\nimport os\n```\n> quote", "README.md");
        Assert.Contains("<span class=\"hd\"># Title</span>", html, StringComparison.Ordinal);
        Assert.Contains("Use <span class=\"st\">`npm i`</span>.", html, StringComparison.Ordinal);
        Assert.Contains("<span class=\"cm\">```python</span>\n</span><span class=\"line\"><span class=\"kw\">import</span> os\n</span><span class=\"line\"><span class=\"cm\">```</span>", html, StringComparison.Ordinal);
        Assert.Contains("<span class=\"cm\">&gt; quote</span>", html, StringComparison.Ordinal);
    }

    [Fact]
    public void Diffs_mark_added_and_removed_lines()
    {
        var html = Html("--- a/x\n+++ b/x\n@@ -1 +1 @@\n-old\n+new\n same", "x.diff");
        Assert.Contains("<span class=\"de\">-old</span>", html, StringComparison.Ordinal);
        Assert.Contains("<span class=\"in\">+new</span>", html, StringComparison.Ordinal);
        Assert.Contains("<span class=\"kw\">@@ -1 +1 @@</span>", html, StringComparison.Ordinal);
        Assert.Contains("<span class=\"hd\">--- a/x</span>", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("a.c", "/*")]
    [InlineData("a.py", "\"\"\"")]
    [InlineData("a.js", "`")]
    [InlineData("a.html", "<a b=\"")]
    [InlineData("a.md", "```\n")]
    [InlineData("a.yaml", "key: ")]
    public void Unterminated_input_takes_linear_time(string fileName, string opener)
    {
        var text = opener + string.Concat(Enumerable.Repeat("x \"' # ${ <a b= // ", TextPreview.MaxBytes / 20));
        var timer = Stopwatch.StartNew();
        CodeHighlighter.Render(text, CodeLanguages.ForFileName(fileName), out var lines);
        Assert.Equal(opener.Count(c => c == '\n') + 1, lines);
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(5), $"Took {timer.Elapsed}");
    }

    [Fact]
    public void Emails_decode_as_utf8_with_other_bytes_read_as_latin1()
    {
        var email = TextEncodings.For(ContentTypes.Email);
        byte[] mixed = [.. Encoding.UTF8.GetBytes("Zoë ✓ 😀 "), .. Encoding.Latin1.GetBytes("Café à ñandú é")];
        Assert.Equal("Zoë ✓ 😀 Café à ñandú é", TextPreview.Decode(mixed, truncated: false, email).Text);

        // Every alignment against the reader's buffer, so characters split between reads are covered too.
        for (var pad = 0; pad < 40; pad++)
        {
            var padding = new string('x', 1000 + pad);
            using var reader = new StreamReader(new MemoryStream([.. Encoding.ASCII.GetBytes(padding), .. mixed]), email, true, 1024);
            Assert.Equal(padding + "Zoë ✓ 😀 Café à ñandú é", reader.ReadToEnd());
        }
        Assert.Same(Encoding.UTF8, TextEncodings.For(ContentTypes.PlainText));
    }

    [Fact]
    public void Decoding_drops_a_cut_character_a_bom_and_carriage_returns()
    {
        var bytes = Encoding.UTF8.GetBytes("﻿a\r\nb✓");
        Assert.Equal("a\nb✓", TextPreview.Decode(bytes, truncated: false).Text);
        Assert.Equal("a\nb", TextPreview.Decode(bytes.AsSpan(0, bytes.Length - 1), truncated: true).Text);
        Assert.Equal("a\nb✓", TextPreview.Decode(bytes, truncated: true).Text);
        Assert.Equal("a b ✓", new TextPreview("  a\n\n b\t✓ ", false).Summary());
        Assert.Equal("abc…", new TextPreview("abcdef", false).Summary(3));
    }

    private static async Task<JsonElement> UploadAsync(AvenvailFactory factory, string fileName, string content)
    {
        using var client = factory.TokenClient();
        var response = await client.PostAsync("/api/v1/uploads", new MultipartFormDataContent { { new ByteArrayContent(Encoding.UTF8.GetBytes(content)), "file", fileName } });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static string PathOf(JsonElement json, string property) => new Uri(json.GetProperty(property).GetString()!).AbsolutePath;

    [Fact]
    public async Task Share_pages_preview_text_with_highlighting()
    {
        await using var factory = new AvenvailFactory();
        using var anon = factory.AnonymousClient();
        var upload = await UploadAsync(factory, "hello.py", "# greet\nprint(\"<b>hi</b>\")\n");

        var response = await anon.GetAsync(PathOf(upload, "shareUrl"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var page = await response.Content.ReadAsStringAsync();
        Assert.Contains("<figure class=\"preview text\"><pre class=\"code\" style=\"--digits:2\"><code>", page, StringComparison.Ordinal);
        Assert.Contains("<span class=\"line\"><span class=\"cm\"># greet</span>\n</span>", page, StringComparison.Ordinal);
        Assert.DoesNotContain("<b>hi", page, StringComparison.Ordinal);
        Assert.Contains("<p>Python · 27 bytes · 2 lines</p>", page, StringComparison.Ordinal);
        Assert.Contains("<meta property=\"og:description\" content=\"# greet print(&quot;&lt;b&gt;hi&lt;/b&gt;&quot;)\">", page, StringComparison.Ordinal);
        Assert.Contains(">Raw</a>", page, StringComparison.Ordinal);
        Assert.Contains("<button type=\"button\" class=\"btn\" id=\"copy\" data-done=\"Copied\" hidden>", page, StringComparison.Ordinal);
        AssertOnlyCopyScript(page, response.Headers.GetValues("Content-Security-Policy").Single());

        var notes = await anon.GetStringAsync(PathOf(await UploadAsync(factory, "notes.txt", "just words"), "shareUrl"));
        Assert.Contains("<pre class=\"code wrap\"", notes, StringComparison.Ordinal);
        Assert.Contains("<p>Plain text · 10 bytes · 1 line</p>", notes, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Markup_previews_as_source_without_an_inline_link()
    {
        await using var factory = new AvenvailFactory();
        using var anon = factory.AnonymousClient();
        var page = await anon.GetStringAsync(PathOf(await UploadAsync(factory, "page.html", "<script>alert(1)</script>"), "shareUrl"));
        Assert.Contains("&lt;<span class=\"tg\">script</span>&gt;", page, StringComparison.Ordinal);
        Assert.Single(page.Split("<script").Skip(1));
        Assert.DoesNotContain(">Raw</a>", page, StringComparison.Ordinal);

        var svg = await anon.GetStringAsync(PathOf(await UploadAsync(factory, "icon.svg", "<svg xmlns=\"http://www.w3.org/2000/svg\"><script>alert(1)</script></svg>"), "shareUrl"));
        Assert.Contains("<p>HTML / XML · ", svg, StringComparison.Ordinal);
        Assert.Contains("&lt;<span class=\"tg\">script</span>&gt;", svg, StringComparison.Ordinal);
        Assert.DoesNotContain(">Raw</a>", svg, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Long_text_previews_its_start()
    {
        await using var factory = new AvenvailFactory();
        using var anon = factory.AnonymousClient();
        var text = string.Concat(Enumerable.Repeat("line of text\n", TextPreview.MaxBytes / 13 + 100));
        var page = await anon.GetStringAsync(PathOf(await UploadAsync(factory, "big.log", text), "shareUrl"));
        Assert.Contains("<p class=\"truncated\">Showing the first 512 KiB. Download the file to see the rest.</p>", page, StringComparison.Ordinal);
        Assert.DoesNotContain(" lines", page, StringComparison.Ordinal);
        Assert.DoesNotContain("id=\"copy\"", page, StringComparison.Ordinal);
        Assert.DoesNotContain("<script", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Limited_and_password_links_do_not_show_the_text()
    {
        await using var factory = new AvenvailFactory();
        using var owner = factory.TokenClient(factory.IssueToken([.. AvenvailClaims.AllScopes]));
        using var anon = factory.AnonymousClient();
        var id = (await UploadAsync(factory, "secret.txt", "launch codes")).GetProperty("id").GetString();
        foreach (var protection in new object[] { new { maxDownloads = 1 }, new { password = "correct horse" } })
        {
            var share = await (await owner.PostAsJsonAsync($"/api/v1/files/{id}/shares", protection)).Content.ReadFromJsonAsync<JsonElement>();
            var page = await anon.GetStringAsync(PathOf(share, "url"));
            Assert.DoesNotContain("launch codes", page, StringComparison.Ordinal);
            Assert.DoesNotContain("class=\"code", page, StringComparison.Ordinal);
            Assert.DoesNotContain("<script", page, StringComparison.Ordinal);
        }
    }

    private static void AssertOnlyCopyScript(string page, string csp)
    {
        var scripts = page.Split("<script>").Skip(1).Select(part => part[..part.IndexOf("</script>", StringComparison.Ordinal)]).ToList();
        var script = Assert.Single(scripts);
        var hash = Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(script)));
        Assert.Contains($"script-src 'sha256-{hash}';", csp, StringComparison.Ordinal);
        Assert.DoesNotContain("script-src 'unsafe-inline'", csp, StringComparison.Ordinal);
    }
}
