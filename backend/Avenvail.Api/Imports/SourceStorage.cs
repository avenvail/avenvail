using System.Net;
using Amazon.S3;
using Amazon.S3.Model;
using Avenvail.Api.Configuration;
using Avenvail.Api.Storage;
using Microsoft.AspNetCore.DataProtection;

namespace Avenvail.Api.Imports;

/// <summary>Where another file host kept its files: a folder under an import root, or an S3-compatible bucket and prefix.</summary>
public sealed record SourceStorageSettings(
    string Type, string? Root = null, string? Path = null, string? Endpoint = null, string? Region = null,
    string? Bucket = null, string? Prefix = null, bool ForcePathStyle = false);

public sealed record StorageKeys(string AccessKey, string SecretKey);

/// <summary>Reads files from another host's storage by their stored names. Never writes to it.</summary>
public sealed class SourceStorage(FolderImportReader folders)
{
    /// <summary>One path segment that can't climb out of its directory or prefix.</summary>
    public static bool SafeName(string name) =>
        name.Length is > 0 and <= 255 && name is not ("." or "..") && !name.Contains('/') && !name.Contains('\\') && !name.Any(char.IsControl);

    /// <summary>A relative stored path made of safe segments, such as abc12/code.png.</summary>
    public static bool SafePath(string path) =>
        path.Length <= 1024 && path.Split('/') is { Length: > 0 and <= 8 } parts && parts.All(SafeName);

    /// <summary>The sizes of the regular files directly inside <paramref name="directory"/>, keyed by their stored path.</summary>
    public async Task<Dictionary<string, long>> ListAsync(SourceStorageSettings storage, StorageKeys? keys, string directory, CancellationToken ct)
    {
        var sizes = new Dictionary<string, long>(StringComparer.Ordinal);
        var prefix = directory.Length == 0 ? "" : directory + "/";
        if (storage.Type == "local")
        {
            var top = folders.ResolveDirectory(storage.Root ?? "", storage.Path ?? "");
            string path;
            try
            {
                path = ImportPaths.Resolve(top, directory);
            }
            catch (ImportPaths.UnsafePathException)
            {
                return sizes;
            }
            if (ImportPaths.Kind(path) != EntryKind.Directory)
            {
                return sizes;
            }
            foreach (var entry in Directory.EnumerateFiles(path))
            {
                if (ImportPaths.Kind(entry) == EntryKind.File)
                {
                    sizes[prefix + System.IO.Path.GetFileName(entry)] = new FileInfo(entry).Length;
                }
            }
            return sizes;
        }

        using var client = Client(storage, keys);
        var request = new ListObjectsV2Request { BucketName = storage.Bucket, Prefix = Key(storage, prefix) };
        var strip = Key(storage, "").Length;
        try
        {
            do
            {
                var page = await client.ListObjectsV2Async(request, ct);
                foreach (var o in page.S3Objects ?? [])
                {
                    var name = o.Key[strip..];
                    if (!name[prefix.Length..].Contains('/'))
                    {
                        sizes[name] = o.Size ?? 0;
                    }
                }
                request.ContinuationToken = page.IsTruncated == true ? page.NextContinuationToken : null;
            }
            while (request.ContinuationToken is not null);
        }
        catch (Exception e) when (e is Amazon.Runtime.AmazonServiceException or Amazon.Runtime.AmazonClientException or HttpRequestException or IOException)
        {
            throw Unreachable(e);
        }
        return sizes;
    }

    /// <summary>Opens a stored file. Throws <see cref="SourceItemException"/> when it isn't there.</summary>
    public async Task<SourceFile> OpenAsync(SourceStorageSettings storage, StorageKeys? keys, string name, CancellationToken ct)
    {
        if (!SafePath(name))
        {
            throw new SourceItemException("unsafe_path", "The file's stored name isn't safe to read.");
        }
        if (storage.Type == "local")
        {
            var directory = folders.ResolveDirectory(storage.Root ?? "", storage.Path ?? "");
            string path;
            try
            {
                path = ImportPaths.Resolve(directory, name);
            }
            catch (ImportPaths.UnsafePathException e)
            {
                throw new SourceItemException("unsafe_path", e.Message);
            }
            switch (ImportPaths.Kind(path))
            {
                case EntryKind.Missing:
                    throw new SourceItemException("source_missing", "The file isn't in the source storage.");
                case EntryKind.File:
                    break;
                default:
                    throw new SourceItemException("special_file", "The stored entry isn't a regular file.");
            }
            var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
            return new SourceFile(stream, stream.Length, null);
        }

        var client = Client(storage, keys);
        try
        {
            var response = await client.GetObjectAsync(new GetObjectRequest { BucketName = storage.Bucket, Key = Key(storage, name) }, ct);
            return new SourceFile(new BoundedReadStream(response.ResponseStream, response.ContentLength, new Owner(response, client)), response.ContentLength, null);
        }
        catch (AmazonS3Exception e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            client.Dispose();
            throw new SourceItemException("source_missing", "The file isn't in the source storage.");
        }
        catch (Exception e) when (e is Amazon.Runtime.AmazonServiceException or Amazon.Runtime.AmazonClientException or HttpRequestException or IOException)
        {
            client.Dispose();
            throw Unreachable(e);
        }
    }

    private static ImportSourceException Unreachable(Exception e) => e is AmazonS3Exception { StatusCode: HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized } s3
        ? new ImportSourceException("storage_unreachable", $"The bucket refused the request: {s3.ErrorCode ?? s3.StatusCode.ToString()}.")
        : new ImportSourceException("storage_unreachable", $"Avenvail can't read the bucket: {e.Message}");

    private static string Key(SourceStorageSettings storage, string name) =>
        string.IsNullOrEmpty(storage.Prefix) ? name : storage.Prefix.TrimEnd('/') + "/" + name;

    private static AmazonS3Client Client(SourceStorageSettings storage, StorageKeys? keys)
    {
        if (keys is null)
        {
            throw new ImportSourceException("credentials_missing", "The storage keys for this import were removed. Start a new import with the keys.");
        }
        return S3StorageProvider.CreateClient(new S3Options
        {
            ServiceUrl = storage.Endpoint ?? "",
            Region = string.IsNullOrWhiteSpace(storage.Region) ? "us-east-1" : storage.Region,
            Bucket = storage.Bucket ?? "",
            ForcePathStyle = storage.ForcePathStyle,
            AccessKey = keys.AccessKey,
            SecretKey = keys.SecretKey,
        });
    }

    private sealed class Owner(GetObjectResponse response, AmazonS3Client client) : IDisposable
    {
        public void Dispose()
        {
            response.Dispose();
            client.Dispose();
        }
    }
}

/// <summary>Encrypts the credentials an import needs while it runs, for <see cref="ImportSource.Secrets"/>.</summary>
public sealed class ImportSecrets(IDataProtectionProvider protection)
{
    public const string Purpose = "Avenvail.Imports.Secrets.v1";

    private IDataProtector Protector => protection.CreateProtector(Purpose);

    public string Protect<T>(T secrets) => Protector.Protect(System.Text.Json.JsonSerializer.Serialize(secrets, System.Text.Json.JsonSerializerOptions.Web));

    public T? Unprotect<T>(ImportSource source) where T : class => source.Secrets is { } value
        ? System.Text.Json.JsonSerializer.Deserialize<T>(Protector.Unprotect(value), System.Text.Json.JsonSerializerOptions.Web)
        : null;
}
