# Security

IdemPipeline handles payment-shaped data, so the HTTP edge is treated as hostile. This page lists the threats considered, the controls in place, and how to operate them. None of the controls change the correctness guarantees described in [DESIGN.md](DESIGN.md).

## Threat model

| Threat | What an attacker does | Control |
|---|---|---|
| **Spoofable tenant** | Sends someone else's `X-Tenant-Id` to read or write their data. | The tenant is a claim of the authenticated API key. A differing `X-Tenant-Id` header gets 403. The header-only mode exists only in Development/Testing and Production refuses to start with it. |
| **Cached-response leakage** | Reuses another tenant's `Idempotency-Key` to get their stored response. | Keys are scoped by `(TenantId, Key)` and the tenant comes from the key, so a stored response can only be replayed to the tenant that created it. Same key + different payload is a 422. |
| **Replay abuse** | Floods `POST /api/dlq/{id}/replay` or repeats writes to cause load or duplicate effects. | Replay is Admin-only, rate limited per key, goes through the idempotency path (see DESIGN.md) and is audit-logged. |
| **Key exhaustion / flooding** | Sends millions of distinct keys or huge bodies and headers. | Per-tenant token bucket on writes, per-IP global limit, 32 KB body / 16 KB header / 8 KB request-line limits, `Idempotency-Key` limited to `[A-Za-z0-9_-]{1,128}`, retention pruning of old keys. |
| **Admin endpoint abuse** | Uses a tenant key on operator endpoints (`/api/audit`, `/api/outbox/stuck`, replay). | `Admin` policy: only `admin` keys (or the dev principal while the fallback is on). Tenant keys get 403. `/metrics` can require Admin (`RequireAuthForMetrics`, on in Production). |
| **Fault-injection hooks in production** | Uses `?simulate-failure` / `?simulate-uncertain` to force rollbacks or uncertain keys. | Hooks work only in Development/Testing and only when their `FaultInjection:*` flag is on. Elsewhere they return 400, and Production refuses to start with a flag on. |
| **Credential leakage** | Reads keys out of config, logs or the repo. | Only SHA-256 hashes are configured. Raw keys, hashes, payloads and idempotency keys are never logged at Information. Comparison is constant-time. Production refuses to start with the dev database password. |

## Controls

- **API-key authentication** (`X-Api-Key`, scheme `ApiKey`): hash, constant-time compare, claims `tenant_id`, `role`, `key_id`. Missing or unknown key: 401 problem+json.
- **Authorization policies:** `Tenant` (tenant/admin keys) and `Admin`. Applied per endpoint; `/health/*` stay anonymous.
- **Tenant isolation:** every tenant-filtered query uses the claim. Another tenant's id returns 404, never 403, so existence is not revealed.
- **Rate limiting** (`RateLimiting:*`): global 200/min per IP, tenant writes token bucket 100/min with burst 20 (per tenant), admin 30/min fixed window (per key). Rejections: 429 + `Retry-After` + problem+json.
- **Edge hardening:** security headers on every response (`nosniff`, `DENY`, `no-referrer`, locked-down `Permissions-Policy` and CSP, HSTS outside Development over HTTPS), CORS only for configured origins and never with credentials, forwarded-headers + HTTPS redirection outside Development/Testing, generic ProblemDetails for unhandled errors.
- **Input validation:** key format; amount in (0, 1,000,000]; currency exactly three uppercase letters; refund `chargeId` not empty. A rejected request rolls back, so it never consumes its idempotency key.
- **Audit log:** `AuditLogs` rows for DLQ replay and idempotency resolve, written in the same transaction as the action (a failed action leaves no row). Actor key id, role, action, target id, tenant, source IP. No payloads. Read with `GET /api/audit` (Admin).
- **Error text:** `GET /api/dlq` returns a fixed `errorCode` and the generic message "Processing failed" to tenants. The raw exception text (which can include hostnames or SQL) is stored for operators but returned by no endpoint.
- **Rate limiting before authorization:** the per-IP limiter runs before the authorization step, so requests with a bad `X-Api-Key` count against it.
- **Supply chain:** CI fails on vulnerable NuGet packages (including transitive); Dependabot checks NuGet and GitHub Actions weekly.

## OWASP API Security Top 10 (2023)

| Risk | Control here |
|---|---|
| API1 Broken object-level authorization | Tenant from claim; every read filters by it; cross-tenant ids give 404. Tests: `TenantIsolationTests`. |
| API2 Broken authentication | Hashed API keys, constant-time compare, 401 on missing/invalid, startup guards. Tests: `ApiKeyAuthTests`. |
| API3 Broken object property level authorization | Responses are explicit records; payloads, hashes and internal columns are never serialized. |
| API4 Unrestricted resource consumption | Rate limits, body/header limits, `?limit` capped at 500, pruning. Test: `RateLimitTests`. |
| API5 Broken function-level authorization | `Admin` policy on replay, outbox/stuck, audit (and metrics in Production). |
| API6 Unrestricted access to sensitive business flows | Idempotency on every write, per-tenant write limits, audit of operator actions. |
| API7 Server-side request forgery | The API makes no outbound calls on behalf of callers; external effects go through the outbox. |
| API8 Security misconfiguration | Production startup guards, security headers, no stack traces, dev-only hooks. Tests: `StartupGuardTests`. |
| API9 Improper inventory management | Small fixed route set; no Swagger/debug routes; fault-injection hooks gated. |
| API10 Unsafe consumption of APIs | Inbound events are processed only after the inbox dedupe; there are no upstream API calls yet. |

## Header fallback is Development/Testing only

`Security:AllowHeaderTenantFallback=true` makes a request without `X-Api-Key` act as role `dev` for the tenant in `X-Tenant-Id`. It exists so local development and the integration tests stay simple. The API logs a Warning when it is on, and **throws at startup in Production**. The `dev` role counts as admin only while the fallback is on.

## Key rotation

1. Generate a new key and hash it (README, "Creating an API key").
2. Add a second `Security__ApiKeys__N__*` group for the same tenant with a new `KeyId`; deploy.
3. Move the client to the new key.
4. Remove the old group; deploy. Audit rows keep the old `KeyId`.

If a key leaks, remove its entry and deploy immediately; the hash alone is useless to an attacker, the raw key is what to revoke.

## Reporting a vulnerability

Please do not open a public issue. Email the maintainer (address in the repository profile) with a description, reproduction steps and impact. Expect an acknowledgement within a few days. There is no bug bounty.

## Known limits

- Refunds are validated against the charge (must exist for the caller's tenant, amount not above the charge, same currency; 404/422 otherwise). The CUMULATIVE amount of several refunds against one charge is not checked (it would need a row lock on the charge).
- API keys are static configuration, not a database-backed registry; rotation needs a deploy.
- `GET /api/dlq` still shows tenant-less dead letters to every tenant (by design: such rows have no owner to filter on).
- Rate-limit state is in memory per instance; behind several instances the limits are per instance.

## Cross-tenant surfaces and logging

- `GET /api/dlq` lists dead letters that have no tenant to every tenant. It returns only id, source, error code and a generic message, never the payload.
- `/api/audit` and `/api/outbox/stuck` span all tenants and are Admin-only. Protect them with `RequireAuthorizationPolicy`.
- `LoggingEventPublisher` logs the aggregate type and id at Information level, never the payload.
