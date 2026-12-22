using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Scalar.AspNetCore;
using StudRp.Money.Api;

// Implements contracts/money.openapi.yaml. Scalar shows that contract (bundled by scripts/bundle_contract.py).
var builder = WebApplication.CreateBuilder(args);

// Non-sensitive settings: money.conf (INI). Sensitive ones: Docker secrets, one file per key
// (/run/secrets/Money__GatewaySecret -> Money:GatewaySecret). Env vars and command-line args are re-added last so they win.
builder.Configuration
    .AddIniFile(builder.Configuration["MoneyConf"] ?? "config/money.conf", optional: false, reloadOnChange: false)
    .AddKeyPerFile("/run/secrets", optional: true)
    .AddEnvironmentVariables()
    .AddCommandLine(args);

// A secret file saved on Windows ends with \r\n, of which .NET only removes the \n on Linux: hence the Trim().
builder.Services.AddOptions<MoneyOptions>().Bind(builder.Configuration.GetSection("Money")).PostConfigure(o =>
    (o.GatewaySecret, o.WebhookSecret, o.KeycloakClientSecret, o.SumUpApiKey) =
    (o.GatewaySecret.Trim(), o.WebhookSecret.Trim(), o.KeycloakClientSecret.Trim(), o.SumUpApiKey.Trim()));
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull);
builder.Services.AddProblemDetails(o => o.CustomizeProblemDetails = ctx =>
{
    var (slug, title) = Http.Describe(ctx.ProblemDetails.Status ?? 500);
    ctx.ProblemDetails.Type = Http.ErrorBase + slug;
    ctx.ProblemDetails.Title = title;
    ctx.ProblemDetails.Instance = ctx.HttpContext.Request.Path;
    ctx.ProblemDetails.Extensions.Remove("traceId");
    ctx.ProblemDetails.Extensions["requestId"] = Http.RequestId(ctx.HttpContext)?.ToString();
});
builder.Services.AddHttpClient("SumUp", c => c.Timeout = TimeSpan.FromSeconds(30));
builder.Services.AddHttpClient("Gateway", (sp, c) =>
{
    c.BaseAddress = new Uri(sp.GetRequiredService<IOptions<MoneyOptions>>().Value.GatewayUrl);
    c.Timeout = TimeSpan.FromSeconds(5);
});
builder.Services.AddMemoryCache();
builder.Services.AddSingleton<ServiceToken>();
builder.Services.AddSingleton<SumUpGateway>();
builder.Services.AddSingleton<IPaymentGateway>(sp =>
    sp.GetRequiredService<IOptions<MoneyOptions>>().Value.Provider == "SumUp" ? sp.GetRequiredService<SumUpGateway>() : new FakeGateway());
builder.Services.AddSingleton<AssociationDirectory>();
builder.Services.AddSingleton<IEventPublisher, HttpEventPublisher>();
builder.Services.AddSingleton<IncomingEvents>();
builder.Services.AddSingleton<PaymentService>();

var app = builder.Build();

// Fail fast: refuse to start without the gateway and webhook secrets, or with SumUp but no SumUp key.
var problems = app.Services.GetRequiredService<IOptions<MoneyOptions>>().Value.Validate().ToList();
if (problems.Count > 0) throw new InvalidOperationException("Invalid configuration:\n- " + string.Join("\n- ", problems));

app.Use(Http.RequestIdMiddleware);
app.UseExceptionHandler(new ExceptionHandlerOptions
{
    StatusCodeSelector = e => e switch
    {
        BadHttpRequestException bad => bad.StatusCode, // malformed request: only thrown in Development
        HttpRequestException or TaskCanceledException => 503, // ADMIN or Keycloak unreachable
        _ => 500,
    },
});
app.UseStatusCodePages();
app.UseStaticFiles(); // wwwroot/openapi/money.json = the bundled contract

app.MapScalarApiReference(o =>
{
    o.WithTitle("STUD'RP MONEY")
        .WithOpenApiRoutePattern("/openapi/money.json")
        .WithOperationTitleSource(OperationTitleSource.Path)
        .AddServer("/", "Ce serveur")
        .AddServer("https://api.studrp.example/api/money", "Via la gateway")
        .AddPreferredSecuritySchemes("serviceToken");
    if (app.Environment.IsDevelopment()) o.WithJavaScriptConfiguration("/scalar-dev.js"); // "Test Request" without a gateway
});
app.MapGet("/", () => Results.Redirect("/scalar/v1"));

// --- Santé ------------------------------------------------------------------------------------------------
app.MapGet("/health", async (IPaymentGateway sumUp, CancellationToken ct) =>
    new Health(await sumUp.IsReachableAsync(ct) ? "UP" : "DOWN", "money", "1.0.0"));

// --- Paiements --------------------------------------------------------------------------------------------
var payments = app.MapGroup("/v1/associations/{association}/payments");

payments.MapGet("", (string association, PaymentStatus? status, PaymentPurpose? purpose, DateTimeOffset? from, DateTimeOffset? to,
        int? page, int? pageSize, HttpContext http, PaymentService svc) =>
    page is < 1 || pageSize is < 1 or > 100
        ? Http.Problem(http, 400, "bad-request", "Requête invalide", "page >= 1 et pageSize entre 1 et 100.")
        : Results.Ok(svc.List(association, status, purpose, from?.UtcDateTime, to?.UtcDateTime, page ?? 1, pageSize ?? 20)))
    .AddEndpointFilter(Http.RequireRole("SERVICE", "BUREAU", "STUDRP_ADMIN"));

payments.MapPost("", async (string association, PaymentCreate req, [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        HttpContext http, PaymentService svc, CancellationToken ct) =>
    {
        if (!Guid.TryParse(idempotencyKey, out var key))
            return Http.Problem(http, 400, "bad-request", "Requête invalide", "En-tête Idempotency-Key (UUID) obligatoire.");
        if (Validation.Check(req) is { Count: > 0 } errors)
            return Http.Problem(http, 422, "validation", "Données invalides", "Un ou plusieurs champs sont invalides.", errors);
        var result = await svc.IdempotentAsync($"{association}:create:{key}", req,
            () => svc.CreateAsync(association, req, Http.RequestId(http), ct));
        return result.Payment is { } p
            ? Results.Created($"/v1/associations/{association}/payments/{p.PaymentId}", p)
            : Http.Problem(http, result);
    }).AddEndpointFilter(Http.RequireRole("SERVICE"));

payments.MapGet("/{paymentId:guid}", async (string association, Guid paymentId, HttpContext http, PaymentService svc, CancellationToken ct) =>
    await svc.GetAsync(association, paymentId, Http.RequestId(http), ct) is { } p
        ? Results.Ok(p)
        : Http.Problem(http, 404, "not-found", "Ressource introuvable", $"Aucun paiement {paymentId} dans l'association {association}."))
    .AddEndpointFilter(Http.RequireRole("SERVICE"));

payments.MapPost("/{paymentId:guid}/refunds", async (string association, Guid paymentId, RefundCreate req,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey, HttpContext http, PaymentService svc, CancellationToken ct) =>
    {
        if (!Guid.TryParse(idempotencyKey, out var key))
            return Http.Problem(http, 400, "bad-request", "Requête invalide", "En-tête Idempotency-Key (UUID) obligatoire.");
        if (string.IsNullOrWhiteSpace(req.Reason) || !Validation.IsSafeText(req.Reason, 255))
            return Http.Problem(http, 422, "validation", "Données invalides", "Un ou plusieurs champs sont invalides.",
                [new FieldError("reason", "obligatoire, 255 caractères max, sans caractères spéciaux")]);
        var result = await svc.IdempotentAsync($"{association}:refund:{paymentId}:{key}", req,
            () => svc.RefundAsync(association, paymentId, Http.RequestId(http), ct));
        return result.Payment is { } p ? Results.Json(p, Http.Json, statusCode: 201) : Http.Problem(http, result);
    }).AddEndpointFilter(Http.RequireRole("SERVICE", "STUDRP_ADMIN"));

// --- Fournisseur : notification SumUp (publique) -----------------------------------------------------------
app.MapPost("/v1/providers/sumup/notifications", async (JsonElement body, PaymentService svc, CancellationToken ct) =>
{
    // Only the checkout id is used, and only as a lookup key: the status is re-read from SumUp.
    if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String
        && id.GetString() is { Length: > 0 and <= 100 } checkoutId)
        await svc.OnProviderNotificationAsync(checkoutId, ct);
    return new WebhookAck(true);
});

// --- Webhooks : événements poussés par la gateway (signés HMAC) --------------------------------------------
app.MapPost("/v1/webhooks/events", async (HttpContext http, IncomingEvents incoming, CancellationToken ct) =>
{
    const int maxBytes = 256 * 1024;
    if (http.Request.ContentLength > maxBytes)
        return Http.Problem(http, 413, "payload-too-large", "Requête trop volumineuse", "256 Ko maximum.");
    using var buffer = new MemoryStream();
    await http.Request.Body.CopyToAsync(buffer, ct);
    if (buffer.Length > maxBytes)
        return Http.Problem(http, 413, "payload-too-large", "Requête trop volumineuse", "256 Ko maximum.");
    var raw = buffer.ToArray();

    if (!incoming.IsSignatureValid(raw, http.Request.Headers["X-StudRP-Signature"]))
        return Http.Problem(http, 401, "invalid-signature", "Signature invalide", "X-StudRP-Signature ne correspond pas au corps reçu.");
    EventEnvelope? e;
    try { e = JsonSerializer.Deserialize<EventEnvelope>(raw, Http.Json); }
    catch (JsonException) { e = null; }
    if (e is null || e.Id == Guid.Empty)
        return Http.Problem(http, 400, "bad-request", "Requête invalide", "Enveloppe d'événement illisible.");
    return Results.Ok(new WebhookAck(true, Duplicate: !incoming.Handle(e)));
});

app.Run();

public partial class Program;
