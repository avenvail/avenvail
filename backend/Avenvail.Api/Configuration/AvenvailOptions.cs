namespace Avenvail.Api.Configuration;

public sealed class AvenvailOptions
{
    public const string Section = "Avenvail";

    /// <summary>Public base URL used for every generated link. Never derived from the Host header.</summary>
    public string BaseUrl { get; set; } = "";

    public string? DefaultTimeZone { get; set; }

    public string DataDirectory { get; set; } = "/data";

    public long MaxUploadBytes { get; set; } = 100L * 1024 * 1024;

    /// <summary>Uploads to local storage are refused when free space would drop below this.</summary>
    public long MinFreeDiskBytes { get; set; } = 512L * 1024 * 1024;

    /// <summary>Days a deleted file stays in Trash before it is removed for good. Zero skips Trash.</summary>
    public int TrashRetentionDays { get; set; } = 30;

    /// <summary>Sign-in attempts allowed from one IP address per minute.</summary>
    public int SignInsPerMinute { get; set; } = 10;

    /// <summary>
    /// Where this instance's source code is, linked from the dashboard, the sign-in page and share pages.
    /// <c>{revision}</c> is replaced with <see cref="SourceRevision"/>. Change it if you run a modified version.
    /// </summary>
    public string SourceUrl { get; set; } = Instance.SourceCode.DefaultUrl;

    /// <summary>The commit this build came from. Set by the published images.</summary>
    public string SourceRevision { get; set; } = "";

    public StorageOptions Storage { get; set; } = new();

    public CleanupOptions Cleanup { get; set; } = new();

    public JobOptions Jobs { get; set; } = new();

    public WorkflowEngineOptions Workflows { get; set; } = new();

    public ResumableUploadOptions ResumableUploads { get; set; } = new();

    public OutboundOptions Outbound { get; set; } = new();

    public OidcOptions Oidc { get; set; } = new();

    public TrustedHeaderOptions TrustedHeader { get; set; } = new();

    public Imports.ImportOptions Imports { get; set; } = new();

    public Watching.WatchedFolderOptions WatchedFolders { get; set; } = new();

    public LiveOptions Live { get; set; } = new();

    public AssistantOptions Assistants { get; set; } = new();

    public UpdateOptions Updates { get; set; } = new();

    /// <summary>
    /// One-time secret required to create the administrator on first run. When neither this nor
    /// <see cref="BootstrapSecretFile"/> is set, one is generated into the data directory.
    /// </summary>
    public string BootstrapSecret { get; set; } = "";

    /// <summary>Path to a file holding the bootstrap secret (e.g. a Docker secret).</summary>
    public string BootstrapSecretFile { get; set; } = "";

    public Uri BaseUri => new(BaseUrl.TrimEnd('/') + "/");

    public string BaseOrigin => BaseUri.GetLeftPart(UriPartial.Authority);

    public string Url(string relative) => new Uri(BaseUri, relative.TrimStart('/')).AbsoluteUri;

    public bool PasswordLoginDisabled => Oidc.DisablePasswordLogin || TrustedHeader.DisablePasswordLogin;

    /// <summary>Validates configuration without echoing secret values.</summary>
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (DefaultTimeZone is { Length: > 0 } zone && !TimeZoneResolver.IsSupported(zone))
        {
            errors.Add("Avenvail:DefaultTimeZone must be an IANA time zone, such as America/Chicago.");
        }
        if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var baseUri) || (baseUri.Scheme != "https" && baseUri.Scheme != "http"))
        {
            errors.Add("Avenvail:BaseUrl must be an absolute http(s) URL, e.g. https://files.example.com.");
        }
        if (!Uri.TryCreate(SourceUrl.Replace("{revision}", "main", StringComparison.Ordinal), UriKind.Absolute, out var source) || (source.Scheme != "https" && source.Scheme != "http"))
        {
            errors.Add("Avenvail:SourceUrl must be an absolute http(s) URL, e.g. https://github.com/you/avenvail/tree/{revision}.");
        }
        if (MaxUploadBytes <= 0)
        {
            errors.Add("Avenvail:MaxUploadBytes must be positive.");
        }
        if (SignInsPerMinute < 1)
        {
            errors.Add("Avenvail:SignInsPerMinute must be at least 1.");
        }
        if (Assistants.RequestsPerMinute < 1)
        {
            errors.Add("Avenvail:Assistants:RequestsPerMinute must be at least 1.");
        }
        if (TrashRetentionDays < 0)
        {
            errors.Add("Avenvail:TrashRetentionDays must be zero or more.");
        }
        if (BootstrapSecret.Length is > 0 and < 16)
        {
            errors.Add("Avenvail:BootstrapSecret must be at least 16 characters (e.g. `openssl rand -base64 32`).");
        }
        if (BootstrapSecret.Length > 0 && BootstrapSecretFile.Length > 0)
        {
            errors.Add("Set only one of Avenvail:BootstrapSecret and Avenvail:BootstrapSecretFile.");
        }
        if (Cleanup.PendingUploadGrace < TimeSpan.FromMinutes(1))
        {
            errors.Add("Avenvail:Cleanup:PendingUploadGrace must be at least one minute; uploads still in progress would be discarded.");
        }
        if (Jobs.Workers is < 0 or > 16)
        {
            errors.Add("Avenvail:Jobs:Workers must be between 0 and 16.");
        }
        if (Jobs.LongWorkers is < 1 or > 8)
        {
            errors.Add("Avenvail:Jobs:LongWorkers must be between 1 and 8.");
        }
        if (Jobs.LeaseDuration < TimeSpan.FromSeconds(10))
        {
            errors.Add("Avenvail:Jobs:LeaseDuration must be at least 10 seconds.");
        }
        if (WatchedFolders.CheckInterval < TimeSpan.FromSeconds(5))
        {
            errors.Add("Avenvail:WatchedFolders:CheckInterval must be at least five seconds.");
        }
        if (WatchedFolders.SettleTime < TimeSpan.Zero)
        {
            errors.Add("Avenvail:WatchedFolders:SettleTime can't be negative.");
        }
        if (ResumableUploads.ChunkBytes is < 1024 or > 1L << 30)
        {
            errors.Add("Avenvail:ResumableUploads:ChunkBytes must be between 1 KiB and 1 GiB. Keep it below your reverse proxy's request body limit.");
        }
        if (ResumableUploads.SessionLifetime < TimeSpan.FromMinutes(5))
        {
            errors.Add("Avenvail:ResumableUploads:SessionLifetime must be at least five minutes.");
        }
        if (Oidc.Enabled)
        {
            if (!Uri.TryCreate(Oidc.Authority, UriKind.Absolute, out var authority) || (authority.Scheme != "https" && authority.Scheme != "http"))
            {
                errors.Add("Avenvail:Oidc:Authority must be an absolute URL, the issuer of your identity provider, e.g. https://id.example.com.");
            }
            else if (authority.Scheme != "https" && baseUri?.Scheme == "https")
            {
                errors.Add("Avenvail:Oidc:Authority must use https when Avenvail:BaseUrl does.");
            }
            if (string.IsNullOrWhiteSpace(Oidc.ClientId))
            {
                errors.Add("Avenvail:Oidc:ClientId is required when Avenvail:Oidc:Authority is set.");
            }
            if (Oidc.ClientSecret.Length > 0 && Oidc.ClientSecretFile.Length > 0)
            {
                errors.Add("Set only one of Avenvail:Oidc:ClientSecret and Avenvail:Oidc:ClientSecretFile.");
            }
            else if (Oidc.ClientSecretFile.Length > 0 && !File.Exists(Oidc.ClientSecretFile))
            {
                errors.Add("Avenvail:Oidc:ClientSecretFile points to a file that does not exist.");
            }
            if (!Oidc.ScopeList.Contains("openid"))
            {
                errors.Add("Avenvail:Oidc:Scopes must include openid.");
            }
        }
        else if (Oidc.DisablePasswordLogin)
        {
            errors.Add("Avenvail:Oidc:DisablePasswordLogin needs single sign-on configured (Avenvail:Oidc:Authority), or nobody could sign in.");
        }
        if (TrustedHeader.Enabled)
        {
            var header = TrustedHeader;
            if (header.TrustedProxyList.Count == 0)
            {
                errors.Add("Avenvail:TrustedHeader:TrustedProxies is required: list the addresses or CIDR ranges of the reverse proxy that signs people in, e.g. 172.20.0.10.");
            }
            else if (header.InvalidProxyEntries().FirstOrDefault() is { } invalid)
            {
                errors.Add($"Avenvail:TrustedHeader:TrustedProxies has an entry that is not an IP address or CIDR range: {invalid}.");
            }
            else if (header.TrustsEveryone())
            {
                errors.Add("Avenvail:TrustedHeader:TrustedProxies can't trust every address. List only your reverse proxy.");
            }
            if (!TrustedHeaderOptions.IsHeaderName(header.UserHeader))
            {
                errors.Add("Avenvail:TrustedHeader:UserHeader must be a header name, e.g. Remote-User.");
            }
            if ((header.AllowedGroupList.Count > 0 || header.AdminGroupList.Count > 0) && !TrustedHeaderOptions.IsHeaderName(header.GroupsHeader))
            {
                errors.Add("Avenvail:TrustedHeader:GroupsHeader must be a header name, e.g. Remote-Groups, when AllowedGroups or AdminGroups is set.");
            }
            if (header.LogoutUrl.Length > 0 && (!Uri.TryCreate(header.LogoutUrl, UriKind.Absolute, out var logout) || (logout.Scheme != "https" && logout.Scheme != "http")))
            {
                errors.Add("Avenvail:TrustedHeader:LogoutUrl must be an absolute http(s) URL, e.g. https://auth.example.com/logout.");
            }
        }
        else if (TrustedHeader.DisablePasswordLogin)
        {
            errors.Add("Avenvail:TrustedHeader:DisablePasswordLogin needs Avenvail:TrustedHeader:Enabled, or nobody could sign in.");
        }
        switch (Storage.Provider)
        {
            case "local":
                break;
            case "s3":
                var s3 = Storage.S3;
                if (!Uri.TryCreate(s3.ServiceUrl, UriKind.Absolute, out var s3Uri))
                {
                    errors.Add("Avenvail:Storage:S3:ServiceUrl must be an absolute URL.");
                }
                else if (s3Uri.Scheme != "https" && !s3.AllowInsecureHttp)
                {
                    errors.Add("Avenvail:Storage:S3:ServiceUrl must use https unless Avenvail:Storage:S3:AllowInsecureHttp is true (private development endpoints only).");
                }
                if (string.IsNullOrEmpty(s3.Bucket))
                {
                    errors.Add("Avenvail:Storage:S3:Bucket is required.");
                }
                CheckSecret(errors, "Avenvail:Storage:S3:AccessKey", s3.AccessKey, s3.AccessKeyFile);
                CheckSecret(errors, "Avenvail:Storage:S3:SecretKey", s3.SecretKey, s3.SecretKeyFile);
                if (s3.Prefix.Trim('/') is { Length: > 0 } prefix)
                {
                    try
                    {
                        Avenvail.Api.Storage.StorageKeys.Validate(prefix);
                    }
                    catch (ArgumentException)
                    {
                        errors.Add("Avenvail:Storage:S3:Prefix may only contain lowercase letters, digits, '.', '_', '-' and '/' separators, and no segment may start with '.'.");
                    }
                }
                break;
            default:
                errors.Add("Avenvail:Storage:Provider must be 'local' or 's3'.");
                break;
        }
        return errors;
    }

    private static void CheckSecret(List<string> errors, string name, string value, string file)
    {
        if (value.Length > 0 && file.Length > 0)
        {
            errors.Add($"Set only one of {name} and {name}File.");
        }
        else if (value.Length == 0 && file.Length == 0)
        {
            errors.Add($"{name} or {name}File is required.");
        }
        else if (file.Length > 0 && !File.Exists(file))
        {
            errors.Add($"{name}File points to a file that does not exist.");
        }
    }
}

public sealed class CleanupOptions
{
    /// <summary>How often storage reconciliation runs. Zero disables the background run.</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>
    /// An upload reservation older than this is treated as abandoned by a crash and its bytes are
    /// deleted. Must be longer than the slowest upload you expect to finish.
    /// </summary>
    public TimeSpan PendingUploadGrace { get; set; } = TimeSpan.FromHours(24);
}

public sealed class ResumableUploadOptions
{
    /// <summary>The largest chunk a client may send in one request. Keep it under any proxy body limit (Cloudflare's is 100 MB).</summary>
    public long ChunkBytes { get; set; } = 8L * 1024 * 1024;

    /// <summary>How long an unfinished upload is kept after its last chunk before its staged bytes are removed.</summary>
    public TimeSpan SessionLifetime { get; set; } = TimeSpan.FromHours(24);
}

public sealed class AssistantOptions
{
    /// <summary>Requests each assistant token may make to <c>/mcp</c> per minute.</summary>
    public int RequestsPerMinute { get; set; } = 120;
}

public sealed class UpdateOptions
{
    /// <summary>Whether this instance may ask GitHub once a day for the latest release. False turns it off for good, whatever the dashboard says.</summary>
    public bool Check { get; set; } = true;
}

public sealed class LiveOptions
{
    public int MaxStreamsPerUser { get; set; } = 8;

    public int MaxStreams { get; set; } = 500;

    /// <summary>New streams a user may open per minute.</summary>
    public int ConnectsPerMinute { get; set; } = 30;

    public TimeSpan Heartbeat { get; set; } = TimeSpan.FromSeconds(25);

    /// <summary>A stream ends after this, or when its session expires if sooner, and the browser reconnects.</summary>
    public TimeSpan MaxLifetime { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>How often an open stream checks that its account and session are still valid.</summary>
    public TimeSpan RevalidateInterval { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>Changes are held this long after the first one, then sent together.</summary>
    public TimeSpan CoalesceWindow { get; set; } = TimeSpan.FromMilliseconds(250);

    /// <summary>Distinct ids a stream may hold before its pending changes collapse into one resync.</summary>
    public int MaxPendingIds { get; set; } = 500;
}

public sealed class JobOptions
{
    /// <summary>How many jobs run at once. Zero stops background processing.</summary>
    public int Workers { get; set; } = 2;

    /// <summary>
    /// How many long jobs, such as sending a large video to the media worker, run at once. They run only here, so the
    /// <see cref="Workers"/> stay free for everything else.
    /// </summary>
    public int LongWorkers { get; set; } = 1;

    /// <summary>How long a claimed job stays reserved without a heartbeat before another worker may take it.</summary>
    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>Delay before the first retry; each further retry doubles it, up to an hour.</summary>
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How long running jobs may keep going after shutdown starts before they are stopped and requeued.</summary>
    public TimeSpan ShutdownGrace { get; set; } = TimeSpan.FromSeconds(10);

    public TimeSpan SucceededRetention { get; set; } = TimeSpan.FromDays(7);

    public TimeSpan FailedRetention { get; set; } = TimeSpan.FromDays(30);
}

public sealed class WorkflowEngineOptions
{
    /// <summary>Runs per user that are executing or due, across all workflows.</summary>
    public int MaxActiveRunsPerUser { get; set; } = 20;

    /// <summary>Unfinished runs per user, waiting ones included. Beyond it, events start no new runs.</summary>
    public int MaxOpenRunsPerUser { get; set; } = 1000;

    public int MaxChainDepth { get; set; } = 3;

    /// <summary>How often schedule triggers are checked for times that have come.</summary>
    public TimeSpan ScheduleCheckInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Requests per minute one workflow's webhook accepts.</summary>
    public int WebhookRequestsPerMinute { get; set; } = 60;

    /// <summary>The largest webhook request body. Bodies are kept as trigger data, so this stays small.</summary>
    public int WebhookMaxBodyBytes { get; set; } = 32 * 1024;

    /// <summary>The largest email the Email received trigger reads, attachments included.</summary>
    public long EmailMaxMessageBytes { get; set; } = 50L * 1024 * 1024;

    /// <summary>How often each mailbox that Email received workflows read is checked for new mail.</summary>
    public TimeSpan EmailCheckInterval { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>How long an email that couldn't start its workflow stays listed.</summary>
    public TimeSpan FailedEmailRetention { get; set; } = TimeSpan.FromDays(30);

    public TimeSpan LibraryExecutionLifetime { get; set; } = TimeSpan.FromDays(30);

    /// <summary>How long a failed run keeps its execution data, so it can be retried.</summary>
    public TimeSpan RecoveryPeriod { get; set; } = TimeSpan.FromDays(14);

    public TimeSpan ExecutionDataRetention { get; set; } = TimeSpan.FromHours(24);

    public TimeSpan SucceededHistoryRetention { get; set; } = TimeSpan.FromDays(30);

    public TimeSpan FailedHistoryRetention { get; set; } = TimeSpan.FromDays(90);

    /// <summary>The shortest wait before a step tries again or resumes after a service asked it to wait.</summary>
    public TimeSpan MinRetryDelay { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>The longest wait a service's Retry-After can ask for. A longer one waits this long.</summary>
    public TimeSpan MaxRetryAfter { get; set; } = TimeSpan.FromHours(1);

    /// <summary>How long a step waits before trying again when its file is locked or its resource class is full.</summary>
    public TimeSpan BusyDelay { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>From an upload's reservation to its run's final state.</summary>
    public TimeSpan IntakeExecutionLifetime { get; set; } = TimeSpan.FromHours(1);

    /// <summary>How long quarantined uploads are kept, counted from when they were first quarantined.</summary>
    public TimeSpan QuarantineRetention { get; set; } = TimeSpan.FromDays(30);

    public int MaxWorkingFiles { get; set; } = 10;

    /// <summary>A run's working files may total this many times its baseline: the received size, or the content it loaded.</summary>
    public int MaxWorkingBytesFactor { get; set; } = 4;

    public long MinWorkingBaselineBytes { get; set; } = 64L * 1024 * 1024;

    /// <summary>Working files, quarantine and unfinished resumable uploads together.</summary>
    public long MaxStagingBytes { get; set; } = 10L * 1024 * 1024 * 1024;

    public long MaxStagingBytesPerUser { get; set; } = 2L * 1024 * 1024 * 1024;

    public long MaxQuarantineBytesPerUser { get; set; } = 1L * 1024 * 1024 * 1024;

    /// <summary>Staging refuses new work when less than this share of the disk is free.</summary>
    public int MinFreeDiskPercent { get; set; } = 5;

    /// <summary>When intake and library step jobs are both due, at least this share of claims goes to library jobs.</summary>
    public double LibraryClaimShare { get; set; } = 0.25;

    /// <summary>How long raw links to a file an intake workflow is still processing wait before answering 503.</summary>
    public TimeSpan PendingServeWait { get; set; } = TimeSpan.FromSeconds(20);
}

public sealed class OutboundOptions
{
    /// <summary>Lets every connection and step reach private, loopback and link-local addresses.</summary>
    public bool AllowPrivateNetworks { get; set; }

    /// <summary>Host names that may resolve to private addresses, such as a service on the same machine.</summary>
    public List<string> AllowedHosts { get; set; } = [];
}

/// <summary>Single sign-on with one OpenID Connect provider. Off until <see cref="Authority"/> is set.</summary>
public sealed class OidcOptions
{
    /// <summary>The provider's issuer URL; its discovery document is read from /.well-known/openid-configuration.</summary>
    public string Authority { get; set; } = "";
    public string ClientId { get; set; } = "";
    /// <summary>Empty for a public client; PKCE is always used.</summary>
    public string ClientSecret { get; set; } = "";
    public string ClientSecretFile { get; set; } = "";

    /// <summary>Shown on the sign-in button: "Sign in with {DisplayName}".</summary>
    public string DisplayName { get; set; } = "SSO";

    /// <summary>Space- or comma-separated. Add your provider's groups scope when using <see cref="AllowedGroups"/>.</summary>
    public string Scopes { get; set; } = "openid profile email";

    /// <summary>Creates a Member account the first time someone signs in whose identity isn't linked yet.</summary>
    public bool AutoCreateUsers { get; set; }

    /// <summary>Space- or comma-separated. When set, only members of one of these groups may sign in with single sign-on.</summary>
    public string AllowedGroups { get; set; } = "";

    public string GroupsClaim { get; set; } = "groups";

    /// <summary>Hides the password form and refuses password sign-in. Remove the setting and restart to get it back.</summary>
    public bool DisablePasswordLogin { get; set; }

    public bool Enabled => Authority.Length > 0;

    public IReadOnlyList<string> ScopeList => Split(Scopes);

    public IReadOnlyList<string> AllowedGroupList => Split(AllowedGroups);

    public string ResolveClientSecret() =>
        ClientSecretFile.Length > 0 ? File.ReadAllText(ClientSecretFile).Trim() : ClientSecret;

    private static string[] Split(string value) =>
        value.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

/// <summary>
/// Sign-in by a reverse proxy that authenticates people itself (Authelia, Authentik, oauth2-proxy, Cloudflare Access,
/// Tailscale) and passes the user name in a header. Only requests whose connection comes from <see cref="TrustedProxies"/> count.
/// </summary>
public sealed class TrustedHeaderOptions
{
    public bool Enabled { get; set; }

    /// <summary>Space- or comma-separated IP addresses or CIDR ranges of the proxy. Required when enabled.</summary>
    public string TrustedProxies { get; set; } = "";

    /// <summary>The header holding the user name, matched to Avenvail user names without regard to case.</summary>
    public string UserHeader { get; set; } = "Remote-User";

    /// <summary>The header listing the user's groups, separated by commas or |.</summary>
    public string GroupsHeader { get; set; } = "Remote-Groups";

    /// <summary>Creates a Member account the first time someone signs in whose user name has no account yet.</summary>
    public bool AutoCreateUsers { get; set; }

    /// <summary>Space- or comma-separated. When set, only members of one of these groups are signed in.</summary>
    public string AllowedGroups { get; set; } = "";

    /// <summary>Space- or comma-separated. When set, the groups decide the role at every sign-in: members of these are Admins, everyone else a Member.</summary>
    public string AdminGroups { get; set; } = "";

    /// <summary>Where Sign out goes, usually the proxy's own logout page, since the proxy would sign the person in again.</summary>
    public string LogoutUrl { get; set; } = "";

    /// <summary>Hides the password form and refuses password sign-in.</summary>
    public bool DisablePasswordLogin { get; set; }

    public IReadOnlyList<string> TrustedProxyList => Split(TrustedProxies);

    public IReadOnlyList<string> AllowedGroupList => Split(AllowedGroups);

    public IReadOnlyList<string> AdminGroupList => Split(AdminGroups);

    public IReadOnlyList<System.Net.IPNetwork> TrustedNetworks() =>
        [.. TrustedProxyList.Select(ParseNetwork).OfType<System.Net.IPNetwork>()];

    public IEnumerable<string> InvalidProxyEntries() => TrustedProxyList.Where(e => ParseNetwork(e) is null);

    public bool TrustsEveryone() => TrustedNetworks().Any(n => n.PrefixLength == 0);

    public bool IsTrusted(System.Net.IPAddress? address)
    {
        if (address is null)
        {
            return false;
        }
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }
        return TrustedNetworks().Any(n => n.Contains(address));
    }

    public static bool IsHeaderName(string name) =>
        name.Length > 0 && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static System.Net.IPNetwork? ParseNetwork(string entry)
    {
        if (System.Net.IPAddress.TryParse(entry, out var address) && !entry.Contains('/'))
        {
            if (address.IsIPv4MappedToIPv6)
            {
                address = address.MapToIPv4();
            }
            return new System.Net.IPNetwork(address, address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 32 : 128);
        }
        return System.Net.IPNetwork.TryParse(entry, out var network) ? network : null;
    }

    private static string[] Split(string value) =>
        value.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

public sealed class StorageOptions
{
    public string Provider { get; set; } = "local";
    public S3Options S3 { get; set; } = new();
}

public sealed class S3Options
{
    public string ServiceUrl { get; set; } = "";
    public string Region { get; set; } = "us-east-1";
    public string Bucket { get; set; } = "";
    public string Prefix { get; set; } = "";
    public bool ForcePathStyle { get; set; } = true;
    public bool AllowInsecureHttp { get; set; }
    public string AccessKey { get; set; } = "";
    public string SecretKey { get; set; } = "";

    /// <summary>Paths to files holding the credentials (e.g. Docker secrets), instead of the values.</summary>
    public string AccessKeyFile { get; set; } = "";
    public string SecretKeyFile { get; set; } = "";

    /// <summary>
    /// Sends <c>If-None-Match: *</c> so the service itself refuses to overwrite an object. Turn off
    /// only for services that reject conditional writes; an existence check still runs first.
    /// </summary>
    public bool ConditionalWrites { get; set; } = true;

    public (string AccessKey, string SecretKey) ResolveCredentials() =>
        (Read(AccessKey, AccessKeyFile), Read(SecretKey, SecretKeyFile));

    private static string Read(string value, string file) =>
        file.Length > 0 ? File.ReadAllText(file).Trim() : value;
}
