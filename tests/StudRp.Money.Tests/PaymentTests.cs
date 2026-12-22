using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using StudRp.Money.Api;

namespace StudRp.Money.Tests;

public class SplitTests
{
    [Theory]
    [InlineData(1100, 1051, 49)] // contract example: floor(49.5) = 49
    [InlineData(200, 191, 9)]
    [InlineData(1, 1, 0)]
    public void Platform_gets_the_floor_and_association_the_rest(long amount, long association, long platform)
    {
        var s = Split.Of(amount, 0.045m);
        Assert.Equal((association, platform), (s.AssociationAmountCents, s.PlatformAmountCents));
    }
}

public sealed class CapturedEvents : IEventPublisher
{
    public ConcurrentQueue<EventEnvelope> All { get; } = new();
    public Task PublishAsync(EventEnvelope e, CancellationToken ct) { All.Enqueue(e); return Task.CompletedTask; }
}

/// <summary>Plays the gateway: adds the headers it sends to MONEY once it has checked the Keycloak token.</summary>
public sealed class AsGateway(string roles, string secret = ApiTests.GatewaySecret, string? association = null) : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        req.Headers.Add("X-Gateway-Secret", secret);
        req.Headers.Add("X-User-Roles", roles);
        req.Headers.Add("X-Association", association ?? req.RequestUri!.Segments[3].TrimEnd('/')); // /v1/associations/{association}/...
        return base.SendAsync(req, ct);
    }
}

public class ApiTests : IClassFixture<WebApplicationFactory<Program>>
{
    internal const string GatewaySecret = "test-gateway-secret-0123456789";
    internal const string WebhookSecret = "test-webhook-secret-0123456789";
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly WebApplicationFactory<Program> _app;
    private readonly CapturedEvents _events = new();

    public ApiTests(WebApplicationFactory<Program> factory)
    {
        _app = factory.WithWebHostBuilder(b =>
        {
            b.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Money:GatewaySecret"] = GatewaySecret, ["Money:WebhookSecret"] = WebhookSecret, ["Money:Provider"] = "Fake",
            }));
            b.ConfigureServices(s => s.AddSingleton<IEventPublisher>(_events));
        });
    }

    /// <summary>Through the gateway with these roles; null = direct call, without the gateway.</summary>
    private HttpClient Client(string? roles = "SERVICE", string secret = GatewaySecret, string? association = null) =>
        roles is null ? _app.CreateClient() : _app.CreateDefaultClient(new AsGateway(roles, secret, association));

    internal static object Online(long amount = 1100, string? returnUrl = "https://cnamus.studrp.example/adhesion", string? description = "Cotisation CNAMUS 2026-2027") => new
    {
        purpose = "MEMBERSHIP", method = "ONLINE", amountCents = amount, studentId = Guid.NewGuid(),
        reference = new { kind = "MEMBERSHIP", id = Guid.NewGuid() }, description, returnUrl,
    };

    private static object Sale(long amount = 200, string method = "ONLINE") => new
    {
        purpose = "SALE", method, amountCents = amount, reference = new { kind = "SALE", id = Guid.NewGuid() },
        description = "Soirée d'intégration 2026, 2 jus d'orange", returnUrl = "https://cnamus.studrp.example/billetterie",
    };

    internal static async Task<HttpResponseMessage> Post(HttpClient c, string path, object body, Guid? key = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
        req.Headers.Add("Idempotency-Key", (key ?? Guid.NewGuid()).ToString());
        return await c.SendAsync(req);
    }

    internal static async Task<Payment> Read(HttpResponseMessage res) => (await res.Content.ReadFromJsonAsync<Payment>(Json))!;
    internal static async Task<JsonElement> Problem(HttpResponseMessage res)
    {
        Assert.Equal("application/problem+json", res.Content.Headers.ContentType?.MediaType);
        return await res.Content.ReadFromJsonAsync<JsonElement>();
    }

    [Fact]
    public async Task Online_payment_starts_pending_then_succeeds_and_publishes_the_event()
    {
        var c = Client();
        var res = await Post(c, "/v1/associations/cnamus/payments", Online());
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        var p = await Read(res);
        Assert.Equal(PaymentStatus.PENDING, p.Status);
        Assert.NotNull(p.CheckoutUrl);
        Assert.Equal(new Split(0.045m, 1051, 49), p.Split);
        Assert.Equal($"/v1/associations/cnamus/payments/{p.PaymentId}", res.Headers.Location!.ToString());

        var after = (await c.GetFromJsonAsync<Payment>(res.Headers.Location, Json))!;
        Assert.Equal(PaymentStatus.SUCCEEDED, after.Status);
        Assert.NotNull(after.ProviderTransactionId);
        Assert.NotNull(after.CompletedAt);

        var e = Assert.Single(_events.All, x => x.Data.GetProperty("paymentId").GetGuid() == p.PaymentId);
        Assert.Equal(("payment.succeeded", "money", "cnamus"), (e.Type, e.Source, e.Association));
        Assert.Equal("SUCCEEDED", e.Data.GetProperty("status").GetString());
    }

    [Fact]
    public async Task Terminal_payments_are_not_handled()
    {
        var res = await Post(Client(), "/v1/associations/cnamus/payments", Sale(method: "CARD_TERMINAL"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, res.StatusCode);
        var errors = (await Problem(res)).GetProperty("errors").EnumerateArray().Select(e => e.GetProperty("field").GetString());
        Assert.Contains("method", errors);
    }

    [Fact]
    public async Task Split_follows_the_contract_example()
    {
        var p = await Read(await Post(Client(), "/v1/associations/cnamus/payments", Sale()));
        Assert.Equal(new Split(0.045m, 191, 9), p.Split);
    }

    [Fact]
    public async Task Same_idempotency_key_returns_the_same_payment_and_another_body_conflicts()
    {
        var c = Client();
        var key = Guid.NewGuid();
        var body = Sale();
        var first = await Read(await Post(c, "/v1/associations/cnamus/payments", body, key));
        var again = await Read(await Post(c, "/v1/associations/cnamus/payments", body, key));
        Assert.Equal(first.PaymentId, again.PaymentId);

        var conflict = await Post(c, "/v1/associations/cnamus/payments", Sale(300), key);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Equal("https://docs.studrp.example/errors/conflict", (await Problem(conflict)).GetProperty("type").GetString());
    }

    [Fact]
    public async Task Missing_idempotency_key_is_a_bad_request()
    {
        var res = await Client().PostAsJsonAsync("/v1/associations/cnamus/payments", Sale());
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    [Theory]
    [InlineData(null, "Cotisation", "returnUrl")]                      // ONLINE needs a returnUrl
    [InlineData("javascript:alert(1)", "Cotisation", "returnUrl")]
    [InlineData("https://ok.example", "<script>alert(1)</script>", "description")]
    [InlineData("https://ok.example", "x'; DROP TABLE payments;--", "description")]
    public async Task Invalid_fields_give_422_with_the_field_name(string? returnUrl, string description, string field)
    {
        var res = await Post(Client(), "/v1/associations/cnamus/payments", Online(returnUrl: returnUrl, description: description));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, res.StatusCode);
        var errors = (await Problem(res)).GetProperty("errors").EnumerateArray().Select(e => e.GetProperty("field").GetString());
        Assert.Contains(field, errors);
    }

    [Fact]
    public async Task Amount_must_be_positive()
    {
        var res = await Post(Client(), "/v1/associations/cnamus/payments", Sale(0));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, res.StatusCode);
    }

    [Fact]
    public async Task Unknown_association_and_payments_of_another_association_are_not_found()
    {
        var c = Client();
        Assert.Equal(HttpStatusCode.NotFound, (await Post(c, "/v1/associations/inconnue/payments", Sale())).StatusCode);
        var p = await Read(await Post(c, "/v1/associations/cnamus/payments", Sale()));
        Assert.Equal(HttpStatusCode.NotFound, (await c.GetAsync($"/v1/associations/adecaweb/payments/{p.PaymentId}")).StatusCode);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("SERVICE")] // forged identity headers, without the gateway's secret
    public async Task A_call_that_does_not_come_from_the_gateway_is_a_401_problem(string? roles)
    {
        var res = await Post(Client(roles, secret: "wrong-secret-0123456789"), "/v1/associations/cnamus/payments", Sale());
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
        var problem = await Problem(res);
        Assert.Equal("https://docs.studrp.example/errors/unauthorized", problem.GetProperty("type").GetString());
        Assert.True(Guid.TryParse(problem.GetProperty("requestId").GetString(), out _));
    }

    [Theory]
    [InlineData("SERVICE", "list", 200)]
    [InlineData("STUDENT,BUREAU", "list", 200)] // a person can hold several roles
    [InlineData("STUDRP_ADMIN", "list", 200)]
    [InlineData("STUDENT", "list", 403)]
    [InlineData("", "list", 403)] // signed in, but not a member
    [InlineData("BUREAU", "create", 403)]
    [InlineData("STUDRP_ADMIN", "create", 403)]
    [InlineData("BUREAU", "read", 403)]
    [InlineData("STUDRP_ADMIN", "refund", 201)]
    [InlineData("BUREAU", "refund", 403)]
    public async Task Each_route_accepts_only_the_roles_of_the_contract(string roles, string route, int status)
    {
        var service = Client();
        var p = await Read(await Post(service, "/v1/associations/cnamus/payments", Online()));
        await service.GetAsync($"/v1/associations/cnamus/payments/{p.PaymentId}"); // Fake: PENDING -> SUCCEEDED

        var c = Client(roles);
        var res = route switch
        {
            "list" => await c.GetAsync("/v1/associations/cnamus/payments"),
            "read" => await c.GetAsync($"/v1/associations/cnamus/payments/{p.PaymentId}"),
            "create" => await Post(c, "/v1/associations/cnamus/payments", Online()),
            _ => await Post(c, $"/v1/associations/cnamus/payments/{p.PaymentId}/refunds", new { reason = "Cotisation payée en double" }),
        };
        Assert.Equal(status, (int)res.StatusCode);
    }

    [Fact]
    public async Task Roles_held_in_another_association_are_refused()
    {
        var res = await Client("BUREAU", association: "cnamus").GetAsync("/v1/associations/adecaweb/payments");
        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
        Assert.Equal("https://docs.studrp.example/errors/forbidden", (await Problem(res)).GetProperty("type").GetString());
    }

    [Theory]
    [InlineData("Money:GatewaySecret", "")] // would match a missing header
    [InlineData("Money:GatewaySecret", "trop-court")]
    [InlineData("Money:GatewayUrl", "pas-une-url")]
    [InlineData("Money:GatewayUrl", "http://gateway.test")] // without the Keycloak secret of money-service
    public void Refuses_to_start_with_an_unsafe_configuration(string key, string value)
    {
        using var app = _app.WithWebHostBuilder(b => b.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection([new(key, value)])));
        Assert.Throws<InvalidOperationException>(() => app.CreateClient());
    }

    [Fact]
    public void Secret_files_saved_on_windows_work_in_the_linux_container()
    {
        // .NET only removes the line ending of its own OS: on Linux, "secret\r\n" is read as "secret\r".
        string[] secrets = ["GatewaySecret", "WebhookSecret", "KeycloakClientSecret", "SumUpApiKey"];
        using var app = _app.WithWebHostBuilder(b => b.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(
            secrets.Select(k => new KeyValuePair<string, string?>($"Money:{k}", "0123456789-secret\r")))));
        var o = app.Services.GetRequiredService<IOptions<MoneyOptions>>().Value;
        Assert.All([o.GatewaySecret, o.WebhookSecret, o.KeycloakClientSecret, o.SumUpApiKey], s => Assert.Equal("0123456789-secret", s));
    }

    [Fact]
    public async Task Malformed_json_is_a_400_problem()
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/v1/associations/cnamus/payments")
        {
            Content = new StringContent("""{ "purpose": "INCONNU" """, Encoding.UTF8, "application/json"),
        };
        var res = await Client().SendAsync(req);
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        Assert.Equal("https://docs.studrp.example/errors/bad-request", (await Problem(res)).GetProperty("type").GetString());
    }

    [Fact]
    public async Task Request_id_from_the_gateway_is_reused()
    {
        var c = Client(null);
        var id = Guid.NewGuid();
        c.DefaultRequestHeaders.Add("X-Request-Id", id.ToString());
        var res = await c.GetAsync("/v1/associations/cnamus/payments");
        Assert.Equal(id.ToString(), res.Headers.GetValues("X-Request-Id").Single());
        Assert.Equal(id.ToString(), (await Problem(res)).GetProperty("requestId").GetString());
    }

    [Fact]
    public async Task Refund_only_after_success_and_publishes_payment_refunded()
    {
        var c = Client();
        var p = await Read(await Post(c, "/v1/associations/cnamus/payments", Sale()));
        var refunds = $"/v1/associations/cnamus/payments/{p.PaymentId}/refunds";
        Assert.Equal(HttpStatusCode.Conflict, (await Post(c, refunds, new { reason = "Vente annulée en caisse" })).StatusCode);

        await c.GetAsync($"/v1/associations/cnamus/payments/{p.PaymentId}"); // Fake: PENDING -> SUCCEEDED
        var res = await Post(c, refunds, new { reason = "Vente annulée en caisse" });
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        var refunded = await Read(res);
        Assert.Equal(PaymentStatus.REFUNDED, refunded.Status);
        Assert.NotNull(refunded.RefundedAt);
        Assert.Contains(_events.All, e => e.Type == "payment.refunded" && e.Data.GetProperty("paymentId").GetGuid() == p.PaymentId);
        Assert.Equal(HttpStatusCode.Conflict, (await Post(c, refunds, new { reason = "encore" })).StatusCode);
    }

    [Fact]
    public async Task List_filters_and_paginates()
    {
        var c = Client();
        var created = await Read(await Post(c, "/v1/associations/cnamus/payments", Online(amount: 4242)));
        var page = (await c.GetFromJsonAsync<PaymentPage>("/v1/associations/cnamus/payments?purpose=MEMBERSHIP&status=PENDING&pageSize=100", Json))!;
        Assert.Contains(page.Data, p => p.PaymentId == created.PaymentId);
        Assert.All(page.Data, p => Assert.Equal(PaymentPurpose.MEMBERSHIP, p.Purpose));
        Assert.Equal(100, page.Pagination.PageSize);

        Assert.Equal(HttpStatusCode.BadRequest, (await c.GetAsync("/v1/associations/cnamus/payments?pageSize=101")).StatusCode);
    }

    internal static HttpRequestMessage SignedEvent(object envelope, string secret = WebhookSecret)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(envelope, Json);
        var req = new HttpRequestMessage(HttpMethod.Post, "/v1/webhooks/events") { Content = new ByteArrayContent(body) };
        req.Content.Headers.ContentType = new("application/json");
        req.Headers.Add("X-StudRP-Signature", "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body)));
        return req;
    }

    internal static object AssociationUpdated(Guid id, string slug, string status, decimal rate) => new
    {
        id, type = "association.updated", version = 1, source = "admin", association = slug, occurredAt = DateTime.UtcNow,
        data = new { slug, displayName = slug.ToUpperInvariant(), status, commissionRate = rate },
    };

    [Fact]
    public async Task Signed_association_event_updates_the_commission_rate_and_duplicates_are_ignored()
    {
        var c = Client(null);
        var id = Guid.NewGuid();
        var ack = await (await c.SendAsync(SignedEvent(AssociationUpdated(id, "bde-test", "ACTIVE", 0.1m)))).Content.ReadFromJsonAsync<WebhookAck>(Json);
        Assert.Equal(new WebhookAck(true, false), ack);
        var again = await (await c.SendAsync(SignedEvent(AssociationUpdated(id, "bde-test", "ACTIVE", 0.1m)))).Content.ReadFromJsonAsync<WebhookAck>(Json);
        Assert.Equal(new WebhookAck(true, true), again);

        var p = await Read(await Post(Client(), "/v1/associations/bde-test/payments", Sale(1000)));
        Assert.Equal(new Split(0.1m, 900, 100), p.Split);
    }

    [Fact]
    public async Task Suspended_association_cannot_take_payments()
    {
        await Client(null).SendAsync(SignedEvent(AssociationUpdated(Guid.NewGuid(), "bde-suspendu", "SUSPENDED", 0.05m)));
        var res = await Post(Client(), "/v1/associations/bde-suspendu/payments", Sale());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, res.StatusCode);
    }

    [Fact]
    public async Task Event_with_a_bad_signature_is_rejected()
    {
        var res = await Client(null).SendAsync(SignedEvent(AssociationUpdated(Guid.NewGuid(), "cnamus", "SUSPENDED", 0.9m), "wrong-secret-0123456789"));
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
        Assert.Equal("https://docs.studrp.example/errors/invalid-signature", (await Problem(res)).GetProperty("type").GetString());
        // cnamus is untouched
        var p = await Read(await Post(Client(), "/v1/associations/cnamus/payments", Sale(1000)));
        Assert.Equal(0.045m, p.Split.CommissionRate);
    }

    [Fact]
    public async Task Sumup_notification_is_public_and_acknowledged()
    {
        var res = await Client(null).PostAsJsonAsync("/v1/providers/sumup/notifications", new { id = "chk_inconnu", event_type = "CHECKOUT_STATUS_CHANGED" });
        Assert.Equal(new WebhookAck(true), await res.Content.ReadFromJsonAsync<WebhookAck>(Json));
    }

    [Fact]
    public async Task Health_is_public()
    {
        Assert.Equal(new Health("UP", "money", "1.0.0"), await Client(null).GetFromJsonAsync<Health>("/health", Json));
    }

    [Fact]
    public async Task Scalar_shows_the_bundled_contract()
    {
        var c = Client(null);
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("/scalar/v1")).StatusCode);
        var contract = await c.GetStringAsync("/openapi/money.json");
        Assert.Contains("/v1/associations/{association}/payments/{paymentId}/refunds", contract);
        Assert.DoesNotContain("./common/", contract);
    }
}
