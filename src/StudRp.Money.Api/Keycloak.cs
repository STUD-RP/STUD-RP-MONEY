using System.Net.Http.Headers;
using Microsoft.Extensions.Options;

namespace StudRp.Money.Api;

/// <summary>
/// MONEY's own Keycloak token (client money-service, role SERVICE), sent with its calls to ADMIN and to the event bus.
/// Incoming tokens are checked by the gateway, not here: see <see cref="Http.RequireRole"/>.
/// </summary>
public sealed class ServiceToken(IHttpClientFactory http, IOptions<MoneyOptions> options)
{
    private sealed record TokenResponse(string access_token, int expires_in);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private AuthenticationHeaderValue? _current;
    private DateTime _renewAt;

    /// <summary>Kept until one minute before it expires: the gateway allows 10 token requests a minute.</summary>
    // shortcut: a token revoked early (Keycloak reset) is still used until it expires, 1 h at most; restart MONEY if that happens.
    public async Task<AuthenticationHeaderValue> GetAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_current is null || DateTime.UtcNow >= _renewAt)
            {
                using var form = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "client_credentials",
                    ["client_id"] = "money-service",
                    ["client_secret"] = options.Value.KeycloakClientSecret,
                });
                using var res = await http.CreateClient("Gateway").PostAsync("/auth/realms/studrp/protocol/openid-connect/token", form, ct);
                res.EnsureSuccessStatusCode();
                var token = (await res.Content.ReadFromJsonAsync<TokenResponse>(ct))!;
                _current = new("Bearer", token.access_token);
                _renewAt = DateTime.UtcNow.AddSeconds(token.expires_in - 60);
            }
            return _current;
        }
        finally { _gate.Release(); }
    }
}
