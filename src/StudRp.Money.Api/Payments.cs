using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace StudRp.Money.Api;

/// <summary>Outcome of an operation that can fail with a contract error (RFC 9457).</summary>
public sealed record Outcome(Payment? Payment, int Status = 200, string? ErrorSlug = null, string? ErrorTitle = null, string? Detail = null)
{
    public static Outcome Ok(Payment p) => new(p);
    public static Outcome Error(int status, string slug, string title, string detail) => new(null, status, slug, title, detail);
}

public sealed class PaymentService(IPaymentGateway gateway, AssociationDirectory associations, IEventPublisher events, ILogger<PaymentService> log)
{
    // shortcut: in-memory store (payments, idempotency keys, locks), lost on restart; move to a database before production.
    private readonly ConcurrentDictionary<Guid, Payment> _payments = new();
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _locks = new();
    private readonly ConcurrentDictionary<string, (string Hash, Lazy<Task<Outcome>> Result)> _idempotency = new();

    /// <summary>
    /// Same Idempotency-Key + same body = same result, nothing created twice (even when both calls arrive together).
    /// Same key + another body = 409.
    /// </summary>
    public async Task<Outcome> IdempotentAsync(string scope, object request, Func<Task<Outcome>> action)
    {
        var hash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(request, Http.Json)));
        var entry = _idempotency.GetOrAdd(scope, _ => (hash, new Lazy<Task<Outcome>>(action)));
        if (entry.Hash != hash)
            return Outcome.Error(409, "conflict", "Conflit", "Cette Idempotency-Key a déjà été utilisée avec un autre corps de requête.");
        try { return await entry.Result.Value; }
        catch { _idempotency.TryRemove(scope, out _); throw; } // unexpected crash: let the caller retry with the same key
    }

    public async Task<Outcome> CreateAsync(string association, PaymentCreate req, Guid? correlationId, CancellationToken ct)
    {
        var settings = await associations.GetAsync(association, ct);
        if (settings is null) return Outcome.Error(404, "not-found", "Ressource introuvable", $"Association {association} inconnue.");
        if (settings.Status != "ACTIVE")
            return Outcome.Error(422, "validation", "Données invalides", $"L'association {association} est suspendue.");
        if (settings.CommissionRate is not { } rate || rate is < 0 or > 1)
            return Outcome.Error(422, "validation", "Données invalides", $"Taux de commission de {association} inconnu ou invalide (ADMIN).");

        var p = new Payment(Guid.NewGuid(), req.Purpose!.Value, req.Method!.Value, PaymentStatus.PENDING, req.AmountCents!.Value,
            Split.Of(req.AmountCents.Value, rate), req.StudentId, req.Reference!, null, null, null, DateTime.UtcNow, null, null)
        { Association = association, Description = req.Description };
        try
        {
            var started = await gateway.StartAsync(p, settings, req.ReturnUrl, ct);
            p = p with { CheckoutUrl = started.CheckoutUrl, ProviderReference = started.ProviderReference };
        }
        catch (Exception e) when (e is HttpRequestException or GatewayException or TaskCanceledException)
        {
            log.LogWarning(e, "Payment {Id} could not be started at SumUp", p.PaymentId);
            p = p with { Status = PaymentStatus.FAILED, FailureReason = e.Message, CompletedAt = DateTime.UtcNow };
        }
        _payments[p.PaymentId] = p;
        if (p.Status == PaymentStatus.FAILED) await PublishAsync("payment.failed", p, correlationId);
        return Outcome.Ok(p);
    }

    /// <summary>The payment, after asking SumUp for news if it is still PENDING. Null if unknown in this association.</summary>
    public async Task<Payment?> GetAsync(string association, Guid id, Guid? correlationId, CancellationToken ct)
    {
        if (!_payments.TryGetValue(id, out var p) || p.Association != association) return null;
        return p.Status == PaymentStatus.PENDING ? await RefreshAsync(p, correlationId, ct) : p;
    }

    /// <summary>SumUp notification: never trust its body, only the checkout id, then re-read the status at SumUp.</summary>
    public async Task OnProviderNotificationAsync(string providerReference, CancellationToken ct)
    {
        // shortcut: linear scan of the in-memory store; becomes an indexed lookup with a database.
        var p = _payments.Values.FirstOrDefault(x => x.ProviderReference == providerReference);
        if (p is { Status: PaymentStatus.PENDING }) await RefreshAsync(p, null, ct);
    }

    public async Task<Outcome> RefundAsync(string association, Guid id, Guid? correlationId, CancellationToken ct)
    {
        if (!_payments.TryGetValue(id, out var p) || p.Association != association)
            return Outcome.Error(404, "not-found", "Ressource introuvable", $"Aucun paiement {id} dans l'association {association}.");
        var gate = _locks.GetOrAdd(id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            p = _payments[id];
            if (p.Status != PaymentStatus.SUCCEEDED)
                return Outcome.Error(409, "conflict", "Conflit", $"Seul un paiement SUCCEEDED peut être remboursé (statut actuel : {p.Status}).");
            var settings = await associations.GetAsync(association, ct) ?? new AssociationSettings();
            try { await gateway.RefundAsync(p, settings, ct); }
            catch (Exception e) when (e is HttpRequestException or GatewayException or TaskCanceledException)
            {
                log.LogWarning(e, "Refund of payment {Id} refused by SumUp", id);
                return Outcome.Error(502, "provider-error", "Erreur du fournisseur de paiement", e.Message);
            }
            p = _payments[id] = p with { Status = PaymentStatus.REFUNDED, RefundedAt = DateTime.UtcNow };
        }
        finally { gate.Release(); }
        await PublishAsync("payment.refunded", p, correlationId);
        return Outcome.Ok(p);
    }

    public PaymentPage List(string association, PaymentStatus? status, PaymentPurpose? purpose, DateTime? from, DateTime? to, int page, int pageSize)
    {
        var all = _payments.Values
            .Where(p => p.Association == association
                        && (status is null || p.Status == status) && (purpose is null || p.Purpose == purpose)
                        && (from is null || p.CreatedAt >= from) && (to is null || p.CreatedAt < to))
            .OrderByDescending(p => p.CreatedAt)
            .ToList();
        var data = all.Skip((page - 1) * pageSize).Take(pageSize).ToList();
        return new(data, new Pagination(page, pageSize, all.Count, (all.Count + pageSize - 1) / pageSize));
    }

    // One refresh at a time per payment, so a status change is published exactly once.
    private async Task<Payment> RefreshAsync(Payment p, Guid? correlationId, CancellationToken ct)
    {
        var gate = _locks.GetOrAdd(p.PaymentId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            p = _payments[p.PaymentId];
            if (p.Status != PaymentStatus.PENDING) return p;
            StatusResult s;
            try { s = await gateway.GetStatusAsync(p, await associations.GetAsync(p.Association, ct) ?? new AssociationSettings(), ct); }
            catch (Exception e) when (e is HttpRequestException or GatewayException or TaskCanceledException)
            {
                log.LogWarning(e, "Status of payment {Id} unavailable, still PENDING", p.PaymentId);
                return p;
            }
            if (s.Status == PaymentStatus.PENDING) return p;
            p = _payments[p.PaymentId] = p with
            {
                Status = s.Status, ProviderTransactionId = s.TransactionId, FailureReason = s.FailureReason, CompletedAt = DateTime.UtcNow,
            };
        }
        finally { gate.Release(); }
        await PublishAsync(p.Status == PaymentStatus.SUCCEEDED ? "payment.succeeded" : "payment.failed", p, correlationId);
        return p;
    }

    // Not tied to the request: a client hanging up must not cancel the event.
    private Task PublishAsync(string type, Payment p, Guid? correlationId) =>
        events.PublishAsync(new EventEnvelope(Guid.NewGuid(), type, 1, "money", p.Association, DateTime.UtcNow, correlationId,
            JsonSerializer.SerializeToElement(new PaymentData(p.PaymentId, p.Purpose, p.Method, p.Status, p.AmountCents, p.Split,
                p.StudentId, p.Reference, p.FailureReason), Http.Json)), CancellationToken.None);
}
