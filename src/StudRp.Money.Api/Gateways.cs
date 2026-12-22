using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;

namespace StudRp.Money.Api;

public sealed record StartResult(string ProviderReference, string? CheckoutUrl);
public sealed record StatusResult(PaymentStatus Status, string? TransactionId, string? FailureReason);
public sealed class GatewayException(string message) : Exception(message);

/// <summary>Payment provider: SumUp in production, Fake for tests and demos.</summary>
public interface IPaymentGateway
{
    Task<StartResult> StartAsync(Payment p, AssociationSettings a, string? returnUrl, CancellationToken ct);
    Task<StatusResult> GetStatusAsync(Payment p, AssociationSettings a, CancellationToken ct);
    Task RefundAsync(Payment p, AssociationSettings a, CancellationToken ct);
    Task<bool> IsReachableAsync(CancellationToken ct);
}

/// <summary>No SumUp call: payments start PENDING and succeed on the first status check.</summary>
public sealed class FakeGateway : IPaymentGateway
{
    public Task<StartResult> StartAsync(Payment p, AssociationSettings a, string? returnUrl, CancellationToken ct) =>
        Task.FromResult(new StartResult($"fake-{p.PaymentId:N}", $"https://checkout.sumup.example/pay/fake-{p.PaymentId:N}"));

    public Task<StatusResult> GetStatusAsync(Payment p, AssociationSettings a, CancellationToken ct) =>
        Task.FromResult(new StatusResult(PaymentStatus.SUCCEEDED, $"TX-FAKE-{p.PaymentId.ToString()[..8].ToUpperInvariant()}", null));

    public Task RefundAsync(Payment p, AssociationSettings a, CancellationToken ct) => Task.CompletedTask;
    public Task<bool> IsReachableAsync(CancellationToken ct) => Task.FromResult(true);
}

/// <summary>
/// SumUp REST API: hosted checkout, SumUp's page enters the card and runs 3-D Secure (no card data reaches MONEY).
/// One payment, to the association's merchant account.
/// </summary>
public sealed class SumUpGateway(IHttpClientFactory httpFactory, IOptions<MoneyOptions> options) : IPaymentGateway
{
    private static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    public async Task<StartResult> StartAsync(Payment p, AssociationSettings a, string? returnUrl, CancellationToken ct)
    {
        if (a.MerchantCode == "") throw new GatewayException("Merchant code SumUp de l'association manquant.");
        var checkout = (await SendAsync(HttpMethod.Post, "/v0.1/checkouts", a, new
        {
            checkout_reference = p.PaymentId.ToString(),
            amount = p.AmountCents / 100m,
            currency = "EUR",
            merchant_code = a.MerchantCode,
            description = p.Description,
            redirect_url = returnUrl,
            return_url = NotificationUrl(),
            hosted_checkout = new { enabled = true },
        }, ct))!.Value;
        return new(checkout.GetProperty("id").GetString()!, checkout.GetProperty("hosted_checkout_url").GetString());
    }

    public async Task<StatusResult> GetStatusAsync(Payment p, AssociationSettings a, CancellationToken ct)
    {
        if (await SendAsync(HttpMethod.Get, $"/v0.1/checkouts/{E(p.ProviderReference!)}", a, null, ct) is not { } checkout)
            return new(PaymentStatus.PENDING, null, null);
        var txId = checkout.TryGetProperty("transactions", out var txs) && txs.GetArrayLength() > 0
            ? txs[0].GetProperty("id").GetString() : null;
        return Str(checkout, "status") switch
        {
            "PAID" => new(PaymentStatus.SUCCEEDED, txId, null),
            "FAILED" => new(PaymentStatus.FAILED, txId, "Paiement refusé"),
            "EXPIRED" => new(PaymentStatus.FAILED, txId, "Paiement expiré"),
            _ => new(PaymentStatus.PENDING, null, null),
        };
    }

    public async Task RefundAsync(Payment p, AssociationSettings a, CancellationToken ct)
    {
        if (p.ProviderTransactionId is null) throw new GatewayException("Transaction SumUp inconnue, remboursement impossible.");
        await SendAsync(HttpMethod.Post, $"/v0.1/me/refund/{E(p.ProviderTransactionId)}", a, null, ct); // no body = full refund
    }

    public async Task<bool> IsReachableAsync(CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(3));
            using var res = await httpFactory.CreateClient("SumUp").GetAsync(options.Value.SumUpBaseUrl, cts.Token);
            return true; // any HTTP answer means SumUp is up
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { return false; }
    }

    // SumUp requires an HTTPS URL it can reach.
    private string? NotificationUrl() => options.Value.PublicBaseUrl is { } b && b.StartsWith("https://")
        ? b.TrimEnd('/') + "/v1/providers/sumup/notifications" : null;

    private async Task<JsonElement?> SendAsync(HttpMethod method, string path, AssociationSettings a, object? body, CancellationToken ct)
    {
        var o = options.Value;
        using var req = new HttpRequestMessage(method, new Uri(new Uri(o.SumUpBaseUrl), path));
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", a.SumUpApiKey != "" ? a.SumUpApiKey : o.SumUpApiKey);
        if (body is not null) req.Content = JsonContent.Create(body, options: Json);

        using var res = await httpFactory.CreateClient("SumUp").SendAsync(req, ct);
        if (method == HttpMethod.Get && res.StatusCode == HttpStatusCode.NotFound) return null;
        if (!res.IsSuccessStatusCode)
        {
            var detail = await res.Content.ReadAsStringAsync(ct);
            throw new GatewayException($"SumUp a répondu {(int)res.StatusCode} : {detail[..Math.Min(detail.Length, 300)]}");
        }
        return res.StatusCode == HttpStatusCode.NoContent ? null : await res.Content.ReadFromJsonAsync<JsonElement>(ct);
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string E(string s) => Uri.EscapeDataString(s);
}
