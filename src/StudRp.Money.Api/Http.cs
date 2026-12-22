using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;

namespace StudRp.Money.Api;

/// <summary>Contract conventions shared by every route: JSON, RFC 9457 errors, X-Request-Id, roles sent by the gateway.</summary>
public static class Http
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    public const string ErrorBase = "https://docs.studrp.example/errors/";

    public static Guid? RequestId(HttpContext c) => c.Items["RequestId"] as Guid?;

    public static IResult Problem(HttpContext c, int status, string slug, string title, string? detail, IReadOnlyList<FieldError>? errors = null) =>
        Results.Json(new Problem(ErrorBase + slug, title, status, detail, c.Request.Path, RequestId(c)?.ToString(), errors),
            Json, "application/problem+json", status);

    public static IResult Problem(HttpContext c, Outcome o) => Problem(c, o.Status, o.ErrorSlug!, o.ErrorTitle!, o.Detail);

    /// <summary>Generic type/title for errors produced by ASP.NET itself (bad JSON, unknown route…).</summary>
    public static (string Slug, string Title) Describe(int status) => status switch
    {
        400 => ("bad-request", "Requête invalide"),
        401 => ("unauthorized", "Authentification requise"),
        403 => ("forbidden", "Accès refusé"),
        404 => ("not-found", "Ressource introuvable"),
        405 => ("method-not-allowed", "Méthode non autorisée"),
        409 => ("conflict", "Conflit"),
        413 => ("payload-too-large", "Requête trop volumineuse"),
        415 => ("unsupported-media-type", "Format non supporté"),
        422 => ("validation", "Données invalides"),
        503 => ("service-unavailable", "Service momentanément indisponible"),
        _ => ("internal-error", "Erreur interne"),
    };

    /// <summary>Reuses the gateway's X-Request-Id (or creates one) and sends it back.</summary>
    public static Task RequestIdMiddleware(HttpContext c, RequestDelegate next)
    {
        var id = Guid.TryParse(c.Request.Headers["X-Request-Id"], out var given) ? given : Guid.NewGuid();
        c.Items["RequestId"] = id;
        c.Response.Headers["X-Request-Id"] = id.ToString();
        return next(c);
    }

    /// <summary>
    /// Endpoint filter of the payment routes: at least one of these roles in the association of the URL. The gateway has checked
    /// the Keycloak token; the identity headers it adds are trusted once X-Gateway-Secret proves that the request comes from it.
    /// </summary>
    public static Func<EndpointFilterInvocationContext, EndpointFilterDelegate, ValueTask<object?>> RequireRole(params string[] allowed) => async (ctx, next) =>
    {
        var c = ctx.HttpContext;
        var secret = c.RequestServices.GetRequiredService<IOptions<MoneyOptions>>().Value.GatewaySecret;
        if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(c.Request.Headers["X-Gateway-Secret"].ToString()), Encoding.UTF8.GetBytes(secret)))
            return Problem(c, 401, "unauthorized", "Authentification requise", "Passez par la gateway avec un jeton Keycloak (X-Gateway-Secret absent ou invalide).");
        var association = c.Request.RouteValues["association"] as string;
        if (!Validation.IsSlug(association))
            return Problem(c, 404, "not-found", "Ressource introuvable", "Slug d'association invalide.");
        // The roles are those held in X-Association: a path the gateway read differently must not carry them to another one.
        if (c.Request.Headers["X-Association"] != association
            || !c.Request.Headers["X-User-Roles"].ToString().Split(',', StringSplitOptions.TrimEntries).Intersect(allowed).Any())
            return Problem(c, 403, "forbidden", "Accès refusé", $"Rôle requis dans l'association {association} : {string.Join(" ou ", allowed)}.");
        return await next(ctx);
    };
}
