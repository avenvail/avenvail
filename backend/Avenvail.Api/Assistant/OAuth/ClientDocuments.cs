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

        var descriptor = OAuthClients.Descriptor(clientId!, OAuthClients.DisplayName(metadata, url.Host), metadata.RedirectUris!, OAuthClients.DocumentSource);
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

/// <summary>Apps that registered or were fetched but never approved are removed after an hour.</summary>
public static class OAuthClientCleanup
{
    public static readonly TimeSpan UnusedLifetime = TimeSpan.FromHours(1);

    public static async Task PruneAsync(AvenvailDbContext db, CancellationToken ct)
    {
        var candidates = await db.Set<OpenIddictEntityFrameworkCoreApplication<Guid>>()
            .Where(a => !a.Authorizations.Any() && a.Properties != null && a.Properties.Contains(OAuthClients.RegisteredProperty))
            .OrderBy(a => a.Id)
            .Select(a => new { a.Id, a.Properties })
            .Take(500)
            .ToListAsync(ct);
        var cutoff = DateTime.UtcNow - UnusedLifetime;
        var stale = candidates.Where(a => RegisteredAt(a.Properties) is { } at && at < cutoff).Select(a => a.Id).ToList();
        if (stale.Count > 0)
        {
            await db.Set<OpenIddictEntityFrameworkCoreApplication<Guid>>().Where(a => stale.Contains(a.Id)).ExecuteDeleteAsync(ct);
        }
    }

    /// <summary>Apps waiting for approval that registered in the last hour.</summary>
    public static async Task<int> PendingAsync(AvenvailDbContext db, CancellationToken ct)
    {
        var candidates = await db.Set<OpenIddictEntityFrameworkCoreApplication<Guid>>()
            .Where(a => !a.Authorizations.Any() && a.Properties != null && a.Properties.Contains(OAuthClients.RegisteredProperty))
            .OrderBy(a => a.Id)
            .Select(a => a.Properties)
            .Take(1000)
            .ToListAsync(ct);
        var cutoff = DateTime.UtcNow - UnusedLifetime;
        return candidates.Count(p => RegisteredAt(p) is { } at && at >= cutoff);
    }

    private static DateTime? RegisteredAt(string? properties)
    {
        try
        {
            using var json = JsonDocument.Parse(properties ?? "{}");
            return json.RootElement.TryGetProperty(OAuthClients.RegisteredProperty, out var value)
                && DateTime.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at) ? at : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
