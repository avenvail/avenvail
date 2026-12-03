using Microsoft.AspNetCore.DataProtection;
using Avenvail.Api.Data;
using Avenvail.Api.Security;

namespace Avenvail.Api.Sharing;

public sealed class ShareIssuer(IDataProtectionProvider dataProtection)
{
    public const string TokenPurpose = "Avenvail.Shares.Token.v1";

    private readonly IDataProtector _protector = dataProtection.CreateProtector(TokenPurpose);

    /// <summary>Adds an unlisted share to the context and returns its bearer token. The caller saves.</summary>
    public (Share Share, string Token) Add(AvenvailDbContext db, StoredFile file, DateTime? expiresAt)
    {
        var token = SecretTokens.Generate();
        var share = new Share
        {
            FileId = file.Id,
            TokenHash = SecretTokens.Hash(token),
            ProtectedToken = _protector.Protect(token),
            ExpiresAt = expiresAt,
        };
        db.Shares.Add(share);
        return (share, token);
    }

    public string Unprotect(Share share) => _protector.Unprotect(share.ProtectedToken);

    public string Unprotect(string protectedToken) => _protector.Unprotect(protectedToken);
}
