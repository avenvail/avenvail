using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace Avenvail.Api.Security;

/// <summary>Bearer capabilities (share links, deletion links, API tokens): 256 random bits, stored only as hashes.</summary>
public static class SecretTokens
{
    public static string Generate() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    /// <summary>Unsalted SHA-256 is appropriate for high-entropy random tokens (not for passwords).</summary>
    public static byte[] Hash(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));

    public static bool FixedTimeEquals(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(Hash(a), Hash(b));
}

public static class AvenvailClaims
{
    public const string Scope = "scope";
    public const string TokenId = "token_id";
    public const string LinkExpiryDays = "link_expiry_days";
    public const string UploadCreate = "upload:create";
    public const string FilesRead = "files:read";
    public const string FilesWrite = "files:write";
    public const string SharesCreate = "shares:create";

    public static readonly IReadOnlyList<string> AllScopes = [UploadCreate, FilesRead, FilesWrite, SharesCreate];
}
