using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Plugins.S3;

public sealed class S3Plugin : IAvenvailPlugin
{
    public string Id => "avenvail.s3";

    public void Configure(IAvenvailPluginBuilder plugin)
    {
        plugin.AddCapability<S3Objects>();
        plugin.AddConnectionType<S3Connection, S3ConnectionType>();
        plugin.AddNode<CopyToS3Node, CopyToS3Executor>();
        plugin.AddNode<MoveToS3Node, MoveToS3Executor>();
    }
}

/// <summary>Stores files as objects in an S3-compatible bucket.</summary>
public sealed class S3Objects : Capability<IS3Client>
{
    public const string CapabilityId = "avenvail.s3.objects";
    public const int CapabilityVersion = 1;
    public static readonly string CapabilityKey = KeyOf(CapabilityId, CapabilityVersion);

    public override string Id => CapabilityId;

    public override int Version => CapabilityVersion;

    public override string Name => "S3 buckets";
}

public interface IS3Client
{
    /// <summary>
    /// Stores the file as the object <paramref name="folder"/>/<paramref name="name"/> under the connection's folder.
    /// Fails with <c>s3_object_exists</c> when the key is taken and <paramref name="conflict"/> is <see cref="RemoteConflict.Fail"/>.
    /// </summary>
    Task<S3Result> PutAsync(IReadOnlyList<string> folder, string name, Capabilities.OutboundFile file, RemoteConflict conflict, CancellationToken ct);
}

/// <param name="Key">The object's key in the bucket.</param>
/// <param name="Url">The object's public address when the connection has one, otherwise its S3 address.</param>
/// <param name="Written">False when <see cref="RemoteConflict.Skip"/> left an existing object.</param>
public sealed record S3Result(string Bucket, string Key, Uri Url, bool Written);
