using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;
using OpenIddict.EntityFrameworkCore.Models;
using OpenIddict.Server;
using Avenvail.Api.Connections;
using Avenvail.Api.Data;
using Avenvail.Plugins.Connections;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static OpenIddict.Server.OpenIddictServerEvents;

namespace Avenvail.Api.Assistant.OAuth;

/// <summary>
/// Reads an app's client ID metadata document: its client ID is an https URL, and the JSON there names the app and
/// where it may be sent back to. Only public addresses, no redirects, 5 seconds and 5 KB.
/// </summary>
public sealed class ClientDocuments(OutboundHttp outbound)
{
    public const int MaxBytes = 5 * 1024;
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    /// <summary>For tests, which serve documents from this computer over http.</summary>
    internal HttpMessageHandler? Handler { get; set; }

    public async Task<(OAuthClientMetadata? Metadata, string? Problem)> FetchAsync(Uri url, CancellationToken ct)
    {
        using var client = Handler is { } handler
            ? new HttpClient(handler, disposeHandler: false) { MaxResponseContentBufferSize = MaxBytes }
            : outbound.Create(new OutboundPolicy(false, Timeout, OutboundOrigins.Of([url]), MaxResponseBytes: MaxBytes, PublicOnly: true));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Accept.ParseAdd("application/json");
            using var response = await client.SendAsync(request, timeout.Token);
            if (response.RequestMessage?.RequestUri is { } final && final != url)
            {
                return (null, "the address redirected.");
            }
            if (!response.IsSuccessStatusCode)
            {
                return (null, $"the address answered {(int)response.StatusCode}.");
            }
            var bytes = await response.Content.ReadAsByteArrayAsync(timeout.Token);
            if (bytes.Length > MaxBytes)
            {
                return (null, $"the document is larger than {MaxBytes / 1024} KB.");
            }
            return (JsonSerializer.Deserialize<OAuthClientMetadata>(bytes), null);
        }
        catch (JsonException)
        {
            return (null, "the document isn't valid JSON.");
        }
        catch (Exception e) when (e is HttpRequestException or OutboundBlockedException or OutboundSendException or OutboundLimitException or IOException or TimeoutException
            || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return (null, e is OutboundBlockedException or OutboundSendException { InnerException: OutboundBlockedException }
                ? "the address isn't public." : "the address couldn't be fetched.");
        }
    }
}

/// <summary>
/// Runs before OpenIddict looks the client up, on authorization requests only: fetches the document every time
/// someone connects, so a changed name or redirect address takes effect, and stores it as a public client.
/// </summary>
public sealed class ClientDocumentHandler(ClientDocuments documents, IOpenIddictApplicationManager applications, AvenvailDbContext db)
    : IOpenIddictServerHandler<ProcessAuthenticationContext>
{
    public static OpenIddictServerHandlerDescriptor Descriptor { get; } =
        OpenIddictServerHandlerDescriptor.CreateBuilder<ProcessAuthenticationContext>()
            .UseScopedHandler<ClientDocumentHandler>()
            .SetOrder(OpenIddictServerHandlers.ValidateClientId.Descriptor.Order - 500)
            .SetType(OpenIddictServerHandlerType.Custom)
            .Build();

    public async ValueTask HandleAsync(ProcessAuthenticationContext context)
    {
        var clientId = context.Request.ClientId;
        if (context.EndpointType != OpenIddictServerEndpointType.Authorization || !OAuthClients.IsDocumentUrl(clientId, out var url))
        {
            return;
        }
        var (metadata, problem) = await documents.FetchAsync(url, context.CancellationToken);
        if (metadata is not null)
        {
            problem = metadata.ClientId != clientId ? "its client_id doesn't match its address." : OAuthClients.Problem(metadata);
        }
        if (problem is not null || metadata is null)
        {
            context.Reject(Errors.InvalidClient, $"The app's client metadata document can't be used: {problem}");
            return;
        }

        var descriptor = OAuthClients.Descriptor(clientId!, OAuthClients.DisplayName(metadata, url.Host), metadata.RedirectUris!,
            OAuthClients.Grants(metadata), OAuthClients.DocumentSource);
        if (await applications.FindByClientIdAsync(clientId!, context.CancellationToken) is { } existing)
        {
            await applications.UpdateAsync(existing, descriptor, context.CancellationToken);
        }
        else
        {
            await OAuthClientCleanup.PruneAsync(db, context.CancellationToken);
            if (await OAuthClientCleanup.PendingAsync(db, context.CancellationToken) >= OAuthServer.MaxPendingClients)
            {
                context.Reject(Errors.TemporarilyUnavailable, "Too many apps are waiting for approval. Try again later.");
                return;
            }
            await applications.CreateAsync(descriptor, context.CancellationToken);
        }
    }
}

/// <summary>
/// Apps that were never approved. A fetched document is removed after an hour, since it's fetched again on the next
/// sign-in. A registration is kept for 30 days, because apps like ChatGPT register once and reuse the client ID.
/// </summary>
public static class OAuthClientCleanup
{
    public static readonly TimeSpan DocumentLifetime = TimeSpan.FromHours(1);
    public static readonly TimeSpan RegistrationLifetime = TimeSpan.FromDays(30);
    public static readonly TimeSpan PendingWindow = TimeSpan.FromHours(1);

    private const string Unapproved = """
        FROM "OpenIddictApplications" AS a
        WHERE NOT EXISTS (SELECT 1 FROM "OpenIddictAuthorizations" AS z WHERE z."ApplicationId" = a."Id")
          AND json_valid(a."Properties")
        """;
    private const string Source = $"json_extract(a.\"Properties\", '$.{OAuthClients.SourceProperty}')";
    private const string Registered = $"json_extract(a.\"Properties\", '$.{OAuthClients.RegisteredProperty}')";

    /// <summary>Registration times are stored in round-trip format, so they compare as text.</summary>
    private static string Stamp(DateTime at) => at.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    public static Task PruneAsync(AvenvailDbContext db, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        return db.Database.ExecuteSqlRawAsync($$"""
            DELETE FROM "OpenIddictApplications" WHERE "Id" IN (SELECT a."Id" {{Unapproved}}
              AND {{Registered}} IS NOT NULL
              AND {{Registered}} < CASE WHEN {{Source}} = {0} THEN {1} ELSE {2} END)
            """, [OAuthClients.DocumentSource, Stamp(now - DocumentLifetime), Stamp(now - RegistrationLifetime)], ct);
    }

    /// <summary>Apps waiting for approval that registered or were fetched in the last hour.</summary>
    public static Task<int> PendingAsync(AvenvailDbContext db, CancellationToken ct) =>
        db.Database.SqlQueryRaw<int>($$"""SELECT COUNT(*) AS "Value" {{Unapproved}} AND {{Registered}} >= {0}""",
            Stamp(DateTime.UtcNow - PendingWindow)).SingleAsync(ct);
}
