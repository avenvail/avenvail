using Microsoft.AspNetCore.DataProtection;
using Avenvail.Api.Data;
using Avenvail.Api.Security;

namespace Avenvail.Api.Sharing;

public sealed class ShareIssuer(IDataProtectionProvider dataProtection)
{
    public const string TokenPurpose = "Avenvail.Shares.Token.v1";

    private readonly IDataProtector _protector = dataProtection.CreateProtector(TokenPurpose);

    /// <summary>Adds an unlisted share of one file to the context and returns its bearer token. The caller saves.</summary>
    public (Share Share, string Token) Add(AvenvailDbContext db, StoredFile file, DateTime? expiresAt) =>
        Add(db, file.OwnerId, expiresAt, fileId: file.Id);

    /// <summary>Adds a share of a folder, with whatever is in it when the link is opened. The caller saves.</summary>
    public (Share Share, string Token) Add(AvenvailDbContext db, Folder folder, DateTime? expiresAt) =>
        Add(db, folder.OwnerId, expiresAt, folderId: folder.Id);

    /// <summary>Adds a share of several files, listed in the given order. The caller saves.</summary>
    public (Share Share, string Token) Add(AvenvailDbContext db, Guid ownerId, IReadOnlyList<Guid> fileIds, DateTime? expiresAt) =>
        Add(db, ownerId, expiresAt, files: fileIds);

    private (Share Share, string Token) Add(AvenvailDbContext db, Guid ownerId, DateTime? expiresAt, Guid? fileId = null, Guid? folderId = null, IReadOnlyList<Guid>? files = null)
    {
        var token = SecretTokens.Generate();
        var share = new Share
        {
            OwnerId = ownerId,
            FileId = fileId,
            FolderId = folderId,
            TokenHash = SecretTokens.Hash(token),
            ProtectedToken = _protector.Protect(token),
            ExpiresAt = expiresAt,
        };
        if (files is not null)
        {
            share.Files.AddRange(files.Select((id, i) => new ShareFile { ShareId = share.Id, FileId = id, Position = i }));
        }
        db.Shares.Add(share);
        return (share, token);
    }

    public string Unprotect(Share share) => _protector.Unprotect(share.ProtectedToken);

    public string Unprotect(string protectedToken) => _protector.Unprotect(protectedToken);
}
