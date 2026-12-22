// Development only (see Program.cs): there is no gateway on a developer's machine, so "Test Request" sends the headers
// the gateway adds once it has checked the Keycloak token. The secret is the placeholder of appsettings.Development.json.
export default {
  onBeforeRequest({ requestBuilder }) {
    const { headers, path } = requestBuilder
    headers.set('X-Gateway-Secret', 'dev-only-gateway-secret')
    headers.set('X-User-Roles', 'SERVICE')
    headers.set('X-Association', path.variables.association ?? '')
    // The example key of the contract, sent twice, would return the first payment again: use a new one unless it was edited.
    if (headers.get('Idempotency-Key') === '3f1c2a8e-7b6d-4e15-9c4a-1d2e3f4a5b6c') headers.set('Idempotency-Key', crypto.randomUUID())
  },
}
