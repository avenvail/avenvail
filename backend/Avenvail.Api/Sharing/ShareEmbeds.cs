using System.Globalization;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Common;
using Avenvail.Api.Data;
using Avenvail.Api.Files;
using Avenvail.Api.Security;

namespace Avenvail.Api.Sharing;

/// <summary>
/// How a user's share links look when pasted into Discord, Slack and other apps that unfurl links: the title,
/// description, site name and accent colour, with <c>{file.name}</c>-style variables filled in per file.
/// </summary>
/// <param name="Enabled">False sends no preview tags, so apps show the page title at most.</param>
/// <param name="Title">Template for the preview title; empty means the file or folder name.</param>
/// <param name="Description">Template for the text under the title; empty means none, or the first lines of a text file.</param>
/// <param name="SiteName">Template for the small line above the title; empty means Avenvail.</param>
/// <param name="Color">Accent colour as #RRGGBB, such as the bar on a Discord embed; empty means none.</param>
public sealed record ShareEmbedSettings(bool Enabled = true, string? Title = null, string? Description = null, string? SiteName = null, string? Color = null)
{
    public static readonly ShareEmbedSettings Default = new();
}

public static partial class ShareEmbeds
{
    public const string PreferenceKey = "share-embed";
    public const int MaxTitleLength = 200;
    public const int MaxDescriptionLength = 500;
    public const int MaxSiteNameLength = 100;
    public const string DefaultSiteName = "Avenvail";

    /// <summary>The variables a template can use, in the order the settings page lists them.</summary>
    public static readonly string[] Variables = ["file.name", "file.size", "file.type", "file.uploaded", "file.width", "file.height", "user.name"];

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [GeneratedRegex("^#[0-9A-Fa-f]{6}$")]
    private static partial Regex ColorPattern();

    [GeneratedRegex(@"\{([a-z]+\.[a-z]+)\}")]
    private static partial Regex VariablePattern();

    public static void MapShareEmbedEndpoints(this IEndpointRouteBuilder app)
    {
        var account = app.MapGroup("/api/v1/account").RequireAuthorization(AuthPolicies.Session).DisableAntiforgery();
        account.MapGet("/link-previews", GetAsync).WithName("GetLinkPreviewSettings").WithSummary("Get link preview settings").Produces<ShareEmbedSettings>();
        account.MapPut("/link-previews", PutAsync).WithName("UpdateLinkPreviewSettings").WithSummary("Update link preview settings").Produces<ShareEmbedSettings>();
    }

    private static async Task<IResult> GetAsync(ClaimsPrincipal user, AvenvailDbContext db, CancellationToken ct) =>
        Results.Json(await LoadAsync(db, FileEndpoints.OwnerId(user), ct), Json);

    private static async Task<IResult> PutAsync(ShareEmbedSettings body, ClaimsPrincipal user, AvenvailDbContext db, CancellationToken ct)
    {
        var settings = Normalize(body);
        if (Validate(settings) is { } problem)
        {
            return problem;
        }
        var ownerId = FileEndpoints.OwnerId(user);
        var value = JsonSerializer.Serialize(settings, Json);
        var stored = await db.UserPreferences.SingleOrDefaultAsync(p => p.UserId == ownerId && p.Key == PreferenceKey, ct);
        if (stored is null)
        {
            db.UserPreferences.Add(new UserPreference { UserId = ownerId, Key = PreferenceKey, Value = value });
        }
        else
        {
            stored.Value = value;
            stored.UpdatedAt = DateTime.UtcNow;
        }
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            return ApiProblems.Result(StatusCodes.Status409Conflict, "link_previews_conflict", "Link previews changed at the same time. Try again.");
        }
        return Results.Json(settings, Json);
    }

    internal static ShareEmbedSettings Normalize(ShareEmbedSettings s) => new(
        s.Enabled,
        Blank(s.Title),
        Blank(s.Description),
        Blank(s.SiteName),
        Blank(s.Color)?.ToUpperInvariant());

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static IResult? Validate(ShareEmbedSettings s)
    {
        if (s.Title?.Length > MaxTitleLength)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "embed_title_too_long", $"The title can be at most {MaxTitleLength} characters.", new { max = MaxTitleLength });
        }
        if (s.Description?.Length > MaxDescriptionLength)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "embed_description_too_long", $"The description can be at most {MaxDescriptionLength} characters.", new { max = MaxDescriptionLength });
        }
        if (s.SiteName?.Length > MaxSiteNameLength)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "embed_site_name_too_long", $"The site name can be at most {MaxSiteNameLength} characters.", new { max = MaxSiteNameLength });
        }
        if (s.Color is { } color && !ColorPattern().IsMatch(color))
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "embed_color_invalid", "The colour must be a hex code such as #7560C5.");
        }
        return null;
    }

    public static async Task<ShareEmbedSettings> LoadAsync(AvenvailDbContext db, Guid ownerId, CancellationToken ct)
    {
        var stored = await db.UserPreferences.AsNoTracking().Where(p => p.UserId == ownerId && p.Key == PreferenceKey).Select(p => p.Value).SingleOrDefaultAsync(ct);
        if (stored is null)
        {
            return ShareEmbedSettings.Default;
        }
        try
        {
            return JsonSerializer.Deserialize<ShareEmbedSettings>(stored, Json) ?? ShareEmbedSettings.Default;
        }
        catch (JsonException)
        {
            return ShareEmbedSettings.Default;
        }
    }

    /// <summary>Replaces known variables; unknown ones stay as typed so a mistake shows in the preview.</summary>
    public static string Render(string template, IReadOnlyDictionary<string, string> values) =>
        VariablePattern().Replace(template, m => values.TryGetValue(m.Groups[1].Value, out var v) ? v : m.Value).Trim();

    // Apps cache a card and show it to everyone, so the date doesn't follow the language of whoever fetched it.
    private static string Day(DateTime utc, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone).ToString("MMM d, yyyy", CultureInfo.InvariantCulture);

    public static Dictionary<string, string> FileValues(StoredFile file, string ownerName, string size, TimeZoneInfo ownerZone) => new()
    {
        ["file.name"] = file.DisplayName,
        ["file.size"] = size,
        ["file.type"] = file.MimeType,
        ["file.uploaded"] = Day(file.CreatedAt, ownerZone),
        ["file.width"] = file.Width?.ToString(CultureInfo.InvariantCulture) ?? "",
        ["file.height"] = file.Height?.ToString(CultureInfo.InvariantCulture) ?? "",
        ["user.name"] = ownerName,
    };

    public static Dictionary<string, string> CollectionValues(string name, string size, DateTime created, string ownerName, TimeZoneInfo ownerZone) => new()
    {
        ["file.name"] = name,
        ["file.size"] = size,
        ["file.type"] = "",
        ["file.uploaded"] = Day(created, ownerZone),
        ["file.width"] = "",
        ["file.height"] = "",
        ["user.name"] = ownerName,
    };

    /// <summary>The text tags every preview shares: title, description, site name, URL and accent colour.</summary>
    public static string TextTags(ShareEmbedSettings s, IReadOnlyDictionary<string, string> values, string defaultTitle, string? defaultDescription, string url)
    {
        var title = Clip(Pick(s.Title, values) ?? defaultTitle, MaxTitleLength);
        var description = Pick(s.Description, values) ?? defaultDescription;
        var site = Pick(s.SiteName, values) ?? DefaultSiteName;
        var meta = new StringBuilder()
            .Append($"<meta property=\"og:title\" content=\"{Enc(title)}\"><meta name=\"twitter:title\" content=\"{Enc(title)}\">")
            .Append($"<meta property=\"og:url\" content=\"{Enc(url)}\">")
            .Append($"<meta property=\"og:site_name\" content=\"{Enc(Clip(site, MaxSiteNameLength))}\">");
        if (description is { Length: > 0 })
        {
            var clipped = Clip(description, MaxDescriptionLength);
            meta.Append($"<meta property=\"og:description\" content=\"{Enc(clipped)}\"><meta name=\"twitter:description\" content=\"{Enc(clipped)}\"><meta name=\"description\" content=\"{Enc(clipped)}\">");
        }
        if (s.Color is { } color)
        {
            meta.Append($"<meta name=\"theme-color\" content=\"{Enc(color)}\">");
        }
        return meta.ToString();
    }

    private static string? Pick(string? template, IReadOnlyDictionary<string, string> values) =>
        template is null ? null : Render(template, values) is { Length: > 0 } rendered ? rendered : null;

    private static string Clip(string value, int max) => value.Length <= max ? value : value[..(max - 1)] + "…";

    private static string Enc(string value) => ShareEndpoints.Enc(value);
}
