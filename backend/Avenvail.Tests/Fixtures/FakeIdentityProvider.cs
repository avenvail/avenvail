using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Avenvail.Tests.Fixtures;

/// <summary>
/// An in-memory OpenID Connect provider served through the OIDC handler's backchannel: discovery, keys, a token
/// endpoint that enforces PKCE and the redirect URI, and userinfo.
/// </summary>
public sealed class FakeIdentityProvider : HttpMessageHandler
{
    public const string Issuer = "https://id.test";
    public const string ClientId = "avenvail";
    public const string ClientSecret = "client-secret";

    private readonly RsaSecurityKey _key = new(RSA.Create(2048)) { KeyId = "test-key" };
    private readonly ConcurrentDictionary<string, Grant> _codes = new();
    private readonly ConcurrentDictionary<string, Dictionary<string, object>> _userInfo = new();

    private sealed record Grant(string RedirectUri, string Challenge, string Nonce, Dictionary<string, object> Claims);

    /// <summary>Claims the provider returns only from userinfo, the way some providers send groups.</summary>
    public Dictionary<string, object> UserInfoOnly { get; } = [];

    /// <summary>Approves the authorization request at <paramref name="authorize"/> for a user and returns the callback URL.</summary>
    public string Approve(Uri authorize, string subject, Dictionary<string, object>? claims = null)
    {
        var query = System.Web.HttpUtility.ParseQueryString(authorize.Query);
        Assert.Equal(ClientId, query["client_id"]);
        Assert.Equal("code", query["response_type"]);
        Assert.Equal("S256", query["code_challenge_method"]);
        var all = new Dictionary<string, object>(claims ?? []) { ["sub"] = subject };
        var code = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        _codes[code] = new Grant(query["redirect_uri"]!, query["code_challenge"]!, query["nonce"]!, all);
        return $"{query["redirect_uri"]}?code={code}&state={Uri.EscapeDataString(query["state"]!)}&iss={Uri.EscapeDataString(Issuer)}";
    }

    /// <summary>The callback URL for a user who cancels at the provider.</summary>
    public static string Deny(Uri authorize)
    {
        var query = System.Web.HttpUtility.ParseQueryString(authorize.Query);
        return $"{query["redirect_uri"]}?error=access_denied&state={Uri.EscapeDataString(query["state"]!)}";
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var path = request.RequestUri!.AbsolutePath;
        return path switch
        {
            "/.well-known/openid-configuration" => Json(new Dictionary<string, object>
            {
                ["issuer"] = Issuer,
                ["authorization_endpoint"] = $"{Issuer}/authorize",
                ["token_endpoint"] = $"{Issuer}/token",
                ["userinfo_endpoint"] = $"{Issuer}/userinfo",
                ["jwks_uri"] = $"{Issuer}/jwks",
                ["response_types_supported"] = new[] { "code" },
                ["subject_types_supported"] = new[] { "public" },
                ["id_token_signing_alg_values_supported"] = new[] { "RS256" },
                ["code_challenge_methods_supported"] = new[] { "S256" },
            }),
            "/jwks" => Json(new { keys = new[] { JsonWebKeyConverter.ConvertFromRSASecurityKey(new RsaSecurityKey(_key.Rsa.ExportParameters(false)) { KeyId = _key.KeyId }) } }),
            "/token" => await TokenAsync(request, ct),
            "/userinfo" => UserInfo(request),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        };
    }

    private async Task<HttpResponseMessage> TokenAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var form = System.Web.HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync(ct));
        if (form["grant_type"] != "authorization_code" || !_codes.TryRemove(form["code"] ?? "", out var grant) ||
            form["redirect_uri"] != grant.RedirectUri || form["client_id"] != ClientId || form["client_secret"] != ClientSecret ||
            Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(form["code_verifier"] ?? ""))) != grant.Challenge)
        {
            return new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = JsonContent.Create(new { error = "invalid_grant" }) };
        }
        var accessToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        _userInfo[accessToken] = new Dictionary<string, object>(grant.Claims.Concat(UserInfoOnly));
        var idClaims = new Dictionary<string, object>(grant.Claims) { ["nonce"] = grant.Nonce };
        var idToken = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = ClientId,
            Claims = idClaims,
            IssuedAt = DateTime.UtcNow,
            Expires = DateTime.UtcNow.AddMinutes(5),
            SigningCredentials = new SigningCredentials(_key, SecurityAlgorithms.RsaSha256),
        });
        return Json(new { access_token = accessToken, id_token = idToken, token_type = "Bearer", expires_in = 300 });
    }

    private HttpResponseMessage UserInfo(HttpRequestMessage request) =>
        request.Headers.Authorization?.Parameter is { } token && _userInfo.TryGetValue(token, out var claims)
            ? Json(claims)
            : new HttpResponseMessage(HttpStatusCode.Unauthorized);

    private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
}
