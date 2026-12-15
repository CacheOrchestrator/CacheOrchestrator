# CacheOrchestrator Minimal sample

The smallest application that uses CacheOrchestrator. It uses in-memory stores for a GET and a read-only POST. You get a working miss and then a hit in `X-CacheOrchestrator` before you open a larger sample.

## Run

```bash
dotnet run --project samples/CacheOrchestrator.Minimal
```

In another terminal:

```bash
curl -i http://localhost:5290/hello
curl -i http://localhost:5290/hello
```

This sample explicitly sets `Cache:EmitDiagnosticsHeaders` to `true` in `appsettings.json` for every launch profile. The library default is `false`. Leave diagnostics disabled on public hosts unless clients need the details.

The first response waits about 200 ms (`oc=miss`). The second is served from Output Cache (`oc=hit`).

In a browser, open DevTools, enable **Disable cache** on the Network tab, and request the same URL twice. Otherwise the browser’s own cache hides the server hit.

The domain lives in `appsettings.json` (`Cache:Domains:hello`). The endpoint uses `.CacheOutputWithDomain("hello")` and `IDomainDataCache.GetOrSetAsync`.

## Read-only POST

```bash
curl -i --data 'A' http://localhost:5290/echo
curl -i --data 'A' http://localhost:5290/echo
curl -i --data 'B' http://localhost:5290/echo
```

The two A requests share `generatedAtUtc` while the entry is fresh. B has its own entry. Look for `oc=hit` on the second A alongside `Cache-Control: no-store`. The [body hash](../../docs/reference/cache-identity.md) distinguishes server entries. The response has no generated ETag and stays out of browser and Edge caches. Bodies over 65,536 bytes still reach the handler in full and bypass caching.

## Admin API

The default launch profile selects Development. Only `appsettings.Development.json` enables the Admin API with the local demo key. Keep the demo on loopback. With the base configuration alone, `MapCacheOrchestratorAdmin()` maps no routes.

```bash
curl -i -H "X-CacheOrchestrator-Admin-Key: dev-admin-key" http://localhost:5290/cache-admin/local/health
```

For a multi-instance UI, run [CacheOrchestrator.AdminConsole](../../src/CacheOrchestrator.AdminConsole) and point `AdminConsole:Instances` at this port. See [docs/reference/admin.md](../../docs/reference/admin.md).

## Next

- [Getting started](../../docs/guide/getting-started.md)
- [Guide](../../docs/guide/README.md) — concepts, topologies, operations
- [Playground sample](../CacheOrchestrator.Sample) — TTLs, schedule, Redis, CRUD, Prometheus `/metrics`
- [Documentation index](../../docs/README.md)
