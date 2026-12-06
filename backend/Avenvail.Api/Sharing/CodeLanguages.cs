using System.Collections.Frozen;

namespace Avenvail.Api.Sharing;

public enum CodeSyntax
{
    Code,
    Markup,
    Markdown,
    Diff,
}

/// <param name="HashComments"><c>#</c> starts a comment only at the start of a line or after whitespace, so <c>${#x}</c> and URL fragments stay code.</param>
/// <param name="Keys">Names before <c>:</c> or <c>=</c> at the start of a line (YAML, TOML, INI) or quoted names before <c>:</c> (JSON) are keys.</param>
public sealed record CodeLanguage(
    string Id,
    string Label,
    CodeSyntax Syntax = CodeSyntax.Code,
    string[]? LineComments = null,
    (string Open, string Close)[]? BlockComments = null,
    string Quotes = "\"'",
    bool TripleQuotes = false,
    bool MultilineQuotes = false,
    bool HashComments = false,
    bool Keys = false,
    bool Variables = false,
    bool CaseInsensitive = false,
    string Keywords = "",
    string Constants = "")
{
    private FrozenSet<string>? _keywords;
    private FrozenSet<string>? _constants;

    private StringComparer Comparer => CaseInsensitive ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public FrozenSet<string> KeywordSet => _keywords ??= Keywords.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToFrozenSet(Comparer);

    public FrozenSet<string> ConstantSet => _constants ??= Constants.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToFrozenSet(Comparer);
}

/// <summary>The languages share pages highlight, chosen by file extension. Keep frontend/app/utils/pastes.ts in step.</summary>
public static class CodeLanguages
{
    private static readonly string[] Slashes = ["//"];
    private static readonly (string, string)[] CBlock = [("/*", "*/")];

    private const string CLike = "true false null";

    public static readonly CodeLanguage Bash = new("bash", "Shell", LineComments: ["#"], HashComments: true, Variables: true, MultilineQuotes: true,
        Keywords: "if then else elif fi for while until do done case esac in function return local export readonly declare unset shift exit break continue select time source alias set trap eval exec",
        Constants: "true false");

    public static readonly CodeLanguage CSharp = new("csharp", "C#", LineComments: Slashes, BlockComments: CBlock,
        Keywords: "abstract as async await base bool break byte case catch char checked class const continue decimal default delegate do double else enum event explicit extern finally fixed float for foreach goto if implicit in init int interface internal is lock long namespace new object operator out override params private protected public readonly record ref required return sbyte sealed short sizeof stackalloc static string struct switch this throw try typeof uint ulong unchecked unsafe ushort using var virtual void volatile when where while with yield get set value let from select",
        Constants: CLike);

    public static readonly CodeLanguage C = new("c", "C / C++", LineComments: Slashes, BlockComments: CBlock,
        Keywords: "auto bool break case catch char class const constexpr continue default delete do double else enum explicit extern float for friend goto if inline int long namespace new noexcept operator private protected public register return short signed sizeof static struct switch template this throw try typedef typename union unsigned using virtual void volatile while include define ifdef ifndef endif pragma",
        Constants: "true false NULL nullptr");

    public static readonly CodeLanguage Css = new("css", "CSS", BlockComments: CBlock, LineComments: Slashes,
        Keywords: "important media import supports keyframes font-face layer container");

    public static readonly CodeLanguage Go = new("go", "Go", LineComments: Slashes, BlockComments: CBlock, Quotes: "\"'`", MultilineQuotes: true,
        Keywords: "break case chan const continue default defer else fallthrough for func go goto if import interface map package range return select struct switch type var any bool byte error float32 float64 int int8 int16 int32 int64 rune string uint uint8 uint16 uint32 uint64",
        Constants: "true false nil iota");

    public static readonly CodeLanguage Java = new("java", "Java / Kotlin", LineComments: Slashes, BlockComments: CBlock,
        Keywords: "abstract assert boolean break byte case catch char class const continue default do double else enum extends final finally float for if implements import instanceof int interface long native new package private protected public return short static super switch synchronized this throw throws transient try var void volatile while fun val when object companion data sealed override open suspend is in out",
        Constants: CLike);

    public static readonly CodeLanguage JavaScript = new("javascript", "JavaScript", LineComments: Slashes, BlockComments: CBlock, Quotes: "\"'`", MultilineQuotes: true,
        Keywords: "async await break case catch class const continue debugger default delete do else export extends finally for from function if import in instanceof let new of return static super switch this throw try typeof var void while with yield type interface enum implements private protected public readonly declare namespace abstract as satisfies keyof",
        Constants: "true false null undefined NaN Infinity");

    public static readonly CodeLanguage TypeScript = JavaScript with { Id = "typescript", Label = "TypeScript" };

    public static readonly CodeLanguage Json = new("json", "JSON", Quotes: "\"", Keys: true, Constants: CLike);

    public static readonly CodeLanguage Lua = new("lua", "Lua", LineComments: ["--"], BlockComments: [("--[[", "]]")],
        Keywords: "and break do else elseif end for function goto if in local not or repeat return then until while",
        Constants: "true false nil");

    public static readonly CodeLanguage Php = new("php", "PHP", LineComments: ["//", "#"], BlockComments: CBlock, HashComments: true, Variables: true,
        Keywords: "abstract and array as break callable case catch class clone const continue declare default do echo else elseif empty enddeclare endfor endforeach endif endswitch endwhile extends final finally fn for foreach function global goto if implements include instanceof insteadof interface isset list match namespace new or print private protected public readonly require return static switch throw trait try unset use var while yield",
        Constants: "true false null TRUE FALSE NULL");

    public static readonly CodeLanguage PowerShell = new("powershell", "PowerShell", LineComments: ["#"], BlockComments: [("<#", "#>")], HashComments: true, Variables: true, CaseInsensitive: true,
        Keywords: "begin break catch class continue data do dynamicparam else elseif end enum exit filter finally for foreach from function if in param process return switch throw trap try until using var while",
        Constants: "true false null");

    public static readonly CodeLanguage Python = new("python", "Python", LineComments: ["#"], HashComments: true, TripleQuotes: true,
        Keywords: "and as assert async await break class continue def del elif else except finally for from global if import in is lambda nonlocal not or pass raise return try while with yield match case self print",
        Constants: "True False None");

    public static readonly CodeLanguage Ruby = new("ruby", "Ruby", LineComments: ["#"], HashComments: true,
        Keywords: "alias and begin break case class def defined do else elsif end ensure for if in module next not or redo rescue retry return self super then undef unless until when while yield require puts attr_accessor attr_reader",
        Constants: "true false nil");

    public static readonly CodeLanguage Rust = new("rust", "Rust", LineComments: Slashes, BlockComments: CBlock, Quotes: "\"",
        Keywords: "as async await break const continue crate dyn else enum extern fn for if impl in let loop match mod move mut pub ref return self Self static struct super trait type unsafe use where while i8 i16 i32 i64 i128 isize u8 u16 u32 u64 u128 usize f32 f64 bool char str String Vec Option Result Some None Ok Err",
        Constants: "true false");

    public static readonly CodeLanguage Sql = new("sql", "SQL", LineComments: ["--"], BlockComments: CBlock, Quotes: "'\"`", CaseInsensitive: true,
        Keywords: "add all alter and as asc begin between by case check column commit constraint create cross database default delete desc distinct drop else end exists foreign from full group having if in index inner insert into is join key left like limit not null offset on or order outer primary references returning right rollback select set table then transaction union unique update values view when where with integer int text varchar real blob boolean date timestamp count sum avg min max",
        Constants: "true false");

    public static readonly CodeLanguage Swift = new("swift", "Swift", LineComments: Slashes, BlockComments: CBlock, Quotes: "\"",
        Keywords: "as associatedtype break case catch class continue default defer do else enum extension fallthrough fileprivate for func guard if import in init inout internal is let open operator private protocol public repeat rethrows return self Self static struct subscript super switch throw throws try typealias var where while async await some any",
        Constants: "true false nil");

    public static readonly CodeLanguage Toml = new("toml", "TOML / INI", LineComments: ["#", ";"], HashComments: true, Keys: true, Constants: "true false");

    public static readonly CodeLanguage Yaml = new("yaml", "YAML", LineComments: ["#"], HashComments: true, Keys: true, Constants: "true false null yes no on off ~");

    public static readonly CodeLanguage Dockerfile = new("dockerfile", "Dockerfile", LineComments: ["#"], HashComments: true, Variables: true, CaseInsensitive: false,
        Keywords: "FROM AS RUN CMD LABEL EXPOSE ENV ADD COPY ENTRYPOINT VOLUME USER WORKDIR ARG ONBUILD STOPSIGNAL HEALTHCHECK SHELL");

    public static readonly CodeLanguage Markup = new("html", "HTML / XML", CodeSyntax.Markup);

    public static readonly CodeLanguage Markdown = new("markdown", "Markdown", CodeSyntax.Markdown);

    public static readonly CodeLanguage Diff = new("diff", "Diff", CodeSyntax.Diff);

    private static readonly FrozenDictionary<string, CodeLanguage> ByExtension = Index(
    [
        (Bash, ".sh .bash .zsh .fish .env"),
        (CSharp, ".cs .csx"),
        (C, ".c .h .cpp .cc .cxx .hpp .hh"),
        (Css, ".css .scss .less"),
        (Go, ".go"),
        (Java, ".java .kt .kts .scala .groovy .gradle .dart"),
        (JavaScript, ".js .mjs .cjs .jsx"),
        (TypeScript, ".ts .tsx .mts .cts"),
        (Json, ".json .jsonc .json5 .geojson .webmanifest .ipynb"),
        (Lua, ".lua"),
        (Php, ".php"),
        (PowerShell, ".ps1 .psm1 .psd1"),
        (Python, ".py .pyw .pyi"),
        (Ruby, ".rb .rake .gemspec"),
        (Rust, ".rs"),
        (Sql, ".sql"),
        (Swift, ".swift"),
        (Toml, ".toml .ini .cfg .conf .properties"),
        (Yaml, ".yaml .yml"),
        (Markup, ".html .htm .xml .svg .xaml .csproj .vue .svelte .plist"),
        (Dockerfile, ".dockerfile"),
        (Markdown, ".md .markdown .mdx"),
        (Diff, ".diff .patch"),
    ]);

    private static readonly FrozenDictionary<string, CodeLanguage> ByName = Index(
    [
        (Dockerfile, "Dockerfile Containerfile"),
        (Bash, "Makefile .bashrc .zshrc .profile"),
        (Toml, ".gitconfig .editorconfig"),
    ]);

    /// <summary>Extensions and file names with a language; the paste dialog's list (frontend utils/pastes.ts) must match.</summary>
    internal static IEnumerable<KeyValuePair<string, CodeLanguage>> Known => ByExtension.Concat(ByName);

    private static FrozenDictionary<string, CodeLanguage> Index((CodeLanguage Language, string Keys)[] map) =>
        map.SelectMany(m => m.Keys.Split(' ').Select(k => KeyValuePair.Create(k, m.Language))).ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    /// <summary>Null for plain text, logs and anything else without a known extension.</summary>
    public static CodeLanguage? ForFileName(string fileName)
    {
        var name = Path.GetFileName(fileName);
        if (ByName.TryGetValue(name, out var named))
        {
            return named;
        }
        var extension = Path.GetExtension(name);
        if (ByExtension.TryGetValue(extension, out var language))
        {
            return language;
        }
        // .txt always means plain text, so a paste saved as plain text never turns into a Dockerfile.
        return name.StartsWith("Dockerfile.", StringComparison.OrdinalIgnoreCase) && !extension.Equals(".txt", StringComparison.OrdinalIgnoreCase) ? Dockerfile : null;
    }
}
