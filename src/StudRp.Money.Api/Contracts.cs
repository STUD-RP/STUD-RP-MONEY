using System.Text.Json;
using System.Text.Json.Serialization;

namespace StudRp.Money.Api;

// Types of contracts/money.openapi.yaml + contracts/common/*.yaml. Enum members keep the contract's spelling.

[JsonConverter(typeof(JsonStringEnumConverter<PaymentPurpose>))]
public enum PaymentPurpose { SALE, MEMBERSHIP, TOP_UP }

[JsonConverter(typeof(JsonStringEnumConverter<PaymentMethod>))]
public enum PaymentMethod { ACCOUNT, CASH, CARD_TERMINAL, ONLINE }

[JsonConverter(typeof(JsonStringEnumConverter<PaymentStatus>))]
public enum PaymentStatus { PENDING, SUCCEEDED, FAILED, REFUNDED }

[JsonConverter(typeof(JsonStringEnumConverter<ReferenceKind>))]
public enum ReferenceKind { SALE, MEMBERSHIP, TOP_UP }

public sealed record PaymentReference(ReferenceKind Kind, Guid Id);

public sealed record Split(decimal CommissionRate, long AssociationAmountCents, long PlatformAmountCents)
{
    /// <summary>platform = floor(amount × rate), the association gets the rest (rounding in its favour).</summary>
    public static Split Of(long amountCents, decimal commissionRate)
    {
        var platform = (long)Math.Floor(amountCents * commissionRate);
        return new(commissionRate, amountCents - platform, platform);
    }
}

/// <summary>Request body. Everything nullable so a missing field gives a 422 with its name, not a default value.</summary>
public sealed record PaymentCreate(PaymentPurpose? Purpose, PaymentMethod? Method, long? AmountCents, Guid? StudentId,
    PaymentReference? Reference, string? Description, string? ReturnUrl);

public sealed record RefundCreate(string? Reason);

public sealed record Payment(
    Guid PaymentId, PaymentPurpose Purpose, PaymentMethod Method, PaymentStatus Status, long AmountCents, Split Split,
    Guid? StudentId, PaymentReference Reference, string? CheckoutUrl, string? ProviderTransactionId, string? FailureReason,
    DateTime CreatedAt, DateTime? CompletedAt, DateTime? RefundedAt)
{
    // Internal state, not part of the contract.
    [JsonIgnore] public string Association { get; init; } = "";
    [JsonIgnore] public string? Description { get; init; }
    /// <summary>SumUp checkout id.</summary>
    [JsonIgnore] public string? ProviderReference { get; init; }
}

public sealed record Pagination(int Page, int PageSize, int TotalItems, int TotalPages);
public sealed record PaymentPage(IReadOnlyList<Payment> Data, Pagination Pagination);
public sealed record Health(string Status, string Service, string Version);
public sealed record WebhookAck(bool Received, bool? Duplicate = null);

public sealed record FieldError(string Field, string Message);
public sealed record Problem(string Type, string Title, int Status, string? Detail, string? Instance, string? RequestId,
    IReadOnlyList<FieldError>? Errors = null);

public sealed record EventEnvelope(Guid Id, string Type, int Version, string Source, string Association,
    DateTime OccurredAt, Guid? CorrelationId, JsonElement Data);

public sealed record PaymentData(Guid PaymentId, PaymentPurpose Purpose, PaymentMethod Method, PaymentStatus Status,
    long AmountCents, Split Split, Guid? StudentId, PaymentReference Reference, string? FailureReason);
