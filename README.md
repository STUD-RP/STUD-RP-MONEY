# STUD'RP MONEY — Service de paiement

Service .NET 9 qui implémente le contrat **`contracts/money.openapi.yaml`** (+ `contracts/common/*.yaml`, équipe 6).
Seul service qui parle à SumUp. Paiement **en ligne uniquement** (le TPE n'est pas géré par MONEY).
Montants en centimes d'euro, sans TVA, erreurs RFC 9457 (`application/problem+json`).

`contracts/money.openapi.yaml` est le contrat de l'équipe 6 du 22/12/2026, **sans le TPE** (retour à leur faire).

| Route | Rôle | Accès |
|---|---|---|
| `GET /health` | État du service (et de SumUp) | public |
| `GET /v1/associations/{association}/payments` | Lister (filtres `status`, `purpose`, `from`, `to`, pagination) | `SERVICE`, `BUREAU`, `STUDRP_ADMIN` |
| `POST /v1/associations/{association}/payments` | Créer un paiement `ONLINE` : page SumUp → `checkoutUrl` (`Idempotency-Key` obligatoire) | `SERVICE` |
| `GET /v1/associations/{association}/payments/{paymentId}` | Lire, statut relu chez SumUp tant qu'il est `PENDING` | `SERVICE` |
| `POST /v1/associations/{association}/payments/{paymentId}/refunds` | Remboursement total SumUp (`Idempotency-Key` obligatoire) | `SERVICE`, `STUDRP_ADMIN` |
| `POST /v1/providers/sumup/notifications` | Notification SumUp (le corps n'est jamais cru : statut relu chez SumUp) | public |
| `POST /v1/webhooks/events` | Événements de la gateway (`association.*`), signature HMAC vérifiée | signé |
| `/scalar/v1` | Documentation : le contrat lui-même | public |

## Authentification (Keycloak, via la gateway)

- **Appels reçus** : la gateway vérifie le jeton Keycloak, puis transmet `X-User-Roles` et `X-Association`. MONEY ne les
  croit que si `X-Gateway-Secret` est le bon, sinon `401` : un appel direct, sans passer par la gateway, est refusé.
  Rôle insuffisant ou autre association : `403`.
- **Appels émis** : MONEY demande son propre jeton à Keycloak (client `money-service`) et l'envoie à ADMIN
  (`bank-settings`) et au bus d'événements (`POST /api/events`), toujours par la gateway (`GatewayUrl`).

## Partage et événements

`platformAmountCents = floor(amountCents × commissionRate)`, l'association reçoit le reste.
Un seul paiement SumUp, encaissé par l'association ; le `split` sert au suivi de la commission.

Événements émis : `payment.succeeded`, `payment.failed`, `payment.refunded` (enveloppe `EventEnvelope`, `source: money`).

## Lancer

```sh
dotnet run --project src/StudRp.Money.Api        # http://localhost:3005/scalar/v1
dotnet test
```

En local, « Test Request » marche dans Scalar sans jeton : `wwwroot/scalar-dev.js` joue le rôle de la gateway.
Avec curl ou Postman, ajouter ses 3 en-têtes :

```sh
curl http://localhost:3005/v1/associations/cnamus/payments \
  -H "X-Gateway-Secret: dev-only-gateway-secret" -H "X-User-Roles: SERVICE" -H "X-Association: cnamus"
```

Avec Docker (http://localhost:49161, en ligne https://stud-money.tompr.fr), le secret est celui de `secrets/` :

```sh
for f in secrets/*.example; do cp -n "$f" "${f%.example}"; done   # -n : garde les valeurs déjà en place
openssl rand -hex 32 > secrets/gateway_secret.txt                 # ou les valeurs données par l'équipe 6
openssl rand -hex 32 > secrets/webhook_secret.txt
docker compose up -d --build
```

Après une modification d'un contrat : `python scripts/bundle_contract.py` (fusionne les 3 YAML en
`wwwroot/openapi/money.json`, le fichier affiché par Scalar, qui ne suit pas les `$ref` entre fichiers).

## Configuration

| Où | Quoi |
|---|---|
| `src/StudRp.Money.Api/config/money.conf` | `Provider` (`Fake`/`SumUp`), `GatewayUrl`, URL publique, associations de démo (taux, merchant code) |
| `secrets/*.txt` (secrets Docker, non commités) | `gateway_secret`, `webhook_secret`, `keycloak_client_secret` (client `money-service`), `sumup_api_key` |
| Arguments / variables d'env. | Surchargent tout : `--Money:Provider=SumUp` ou `Money__Provider=SumUp` |

- **Avec la gateway** (`GatewayUrl` rempli) : le compte SumUp, sa clé et le taux de commission de chaque association
  viennent d'ADMIN. S'il ne répond pas, la création renvoie `503` plutôt que d'utiliser un taux périmé.
- **Sans la gateway** : ils viennent de `money.conf`, ou des arguments de lancement :

```sh
dotnet run --project src/StudRp.Money.Api --Money:Associations:cnamus:MerchantCode=MC7XK2PQ --Money:Associations:cnamus:CommissionRate=0.05
```

`Provider = Fake` simule SumUp : le paiement passe `SUCCEEDED` au premier `GET`.
Pour le vrai SumUp (sandbox, sans argent réel) sans la gateway : `Provider = SumUp`, le merchant code ci-dessus, et la clé
API dans `secrets/sumup_api_key.txt` (ou `dotnet user-secrets set "Money:SumUpApiKey" "<clé>" --project src/StudRp.Money.Api`).

## À obtenir des autres équipes

- **Équipe 6** : `X-Gateway-Secret`, secret du client Keycloak `money-service`, secret webhook de MONEY.
- **Équipe 7** : adresse de la gateway (`GatewayUrl`, et serveur « Via la gateway » de Scalar dans `Program.cs`).
- **SumUp** : format exact des notifications (seul `id` est utilisé, comme le contrat le prévoit).

## Limites connues

- Paiements, clés d'idempotence, événements reçus et suspensions d'association en mémoire : perdus au redémarrage
  (base de données à prévoir).
- Pas de file d'attente pour les événements émis : perdus si la gateway est indisponible.
- Un changement de compte SumUp chez ADMIN est pris en compte en 5 minutes au plus (aucun événement ne l'annonce).
