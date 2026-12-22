using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace StudRp.Money.Api;

public interface IEventPublisher
{
    Task PublishAsync(EventEnvelope e, CancellationToken ct);
}

/// <summary>Publishes MONEY's events (payment.*) with POST /api/events: the gateway pushes them to the subscribers.</summary>
public sealed class HttpEventPublisher(IHttpClientFactory http, IOptions<MoneyOptions> options, ServiceToken token, ILogger<HttpEventPublisher> log) : IEventPublisher
{
    // shortcut: no outbox/retry, an event is lost if the gateway is down; add a persisted outbox before production.
    public async Task PublishAsync(EventEnvelope e, CancellationToken ct)
    {
        if (options.Value.GatewayUrl == "")
        {
            log.LogInformation("Event {Type} {Id} not published (Money:GatewayUrl empty)", e.Type, e.Id);
            return;
        }
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "/api/events") { Content = JsonContent.Create(e, options: Http.Json) };
            req.Headers.Authorization = await token.GetAsync(ct);
            if (e.CorrelationId is { } c) req.Headers.Add("X-Request-Id", c.ToString());
            using var res = await http.CreateClient("Gateway").SendAsync(req, ct);
            if (!res.IsSuccessStatusCode) log.LogError("Event {Type} {Id} rejected by the gateway: {Status}", e.Type, e.Id, (int)res.StatusCode);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            log.LogError(ex, "Event {Type} {Id} could not be published", e.Type, e.Id);
        }
    }
}

/// <summary>POST /v1/webhooks/events: events pushed by the gateway (association.*).</summary>
public sealed class IncomingEvents(IOptions<MoneyOptions> options, AssociationDirectory associations)
{
    // shortcut: in-memory, unbounded set of processed ids; persist it with the payments.
    private readonly ConcurrentDictionary<Guid, byte> _seen = new();

    /// <summary>X-StudRP-Signature = "sha256=" + hex(HMAC-SHA256(raw body, webhook secret)), compared in constant time.</summary>
    public bool IsSignatureValid(byte[] body, string? header)
    {
        if (header is null || !header.StartsWith("sha256=") || header.Length != 7 + 64) return false;
        var expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(options.Value.WebhookSecret), body);
        try { return CryptographicOperations.FixedTimeEquals(expected, Convert.FromHexString(header[7..])); }
        catch (FormatException) { return false; }
    }

    /// <summary>Returns false when this event id was already processed.</summary>
    public bool Handle(EventEnvelope e)
    {
        if (!_seen.TryAdd(e.Id, 0)) return false;
        if (e.Type is "association.created" or "association.updated"
            && e.Data.ValueKind == JsonValueKind.Object
            && e.Data.TryGetProperty("slug", out var slug) && Validation.IsSlug(slug.GetString()))
        {
            var status = e.Data.TryGetProperty("status", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
            decimal? rate = e.Data.TryGetProperty("commissionRate", out var r) && r.ValueKind == JsonValueKind.Number ? r.GetDecimal() : null;
            associations.Apply(slug.GetString()!,
                status is "ACTIVE" or "SUSPENDED" ? status : null,
                rate is >= 0m and <= 1m ? rate : null);
        }
        return true; // other types: MONEY is not interested, acknowledged anyway
    }
}
