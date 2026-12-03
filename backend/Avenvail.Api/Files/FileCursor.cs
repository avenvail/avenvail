using System.Globalization;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Data;

namespace Avenvail.Api.Files;

/// <summary>Opaque keyset cursor: the last row's sort key plus its id as a unique tie-breaker.</summary>
public sealed record FileCursor(Guid Id, string? Name, long Size)
{
    private const string NoCase = "NOCASE";

    /// <summary>For <c>best</c>, <paramref name="size"/> carries the score.</summary>
    public static string Encode(string sort, Guid id, string name, long size)
    {
        var key = sort switch
        {
            "name-asc" or "name-desc" => name,
            "size-asc" or "size-desc" or "best" => size.ToString(CultureInfo.InvariantCulture),
            _ => "",
        };
        return WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes($"{sort}\n{id}\n{key}"));
    }

    public static FileCursor? Parse(string cursor, string sort)
    {
        string[] parts;
        try
        {
            parts = Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(cursor)).Split('\n', 3);
        }
        catch (FormatException)
        {
            return null;
        }
        if (parts.Length != 3 || parts[0] != sort || !Guid.TryParse(parts[1], out var id))
        {
            return null;
        }
        long size = 0;
        if ((sort.StartsWith("size", StringComparison.Ordinal) || sort == "best") && !long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out size))
        {
            return null;
        }
        return new FileCursor(id, parts[2], size);
    }

    public static IQueryable<StoredFile> Apply(IQueryable<StoredFile> query, string sort, FileCursor? after)
    {
        switch (sort)
        {
            case "oldest":
                if (after is not null)
                {
                    query = query.Where(f => f.Id.CompareTo(after.Id) > 0);
                }
                return query.OrderBy(f => f.Id);
            case "name-asc":
                if (after is not null)
                {
                    var name = after.Name!;
                    query = query.Where(f =>
                        string.Compare(EF.Functions.Collate(f.DisplayName, NoCase), name) > 0 ||
                        (EF.Functions.Collate(f.DisplayName, NoCase) == name && f.Id.CompareTo(after.Id) > 0));
                }
                return query.OrderBy(f => EF.Functions.Collate(f.DisplayName, NoCase)).ThenBy(f => f.Id);
            case "name-desc":
                if (after is not null)
                {
                    var name = after.Name!;
                    query = query.Where(f =>
                        string.Compare(EF.Functions.Collate(f.DisplayName, NoCase), name) < 0 ||
                        (EF.Functions.Collate(f.DisplayName, NoCase) == name && f.Id.CompareTo(after.Id) < 0));
                }
                return query.OrderByDescending(f => EF.Functions.Collate(f.DisplayName, NoCase)).ThenByDescending(f => f.Id);
            case "size-asc":
                if (after is not null)
                {
                    var size = after.Size;
                    query = query.Where(f => f.Size > size || (f.Size == size && f.Id.CompareTo(after.Id) > 0));
                }
                return query.OrderBy(f => f.Size).ThenBy(f => f.Id);
            case "size-desc":
                if (after is not null)
                {
                    var size = after.Size;
                    query = query.Where(f => f.Size < size || (f.Size == size && f.Id.CompareTo(after.Id) < 0));
                }
                return query.OrderByDescending(f => f.Size).ThenByDescending(f => f.Id);
            default:
                if (after is not null)
                {
                    query = query.Where(f => f.Id.CompareTo(after.Id) < 0);
                }
                return query.OrderByDescending(f => f.Id);
        }
    }
}
