using System.ComponentModel.DataAnnotations;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Plugins.S3;

public enum S3AddressStyle
{
    Auto,
    Path,
    VirtualHosted,
}

public sealed partial class S3Connection : ConnectionTypeDescriptor<S3Connection.Settings>
{
    public const string DefaultRegion = "us-east-1";

    public sealed record Settings(
        [property: Setting("Endpoint", Help = "The service's S3 address, without the bucket, such as https://ACCOUNT_ID.r2.cloudflarestorage.com."), Required, MaxLength(2000), RegularExpression(@"^https?://\S+$")] string Endpoint,
        [property: Setting("Bucket"), Required, MaxLength(255), RegularExpression(@"^[A-Za-z0-9][A-Za-z0-9._-]*$")] string Bucket,
        [property: Setting("Access key ID"), Required, MaxLength(256)] string AccessKeyId,
        [property: Setting("Secret access key", Help = "Encrypted, and never shown again."), Required, Secret, MaxLength(512)] string SecretAccessKey,
        [property: Setting("Folder", Help = "Keys start with this folder, such as avenvail/. Leave it empty to store at the top of the bucket.", Placeholder = "The top of the bucket"), MaxLength(1000)] string? Folder = null,
        [property: Setting("Public address", Help = "Where the bucket's files can be opened, such as a custom domain or r2.dev address. Steps give links under it.", Placeholder = "No public address"), MaxLength(2000), RegularExpression(@"^https?://[^\s?#]+$")] string? PublicUrl = null,
        [property: Setting("Region", Help = "Worked out from the endpoint when empty, or us-east-1.", Placeholder = "Automatic"), Advanced, MaxLength(64), RegularExpression(@"^[a-z0-9-]+$")] string? Region = null,
        [property: Setting("Addresses"), Advanced,
            Choice(S3AddressStyle.Auto, "Automatic", Help = "Bucket in the host name for Amazon S3, in the path for everything else."),
            Choice(S3AddressStyle.Path, "Path", Help = "https://endpoint/bucket/key. MinIO and most self-hosted servers need this."),
            Choice(S3AddressStyle.VirtualHosted, "Bucket in host name", Help = "https://bucket.endpoint/key.")] S3AddressStyle AddressStyle = S3AddressStyle.Auto);

    public override string Id => "avenvail.s3.bucket";
    public override string Name => "S3-compatible storage";
    public override string Description => "A bucket on any S3-compatible service";
    public override string Icon => "i-lucide-database";
    public override string Category => ConnectionCategories.Storage;
    public override IReadOnlyList<string> Keywords => ["s3", "bucket", "object storage", "backup", "cloud"];
    public override IReadOnlyList<ProvidedCapability> Provides => [new(S3Objects.CapabilityId, S3Objects.CapabilityVersion)];
    public override TimeSpan Timeout => TimeSpan.FromSeconds(30);
    public override int MaxResponseBytes => 256 * 1024;

    /// <summary>The most one PutObject takes on Amazon S3 and R2.</summary>
    public override long MaxUploadBytes => 5L * 1024 * 1024 * 1024;

    private static ConnectionPreset Preset(string id, string name, string description, string? logo, string? endpoint, ConnectionHosting hosting, string setup, string? setupUrl, params string[] keywords) =>
        new(id, name, description, "i-lucide-database", endpoint is null ? [] : new JsonObject { ["endpoint"] = endpoint }, hosting)
        {
            Logo = logo,
            DocsPath = $"/connections/storage#{id}",
            SetupUrl = setupUrl,
            Setup = setup,
            Keywords = ["s3", "bucket", .. keywords],
        };

    public override IReadOnlyList<ConnectionPreset> Presets =>
    [
        Preset("r2", "Cloudflare R2", "Object storage without egress fees", "i-simple-icons-cloudflare", null, ConnectionHosting.Hosted,
            "The endpoint is https://ACCOUNT_ID.r2.cloudflarestorage.com (.eu. before r2 for EU buckets). Create an R2 API token with Object Read & Write on the bucket, and use its Access Key ID and Secret Access Key.",
            "https://dash.cloudflare.com/?to=/:account/r2/api-tokens", "cloudflare", "r2"),
        Preset("b2", "Backblaze B2", "Low-cost cloud storage", "i-simple-icons-backblaze", null, ConnectionHosting.Hosted,
            "The endpoint is on the bucket's page, such as https://s3.us-west-004.backblazeb2.com. Create an application key for the bucket and use its keyID and applicationKey.",
            "https://secure.backblaze.com/app_keys.htm", "backblaze", "b2"),
        Preset("minio", "MinIO", "Self-hosted object storage", "i-simple-icons-minio", null, ConnectionHosting.SelfHosted,
            "The endpoint is the API address, usually on port 9000, such as http://minio:9000, not the console. Create an access key under Access Keys.",
            null, "minio", "self-hosted"),
        Preset("aws", "Amazon S3", "Object storage on AWS", "i-simple-icons-amazons3", "https://s3.us-east-1.amazonaws.com", ConnectionHosting.Hosted,
            "Change us-east-1 in the endpoint to the bucket's region. Create an IAM user or access key that can s3:PutObject on the bucket, and s3:GetObject to check it.",
            "https://console.aws.amazon.com/iam/home#/security_credentials", "aws", "amazon"),
        Preset("wasabi", "Wasabi", "Flat-rate cloud storage", "i-simple-icons-wasabi", "https://s3.us-east-1.wasabisys.com", ConnectionHosting.Hosted,
            "Change us-east-1 in the endpoint to the bucket's region, such as s3.eu-central-1.wasabisys.com. Create an access key under Access Keys.",
            "https://console.wasabisys.com/access_keys", "wasabi"),
        Preset("s3", "S3-compatible", "Any bucket that speaks the S3 API", "i-lucide-database", null, ConnectionHosting.SelfHosted,
            "Works with Garage, SeaweedFS, Ceph, DigitalOcean Spaces, Hetzner, Scaleway and other S3-compatible services. Set Addresses to Path if the service doesn't take the bucket in the host name.",
            null, "garage", "seaweedfs", "ceph", "spaces", "digitalocean", "hetzner", "scaleway", "ovh"),
    ];

    protected override Uri? EndpointOf(Settings settings) => new(settings.Endpoint);

    protected override string? ProblemOf(Settings settings)
    {
        if (!Uri.TryCreate(settings.Endpoint, UriKind.Absolute, out _))
        {
            return "The endpoint isn't a valid address.";
        }
        if (settings.PublicUrl is { Length: > 0 } publicUrl && TryPublicUri(publicUrl, []) is null)
        {
            return "The public address isn't a valid http or https address.";
        }
        try
        {
            FolderOf(settings);
            BucketUri(settings);
        }
        catch (Exception e) when (e is NodeException or UriFormatException)
        {
            return e is NodeException ? $"Folder: {e.Message}" : "The endpoint and bucket don't make a valid address.";
        }
        return null;
    }

    protected override IReadOnlyList<Uri> OriginsOf(Settings settings) => [new(BucketUri(settings).GetLeftPart(UriPartial.Authority))];

    /// <summary>The region requests are signed for: the setting, the one in an AWS, Backblaze or Wasabi endpoint, auto for R2, or us-east-1.</summary>
    public static string RegionOf(Settings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.Region))
        {
            return settings.Region.Trim();
        }
        var host = new Uri(settings.Endpoint).Host.ToLowerInvariant();
        if (host.EndsWith(".r2.cloudflarestorage.com", StringComparison.Ordinal))
        {
            return "auto";
        }
        return HostRegion().Match(host) is { Success: true } m ? m.Groups[1].Value : DefaultRegion;
    }

    public static bool UsesVirtualHost(Settings settings) => settings.AddressStyle switch
    {
        S3AddressStyle.Path => false,
        S3AddressStyle.VirtualHosted => true,
        _ => new Uri(settings.Endpoint).Host.EndsWith(".amazonaws.com", StringComparison.OrdinalIgnoreCase) && DnsBucket().IsMatch(settings.Bucket),
    };

    /// <summary>The bucket's address with a trailing slash: keys go after it.</summary>
    public static Uri BucketUri(Settings settings)
    {
        var endpoint = new Uri(settings.Endpoint);
        var path = endpoint.AbsolutePath.TrimEnd('/');
        var bucketSuffix = "/" + settings.Bucket;
        if (path.EndsWith(bucketSuffix, StringComparison.Ordinal))
        {
            path = path[..^bucketSuffix.Length];
        }
        if (UsesVirtualHost(settings))
        {
            var builder = new UriBuilder(endpoint) { Host = $"{settings.Bucket}.{endpoint.Host}", Path = path + "/", Query = "", Fragment = "" };
            return builder.Uri;
        }
        return new UriBuilder(endpoint) { Path = $"{path}/{S3Signer.Escape(settings.Bucket)}/", Query = "", Fragment = "" }.Uri;
    }

    /// <summary>The object's link under the public address, keeping any path the address has. Null when the address isn't a valid http or https one.</summary>
    public static Uri? TryPublicUri(string publicUrl, IReadOnlyList<string> parts)
    {
        if (!Uri.TryCreate(publicUrl, UriKind.Absolute, out var root) || root.Scheme is not ("http" or "https") || root.Query.Length > 0 || root.Fragment.Length > 0)
        {
            return null;
        }
        var builder = new UriBuilder(root) { Query = "", Fragment = "" };
        builder.Path = builder.Path.TrimEnd('/') + "/" + string.Join('/', parts.Select(S3Signer.Escape));
        return builder.Uri;
    }

    /// <summary>The connection's folder as key parts.</summary>
    public static IReadOnlyList<string> FolderOf(Settings settings) => RemotePath.Segments(settings.Folder);

    [GeneratedRegex(@"^s3[.-](?:dualstack\.)?([a-z]{2}(?:-[a-z]+)+-\d+)\.(?:amazonaws\.com|backblazeb2\.com|wasabisys\.com)$")]
    private static partial Regex HostRegion();

    [GeneratedRegex(@"^[a-z0-9][a-z0-9-]{1,61}[a-z0-9]$")]
    private static partial Regex DnsBucket();
}
