using System.Globalization;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Data;

namespace Avenvail.Api.Files;

public static class FolderNames
{
    public const int MaxLength = 255;

    /// <summary>Returns the trimmed name, or null when it is empty, too long or has path or control characters.</summary>
    public static string? Clean(string? name)
    {
        var trimmed = name?.Trim().Normalize(NormalizationForm.FormC);
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > MaxLength || trimmed is "." or "..")
        {
            return null;
        }
        foreach (var c in trimmed)
        {
            if (c is '/' or '\\' || char.IsControl(c) || CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.Format)
            {
                return null;
            }
        }
        return trimmed;
    }

    public static string Normalize(string name) => name.Normalize(NormalizationForm.FormC).ToUpperInvariant();

    public static Task<bool> TakenAsync(AvenvailDbContext db, Guid ownerId, Guid? parentId, string name, Guid? except, CancellationToken ct)
    {
        var normalized = Normalize(name);
        return db.Folders.AnyAsync(f => f.OwnerId == ownerId && f.ParentId == parentId && f.State == FolderState.Active &&
            f.NormalizedName == normalized && f.Id != except, ct);
    }

    /// <summary>The name itself, or "name (2)", "name (3)" and so on when a sibling already uses it.</summary>
    public static async Task<string> FreeNameAsync(AvenvailDbContext db, Guid ownerId, Guid? parentId, string name, CancellationToken ct)
    {
        var candidate = name;
        for (var n = 2; await TakenAsync(db, ownerId, parentId, candidate, null, ct); n++)
        {
            var suffix = $" ({n})";
            candidate = name[..Math.Min(name.Length, MaxLength - suffix.Length)] + suffix;
        }
        return candidate;
    }
}
