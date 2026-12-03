using Avenvail.Plugins.Connections;

namespace Avenvail.Plugins.WebDav;

public sealed class WebDavPlugin : IAvenvailPlugin
{
    public string Id => "avenvail.webdav";

    public void Configure(IAvenvailPluginBuilder plugin)
    {
        plugin.AddCapability<WebDavFiles>();
        plugin.AddConnectionType<WebDavConnection, WebDavConnectionType>();
        plugin.AddNode<CopyToWebDavNode, CopyToWebDavExecutor>();
        plugin.AddNode<MoveToWebDavNode, MoveToWebDavExecutor>();
    }
}

/// <summary>Stores files in folders on a WebDAV server.</summary>
public sealed class WebDavFiles : Capability<IWebDavClient>
{
    public const string CapabilityId = "avenvail.webdav.files";
    public const int CapabilityVersion = 1;
    public static readonly string CapabilityKey = KeyOf(CapabilityId, CapabilityVersion);

    public override string Id => CapabilityId;

    public override int Version => CapabilityVersion;

    public override string Name => "WebDAV folders";
}

public enum WebDavConflict
{
    Rename,
    Replace,
    Skip,
    Fail,
}

public interface IWebDavClient
{
    /// <summary>
    /// Stores the file at <paramref name="folder"/>/<paramref name="name"/> under the connection's folder, creating
    /// missing folders. Fails with <c>webdav_file_exists</c> when the name is taken and <paramref name="conflict"/> is
    /// <see cref="WebDavConflict.Fail"/>.
    /// </summary>
    Task<WebDavResult> PutAsync(IReadOnlyList<string> folder, string name, Capabilities.OutboundFile file, WebDavConflict conflict, CancellationToken ct);
}

/// <param name="Path">The file's path under the connection's folder, starting with a slash.</param>
/// <param name="Address">The file's WebDAV address.</param>
/// <param name="Written">False when <see cref="WebDavConflict.Skip"/> left an existing file.</param>
public sealed record WebDavResult(string Path, Uri Address, bool Written);
