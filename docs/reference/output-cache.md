# Output Cache

> **Reference** — Output Cache policy, endpoint binding, headers, auth, and tags.

Output Cache stores the **full HTTP response**. By default that means **GET** and **HEAD** with Url identity (path, query, host, domain vary). Other methods are not cached by Output Cache unless the endpoint opts in with **[endpoint cache identity](cache-identity.md)**. CacheOrchestrator applies ASP.NET Core Output Caching per **domain**: TTL, tags, vary rules, `Cache-Control`, and ETag all come from that domain.

## Table of Contents

- [Register](#register)
- [Base policy and endpoints without a domain](#base-policy-and-endpoints-without-a-domain)
- [Minimal APIs](#minimal-apis)
- [Domain name templates](#domain-name-templates)
- [Controllers](#controllers)
- [Policy](#policy)
- [Endpoint cache identity](#endpoint-cache-identity)
- [Authenticated traffic](#authenticated-traffic)
- [Headers](#headers)

## Register

```csharp
builder.Services.AddCacheOrchestrator(builder.Configuration);
```

In an app that has already registered authentication and authorization, use this order after service registration. Public samples can omit the two authentication and authorization calls.

```csharp
var app = builder.Build();
app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();
app.UseCacheOrchestrator();
// Map endpoints here.
```

For protected routes, establish the caller and enforce access before cache lookup. A hit can complete the response without running the endpoint. Keep authorization policies on the endpoints. `Cache-Control: private` governs downstream storage. For per-user server entries, also configure [identity variation](vary.md#authorization) with all required user and tenant claims.

`UseCacheOrchestrator` calls `UseOutputCache`. For a Redis store, install `CacheOrchestrator.Redis` and call `AddRedisBackend()` — see [backends.md](backends.md).

## Base policy and endpoints without a domain

ASP.NET Core Output Caching is **policy-driven**. CacheOrchestrator registers a **base policy of `NoCache`**: responses are **not** cached unless an endpoint opts in.

| Endpoint | Output Cache |
|----------|----------------|
| `.CacheOutputWithDomain("…")` / `[CacheDomain("…")]` | **Yes** — domain policy (TTL, tags, Client Cache headers, diagnostics; encoding vary from domain settings) |
| No domain metadata | **No** — base `NoCache` |
| Explicit `.CacheOutput(p => p.NoCache())` / `OutputCacheAttribute { NoStore = true }` | **No** — redundant with the base policy, still fine on Admin / metrics / ops routes |

**Without `.CacheOutputWithDomain` / `[CacheDomain]`, there is no Output Cache entry.** You do not need a separate `.NoCache()` / `NoStore` for that. Built-in Admin and sample `/metrics` may still set `NoStore` explicitly; that is harmless.

Data Cache is separate: `IDomainDataCache` / `ICacheOrchestrator` still need a domain (endpoint metadata, explicit overload, or `CacheDomainContext`) or the factory runs uncached — see [FAQ](../guide/faq.md#data-cache-runs-uncached--why).

## Minimal APIs

```csharp
using CacheOrchestrator.OutputCache;

app.MapGet("/api/products", () => /* ... */)
   .CacheOutputWithDomain("products");

app.MapGet("/api/products/{id}", () => /* ... */)
   .CacheOutputWithDomain("store", resourceRouteKey: "id", entityKind: "products");
```

`resourceRouteKey` and `entityKind` tag the Output Cache entry so `InvalidateEntityAsync` can purge that row.

## Domain name templates

A **domain name template** selects which **configured** domain applies to the request. The profile of each selected domain stays in `Cache:Domains`.

Use a string template when the same endpoint serves a finite set of named domains:

```csharp
group.MapGet("{tileset}/{z:int}/{x:int}/{y:int}.{ext?}", HandleTileAsync)
     .CacheOutputWithDomainTemplate("tiles-{route:tileset}");
```

```json
{
  "Cache": {
    "Domains": {
      "tiles-satellite": { "Version": "1" },
      "tiles-osm": { "Version": "1" },
      "tiles-vehicle": { "Version": "1" }
    }
  }
}
```

The template resolves `{route:tileset}` to `tiles-satellite`, `tiles-osm`, or `tiles-vehicle`. It never creates a domain at request time. An empty or unknown name fails closed: the handler still runs, Output Cache and request-scoped Data Cache are bypassed, the response gets `Cache-Control: no-store`, and diagnostics use `domain=_` rather than echoing the unresolved value.

Templates also support `{host}`, `{header:Name}`, `{query:key}`, and application-defined `{custom:key}` providers; see [Extensibility](extensibility.md#domain-template-token-providers).

For arbitrary selection logic, use a short resolver instead of a string template:

```csharp
app.MapGet("/api/t/{tenant}/items/{id}", (string tenant, string id) => /* ... */)
   .CacheOutputWithDomain(
       http => $"tenant-{http.Request.RouteValues["tenant"]}",
       resourceRouteKey: "id",
       entityKind: "items");
```

List every name the template or resolver may return under `Cache:Domains` (shared defaults can live in `DomainDefaults`).

## Controllers

```csharp
using CacheOrchestrator.OutputCache;

[CacheDomain("products")]
public class ProductsController : ControllerBase
{
    [HttpGet]
    public IActionResult List() => Ok(/* ... */);

    [HttpGet("{id:int}")]
    [CacheDomain("store", resourceRouteKey: "id", entityKind: "products")]
    public IActionResult Get(int id) => Ok(/* ... */);
}
```

The action attribute overrides the controller. `AddCacheOrchestrator` registers `CacheDomainConvention`, which attaches `DomainOutputCachePolicy` when `[CacheDomain]` is present.

If a Minimal endpoint only has the attribute in metadata:

```csharp
app.MapGet(...).CacheOutputWithDomainAttribute();
```

## Policy

`DomainOutputCachePolicy` decides lookup and store:

| Condition | Result |
|-----------|--------|
| No identity metadata and not GET/HEAD | No output caching |
| Identity metadata present, method has no binding | No output caching |
| Content-hash within the size limit | Allow server caching by body hash. Send client `no-store`, bypass Edge and omit generated ETags. |
| Content-hash over the size limit | Bypass both server caches. Keep the same response restrictions and the complete request body. |
| Identity contract returns null | Bypass this request |
| Request `Cache-Control: no-store` | Bypass; client `no-store` |
| Auth signal matches `AuthBypassMode` (default `AuthenticatedOrAuthorization`) | Bypass; client blocked |
| `AuthBypassMode: Never` | Cache allowed; optional `auth-user` vary |
| `OutputCache.Enabled: false` | Off (`oc=off`). Client Cache headers and configured response `Vary` still apply. |
| Enabled | Lookup and store, locking, TTL from the domain |
| Status not in `CacheableStatusCodes` | No store |
| `Set-Cookie` or response `Authorization` | No store; client blocked |
| One of the response tags was invalidated while the response was prepared | No store. See [concurrent reads](invalidation.md#isolating-concurrent-entity-reads). |
| `IDomainDataCache` returned a fail-safe value | Skip OC and shared Edge storage. Data Cache serves the value until the source answers again. The client header does not change. |
| Endpoint returns `Cache-Control: no-store` or `private` | Skip Output Cache storage and mark the response ineligible for shared Edge caching. Preserve the endpoint restriction or apply a stricter domain or bypass rule. |
| Endpoint returns `no-cache`, `max-age=0` or `s-maxage=0` | Skip OC and shared Edge storage. A public response becomes `no-store` because OC cannot revalidate it with the handler. |
| Endpoint returns `Vary: *` or names a header outside the cache key | Skip OC and shared Edge storage and send `no-store`. |
| Authentication signal and `ClientCache.Cacheability: Public` while `ClientCache.ForcePrivateWhenAuthenticated` is `true` | Client header forced to **private**. A signed-in identity or an `Authorization` header with `TreatAuthorizationAsAuthSignal: true` counts even in `AuthBypassMode: Never`. |

**Vary:** host, query keys (tracking omitted; optional allow/deny lists), `Accept-Encoding`, `Accept` by default, optional `Accept-Language` / headers / cookies, and `data-version` from `Version`. When authenticated traffic is cached and `VaryOutputCacheByUser` is `true`, the policy also adds **`auth-user`**. Endpoint identity material is folded into Output Cache `VaryByValues` as `co-id:*`; see [cache keys](cache-keys.md) and [endpoint cache identity](cache-identity.md). The complete domain vary matrix is in [domain vary dimensions](vary.md).

Edge metadata is finalized in the response-start callback. If Output Cache reaches its storage decision before that callback runs (for example on a bodyless or buffered response), storage is skipped. This leaves endpoint callbacks free to tighten privacy without starting the response prematurely. Set restrictions before writing, or register them inside the endpoint before the response starts. Outer middleware callbacks registered before the caching policy may run after it.

**Endpoint restrictions.** Set `Cache-Control` before writing the body. An explicit `private` response keeps its own freshness directives, including any `max-age`. An explicit `no-store` takes precedence over `private`. Setting `ClientCache.Cacheability` to `Private` or `NoStore` in the domain alone still allows server-side Output Cache. A response directive cannot prevent a lookup that happened before the handler ran. Use request-time bypass or vary rules whenever visibility depends on the caller.

Declare representation headers in `VaryByHeaders` or call `AddHeader` in a contributor on every request, including requests where the header is absent. The policy checks the endpoint's original `Vary` before merging its own names. With `EmitResponseVary: false`, an explicit endpoint `Vary` prevents OC storage even for covered names. ASP.NET Core can snapshot the response before the endpoint's final callback and OC could lose that header on replay. Data Cache reads occur before the response is finalized, so configure both layers consistently.

**Tags.** All entries carry `domain:{name}`. When `resourceRouteKey` and `entityKind` resolve, the policy adds `entity:{domain}:{entityKind}:{id}` and `entitykind:{domain}:{entityKind}`. An endpoint with a kind and no resource id is a list and gets `entitykind` and `entityset:{domain}:{entityKind}`. The entity tag also partitions the Output Cache key so opaque IDs that differ in case remain distinct.

**Upgrading from 3.0.** The new Output Cache policy generation makes existing OC entries unreachable to upgraded instances. Expect cold OC reads during rollout. Data Cache keys change for contributions using [reserved materializer names](vary.md#reserved-vary-names). Drain old instances and purge affected Edge copies when tightening visibility. Previously delivered browser copies follow their original freshness policy.

**ETag** defaults to `Auto`. Each stored response gets its own weak ETag built from the domain `Version`, the storage time and a random part. ASP.NET Core answers a matching `If-None-Match` with 304 on an Output Cache hit. Invalidation, expiration or a new `Version` produces a new ETag. An ETag set by the endpoint is kept. Responses that bypass Output Cache get no generated ETag. Explicit `Version`, `Resource` (per URL or ID) and `None` override this selection. [Content-hash bindings](cache-identity.md) and strict domains suppress generated ETags. [Revision-bound methods](invalidation.md#isolating-concurrent-entity-reads) suppress only the generation-based `Version` and `Resource` values. See [domain-profiles.md](../guide/domain-profiles.md).

**Request lifetime.** Route identity is available to entity helpers even when authentication or a request directive bypasses caching. An explicit Data Cache domain changes subsequent data operations. The endpoint keeps its original Output Cache status policy, response tags and client headers. Each HTTP data operation passes the snapshot used to build its key through to Core, including when configuration reloads during the request.

## Endpoint cache identity

Without identity bindings, Output Cache applies to **GET/HEAD** with Url identity. For read-only POST (search / GraphQL), custom GET keys, or Url identity on POST, bind identity per method.

Full concept, rules, cheat sheet, and mixed Minimal API / MVC DX examples: **[cache-identity.md](cache-identity.md)**.

```csharp
using CacheOrchestrator.Identity;

app.MapPost("/graphql", ...)
   .CacheOutputWithDomain("graphql")
   .WithContentHashCacheIdentity(["POST"], maxBodyBytes: 65_536);
```

## Authenticated traffic

By default any signed-in user or `Authorization` header skips Output Cache (`AuthBypassMode: AuthenticatedOrAuthorization`). That is the safe setting for mixed public and private APIs.

- **AuthBypassMode** — `Never`, `AuthenticatedIdentityOnly`, `AuthorizationHeaderOnly`, or `AuthenticatedOrAuthorization`.
- **VaryOutputCacheByUser** (default `true`) — when you allow authenticated caching, partition entries by user, selected claims, or an Authorization hash.
- **DataCacheRespectAuthBypass** (default `true`) — Data Cache also skips when Output Cache would bypass. Set it to `false` only when the object cached by Data Cache is shared between callers.

The following examples are domain entries placed under `Cache:Domains`.

**Private dashboard (per-user server cache):**

```json
{
"user-dashboard": {
  "AuthBypassMode": "Never",
  "VaryOutputCacheByUser": true,
  "RequireAllAuthClaims": true,
  "VaryByAuthClaims": [ "sub", "tenant_id" ],
  "ClientCache": { "Cacheability": "NoStore" },
  "OutputCache": {
    "TtlSeconds": 30
  }
}
}
```

Alice and Bob each get a separate server entry when their `sub` values differ. Use the actual claim names after authentication and include every relevant tenant or issuer dimension. Missing or ambiguous claims bypass both server caches. Strict mode disables client and Edge storage. See [authenticated variation](vary.md#authorization).

**Public tiles with an API key (one shared entry):**

```json
{
"osm-tiles": {
  "AuthBypassMode": "Never",
  "VaryOutputCacheByUser": false,
  "TreatAuthorizationAsAuthSignal": false,
  "ClientCache": {
    "Cacheability": "Public",
    "TtlSeconds": 86400
  },
  "OutputCache": {
    "TtlSeconds": 3600
  }
}
}
```

Clients send `Authorization: Bearer <map-key>` for rate limits or billing. The body is the same for everyone. Use this only when the payload does not depend on the caller.

See [vary.md](vary.md), [configuration.md](configuration.md), and [domain-profiles.md](../guide/domain-profiles.md).

## Headers

On response start the policy sets:

- **Cache-Control** — from `ClientCacheHeaderGenerator`, including the [Client Cache Schedule](../guide/client-cache-schedule.md) ramp when `ScheduledUpdateUtc` is set.
- **X-CacheOrchestrator** — domain, client, output (and data / ms when Output Cache missed). Written only when `Cache:EmitDiagnosticsHeaders` is explicitly enabled. See [observability.md](observability.md).

## Related

- [Guide — concepts](../guide/concepts.md) — domain model, three primary layers and optional Edge Cache
- [vary.md](vary.md) — shared vary matrix for Output Cache and Data Cache  
- [cache-keys.md](cache-keys.md) — Output Cache prefix, vary, and Version  
- [cache-identity.md](cache-identity.md) — per-method identity bindings (`WithCacheIdentity`, content-hash)  
- [configuration.md](configuration.md) — `OutputCache` / `ClientCache` domain settings  
- [invalidation.md](invalidation.md) — tags, Version, entity wiring  
- [observability.md](observability.md) — `X-CacheOrchestrator`, metrics, health
