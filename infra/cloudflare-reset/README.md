# Public reset-status Cloudflare mirror

A read-only, optional mirror of the public `codex-resets.com/api/v1/status` feed.
It never reads a Codex account, session, token, or reset card. Client requests
do not trigger upstream requests. Do not deploy it as a general URL proxy.

## Deployment

1. Create a Cloudflare Worker and a dedicated D1 database in an authorized
   account. Bind the database to the Worker as `DB`.
2. Deploy `worker.mjs` as an ES module. No secret or GitHub token is required.
3. Add a Cron Trigger `*/10 * * * *` (UTC). The scheduled handler initializes
   the database and fetches the fixed upstream URL. A new deployment returns
   HTTP 503 until the first successful synchronization.
4. Verify the public GET `/status.json` returns HTTP 200, the original feed
   `source`, a fresh `upstreamSuccessAtUtc` and `meta.generated_at`, and
   correct original event timestamps. Confirm multiple actual Cron runs.
5. If a network does not permit the endpoint, do not bypass that policy.
   Deploy a client fallback only where the destination is authorized.
   Check Cloudflare account plan limits for the intended client population.

The response uses public mirror schema version 1. It returns 503 rather than
serve stale data (60-minute TTL on both timestamps), rejects other methods and
query strings, preserves upstream event identity and provenance, bounds input
and rejects malformed, older, or conflicting snapshots. D1 conditional UPSERT
prevents slow overlapping fetches from rolling the snapshot back. The Worker
log contains only fixed success/no-change labels; it does not log request
payloads. Keep the upstream source attribution visible in the client.

## Test

With Node.js 24 installed:

```sh
node --test worker.test.mjs
```

Tests use a synthetic fixture, SQLite and injected fetch responses, not a live
Cloudflare service. Verify actual Cron and client access separately.
