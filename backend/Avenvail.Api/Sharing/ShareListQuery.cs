using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Data;
using Avenvail.Api.FileData;
using Avenvail.Api.Security;

namespace Avenvail.Api.Sharing;

/// <summary>Search, filters, sort order and keyset cursor for the shared links list.</summary>
public sealed partial class ShareListQuery
{
    public static readonly TimeSpan ExpiringSoon = TimeSpan.FromDays(7);

    private static readonly string[] States = ["all", "active", "inactive"];
    private static readonly string[] Accesses = ["public", "password"];
    private static readonly string[] Expiries = ["never", "soon"];
    private static readonly string[] Sorts = ["created", "expires", "activity"];

    public sealed record ParseError(string Code, string Message);

    public sealed record Parsed(ShareListQuery? Query, ParseError? Error);

    public string State { get; }
    public string? Access { get; }
    public string? Expiry { get; }
    public string Sort { get; }
    private readonly DateTime? _afterKey;
    private readonly Guid? _afterId;

    private ShareListQuery(string state, string? access, string? expiry, string sort, DateTime? afterKey, Guid? afterId)
    {
        State = state;
        Access = access;
        Expiry = expiry;
        Sort = sort;
        _afterKey = afterKey;
        _afterId = afterId;
    }

    public static Parsed Parse(string? state, string? access, string? expiry, string? sort, string? cursor)
    {
        state ??= "all";
        sort ??= "created";
        if (!States.Contains(state))
        {
            return Fail("invalid_state", "State must be all, active or inactive.");
        }
        if (access is not null && !Accesses.Contains(access))
        {
            return Fail("invalid_filter", "Access must be public or password.");
        }
        if (expiry is not null && !Expiries.Contains(expiry))
        {
            return Fail("invalid_filter", "Expiry must be never or soon.");
        }
        if (!Sorts.Contains(sort))
        {
            return Fail("invalid_sort", "Sort must be created, expires or activity.");
        }
        DateTime? afterKey = null;
        Guid? afterId = null;
        if (cursor is not null)
        {
            if (!TryParseCursor(cursor, sort, out afterKey, out var id))
            {
                return Fail("invalid_cursor", "The page cursor is not valid. Reload the list.");
            }
            afterId = id;
        }
        return new Parsed(new ShareListQuery(state, access, expiry, sort, afterKey, afterId), null);
    }

    private static Parsed Fail(string code, string message) => new(null, new ParseError(code, message));

    private static bool TryParseCursor(string cursor, string sort, out DateTime? key, out Guid id)
    {
        key = null;
        if (sort == "created")
        {
            return Guid.TryParse(cursor, out id);
        }
        id = default;
        var dot = cursor.IndexOf('.', StringComparison.Ordinal);
        if (dot < 0
            || !long.TryParse(cursor.AsSpan(0, dot), NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
            || ticks > DateTime.MaxValue.Ticks
            || !Guid.TryParse(cursor.AsSpan(dot + 1), out id))
        {
            return false;
        }
        key = new DateTime(ticks, DateTimeKind.Utc);
        return true;
    }

    /// <summary>Search, access and expiry filters, but not the state, so tab counts can share them.</summary>
    public IQueryable<Share> Filter(IQueryable<Share> query, string? search, DateTime now)
    {
        if (!string.IsNullOrWhiteSpace(search))
        {
            var text = search.Trim();
            if (LinkToken(text) is { } token)
            {
                var hash = SecretTokens.Hash(token);
                var pattern = "%" + SearchIndex.EscapeLike(text) + "%";
                query = query.Where(s => s.TokenHash == hash
                    || EF.Functions.Like(s.Name!, pattern, "\\")
                    || EF.Functions.Like(s.File!.DisplayName, pattern, "\\")
                    || EF.Functions.Like(s.Folder!.Name, pattern, "\\")
                    || s.Files.Any(f => f.File.State == FileState.Active && EF.Functions.Like(f.File.DisplayName, pattern, "\\")));
            }
            else
            {
                var pattern = "%" + SearchIndex.EscapeLike(text) + "%";
                query = query.Where(s => EF.Functions.Like(s.Name!, pattern, "\\")
                    || EF.Functions.Like(s.File!.DisplayName, pattern, "\\")
                    || EF.Functions.Like(s.Folder!.Name, pattern, "\\")
                    || s.Files.Any(f => f.File.State == FileState.Active && EF.Functions.Like(f.File.DisplayName, pattern, "\\")));
            }
        }
        query = Access switch
        {
            "public" => query.Where(s => s.PasswordHash == null),
            "password" => query.Where(s => s.PasswordHash != null),
            _ => query,
        };
        var soon = now + ExpiringSoon;
        return Expiry switch
        {
            "never" => query.Where(s => s.ExpiresAt == null),
            "soon" => InState(query, "active", now).Where(s => s.ExpiresAt != null && s.ExpiresAt <= soon),
            _ => query,
        };
    }

    public static IQueryable<Share> InState(IQueryable<Share> query, string state, DateTime now) => state switch
    {
        "active" => query.Where(s => s.RevokedAt == null && (s.ExpiresAt == null || s.ExpiresAt > now) && (s.MaxDownloads == null || s.DownloadCount < s.MaxDownloads)
            && (s.FileId != null || s.FolderId != null || s.Files.Any(f => f.File.State == FileState.Active))),
        "inactive" => query.Where(s => s.RevokedAt != null || (s.ExpiresAt != null && s.ExpiresAt <= now) || (s.MaxDownloads != null && s.DownloadCount >= s.MaxDownloads)
            || (s.FileId == null && s.FolderId == null && !s.Files.Any(f => f.File.State == FileState.Active))),
        _ => query,
    };

    /// <summary>Orders the query and skips past the cursor. Ties on the sort key fall back to the share id.</summary>
    public IQueryable<Share> Page(IQueryable<Share> query)
    {
        var never = DateTime.MaxValue;
        var unused = DateTime.MinValue;
        switch (Sort)
        {
            case "expires":
                if (_afterKey is { } e && _afterId is { } eid)
                {
                    query = query.Where(s => (s.ExpiresAt ?? never) > e || ((s.ExpiresAt ?? never) == e && s.Id.CompareTo(eid) < 0));
                }
                return query.OrderBy(s => s.ExpiresAt ?? never).ThenByDescending(s => s.Id);
            case "activity":
                if (_afterKey is { } a && _afterId is { } aid)
                {
                    query = query.Where(s => (s.LastAccessedAt ?? unused) < a || ((s.LastAccessedAt ?? unused) == a && s.Id.CompareTo(aid) < 0));
                }
                return query.OrderByDescending(s => s.LastAccessedAt ?? unused).ThenByDescending(s => s.Id);
            default:
                if (_afterId is { } id)
                {
                    query = query.Where(s => s.Id.CompareTo(id) < 0);
                }
                return query.OrderByDescending(s => s.Id);
        }
    }

    public string CursorAfter(Share last) => Sort switch
    {
        "expires" => Cursor(last.ExpiresAt ?? DateTime.MaxValue, last.Id),
        "activity" => Cursor(last.LastAccessedAt ?? DateTime.MinValue, last.Id),
        _ => last.Id.ToString(),
    };

    private static string Cursor(DateTime key, Guid id) => $"{key.Ticks.ToString(CultureInfo.InvariantCulture)}.{id}";

    /// <summary>The token in a pasted share link (any of its /s/{token} addresses) or a bare token.</summary>
    public static string? LinkToken(string text)
    {
        var match = LinkPattern().Match(text);
        return match.Success ? match.Groups["token"].Value : null;
    }

    [GeneratedRegex(@"^(?:.*/s/)?(?<token>[A-Za-z0-9_-]{43})(?:/raw)?(?:[/?#].*)?$")]
    private static partial Regex LinkPattern();
}
