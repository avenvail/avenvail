using System.Globalization;
using System.Linq.Expressions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.ApiDocs;
using Avenvail.Api.Data;
using Avenvail.Api.Files;

namespace Avenvail.Api.FileData;

/// <summary>Why a part of a search can't run. <see cref="Code"/> is translated by the UI; <see cref="Message"/> is the English text.</summary>
public sealed record SearchProblem(string Code, string Message, IReadOnlyDictionary<string, object?> Args);

public static class SearchProperties
{
    public const string Tag = "tag";
    public const string Type = "type";
    public const string Folder = "in";
    public const string Field = "field";

    /// <summary>Keys the syntax uses itself, which fields can't have.</summary>
    public static readonly string[] Reserved = [Tag, Type, Folder];
}

/// <summary>
/// A part of a search with what it refers to: for a filter, the property, the field it names and its label, and the
/// tags or folders its values resolved to.
/// </summary>
public sealed record SearchPart(
    int Start, int Length, [property: ApiValues(typeof(SearchPartKinds))] string Kind, bool Negated, string? Key,
    [property: ApiValues(":", ">", ">=", "<", "<=")] string? Op, IReadOnlyList<string> Values, IReadOnlyList<bool> Quoted,
    [property: ApiValues(typeof(SearchProperties))] string? Property, Guid? FieldId, [property: ApiValues(typeof(FieldTypes))] string? FieldType, string? Label, IReadOnlyList<Guid> Ids, SearchProblem? Problem)
{
    /// <summary>Whether the field is included in search, so its text is matched through the index.</summary>
    public bool Indexed { get; init; }
}

/// <summary>A search query parsed and resolved against the caller's fields, tags and folders.</summary>
public sealed record ParsedSearch(SearchQuery Text, IReadOnlyList<SearchPart> Parts, IReadOnlyList<SearchProblem> Problems)
{
    public IEnumerable<SearchProblem> AllProblems => Problems.Concat(Parts.Where(p => p.Problem is not null).Select(p => p.Problem!));

    public bool IsValid => !AllProblems.Any();

    public IEnumerable<SearchPart> Filters => Parts.Where(p => p.Kind == SearchPartKinds.Filter);

    /// <summary>The words to highlight in match details: the search's own, plus those of text field filters.</summary>
    public SearchQuery Highlight => Text with
    {
        Include = [.. Text.Include, .. Filters
            .Where(p => !p.Negated && p.Indexed && p.FieldType is FieldTypes.Text or FieldTypes.LongText or FieldTypes.Link)
            .SelectMany(p => p.Values.Select((v, i) => SearchQuery.Fts(v, p.Quoted[i]) is { } fts ? new SearchTerm(fts, v) : null))
            .OfType<SearchTerm>()],
    };
}

/// <summary>Resolves and applies the filters of a search query (ADR 0014).</summary>
public static class SearchFilters
{
    public const int MaxFilters = 10;

    private static readonly string[] Comparisons = [">", ">=", "<", "<="];

    public static async Task<ParsedSearch> ParseAsync(AvenvailDbContext db, string? q, Guid ownerId, CancellationToken ct)
    {
        var syntax = SearchSyntax.Parse(q);
        var text = SearchQuery.From(syntax);
        var problems = new List<SearchProblem>();
        var filterCount = syntax.Count(p => p.Kind == SearchPartKinds.Filter);
        if (filterCount > MaxFilters)
        {
            problems.Add(Problem("search_too_many_filters", $"Use at most {MaxFilters} filters at once.", ("max", MaxFilters)));
        }
        var keys = syntax.Where(p => p.Kind == SearchPartKinds.Filter && !SearchProperties.Reserved.Contains(p.Key)).Select(p => p.Key!).Distinct().ToList();
        var fields = keys.Count == 0
            ? []
            : await db.Set<FieldDefinition>().AsNoTracking().Where(f => f.OwnerId == ownerId && keys.Contains(f.Key)).ToDictionaryAsync(f => f.Key, ct);
        var tagNames = syntax.Where(p => p.Key == SearchProperties.Tag).SelectMany(p => p.Values).Select(TagNames.Normalize).Distinct().ToList();
        var tags = tagNames.Count == 0
            ? []
            : await db.Tags.AsNoTracking().Where(t => t.OwnerId == ownerId && tagNames.Contains(t.NormalizedName)).ToDictionaryAsync(t => t.NormalizedName, t => t.Id, ct);
        var folders = syntax.Any(p => p.Key == SearchProperties.Folder)
            ? await db.Folders.AsNoTracking().Where(f => f.OwnerId == ownerId && f.State == FolderState.Active)
                .Select(f => new FolderRow(f.Id, f.ParentId, f.Name, f.NormalizedName)).ToListAsync(ct)
            : [];

        var parts = syntax.Select(p => p.Kind != SearchPartKinds.Filter
            ? Part(p, null, null, null)
            : p.Key switch
            {
                SearchProperties.Tag => Tag(p, tags),
                SearchProperties.Type => Type(p),
                SearchProperties.Folder => Folder(p, folders),
                _ => fields.TryGetValue(p.Key!, out var field)
                    ? Field(p, field)
                    : Part(p, null, null, Problem("search_field_unknown", $"No field has the key {p.Key}. Put text with a colon in quotes, such as \"10:30\".", ("key", p.Key))),
            }).ToList();
        return new ParsedSearch(text, parts, problems);
    }

    private sealed record FolderRow(Guid Id, Guid? ParentId, string Name, string NormalizedName);

    private static SearchPart Part(SyntaxPart p, string? property, string? label, SearchProblem? problem, IReadOnlyList<Guid>? ids = null, FieldDefinition? field = null) =>
        new(p.Start, p.Length, p.Kind, p.Negated, p.Key, p.Op, p.Values, p.Quoted, property, field?.Id, field?.Type, label, ids ?? [], problem) { Indexed = field?.Searchable == true };

    private static SearchProblem? Shape(SyntaxPart p, string label, bool comparable)
    {
        if (p.Op != ":" && !comparable)
        {
            return Problem("search_comparison_unsupported", $"{label} can't be compared; compare numbers and dates only.", ("label", label));
        }
        return p.Op != ":" && p.Values.Count == 0
            ? Problem("search_value_required", $"Add a value after {p.Key}{p.Op}", ("key", p.Key + p.Op))
            : null;
    }

    private static SearchPart Tag(SyntaxPart p, Dictionary<string, Guid> tags)
    {
        const string label = "Tag";
        if (Shape(p, label, false) is { } problem)
        {
            return Part(p, SearchProperties.Tag, label, problem);
        }
        var ids = new List<Guid>();
        foreach (var value in p.Values)
        {
            if (!tags.TryGetValue(TagNames.Normalize(value), out var id))
            {
                return Part(p, SearchProperties.Tag, label, Problem("search_tag_unknown", $"No tag is named {value}.", ("value", value)));
            }
            ids.Add(id);
        }
        return Part(p, SearchProperties.Tag, label, null, ids);
    }

    private static SearchPart Type(SyntaxPart p)
    {
        const string label = "Type";
        var problem = Shape(p, label, false);
        if (problem is null && p.Values.Count == 0)
        {
            problem = Problem("search_value_required", "Add a value after type:", ("key", "type:"));
        }
        problem ??= p.Values.Where(v => !FileCategories.All.Contains(v.ToLowerInvariant()))
            .Select(v => Problem("search_type_unknown", $"{v} isn't a type. Types are {string.Join(", ", FileCategories.All)}.", ("value", v), ("types", string.Join(", ", FileCategories.All))))
            .FirstOrDefault();
        return Part(p, SearchProperties.Type, label, problem);
    }

    private static SearchPart Folder(SyntaxPart p, List<FolderRow> folders)
    {
        const string label = "Folder";
        var problem = Shape(p, label, false);
        if (problem is null && p.Values.Count == 0)
        {
            problem = Problem("search_value_required", "Add a folder after in:", ("key", "in:"));
        }
        if (problem is not null)
        {
            return Part(p, SearchProperties.Folder, label, problem);
        }
        var ids = new List<Guid>();
        foreach (var value in p.Values)
        {
            var segments = value.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(FolderNames.Normalize).ToList();
            List<FolderRow> found;
            if (segments.Count == 1)
            {
                found = [.. folders.Where(f => f.NormalizedName == segments[0])];
            }
            else
            {
                Guid? parent = null;
                found = [];
                foreach (var segment in segments)
                {
                    var next = folders.FirstOrDefault(f => f.ParentId == parent && f.NormalizedName == segment);
                    if (next is null)
                    {
                        found = [];
                        break;
                    }
                    found = [next];
                    parent = next.Id;
                }
            }
            if (found.Count == 0)
            {
                return Part(p, SearchProperties.Folder, label, Problem("search_folder_unknown", $"No folder is named {value}.", ("value", value)));
            }
            if (found.Count > 1)
            {
                var paths = string.Join(", ", found.Select(f => Path(f, folders)).Order(StringComparer.OrdinalIgnoreCase));
                return Part(p, SearchProperties.Folder, label, Problem("search_folder_ambiguous", $"Several folders are named {value}: {paths}. Use the folder's path.", ("value", value), ("paths", paths)));
            }
            ids.Add(found[0].Id);
        }
        return Part(p, SearchProperties.Folder, label, null, ids);
    }

    private static string Path(FolderRow folder, List<FolderRow> folders)
    {
        var names = new List<string>();
        for (var f = folder; f is not null; f = f.ParentId is { } parent ? folders.FirstOrDefault(x => x.Id == parent) : null)
        {
            names.Insert(0, f.Name);
        }
        return string.Join('/', names);
    }

    private static SearchPart Field(SyntaxPart p, FieldDefinition field)
    {
        var label = field.Label;
        var comparable = field.Type is FieldTypes.Number or FieldTypes.Date;
        var problem = Shape(p, label, comparable);
        if (problem is null)
        {
            foreach (var value in p.Values)
            {
                problem = field.Type switch
                {
                    FieldTypes.Number when !TryNumber(value, out _) =>
                        Problem("search_number_invalid", $"{label} is a number field; {value} isn't a number.", ("label", label), ("value", value)),
                    FieldTypes.Date when !TryDate(value, out _) =>
                        Problem("search_date_invalid", $"{label} is a date field; use a date such as 2026-12-01.", ("label", label), ("value", value)),
                    FieldTypes.Boolean when TryBoolean(value) is null =>
                        Problem("search_boolean_invalid", $"{label} is a yes/no field; use yes or no.", ("label", label), ("value", value)),
                    FieldTypes.Choice when !FieldTypes.Choices(field.Options).Contains(value, StringComparer.OrdinalIgnoreCase) =>
                        Problem("search_choice_unknown", $"{value} isn't one of the choices of {label}.", ("label", label), ("value", value)),
                    FieldTypes.Text or FieldTypes.LongText or FieldTypes.Link when field.Searchable && SearchQuery.Words(value).Count == 0 =>
                        Problem("search_value_no_words", $"Search {label} for at least one word or number.", ("label", label)),
                    _ => null,
                };
                if (problem is not null)
                {
                    break;
                }
            }
        }
        return Part(p, SearchProperties.Field, label, problem, field: field);
    }

    /// <summary>Narrows <paramref name="files"/> by every filter of a valid search.</summary>
    public static IQueryable<StoredFile> Apply(AvenvailDbContext db, IQueryable<StoredFile> files, ParsedSearch search, Guid ownerId)
    {
        var n = 0;
        foreach (var part in search.Filters)
        {
            var predicate = Predicate(db, part, ownerId, n++);
            files = files.Where(part.Negated ? Not(predicate) : predicate);
        }
        return files;
    }

    private static Expression<Func<StoredFile, bool>> Predicate(AvenvailDbContext db, SearchPart part, Guid ownerId, int n)
    {
        switch (part.Property)
        {
            case SearchProperties.Tag:
                var tagIds = part.Ids.ToList();
                return tagIds.Count == 0 ? f => f.Tags.Any() : f => f.Tags.Any(ft => tagIds.Contains(ft.TagId));
            case SearchProperties.Type:
                return FileCategories.Any(part.Values.Select(v => v.ToLowerInvariant()));
            case SearchProperties.Folder:
                var scope = FolderScope(db, part.Ids, ownerId, n);
                return f => f.FolderId != null && scope.Contains(f.FolderId.Value);
        }
        var fieldId = part.FieldId!.Value;
        var values = db.Set<FileField>();
        if (part.Values.Count == 0)
        {
            return f => values.Any(v => v.FileId == f.Id && v.FieldId == fieldId);
        }
        switch (part.FieldType)
        {
            case FieldTypes.Number:
                if (part.Op != ":")
                {
                    TryNumber(part.Values[0], out var bound);
                    return part.Op switch
                    {
                        ">" => f => values.Any(v => v.FileId == f.Id && v.FieldId == fieldId && v.NumberValue > bound),
                        ">=" => f => values.Any(v => v.FileId == f.Id && v.FieldId == fieldId && v.NumberValue >= bound),
                        "<" => f => values.Any(v => v.FileId == f.Id && v.FieldId == fieldId && v.NumberValue < bound),
                        _ => f => values.Any(v => v.FileId == f.Id && v.FieldId == fieldId && v.NumberValue <= bound),
                    };
                }
                var numbers = part.Values.Select(v => TryNumber(v, out var x) ? x : 0).Cast<double?>().ToList();
                return f => values.Any(v => v.FileId == f.Id && v.FieldId == fieldId && numbers.Contains(v.NumberValue));
            case FieldTypes.Date:
                if (part.Op != ":")
                {
                    TryDate(part.Values[0], out var day);
                    return part.Op switch
                    {
                        ">" => f => values.Any(v => v.FileId == f.Id && v.FieldId == fieldId && v.DateValue > day),
                        ">=" => f => values.Any(v => v.FileId == f.Id && v.FieldId == fieldId && v.DateValue >= day),
                        "<" => f => values.Any(v => v.FileId == f.Id && v.FieldId == fieldId && v.DateValue < day),
                        _ => f => values.Any(v => v.FileId == f.Id && v.FieldId == fieldId && v.DateValue <= day),
                    };
                }
                var days = part.Values.Select(v => TryDate(v, out var d) ? d : DateTime.MinValue).Cast<DateTime?>().ToList();
                return f => values.Any(v => v.FileId == f.Id && v.FieldId == fieldId && days.Contains(v.DateValue));
            case FieldTypes.Boolean:
                var flags = part.Values.Select(v => TryBoolean(v) == true ? "true" : "false").Distinct().ToList();
                return f => values.Any(v => v.FileId == f.Id && v.FieldId == fieldId && flags.Contains(v.FilterText!));
            case FieldTypes.Choice:
                var choices = part.Values.Select(v => v.ToLowerInvariant()).ToList();
                return f => values.Any(v => v.FileId == f.Id && v.FieldId == fieldId && choices.Contains(v.FilterText!));
            case FieldTypes.List:
                Expression<Func<StoredFile, bool>>? any = null;
                foreach (var value in part.Values)
                {
                    var item = "\n" + value.ToLowerInvariant() + "\n";
                    Expression<Func<StoredFile, bool>> one = f => values.Any(v => v.FileId == f.Id && v.FieldId == fieldId && v.FilterText!.Contains(item));
                    any = any is null ? one : Or(any, one);
                }
                return any!;
            default:
                var ids = part.Indexed ? Words(db, part, ownerId, n) : Substring(db, part, ownerId, n);
                return f => ids.Contains(f.Id);
        }
    }

    /// <summary>Files whose entry for the field matches any value, each value's words as prefixes or its phrase.</summary>
    private static IQueryable<Guid> Words(AvenvailDbContext db, SearchPart part, Guid ownerId, int n)
    {
        var match = string.Join(" OR ", part.Values.Select((v, i) => "(" + SearchQuery.Fts(v, part.Quoted[i]) + ")"));
        var sql = $"""
            SELECT e."FileId" AS "Value" FROM "SearchEntriesFts" JOIN "SearchEntries" e ON e."Id" = "SearchEntriesFts"."rowid"
            WHERE "SearchEntriesFts" MATCH @fm{n} AND e."OwnerId" = @fo{n} AND e."Source" = 'field' AND e."SourceId" = @ff{n}
            """;
        return db.Database.SqlQueryRaw<Guid>(sql,
            new SqliteParameter($"@fm{n}", match), new SqliteParameter($"@fo{n}", Key(ownerId)), new SqliteParameter($"@ff{n}", Key(part.FieldId!.Value)));
    }

    private static IQueryable<Guid> Substring(AvenvailDbContext db, SearchPart part, Guid ownerId, int n)
    {
        var conditions = string.Join(" OR ", part.Values.Select((_, i) => $"""json_extract(v."Value", '$') LIKE @fs{n}_{i} ESCAPE '\'"""));
        var parameters = new List<object> { new SqliteParameter($"@fo{n}", Key(ownerId)), new SqliteParameter($"@ff{n}", Key(part.FieldId!.Value)) };
        parameters.AddRange(part.Values.Select((v, i) => new SqliteParameter($"@fs{n}_{i}", "%" + SearchIndex.EscapeLike(v) + "%")));
        var sql = $"""
            SELECT v."FileId" AS "Value" FROM "FileFields" v JOIN "Files" f ON f."Id" = v."FileId"
            WHERE v."FieldId" = @ff{n} AND f."OwnerId" = @fo{n} AND ({conditions})
            """;
        return db.Database.SqlQueryRaw<Guid>(sql, [.. parameters]);
    }

    private static IQueryable<Guid> FolderScope(AvenvailDbContext db, IReadOnlyList<Guid> ids, Guid ownerId, int n)
    {
        var sql = $"""
            WITH RECURSIVE tree("Id") AS (
                SELECT "Id" FROM "Folders" WHERE "Id" IN (SELECT "value" FROM json_each(@fi{n})) AND "OwnerId" = @fo{n} AND "State" = 'Active'
                UNION
                SELECT f."Id" FROM "Folders" f JOIN tree ON f."ParentId" = tree."Id" WHERE f."OwnerId" = @fo{n} AND f."State" = 'Active'
            )
            SELECT "Id" AS "Value" FROM tree
            """;
        return db.Database.SqlQueryRaw<Guid>(sql,
            new SqliteParameter($"@fi{n}", System.Text.Json.JsonSerializer.Serialize(ids.Select(Key))), new SqliteParameter($"@fo{n}", Key(ownerId)));
    }

    private static string Key(Guid id) => id.ToString().ToUpperInvariant();

    public static bool TryNumber(string value, out double number) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out number) && double.IsFinite(number);

    public static bool TryDate(string value, out DateTime day)
    {
        var ok = DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d);
        day = ok ? DateTime.SpecifyKind(d.ToDateTime(TimeOnly.MinValue), DateTimeKind.Utc) : default;
        return ok;
    }

    public static bool? TryBoolean(string value) => value.ToLowerInvariant() switch
    {
        "yes" or "true" => true,
        "no" or "false" => false,
        _ => null,
    };

    private static SearchProblem Problem(string code, string message, params (string Key, object? Value)[] args) =>
        new(code, message, args.ToDictionary(a => a.Key, a => a.Value));

    private static Expression<Func<StoredFile, bool>> Not(Expression<Func<StoredFile, bool>> e) =>
        Expression.Lambda<Func<StoredFile, bool>>(Expression.Not(e.Body), e.Parameters);

    private static Expression<Func<StoredFile, bool>> Or(Expression<Func<StoredFile, bool>> a, Expression<Func<StoredFile, bool>> b)
    {
        var body = new Rebind(b.Parameters[0], a.Parameters[0]).Visit(b.Body);
        return Expression.Lambda<Func<StoredFile, bool>>(Expression.OrElse(a.Body, body), a.Parameters);
    }

    private sealed class Rebind(ParameterExpression from, ParameterExpression to) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) => node == from ? to : base.VisitParameter(node);
    }
}
