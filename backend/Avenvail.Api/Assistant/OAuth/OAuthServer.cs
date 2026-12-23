using System.Collections.Immutable;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Microsoft.IdentityModel.Tokens;
using OpenIddict.Abstractions;
using OpenIddict.Server.AspNetCore;
using Microsoft.AspNetCore;
using OpenIddict.Validation.AspNetCore;
using Avenvail.Api.Auth;
using Avenvail.Api.Common;
using Avenvail.Api.Configuration;
using Avenvail.Api.Data;
using Avenvail.Api.Security;
using Avenvail.Plugins.Assistant;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static OpenIddict.Server.OpenIddictServerEvents;

namespace Avenvail.Api.Assistant.OAuth;

/// <summary>
/// Lets apps such as hosted Claude and ChatGPT connect to <c>/mcp</c> with OAuth instead of a pasted token. Each approval
/// becomes an assistant token of its own (a connected app) with the scopes the person ticked, so revoking, scopes and
/// the owner checks are the same as for tokens. Off with the MCP server.
/// </summary>
public static class OAuthServer
{
    public const string AuthorizePath = "/oauth/authorize";
    public const string TokenPath = "/oauth/token";
    public const string RevokePath = "/oauth/revoke";
    public const string RegisterPath = "/oauth/register";
    public const string MetadataPath = "/.well-known/oauth-authorization-server";
    public const string ResourceMetadataPath = "/.well-known/oauth-protected-resource";
    /// <summary>The web app's page where the person signs in and approves.</summary>
    public const string ConsentPage = "/connect";
    public const string TokenIdClaim = "avenvail_token_id";
    public const int RequestsPerMinute = 60;
    /// <summary>Apps that registered in the last hour and wait for approval. More are refused until some are approved or expire.</summary>
    public const int MaxPendingClients = 100;
    public const string ConsentTicketParameter = "consent_ticket";
    public const string ConsentParameter = "consent";

    public static readonly TimeSpan AccessTokenLifetime = TimeSpan.FromHours(1);
    public static readonly TimeSpan RefreshTokenLifetime = TimeSpan.FromDays(30);

    public static bool Handles(PathString path) =>
        path.StartsWithSegments("/oauth") || path.StartsWithSegments(MetadataPath) || path.StartsWithSegments(ResourceMetadataPath)
        || path.StartsWithSegments("/api/v1/oauth");

    /// <summary>The protected resource: tokens are issued for this audience and refused anywhere else.</summary>
    public static string Resource(AvenvailOptions options) => options.Url(McpServer.Path);

    public static string Issuer(AvenvailOptions options) => options.BaseUri.AbsoluteUri;

    public static string ResourceMetadataUrl(AvenvailOptions options) => options.Url(ResourceMetadataPath + McpServer.Path);

    public static IServiceCollection AddAvenvailOAuth(this IServiceCollection services, AvenvailOptions avenvail)
    {
        services.AddSingleton<ClientDocuments>();
        services.AddSingleton<ConsentTickets>();
        services.AddOpenIddict()
            .AddCore(o =>
            {
                o.UseEntityFrameworkCore().UseDbContext<AvenvailDbContext>().ReplaceDefaultEntities<Guid>();
                o.ReplaceApplicationManager(typeof(OAuthApplicationManager<>));
            })
            .AddServer(o =>
            {
                o.SetIssuer(avenvail.BaseUri);
                o.SetAuthorizationEndpointUris(AuthorizePath[1..])
                    .SetTokenEndpointUris(TokenPath[1..])
                    .SetRevocationEndpointUris(RevokePath[1..])
                    .SetConfigurationEndpointUris(MetadataPath[1..]);
                o.AllowAuthorizationCodeFlow().AllowRefreshTokenFlow().RequireProofKeyForCodeExchange();
                o.RegisterScopes([.. AssistantScopes.All, Scopes.OfflineAccess]);
                o.RegisterResources(Resource(avenvail));
                o.IgnoreScopePermissions().IgnoreResourcePermissions();
                o.SetAccessTokenLifetime(AccessTokenLifetime).SetRefreshTokenLifetime(RefreshTokenLifetime).SetAuthorizationCodeLifetime(TimeSpan.FromMinutes(2));
                // Tokens are protected with the instance's data protection keys in /data/keys. No JSON web tokens are
                // issued, so the signing and encryption keys OpenIddict insists on are never used.
                o.UseDataProtection();
                o.AddEncryptionKey(new SymmetricSecurityKey(RandomNumberGenerator.GetBytes(32)))
                    .AddSigningKey(new ECDsaSecurityKey(ECDsa.Create(ECCurve.NamedCurves.nistP256)));
                // The base URL decides https; behind a reverse proxy the request itself may arrive over http.
                o.UseAspNetCore().EnableAuthorizationEndpointPassthrough().EnableTokenEndpointPassthrough().DisableTransportSecurityRequirement();
                o.AddEventHandler(ClientDocumentHandler.Descriptor);
                // Every client is public and PKCE protects the code, so a secret is ignored rather than refused: Home
                // Assistant's application credentials can't be saved without one and send whatever was typed.
                o.AddEventHandler<ExtractTokenRequestContext>(b => b.UseInlineHandler(ctx =>
                {
                    ctx.Request?.ClientSecret = null;
                    return default;
                }).SetOrder(int.MaxValue));
                o.AddEventHandler<ExtractRevocationRequestContext>(b => b.UseInlineHandler(ctx =>
                {
                    ctx.Request?.ClientSecret = null;
                    return default;
                }).SetOrder(int.MaxValue));
                // Endpoint addresses come from the base URL like the issuer, never from the request, which may reach
                // Avenvail over http behind a TLS proxy. Every client is public, so none is the only way to authenticate.
                o.AddEventHandler<HandleConfigurationRequestContext>(b => b.UseInlineHandler(ctx =>
                {
                    ctx.AuthorizationEndpoint = new Uri(avenvail.Url(AuthorizePath));
                    ctx.TokenEndpoint = new Uri(avenvail.Url(TokenPath));
                    ctx.RevocationEndpoint = new Uri(avenvail.Url(RevokePath));
                    ctx.TokenEndpointAuthenticationMethods.Clear();
                    ctx.TokenEndpointAuthenticationMethods.Add(ClientAuthenticationMethods.None);
                    ctx.RevocationEndpointAuthenticationMethods.Clear();
                    ctx.RevocationEndpointAuthenticationMethods.Add(ClientAuthenticationMethods.None);
                    ctx.Metadata["client_id_metadata_document_supported"] = true;
                    ctx.Metadata["registration_endpoint"] = avenvail.Url(RegisterPath);
                    return default;
                }).SetOrder(int.MaxValue));
                o.Configure(options => options.CodeChallengeMethods.Remove(CodeChallengeMethods.Plain));
            })
            .AddValidation(o =>
            {
                o.UseLocalServer();
                o.UseDataProtection();
                o.UseAspNetCore();
                o.AddAudiences(Resource(avenvail));
                // A token the app revoked at /oauth/revoke stops working at once, not when it expires.
                o.EnableTokenEntryValidation();
                o.EnableAuthorizationEntryValidation();
            });
        return services;
    }

    /// <summary>
    /// Limits <c>/oauth/*</c> per address before OpenIddict sees the request, so refused requests, revocation and
    /// client document fetches all count. Runs ahead of authentication, where OpenIddict handles them.
    /// </summary>
    public static IApplicationBuilder UseOAuthRateLimit(this IApplicationBuilder app)
    {
        var limiter = PartitionedRateLimiter.Create<HttpContext, string>(ctx => RateLimitPartition.GetFixedWindowLimiter(
            ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = RequestsPerMinute, Window = TimeSpan.FromMinutes(1) }));
        return app.UseWhen(ctx => ctx.Request.Path.StartsWithSegments("/oauth"), branch => branch.Use(async (ctx, next) =>
        {
            using var lease = limiter.AttemptAcquire(ctx);
            if (!lease.IsAcquired)
            {
                await ApiProblems.Write(ctx, StatusCodes.Status429TooManyRequests, "rate_limited", "Too many requests. Wait a minute and try again.");
                return;
            }
            await next(ctx);
        }));
    }

    /// <param name="ClientId">The app's client ID: a URL for apps that publish a metadata document.</param>
    /// <param name="ClientName">The name the app gave itself.</param>
    /// <param name="Host">Where the app's document lives, or where approval sends the person back to.</param>
    /// <param name="Verified">The name comes from a document on the app's own site, rather than a registration anyone could send.</param>
    /// <param name="RedirectUri">Where approval sends the person back to.</param>
    /// <param name="Requested">The scopes the app asked for that Avenvail offers.</param>
    /// <param name="Available">The scopes the person can choose from: the requested ones, or every scope when the app asked for none.</param>
    public sealed record ConsentInfo(string ClientId, string ClientName, string? Host, bool Verified, string RedirectUri, IReadOnlyList<string> Requested, IReadOnlyList<string> Available);

    /// <param name="Request">The authorization request's query string, as the consent page received it.</param>
    /// <param name="Scopes">The scopes the person ticked.</param>
    public sealed record ApproveConsentRequest(string Request, string[] Scopes);

    /// <param name="Ticket">Send back to the authorization endpoint as consent_ticket. Valid once, for a few minutes, for this person and request only.</param>
    public sealed record ConsentApproval(string Ticket);

    public static void MapAvenvailOAuth(this IEndpointRouteBuilder app)
    {
        app.MapMethods(AuthorizePath, [HttpMethods.Get, HttpMethods.Post], AuthorizeAsync).DisableAntiforgery().ExcludeFromDescription();
        app.MapPost(TokenPath, TokenAsync).DisableAntiforgery().ExcludeFromDescription();
        app.MapPost(RegisterPath, RegisterAsync).DisableAntiforgery().ExcludeFromDescription();
        app.MapGet(ResourceMetadataPath, ResourceMetadata).ExcludeFromDescription();
        app.MapGet(ResourceMetadataPath + McpServer.Path, ResourceMetadata).ExcludeFromDescription();

        var consent = app.MapGroup("/api/v1/oauth/consent").RequireAuthorization(AuthPolicies.Session).WithTags("AI assistants");
        consent.MapGet("", ConsentAsync).WithName("GetOAuthConsent").WithSummary("Describe an app that asks to connect").Produces<ConsentInfo>();
        consent.MapPost("", ApproveAsync).RequireIdentityConfirmation().DisableAntiforgery().WithName("ApproveOAuthConsent")
            .WithSummary("Approve an app with the chosen scopes").Produces<ConsentApproval>();
    }

    private static IResult ResourceMetadata(IOptions<AvenvailOptions> options, AssistantToolRegistry registry) =>
        Results.Json(new JsonObject
        {
            ["resource"] = Resource(options.Value),
            ["authorization_servers"] = new JsonArray(Issuer(options.Value)),
            ["scopes_supported"] = new JsonArray([.. registry.Scopes.Select(s => (JsonNode)s)]),
            ["bearer_methods_supported"] = new JsonArray("header"),
            ["resource_name"] = "Avenvail",
            ["resource_documentation"] = "https://docs.avenvail.dev/assistants",
        });

    /// <summary>
    /// OpenIddict has already checked the client, redirect address, PKCE and resource. Without an approval from the
    /// consent page, the person is sent there; with one, the app gets its code.
    /// </summary>
    private static async Task<IResult> AuthorizeAsync(HttpContext ctx, UserManager<User> users, ConsentTickets tickets, IOpenIddictApplicationManager applications,
        IOpenIddictAuthorizationManager authorizations, AvenvailDbContext db, IOptions<AvenvailOptions> options, CancellationToken ct)
    {
        var request = ctx.GetOpenIddictServerRequest() ?? throw new InvalidOperationException("Not an authorization request.");
        if ((string?)request[ConsentParameter] == "deny")
        {
            return Forbid(Errors.AccessDenied, "The person didn't approve the app.");
        }
        var parameters = Canonical(HttpMethods.IsPost(ctx.Request.Method) && ctx.Request.HasFormContentType ? await ctx.Request.ReadFormAsync(ct) : ctx.Request.Query);
        var ticket = (string?)request[ConsentTicketParameter];
        var user = AuthPolicies.IsSession(ctx.User) ? await users.GetUserAsync(ctx.User) : null;
        var approval = ticket is not null && user is not null ? tickets.Read(ticket, user, Hash(parameters)) : null;
        if (approval is null || await ApprovalUsedAsync(db, user!.Id, request.ClientId!, approval.IssuedAt, ct))
        {
            return AskForConsent();
        }

        IResult AskForConsent()
        {
            if (request.HasPromptValue(PromptValues.None))
            {
                return Forbid(user is null ? Errors.LoginRequired : Errors.ConsentRequired, "The person needs to approve the app.");
            }
            return Results.Redirect(ConsentPage + QueryString.Create(parameters.Select(p => new KeyValuePair<string, string?>(p.Key, p.Value))));
        }

        var scopes = approval.Scopes;
        var clientId = request.ClientId!;
        var application = await applications.FindByClientIdAsync(clientId, ct) ?? throw new InvalidOperationException("The client disappeared.");
        var name = await applications.GetDisplayNameAsync(application, ct) ?? clientId;
        var row = new ApiToken
        {
            OwnerId = user!.Id,
            Name = name.Length <= OAuthClients.MaxNameLength ? name : name[..OAuthClients.MaxNameLength],
            Identifier = OAuthClients.Host(clientId, request.RedirectUri) ?? "app",
            SecretHash = SecretTokens.Hash(SecretTokens.Generate()),
            Scopes = string.Join(' ', scopes),
            Kind = ApiTokenKinds.Assistant,
            OAuthClientId = clientId,
        };
        var identity = new ClaimsIdentity(TokenValidationParameters.DefaultAuthenticationType, Claims.Name, Claims.Role);
        identity.SetClaim(Claims.Subject, user.Id.ToString());
        identity.SetScopes(await applications.HasPermissionAsync(application, Permissions.GrantTypes.RefreshToken, ct) ? [.. scopes, Scopes.OfflineAccess] : scopes);
        identity.SetResources(Resource(options.Value));
        var applicationId = (await applications.GetIdAsync(application, ct))!;
        var connected = await ReplaceConnectionAsync(db, ctx.RequestServices, row, approval.IssuedAt, async () =>
        {
            identity.SetClaim(TokenIdClaim, row.Id.ToString());
            var authorization = await authorizations.CreateAsync(identity, user.Id.ToString(), applicationId,
                AuthorizationTypes.Permanent, identity.GetScopes(), ct);
            row.OAuthAuthorizationId = await authorizations.GetIdAsync(authorization, ct);
            identity.SetAuthorizationId(row.OAuthAuthorizationId);
            Audit.Add(db, user.Id, "assistants.app_connected", row.Id, new { client = clientId, scopes });
        }, ct);
        if (!connected)
        {
            return AskForConsent();
        }
        identity.SetDestinations(_ => [Destinations.AccessToken]);
        return Results.SignIn(new ClaimsPrincipal(identity), null, OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
    }

    /// <summary>
    /// Revokes the person's earlier connection of the same app and adds the new one, with its authorization, in one write
    /// transaction, so a failure part way leaves the earlier connection working. SQLite transactions here take the write
    /// lock first, so two approvals run one after the other, and a unique index allows only one active connection per
    /// person and app. False, changing nothing, when the approval was used in the meantime.
    /// </summary>
    private static async Task<bool> ReplaceConnectionAsync(AvenvailDbContext db, IServiceProvider services, ApiToken row, DateTime approvedAt, Func<Task> authorize, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            List<string?> replaced;
            await using (var transaction = await db.Database.BeginTransactionAsync(ct))
            {
                if (await ApprovalUsedAsync(db, row.OwnerId, row.OAuthClientId!, approvedAt, ct))
                {
                    return false;
                }
                var previous = await db.ApiTokens
                    .Where(t => t.OwnerId == row.OwnerId && t.OAuthClientId == row.OAuthClientId && t.Kind == ApiTokenKinds.Assistant && t.RevokedAt == null)
                    .Select(t => new { t.Id, t.OAuthAuthorizationId })
                    .ToListAsync(ct);
                var ids = previous.Select(p => p.Id).ToList();
                var now = DateTime.UtcNow;
                await db.ApiTokens.Where(t => ids.Contains(t.Id)).ExecuteUpdateAsync(u => u.SetProperty(t => t.RevokedAt, now), ct);
                db.ApiTokens.Add(row);
                try
                {
                    await db.SaveChangesAsync(ct);
                }
                catch (DbUpdateException e) when (e.InnerException is Microsoft.Data.Sqlite.SqliteException { SqliteErrorCode: 19 } && attempt < 3)
                {
                    db.Entry(row).State = EntityState.Detached;
                    continue;
                }
                await authorize();
                await db.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
                replaced = [.. previous.Select(p => p.OAuthAuthorizationId)];
            }
            foreach (var authorizationId in replaced.OfType<string>())
            {
                await RevokeAuthorizationAsync(services, authorizationId, ct);
            }
            return true;
        }
    }

    /// <summary>
    /// An approval connects the app once. It's spent when the app was connected or disconnected after it was given, so
    /// sending it again can't bring back a connection the person removed.
    /// </summary>
    private static Task<bool> ApprovalUsedAsync(AvenvailDbContext db, Guid ownerId, string clientId, DateTime approvedAt, CancellationToken ct) =>
        db.ApiTokens.AnyAsync(t => t.OwnerId == ownerId && t.OAuthClientId == clientId && t.Kind == ApiTokenKinds.Assistant
            && (t.CreatedAt >= approvedAt || t.RevokedAt >= approvedAt), ct);

    /// <summary>Codes and refresh tokens are honoured only while the connected app they belong to is.</summary>
    private static async Task<IResult> TokenAsync(HttpContext ctx, AvenvailDbContext db, CancellationToken ct)
    {
        var request = ctx.GetOpenIddictServerRequest() ?? throw new InvalidOperationException("Not a token request.");
        if (!request.IsAuthorizationCodeGrantType() && !request.IsRefreshTokenGrantType())
        {
            return Forbid(Errors.UnsupportedGrantType, "Only authorization codes and refresh tokens are accepted.");
        }
        var principal = (await ctx.AuthenticateAsync(OpenIddictServerAspNetCoreDefaults.AuthenticationScheme)).Principal;
        if (principal is null || !Guid.TryParse(principal.GetClaim(TokenIdClaim), out var id)
            || !await db.ApiTokens.AnyAsync(Active(id, request.ClientId), ct))
        {
            return Forbid(Errors.InvalidGrant, "This app's access was revoked. Connect it again.");
        }
        return Results.SignIn(principal!, null, OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
    }

    public static System.Linq.Expressions.Expression<Func<ApiToken, bool>> Active(Guid id, string? clientId)
    {
        var now = DateTime.UtcNow;
        return t => t.Id == id && t.Kind == ApiTokenKinds.Assistant && t.OAuthClientId != null && t.OAuthClientId == clientId && t.RevokedAt == null
            && (t.ExpiresAt == null || t.ExpiresAt > now) && t.Owner.DisabledAt == null && t.Owner.DeletedAt == null;
    }

    /// <summary>Dynamic client registration (RFC 7591), for apps that don't publish a client ID metadata document.</summary>
    private static async Task<IResult> RegisterAsync(HttpContext ctx, IOpenIddictApplicationManager applications, AvenvailDbContext db, CancellationToken ct)
    {
        OAuthClientMetadata? metadata;
        try
        {
            metadata = await JsonSerializer.DeserializeAsync<OAuthClientMetadata>(ctx.Request.Body, cancellationToken: ct);
        }
        catch (JsonException)
        {
            metadata = null;
        }
        if (metadata is null)
        {
            return RegistrationError("invalid_client_metadata", "Send the client metadata as a JSON object.");
        }
        if (OAuthClients.Problem(metadata with { ClientId = null }) is { } problem)
        {
            return RegistrationError(problem.StartsWith("The redirect", StringComparison.Ordinal) || problem.StartsWith("redirect_uris", StringComparison.Ordinal)
                ? "invalid_redirect_uri" : "invalid_client_metadata", problem);
        }
        await OAuthClientCleanup.PruneAsync(db, ct);
        if (await OAuthClientCleanup.PendingAsync(db, ct) >= MaxPendingClients)
        {
            return Results.Json(new { error = "temporarily_unavailable", error_description = "Too many apps are waiting for approval. Try again later." },
                statusCode: StatusCodes.Status429TooManyRequests);
        }

        var clientId = "avn_app_" + Guid.NewGuid().ToString("N");
        var name = OAuthClients.DisplayName(metadata, OAuthClients.Host(null, metadata.RedirectUris![0]) ?? "App");
        var grants = OAuthClients.Grants(metadata);
        await applications.CreateAsync(OAuthClients.Descriptor(clientId, name, metadata.RedirectUris, grants, OAuthClients.RegisteredSource), ct);
        return Results.Json(new JsonObject
        {
            ["client_id"] = clientId,
            ["client_id_issued_at"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            ["client_name"] = name,
            ["redirect_uris"] = new JsonArray([.. metadata.RedirectUris.Select(u => (JsonNode)u)]),
            ["grant_types"] = new JsonArray([.. grants.Select(g => (JsonNode)g)]),
            ["response_types"] = new JsonArray(ResponseTypes.Code),
            ["token_endpoint_auth_method"] = ClientAuthenticationMethods.None,
        }, statusCode: StatusCodes.Status201Created);
    }

    private static IResult RegistrationError(string error, string description) =>
        Results.Json(new { error, error_description = description }, statusCode: StatusCodes.Status400BadRequest);

    private static async Task<IResult> ConsentAsync(string request, IOpenIddictApplicationManager applications, AssistantToolRegistry registry, CancellationToken ct)
    {
        var (problem, info) = await DescribeAsync(request, applications, registry, ct);
        return problem ?? Results.Ok(info);
    }

    private static async Task<IResult> ApproveAsync(ApproveConsentRequest body, ClaimsPrincipal principal, UserManager<User> users, ConsentTickets tickets,
        IOpenIddictApplicationManager applications, AssistantToolRegistry registry, CancellationToken ct)
    {
        var (problem, info) = await DescribeAsync(body.Request, applications, registry, ct);
        if (problem is not null)
        {
            return problem;
        }
        var scopes = (body.Scopes ?? []).Distinct(StringComparer.Ordinal).ToArray();
        if (scopes.Length == 0 || scopes.Any(s => !info!.Available.Contains(s)))
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "token_scopes_invalid", $"Scopes must be one or more of: {string.Join(", ", info!.Available)}.");
        }
        var user = await users.GetUserAsync(principal);
        if (user is null)
        {
            return ApiProblems.Result(StatusCodes.Status401Unauthorized, "unauthorized", "Sign in to continue.");
        }
        return Results.Ok(new ConsentApproval(tickets.Issue(user, Hash(Canonical(QueryHelpers.ParseQuery(body.Request))), [.. registry.Scopes.Where(scopes.Contains)])));
    }

    private static async Task<(IResult? Problem, ConsentInfo? Info)> DescribeAsync(string? request, IOpenIddictApplicationManager applications,
        AssistantToolRegistry registry, CancellationToken ct)
    {
        var parameters = QueryHelpers.ParseQuery(request ?? "");
        var clientId = parameters[Parameters.ClientId].ToString();
        var redirectUri = parameters[Parameters.RedirectUri].ToString();
        var application = clientId.Length > 0 ? await applications.FindByClientIdAsync(clientId, ct) : null;
        if (application is null)
        {
            return (ApiProblems.Result(StatusCodes.Status404NotFound, "oauth_client_unknown", "This app isn't known. Start connecting from the app again."), null);
        }
        if (redirectUri.Length == 0 || !await applications.ValidateRedirectUriAsync(application, redirectUri, ct))
        {
            return (ApiProblems.Result(StatusCodes.Status400BadRequest, "oauth_redirect_invalid", "The app's return address doesn't match what it registered."), null);
        }
        var properties = await applications.GetPropertiesAsync(application, ct);
        var verified = properties.TryGetValue(OAuthClients.SourceProperty, out var source) && source.GetString() == OAuthClients.DocumentSource;
        var asked = parameters[Parameters.Scope].ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string[] requested = [.. registry.Scopes.Where(asked.Contains)];
        return (null, new ConsentInfo(clientId, await applications.GetDisplayNameAsync(application, ct) ?? clientId, OAuthClients.Host(clientId, redirectUri),
            verified, redirectUri, requested, requested.Length > 0 ? requested : registry.Scopes));
    }

    /// <summary>Revokes matching connected apps and every access and refresh token issued to them.</summary>
    public static async Task<int> RevokeAsync(AvenvailDbContext db, IServiceProvider services, System.Linq.Expressions.Expression<Func<ApiToken, bool>> which, CancellationToken ct)
    {
        var rows = await db.ApiTokens.Where(which).Where(t => t.Kind == ApiTokenKinds.Assistant && t.RevokedAt == null).ToListAsync(ct);
        var now = DateTime.UtcNow;
        foreach (var row in rows)
        {
            row.RevokedAt = now;
        }
        await db.SaveChangesAsync(ct);
        foreach (var authorizationId in rows.Select(r => r.OAuthAuthorizationId).OfType<string>())
        {
            await RevokeAuthorizationAsync(services, authorizationId, ct);
        }
        return rows.Count;
    }

    public static async Task RevokeAuthorizationAsync(IServiceProvider services, string authorizationId, CancellationToken ct)
    {
        var authorizations = services.GetRequiredService<IOpenIddictAuthorizationManager>();
        if (await authorizations.FindByIdAsync(authorizationId, ct) is { } authorization)
        {
            await authorizations.TryRevokeAsync(authorization, ct);
        }
        await services.GetRequiredService<IOpenIddictTokenManager>().RevokeByAuthorizationIdAsync(authorizationId, ct);
    }

    private static IResult Forbid(string error, string description) =>
        Results.Forbid(new AuthenticationProperties(new Dictionary<string, string?>
        {
            [OpenIddictServerAspNetCoreConstants.Properties.Error] = error,
            [OpenIddictServerAspNetCoreConstants.Properties.ErrorDescription] = description,
        }), [OpenIddictServerAspNetCoreDefaults.AuthenticationScheme]);

    /// <summary>The request's parameters, without the approval ones, in a fixed order.</summary>
    private static List<KeyValuePair<string, string>> Canonical(IEnumerable<KeyValuePair<string, StringValues>> parameters) =>
        [.. parameters
            .Where(p => p.Key is not (ConsentTicketParameter or ConsentParameter))
            .Select(p => new KeyValuePair<string, string>(p.Key, p.Value.ToString()))
            .OrderBy(p => p.Key, StringComparer.Ordinal)];

    private static byte[] Hash(List<KeyValuePair<string, string>> parameters) =>
        SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\u0001', parameters.Select(p => p.Key + '\u0000' + p.Value))));
}

/// <summary>
/// The consent page's approval, carried back to the authorization endpoint. Bound to the person (and their security
/// stamp, so a password change voids it), to the exact request, and valid for five minutes or until it's used.
/// </summary>
public sealed class ConsentTickets(IDataProtectionProvider protection)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    private readonly ITimeLimitedDataProtector _protector = protection.CreateProtector("Avenvail.OAuthConsent").ToTimeLimitedDataProtector();

    private sealed record Payload(Guid User, string? Stamp, string Request, string[] Scopes, DateTime IssuedAt);

    public sealed record Approval(string[] Scopes, DateTime IssuedAt);

    public string Issue(User user, byte[] requestHash, string[] scopes) =>
        _protector.Protect(JsonSerializer.Serialize(new Payload(user.Id, user.SecurityStamp, Convert.ToBase64String(requestHash), scopes, DateTime.UtcNow)), Lifetime);

    public Approval? Read(string ticket, User user, byte[] requestHash)
    {
        try
        {
            var payload = JsonSerializer.Deserialize<Payload>(_protector.Unprotect(ticket));
            return payload is not null && payload.User == user.Id && payload.Stamp == user.SecurityStamp
                && CryptographicOperations.FixedTimeEquals(Convert.FromBase64String(payload.Request), requestHash) ? new Approval(payload.Scopes, payload.IssuedAt) : null;
        }
        catch (Exception e) when (e is CryptographicException or JsonException or FormatException)
        {
            return null;
        }
    }
}
