using System.Text.RegularExpressions;

namespace StudRp.Money.Api;

/// <summary>
/// Whitelist validation of what enters the API (regex): only expected characters get through, so nothing can be
/// injected into SumUp calls, logs, events or the other services. Anchored patterns, no nested quantifiers, timeout.
/// </summary>
public static partial class Validation
{
    public const long MaxAmountCents = 100_000_000; // 1 000 000 €, sanity cap

    [GeneratedRegex(@"^[a-z0-9]+(-[a-z0-9]+)*$", RegexOptions.None, 100)] private static partial Regex Slug();
    [GeneratedRegex(@"^[\p{L}\p{N} .,:'’!?()\-_/#&€+@]*$", RegexOptions.None, 100)] private static partial Regex Text();

    public static bool IsSlug(string? s) => s is { Length: > 0 and <= 40 } && Slug().IsMatch(s);

    /// <summary>Free text (payment label, refund reason): letters, digits, common punctuation; no &lt; &gt; " ; \ { } $ etc.</summary>
    public static bool IsSafeText(string s, int maxLength) => s.Length <= maxLength && Text().IsMatch(s);

    public static List<FieldError> Check(PaymentCreate r)
    {
        var errors = new List<FieldError>();
        void Add(string field, string message) => errors.Add(new(field, message));

        if (r.Purpose is null) Add("purpose", "obligatoire (SALE, MEMBERSHIP, TOP_UP)");
        if (r.Method is null) Add("method", "obligatoire (ONLINE)");
        else if (r.Method != PaymentMethod.ONLINE) Add("method", "seul ONLINE est géré (le TPE n'est pas géré par MONEY)");
        if (r.AmountCents is null) Add("amountCents", "obligatoire");
        else if (r.AmountCents is < 1 or > MaxAmountCents) Add("amountCents", $"doit être entre 1 et {MaxAmountCents}");
        if (r.Reference is null) Add("reference", "obligatoire");
        else if (r.Reference.Id == Guid.Empty) Add("reference.id", "UUID obligatoire");
        if (r.StudentId == Guid.Empty) Add("studentId", "UUID invalide");
        if (r.Description is not null && !IsSafeText(r.Description, 120))
            Add("description", "120 caractères max : lettres, chiffres, espaces et . , : ' ! ? ( ) - _ / # & € + @");
        if (r.ReturnUrl is null) Add("returnUrl", "obligatoire");
        else if (!IsHttpUrl(r.ReturnUrl)) Add("returnUrl", "URL absolue http(s) attendue");
        return errors;
    }

    public static bool IsHttpUrl(string url) =>
        url.Length <= 2048 && Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "https" or "http";
}
