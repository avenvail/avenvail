using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using OpenIddict.Abstractions;
using OpenIddict.Core;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Avenvail.Api.Assistant.OAuth;

/// <summary>The client metadata Avenvail reads from a registration request or a client ID metadata document.</summary>
public sealed record OAuthClientMetadata(
    [property: JsonPropertyName("client_id")] string? ClientId,
    [property: JsonPropertyName("client_name")] string? ClientName,
    [property: JsonPropertyName("client_uri")] string? ClientUri,
    [property: JsonPropertyName("redirect_uris")] string[]? RedirectUris,
    [property: JsonPropertyName("grant_types")] string[]? GrantTypes,
    [property: JsonPropertyName("response_types")] string[]? ResponseTypes,
    [property: JsonPropertyName("token_endpoint_auth_method")] string? TokenEndpointAuthMethod);

/// <summary>
/// Every app that connects is a public client: it proves itself with PKCE, never a secret. Apps arrive two ways: a
/// client ID that is the URL of a metadata document the app publishes, or dynamic registration.
/// </summary>
public static class OAuthClients
{
    public const string SourceProperty = "avenvail_source";
    public const string RegisteredProperty = "avenvail_registered";
    public const string DocumentSource = "document";
    public const string RegisteredSource = "registered";
    public const int MaxRedirectUris = 10;
    public const int MaxNameLength = 100;

    private static readonly string[] RefusedSchemes = ["javascript", "data", "file", "vbscript", "about", "blob", "ftp", "ws", "wss"];

    public static bool IsLoopback(Uri uri) =>
        uri.Scheme == Uri.UriSchemeHttp && (uri.IsLoopback || string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// https anywhere, http only on this computer, or an app's own scheme (like <c>cursor://</c>). Never a fragment or
    /// credentials.
    /// </summary>
    public static bool IsAllowedRedirect(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && uri.Fragment.Length == 0
        && uri.UserInfo.Length == 0
        && value.Length <= 2000
        && (uri.Scheme == Uri.UriSchemeHttps || IsLoopback(uri)
            || (uri.Scheme != Uri.UriSchemeHttp && !RefusedSchemes.Contains(uri.Scheme, StringComparer.OrdinalIgnoreCase)));

    /// <summary>The problem with this metadata, or null when it describes a public client Avenvail accepts.</summary>
    public static string? Problem(OAuthClientMetadata metadata)
    {
        if (metadata.RedirectUris is not { Length: > 0 and <= MaxRedirectUris } uris)
        {
            return $"redirect_uris must list 1 to {MaxRedirectUris} addresses.";
        }
        if (uris.FirstOrDefault(u => !IsAllowedRedirect(u)) is { } bad)
        {
            return $"The redirect address {bad} isn't allowed. Use https, http on localhost, or the app's own scheme.";
        }
        if (metadata.TokenEndpointAuthMethod is { } method && method != ClientAuthenticationMethods.None && metadata.ClientId is not null)
        {
            return "Apps sign in without a client secret: token_endpoint_auth_method must be none.";
        }
        if (metadata.GrantTypes is { } grants && grants.Any(g => g is not (GrantTypes.AuthorizationCode or GrantTypes.RefreshToken)))
        {
            return "grant_types may only list authorization_code and refresh_token.";
        }
        if (metadata.ResponseTypes is { } responses && responses.Any(r => r != ResponseTypes.Code))
        {
            return "response_types may only list code.";
        }
        return null;
    }

    public static string DisplayName(OAuthClientMetadata metadata, string fallback)
    {
        var name = metadata.ClientName?.Trim() ?? "";
        name = new string([.. name.Where(c => !char.IsControl(c))]);
        if (name.Length == 0)
        {
            return fallback;
        }
        return name.Length <= MaxNameLength ? name : name[..MaxNameLength];
    }

    public static OpenIddictApplicationDescriptor Descriptor(string clientId, string displayName, IEnumerable<string> redirectUris, string source)
    {
        var descriptor = new OpenIddictApplicationDescriptor
        {
            ClientId = clientId,
            ClientType = ClientTypes.Public,
            DisplayName = displayName,
            Permissions =
            {
                Permissions.Endpoints.Authorization,
                Permissions.Endpoints.Token,
                Permissions.Endpoints.Revocation,
                Permissions.GrantTypes.AuthorizationCode,
                Permissions.GrantTypes.RefreshToken,
                Permissions.ResponseTypes.Code,
            },
            Requirements = { Requirements.Features.ProofKeyForCodeExchange },
        };
        foreach (var uri in redirectUris)
        {
            descriptor.RedirectUris.Add(new Uri(uri));
        }
        descriptor.Properties[SourceProperty] = JsonSerializer.SerializeToElement(source);
        descriptor.Properties[RegisteredProperty] = JsonSerializer.SerializeToElement(DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        return descriptor;
    }

    /// <summary>Whether the client identifier is the URL of a client ID metadata document.</summary>
    public static bool IsDocumentUrl(string? clientId, [NotNullWhen(true)] out Uri? url)
    {
        url = null;
        if (clientId is null || !clientId.StartsWith("https://", StringComparison.Ordinal)
            || !Uri.TryCreate(clientId, UriKind.Absolute, out var parsed) || parsed.AbsolutePath == "/"
            || parsed.Fragment.Length > 0 || parsed.UserInfo.Length > 0 || clientId.Length > 500
            || parsed.Segments.Any(s => s is "./" or "../" or "." or ".."))
        {
            return false;
        }
        url = parsed;
        return true;
    }

    /// <summary>What the person sees to judge where an approval goes: the document's site, or the redirect address's.</summary>
    public static string? Host(string? clientId, string? redirectUri) =>
        IsDocumentUrl(clientId, out var url) ? url.Host
        : Uri.TryCreate(redirectUri, UriKind.Absolute, out var redirect) ? (redirect.IsAbsoluteUri && redirect.Host.Length > 0 ? redirect.Host : redirect.Scheme + ":")
        : null;
}

/// <summary>
/// Matches redirect addresses exactly, except that an app on this computer may come back on any port, as RFC 8252
/// asks: desktop apps pick a free port each time they sign in.
/// </summary>
public sealed class OAuthApplicationManager<TApplication>(
    IOpenIddictApplicationCache<TApplication> cache,
    ILogger<OpenIddictApplicationManager<TApplication>> logger,
    IOptionsMonitor<OpenIddictCoreOptions> options,
    IOpenIddictApplicationStore<TApplication> store) : OpenIddictApplicationManager<TApplication>(cache, logger, options, store)
    where TApplication : class
{
    public override async ValueTask<bool> ValidateRedirectUriAsync(TApplication application, [StringSyntax(StringSyntaxAttribute.Uri)] string uri, CancellationToken cancellationToken = default)
    {
        if (await base.ValidateRedirectUriAsync(application, uri, cancellationToken))
        {
            return true;
        }
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var presented) || !OAuthClients.IsLoopback(presented))
        {
            return false;
        }
        foreach (var registered in await GetRedirectUrisAsync(application, cancellationToken))
        {
            if (Uri.TryCreate(registered, UriKind.Absolute, out var candidate) && OAuthClients.IsLoopback(candidate)
                && string.Equals(candidate.Host, presented.Host, StringComparison.OrdinalIgnoreCase)
                && candidate.PathAndQuery == presented.PathAndQuery)
            {
                return true;
            }
        }
        return false;
    }
}
