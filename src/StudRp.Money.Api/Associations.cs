using System.Collections.Concurrent;
using System.Net;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace StudRp.Money.Api;

/// <summary>Settings bound from the [Money] sections of money.conf + Docker secrets.</summary>
public sealed class MoneyOptions
{
    /// <summary>"Fake" (simulation, no SumUp call) or "SumUp".</summary>
    public string Provider { get; set; } = "Fake";
    /// <summary>Secret shared with the gateway (X-Gateway-Secret): proves that a request comes from it.</summary>
    public string GatewaySecret { get; set; } = "";
    /// <summary>Secret: HMAC key of the events pushed by the gateway (X-StudRP-Signature).</summary>
    public string WebhookSecret { get; set; } = "";
    /// <summary>Secret of the Keycloak client money-service, for MONEY's own calls to the gateway.</summary>
    public string KeycloakClientSecret { get; set; } = "";
    /// <summary>Secret: SumUp API key, used when the association has none of its own.</summary>
    public string SumUpApiKey { get; set; } = "";
    public string SumUpBaseUrl { get; set; } = "https://api.sumup.com";
    /// <summary>Public URL of MONEY (via the gateway), to give SumUp the notification URL. Empty = no notification.</summary>
    public string PublicBaseUrl { get; set; } = "";
    /// <summary>Gateway: Keycloak, ADMIN and the event bus. Empty = associations of money.conf, events only logged.</summary>
    public string GatewayUrl { get; set; } = "";
    public Dictionary<string, AssociationSettings> Associations { get; set; } = new();

    public IEnumerable<string> Validate()
    {
        if (GatewaySecret.Length < 16) yield return "Money:GatewaySecret must be 16+ characters (Docker secret Money__GatewaySecret).";
        if (WebhookSecret.Length < 16) yield return "Money:WebhookSecret must be 16+ characters (Docker secret Money__WebhookSecret).";
        if (Provider is not ("Fake" or "SumUp")) yield return "Money:Provider must be Fake or SumUp.";
        if (GatewayUrl != "" && !Validation.IsHttpUrl(GatewayUrl)) yield return "Money:GatewayUrl must be an absolute http(s) URL.";
        if (GatewayUrl != "" && KeycloakClientSecret == "")
            yield return "Money:KeycloakClientSecret (Keycloak client money-service) is required with Money:GatewayUrl.";
        if (Provider == "SumUp" && GatewayUrl == "" && SumUpApiKey == ""
            && (Associations.Count == 0 || Associations.Values.Any(a => a.SumUpApiKey == "")))
            yield return "Money:SumUpApiKey (or one per association) is required with the SumUp provider when ADMIN is not connected.";
        foreach (var (slug, a) in Associations)
        {
            if (!Validation.IsSlug(slug)) yield return $"Money:Associations:{slug}: invalid slug.";
            if (a.CommissionRate is < 0 or > 1) yield return $"Money:Associations:{slug}:CommissionRate must be between 0 and 1.";
        }
    }
}

/// <summary>What MONEY needs to know about an association: ADMIN's bank-settings response, or a money.conf section.</summary>
public sealed record AssociationSettings
{
    public decimal? CommissionRate { get; init; }
    public string Status { get; init; } = "ACTIVE";
    [JsonPropertyName("sumupMerchantCode")] public string MerchantCode { get; init; } = "";
    /// <summary>Secret: the association's own SumUp API key.</summary>
    [JsonPropertyName("sumupApiKey")] public string SumUpApiKey { get; init; } = "";
}

/// <summary>With a gateway: rate and SumUp account from ADMIN, status from association.* events. Without: money.conf + events.</summary>
public sealed class AssociationDirectory(IOptions<MoneyOptions> options, IHttpClientFactory http, ServiceToken token, IMemoryCache cache)
{
    // shortcut: in memory, so a suspension is forgotten on restart (bank-settings has no status); persist it with the payments.
    private readonly ConcurrentDictionary<string, AssociationSettings> _fromEvents = new();

    /// <summary>Null = unknown association. Throws HttpRequestException when ADMIN or Keycloak is down: never guess a rate or an account.</summary>
    public async Task<AssociationSettings?> GetAsync(string slug, CancellationToken ct)
    {
        var known = _fromEvents.GetValueOrDefault(slug);
        if (options.Value.GatewayUrl == "") return known ?? options.Value.Associations.GetValueOrDefault(slug);
        var bank = await BankSettingsAsync(slug, ct);
        return known is null ? bank : bank is null ? null : bank with { Status = known.Status };
    }

    /// <summary>association.created / association.updated from ADMIN.</summary>
    public void Apply(string slug, string? status, decimal? commissionRate)
    {
        var current = _fromEvents.GetValueOrDefault(slug) ?? options.Value.Associations.GetValueOrDefault(slug) ?? new AssociationSettings();
        _fromEvents[slug] = current with
        {
            Status = status ?? current.Status,
            CommissionRate = commissionRate ?? current.CommissionRate,
        };
        cache.Remove(slug); // read the new rate from ADMIN at the next payment
    }

    // Short-lived: ADMIN sends no event when an association changes its SumUp account.
    private Task<AssociationSettings?> BankSettingsAsync(string slug, CancellationToken ct) => cache.GetOrCreateAsync(slug, async entry =>
    {
        entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5);
        using var req = new HttpRequestMessage(HttpMethod.Get, $"/api/admin/v1/internal/associations/{slug}/bank-settings");
        req.Headers.Authorization = await token.GetAsync(ct);
        using var res = await http.CreateClient("Gateway").SendAsync(req, ct);
        if (res.StatusCode == HttpStatusCode.NotFound) return null;
        res.EnsureSuccessStatusCode();
        return await res.Content.ReadFromJsonAsync<AssociationSettings>(ct);
    });
}
