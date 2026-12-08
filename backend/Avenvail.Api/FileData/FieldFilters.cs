using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Data;
using Avenvail.Api.Library;

namespace Avenvail.Api.FileData;

/// <summary>Filters a file listing by <c>field.{id}=value</c> query parameters.</summary>
public static class FieldFilters
{
    public const string Prefix = "field.";
    public const int MaxFilters = 10;

    public sealed record Result(IQueryable<StoredFile> Query, LibraryProblem? Problem);

    public static async Task<Result> ApplyAsync(AvenvailDbContext db, IQueryable<StoredFile> query, IEnumerable<KeyValuePair<string, string>> parameters, Guid ownerId, CancellationToken ct)
    {
        var filters = new List<(Guid Id, string Value)>();
        foreach (var (key, given) in parameters)
        {
            if (!key.StartsWith(Prefix, StringComparison.Ordinal))
            {
                continue;
            }
            if (!Guid.TryParse(key[Prefix.Length..], out var id))
            {
                return new Result(query, Invalid($"'{key}' doesn't name a field id."));
            }
            filters.Add((id, given.Trim()));
        }
        if (filters.Count == 0)
        {
            return new Result(query, null);
        }
        if (filters.Count > MaxFilters)
        {
            return new Result(query, Invalid($"Filter by at most {MaxFilters} fields at once."));
        }
        var ids = filters.Select(f => f.Id).Distinct().ToList();
        var fields = await db.Set<FieldDefinition>().AsNoTracking().Where(f => ids.Contains(f.Id) && f.OwnerId == ownerId).ToDictionaryAsync(f => f.Id, ct);
        if (fields.Count != ids.Count)
        {
            return new Result(query, LibraryProblems.FieldNotFound);
        }
        var values = db.Set<FileField>();
        foreach (var (id, raw) in filters)
        {
            var field = fields[id];
            if (raw.Length == 0)
            {
                query = query.Where(f => values.Any(v => v.FileId == f.Id && v.FieldId == id));
                continue;
            }
            switch (field.Type)
            {
                case FieldTypes.Number:
                    if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var n))
                    {
                        return new Result(query, Invalid($"'{field.Label}' is a number field."));
                    }
                    query = query.Where(f => values.Any(v => v.FileId == f.Id && v.FieldId == id && v.NumberValue == n));
                    break;
                case FieldTypes.Date:
                    if (!DateOnly.TryParseExact(raw, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                    {
                        return new Result(query, Invalid($"'{field.Label}' is a date field; use a date such as 2026-12-01."));
                    }
                    var day = DateTime.SpecifyKind(d.ToDateTime(TimeOnly.MinValue), DateTimeKind.Utc);
                    query = query.Where(f => values.Any(v => v.FileId == f.Id && v.FieldId == id && v.DateValue == day));
                    break;
                case FieldTypes.List:
                    var item = "\n" + raw.ToLowerInvariant() + "\n";
                    query = query.Where(f => values.Any(v => v.FileId == f.Id && v.FieldId == id && v.FilterText!.Contains(item)));
                    break;
                case FieldTypes.Boolean:
                    var flag = raw.ToLowerInvariant() is "true" or "yes" or "1" ? "true" : "false";
                    query = query.Where(f => values.Any(v => v.FileId == f.Id && v.FieldId == id && v.FilterText == flag));
                    break;
                default:
                    var text = raw.ToLowerInvariant();
                    query = query.Where(f => values.Any(v => v.FileId == f.Id && v.FieldId == id && v.FilterText == text));
                    break;
            }
        }
        return new Result(query, null);
    }

    private static LibraryProblem Invalid(string detail) =>
        new(StatusCodes.Status400BadRequest, "field_filter_invalid", detail);
}
