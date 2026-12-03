using System.Buffers;
using System.Net;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Avenvail.Api.Configuration;

namespace Avenvail.Api.Storage;

/// <summary>
/// S3-compatible provider. Streams of unknown length are uploaded with multipart upload using one
/// pooled part buffer, so memory per upload is bounded by <see cref="PartSize"/>.
/// </summary>
public sealed class S3StorageProvider : IStorageProvider, IStorageMaintenance, IDisposable
{
    /// <summary>S3 requires non-final parts of at least 5 MiB.</summary>
    public const int PartSize = 8 * 1024 * 1024;

    private readonly AmazonS3Client _s3;
    private readonly string _bucket;
    private readonly string _prefix;

    private readonly bool _conditionalWrites;

    public S3StorageProvider(S3Options options)
    {
        _s3 = CreateClient(options);
        _bucket = options.Bucket;
        _prefix = options.Prefix.Trim('/') is { Length: > 0 } p ? p + "/" : "";
        _conditionalWrites = options.ConditionalWrites;
    }

    public static AmazonS3Client CreateClient(S3Options options)
    {
        var config = new AmazonS3Config
        {
            ServiceURL = options.ServiceUrl,
            ForcePathStyle = options.ForcePathStyle,
            AuthenticationRegion = options.Region,
            // SDK v4 defaults to CRC checksum trailers and streaming SigV4 bodies, which R2 and others reject. Uploads also set UseChunkEncoding = false.
            RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
            ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
        };
        var (accessKey, secretKey) = options.ResolveCredentials();
        return new AmazonS3Client(new BasicAWSCredentials(accessKey, secretKey), config);
    }

    public string Id => "s3";

    public async Task<StoredObject> PutAsync(string key, Stream content, CancellationToken ct)
    {
        var objectKey = ObjectKey(key);
        if (await ExistsAsync(objectKey, ct))
        {
            throw new StorageObjectExistsException(key);
        }
        var buffer = ArrayPool<byte>.Shared.Rent(PartSize);
        try
        {
            var filled = await FillAsync(content, buffer, ct);
            if (filled < PartSize)
            {
                using var body = new MemoryStream(buffer, 0, filled, writable: false);
                try
                {
                    await _s3.PutObjectAsync(new PutObjectRequest
                    {
                        BucketName = _bucket,
                        Key = objectKey,
                        InputStream = body,
                        AutoCloseStream = false,
                        UseChunkEncoding = false,
                        IfNoneMatch = _conditionalWrites ? "*" : null,
                    }, ct);
                }
                catch (AmazonS3Exception e) when (e.StatusCode == HttpStatusCode.PreconditionFailed)
                {
                    throw new StorageObjectExistsException(key);
                }
                return new StoredObject(key, filled);
            }

            var init = await _s3.InitiateMultipartUploadAsync(new InitiateMultipartUploadRequest { BucketName = _bucket, Key = objectKey }, ct);
            try
            {
                var parts = new List<PartETag>();
                long total = 0;
                var partNumber = 1;
                while (filled > 0)
                {
                    using var body = new MemoryStream(buffer, 0, filled, writable: false);
                    var part = await _s3.UploadPartAsync(new UploadPartRequest
                    {
                        BucketName = _bucket,
                        Key = objectKey,
                        UploadId = init.UploadId,
                        PartNumber = partNumber,
                        PartSize = filled,
                        InputStream = body,
                        UseChunkEncoding = false,
                    }, ct);
                    parts.Add(new PartETag(partNumber, part.ETag));
                    total += filled;
                    partNumber++;
                    filled = await FillAsync(content, buffer, ct);
                }
                try
                {
                    await _s3.CompleteMultipartUploadAsync(new CompleteMultipartUploadRequest
                    {
                        BucketName = _bucket,
                        Key = objectKey,
                        UploadId = init.UploadId,
                        PartETags = parts,
                        IfNoneMatch = _conditionalWrites ? "*" : null,
                    }, ct);
                }
                catch (AmazonS3Exception e) when (e.StatusCode == HttpStatusCode.PreconditionFailed)
                {
                    throw new StorageObjectExistsException(key);
                }
                return new StoredObject(key, total);
            }
            catch
            {
                await TryAbortAsync(objectKey, init.UploadId);
                throw;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public async Task<Stream> OpenReadAsync(string key, ReadRange? range, CancellationToken ct)
    {
        range?.Validate();
        var request = new GetObjectRequest { BucketName = _bucket, Key = ObjectKey(key) };
        if (range is { } r)
        {
            request.ByteRange = new ByteRange(r.Offset, r.Offset + r.Length - 1);
        }
        GetObjectResponse response;
        try
        {
            response = await _s3.GetObjectAsync(request, ct);
        }
        catch (AmazonS3Exception e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            throw new StorageObjectNotFoundException(key);
        }
        catch (AmazonS3Exception e) when (e.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            throw new ArgumentOutOfRangeException(nameof(range), "Range extends past the end of the object.");
        }
        if (range is { } requested && response.ContentLength < requested.Length)
        {
            response.Dispose();
            throw new ArgumentOutOfRangeException(nameof(range), "Range extends past the end of the object.");
        }
        return new BoundedReadStream(response.ResponseStream, response.ContentLength, response);
    }

    public async Task<ObjectMetadata> StatAsync(string key, CancellationToken ct)
    {
        try
        {
            var meta = await _s3.GetObjectMetadataAsync(_bucket, ObjectKey(key), ct);
            return new ObjectMetadata(meta.ContentLength);
        }
        catch (AmazonS3Exception e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            throw new StorageObjectNotFoundException(key);
        }
    }

    public Task DeleteAsync(string key, CancellationToken ct) =>
        _s3.DeleteObjectAsync(_bucket, ObjectKey(key), ct);

    /// <summary>Aborts multipart uploads under the prefix that a crashed process never completed or aborted.</summary>
    public async Task<int> PurgeAbandonedWritesAsync(DateTime olderThan, CancellationToken ct)
    {
        var purged = 0;
        string? keyMarker = null;
        string? uploadIdMarker = null;
        while (true)
        {
            var page = await _s3.ListMultipartUploadsAsync(new ListMultipartUploadsRequest
            {
                BucketName = _bucket,
                Prefix = _prefix.Length > 0 ? _prefix : null,
                KeyMarker = keyMarker,
                UploadIdMarker = uploadIdMarker,
            }, ct);
            foreach (var upload in page.MultipartUploads ?? [])
            {
                if (upload.Initiated is { } initiated && initiated.ToUniversalTime() < olderThan)
                {
                    await _s3.AbortMultipartUploadAsync(_bucket, upload.Key, upload.UploadId, ct);
                    purged++;
                }
            }
            if (page.IsTruncated != true || string.IsNullOrEmpty(page.NextKeyMarker))
            {
                return purged;
            }
            keyMarker = page.NextKeyMarker;
            uploadIdMarker = page.NextUploadIdMarker;
        }
    }

    public void Dispose() => _s3.Dispose();

    private string ObjectKey(string key)
    {
        StorageKeys.Validate(key);
        return _prefix + key;
    }

    private async Task<bool> ExistsAsync(string objectKey, CancellationToken ct)
    {
        try
        {
            await _s3.GetObjectMetadataAsync(_bucket, objectKey, ct);
            return true;
        }
        catch (AmazonS3Exception e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }
    }

    private static async Task<int> FillAsync(Stream content, byte[] buffer, CancellationToken ct)
    {
        var filled = 0;
        while (filled < PartSize)
        {
            var n = await content.ReadAsync(buffer.AsMemory(filled, PartSize - filled), ct);
            if (n == 0)
            {
                break;
            }
            filled += n;
        }
        return filled;
    }

    private async Task TryAbortAsync(string objectKey, string uploadId)
    {
        try
        {
            await _s3.AbortMultipartUploadAsync(_bucket, objectKey, uploadId, CancellationToken.None);
        }
        catch (AmazonServiceException)
        {
            // Incomplete multipart uploads should also be expired by a bucket lifecycle rule.
        }
    }
}
