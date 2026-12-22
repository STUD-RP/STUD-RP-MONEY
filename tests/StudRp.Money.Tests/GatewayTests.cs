using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using StudRp.Money.Api;
using static StudRp.Money.Tests.ApiTests;

namespace StudRp.Money.Tests;

public sealed record Call(string Request, string? Auth, string Body);

/// <summary>Stands for everything MONEY calls: the gateway (Keycloak token, ADMIN, event bus) and SumUp. Answers as their contracts say.</summary>
public sealed class StubNetwork : HttpMessageHandler
{
    public ConcurrentQueue<Call> Calls { get; } = new();
    public string? Down { get; set; }
    public int TokenLifetime { get; set; } = 3600;
    public string CommissionRate { get; set; } = "0.05";

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        var call = new Call($"{req.Method} {req.RequestUri}", req.Headers.Authorization?.ToString(),
            req.Content is null ? "" : await req.Content.ReadAsStringAsync(ct));
        Calls.Enqueue(call);
        if (Down is not null && call.Request.EndsWith(Down)) return Answer(HttpStatusCode.BadGateway);
        if (call.Request.Contains("//gateway.test/api/") && call.Auth != "Bearer money-token") return Answer(HttpStatusCode.Unauthorized);
        return call.Request switch
        {
            "POST http://gateway.test/auth/realms/studrp/protocol/openid-connect/token" =>
                Answer(HttpStatusCode.OK, $$"""{"access_token":"money-token","token_type":"Bearer","expires_in":{{TokenLifetime}}}"""),
            "GET http://gateway.test/api/admin/v1/internal/associations/adecaweb/bank-settings" => Answer(HttpStatusCode.OK,
                $$"""{"iban":"FR7630006000011234567890189","sumupMerchantCode":"MC7XK2PQ","sumupApiKey":"sup_sk_adecaweb","commissionRate":{{CommissionRate}}}"""),
            "POST http://gateway.test/api/events" => Answer(HttpStatusCode.Accepted),
            "POST https://api.sumup.com/v0.1/checkouts" =>
                Answer(HttpStatusCode.Created, """{"id":"chk_1","status":"PENDING","hosted_checkout_url":"https://checkout.sumup.com/pay/chk_1"}"""),
            "GET https://api.sumup.com/v0.1/checkouts/chk_1" => Answer(HttpStatusCode.OK, """{"id":"chk_1","status":"PAID","transactions":[{"id":"TX1"}]}"""),
            _ => Answer(HttpStatusCode.NotFound),
        };
    }

    private static HttpResponseMessage Answer(HttpStatusCode status, string json = "{}") =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}

/// <summary>MONEY connected to the gateway: its own Keycloak token, ADMIN's bank settings, the event bus.</summary>
public class GatewayTests(WebApplicationFactory<Program> factory) : IClassFixture<WebApplicationFactory<Program>>
{
    private const string Payments = "/v1/associations/adecaweb/payments"; // not in money.conf: only ADMIN knows it
    private readonly StubNetwork _net = new();

    private HttpClient Client() => factory.WithWebHostBuilder(b =>
    {
        b.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Money:GatewaySecret"] = GatewaySecret, ["Money:WebhookSecret"] = WebhookSecret, ["Money:Provider"] = "SumUp",
            ["Money:GatewayUrl"] = "http://gateway.test", ["Money:KeycloakClientSecret"] = "money-client-secret",
        }));
        b.ConfigureServices(s => s.ConfigureHttpClientDefaults(h => h.ConfigurePrimaryHttpMessageHandler(() => _net)));
    }).CreateDefaultClient(new AsGateway("SERVICE"));

    [Fact]
    public async Task Payment_goes_to_the_sumup_account_and_rate_given_by_admin()
    {
        var res = await Post(Client(), Payments, Online(1000));
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        var p = await Read(res);
        Assert.Equal((PaymentStatus.PENDING, "https://checkout.sumup.com/pay/chk_1"), (p.Status, p.CheckoutUrl));
        Assert.Equal(new Split(0.05m, 950, 50), p.Split);

        var checkout = Assert.Single(_net.Calls, c => c.Request == "POST https://api.sumup.com/v0.1/checkouts");
        Assert.Equal("Bearer sup_sk_adecaweb", checkout.Auth);
        Assert.Equal("MC7XK2PQ", JsonDocument.Parse(checkout.Body).RootElement.GetProperty("merchant_code").GetString());

        var token = Assert.Single(_net.Calls, c => c.Request.EndsWith("/openid-connect/token"));
        Assert.Equal(["client_id=money-service", "client_secret=money-client-secret", "grant_type=client_credentials"], token.Body.Split('&').Order());
    }

    [Theory]
    [InlineData(3600, 1)] // one token for ADMIN and the event: the gateway allows 10 token requests a minute
    [InlineData(30, 2)]   // about to expire: renewed
    public async Task Events_are_published_on_the_gateway_with_a_valid_token(int tokenLifetime, int tokenRequests)
    {
        _net.TokenLifetime = tokenLifetime;
        var c = Client();
        var created = await Post(c, Payments, Online());
        var p = (await c.GetAsync(created.Headers.Location)).EnsureSuccessStatusCode(); // SumUp answers PAID

        var published = Assert.Single(_net.Calls, x => x.Request == "POST http://gateway.test/api/events");
        Assert.Equal("Bearer money-token", published.Auth);
        var e = JsonSerializer.Deserialize<EventEnvelope>(published.Body, Json)!;
        Assert.Equal(("payment.succeeded", "money", "adecaweb"), (e.Type, e.Source, e.Association));
        Assert.Equal((await Read(p)).PaymentId, e.Data.GetProperty("paymentId").GetGuid());
        Assert.Equal(tokenRequests, _net.Calls.Count(x => x.Request.EndsWith("/openid-connect/token")));
    }

    [Theory]
    [InlineData("/bank-settings")]
    [InlineData("/openid-connect/token")]
    public async Task Admin_or_keycloak_outage_is_a_503_and_the_same_key_works_afterwards(string down)
    {
        var (c, key, body) = (Client(), Guid.NewGuid(), Online());
        _net.Down = down;
        var res = await Post(c, Payments, body, key);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, res.StatusCode);
        Assert.Equal("https://docs.studrp.example/errors/service-unavailable", (await Problem(res)).GetProperty("type").GetString());

        _net.Down = null;
        Assert.Equal(HttpStatusCode.Created, (await Post(c, Payments, body, key)).StatusCode);
    }

    [Fact]
    public async Task Payment_status_stays_readable_when_the_event_bus_is_down()
    {
        var c = Client();
        var created = await Post(c, Payments, Online());
        _net.Down = "/api/events";
        Assert.Equal(PaymentStatus.SUCCEEDED, (await Read(await c.GetAsync(created.Headers.Location))).Status);
    }

    [Fact]
    public async Task Association_unknown_to_admin_is_a_404()
    {
        Assert.Equal(HttpStatusCode.NotFound, (await Post(Client(), "/v1/associations/inconnue/payments", Online())).StatusCode);
    }

    [Fact]
    public async Task Suspension_received_before_the_first_payment_is_applied_then_lifted()
    {
        var c = Client();
        (await c.SendAsync(SignedEvent(AssociationUpdated(Guid.NewGuid(), "adecaweb", "SUSPENDED", 0.05m)))).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Post(c, Payments, Online())).StatusCode);

        (await c.SendAsync(SignedEvent(AssociationUpdated(Guid.NewGuid(), "adecaweb", "ACTIVE", 0.05m)))).EnsureSuccessStatusCode();
        Assert.Equal(PaymentStatus.PENDING, (await Read(await Post(c, Payments, Online()))).Status);
    }

    [Fact]
    public async Task New_commission_rate_is_read_again_from_admin_after_the_event()
    {
        var c = Client();
        Assert.Equal(0.05m, (await Read(await Post(c, Payments, Online()))).Split.CommissionRate);
        _net.CommissionRate = "0.04";
        (await c.SendAsync(SignedEvent(AssociationUpdated(Guid.NewGuid(), "adecaweb", "ACTIVE", 0.04m)))).EnsureSuccessStatusCode();
        Assert.Equal(0.04m, (await Read(await Post(c, Payments, Online()))).Split.CommissionRate);
    }

    [Theory]
    [InlineData("4.5")] // a percentage instead of a rate would give the association a negative share
    [InlineData("null")]
    public async Task Unusable_commission_rate_refuses_the_payment(string rate)
    {
        _net.CommissionRate = rate;
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Post(Client(), Payments, Online())).StatusCode);
        Assert.DoesNotContain(_net.Calls, c => c.Request.Contains("sumup.com"));
    }
}
