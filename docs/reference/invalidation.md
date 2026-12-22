# Invalidation

> **Reference** — Version cutovers, tags, observers, and multi-instance purge.

When data changes, retire it in **every** layer that still holds it — Data Cache tags, Output Cache tags, and (via Version or Client Cache Schedule) the client generation story.

Prefer **`ICacheOrchestratorInvalidator`** over talking to Data Cache or Output Cache stores directly. Multi-instance behaviour depends on topology ([deployment](deployment.md), [cluster bus](cluster-bus.md)).

Server invalidation cannot recall responses already cached by a browser. For application-owned versioned URLs and client refresh after writes, see [Client cache busting and invalidation](../guide/client-invalidation.md).

## Table of Contents

- [Version (preferred for bulk cutovers)](#version-preferred-for-bulk-cutovers)
- [Programmatic API (`ICacheOrchestratorInvalidator`)](#programmatic-api-icacheorchestratorinvalidator)
- [When to use which](#when-to-use-which)
- [EF Core SaveChanges (`CacheOrchestrator.EFCore.Invalidation`)](#ef-core-savechanges-cacheorchestratorefcoreinvalidation)
- [Multi-instance invalidation](#multi-instance-invalidation)

## Version (preferred for bulk cutovers)

In config:

```json
{
  "Cache": {
    "Domains": {
      "products": {
        "Version": "v1"
      }
    }
  }
}
```

When you deploy a content update, bump `Version` (and reload configuration).  

- Output Cache vary value `data-version` changes  
- Data Cache keys include the version hex
- Old entries expire by TTL (no mass delete)

For an Edge-enabled domain, a Version change through configuration reload or the Management/Admin API attempts to enqueue a domain-tag purge. For runtime Version updates check `LocalInvalidationErrors` on the [management result](admin.md). HttpBus peers apply a distributed runtime Version without duplicating the origin's Edge purge; shared configuration reloads are observed independently by every process and may enqueue idempotent duplicates. Browser copies retain the cache policy they received.

If `Version` is omitted, the library uses `"1"` and logs a warning (keys stable across restarts).

## Programmatic API (`ICacheOrchestratorInvalidator`)

All methods return **`CacheInvalidationResult`**. Store invalidation is best-effort: a Data Cache or Output Cache failure is reported in the result instead of being thrown.

```csharp
using CacheOrchestrator.Invalidation;

// Entire domain (Output Cache + Data Cache on the owning instance)
CacheInvalidationResult r1 = await invalidator.InvalidateDomainAsync("products", cancellationToken);
if (!r1.Succeeded)
{
    // r1.DataCacheSucceeded / r1.OutputSucceeded / r1.Errors
}

// Several domains
CacheInvalidationResult r2 = await invalidator.InvalidateDomainsAsync(
    ["products", "catalog"], cancellationToken);

// Single entity — requires entries stored with entityKind + resource id / resourceRouteKey
CacheInvalidationResult r3 = await invalidator.InvalidateEntityAsync(
    "store", "products", 42, cancellationToken);

// Several ids of one kind (one local apply + one Bus publish)
CacheInvalidationResult r4 = await invalidator.InvalidateEntitiesAsync(
    "store", "products", [42, 43], cancellationToken);

// Every entry tagged entitykind:store:products
CacheInvalidationResult r5 = await invalidator.InvalidateEntityKindAsync(
    "store", "products", cancellationToken);

// Lists of a kind only; details stay cached
CacheInvalidationResult lists = await invalidator.InvalidateEntitySetsAsync(
    "store", "products", cancellationToken);

// Custom or multiple tags (all Data Cache instances + Output Cache)
CacheInvalidationResult r6 = await invalidator.InvalidateTagsAsync(
    ["domain:store", "entity:store:products:42", "custom:batch-7"], cancellationToken);
```

Use the generic entity overloads with the ID's natural type, as above. `int`, `long`, `Guid`, and other `IFormattable` values are converted with invariant culture, so callers do not need manual `.ToString()` calls. The string overload remains appropriate for identifiers that are genuinely strings, such as `"ABC-42"`.

### `CacheInvalidationResult`

| Property | Meaning |
|----------|---------|
| `Scope` | Label (domain, `domain/id`, joined tags, or `(skipped)`) |
| `Tags` | Tags targeted for eviction |
| `DataCacheSucceeded` | All Data Cache removals for this call succeeded |
| `OutputSucceeded` | All Output Cache evictions succeeded |
| `IsSkipped` | No-op (empty domain/tags); nothing was evicted |
| `Succeeded` | Both layers of **this instance** succeeded and the call was not skipped. Cluster publish failures do not flip this. |
| `Reach` | Which instances were covered: `LocalOnly`, `Distributed` or `Degraded`. See [below](#which-instances-were-covered). |
| `Warnings` | Parts of the request that could not have an effect, such as a custom tag that Edge does not know. Not a failure. |
| `ClusterPublish` | Per-peer bus outcomes for one invalidation operation; `null` when publish was skipped. For a batch, inspect each entry in `Parts`. |
| `Errors` | Non-fatal messages (partial failure or skip reason) |
| `Parts` | Ordered per-domain results represented by `InvalidateDomainsAsync`; empty for a single operation |

Empty input (null domain, no tags) → `CacheInvalidationResult.Skipped(...)` with `IsSkipped == true`, `Succeeded == false`, and no store calls.

#### Which instances were covered

`Succeeded` answers only for the instance that ran the call. Check `Reach` before you assume that other instances serve fresh data:

| `Reach` | Meaning | Typical setup |
|---|---|---|
| `LocalOnly` | Only this instance was cleared. | One instance, or in-memory caches without HttpBus. Fine for a single instance. |
| `Distributed` | Every layer that the domain uses was cleared for all known instances. | Redis for both layers, or HttpBus with every peer confirming. |
| `Degraded` | Other instances can still serve the old value from at least one layer. | Redis Data Cache with in-memory Output Cache, a failed peer, or a failed shared store. |

```csharp
var result = await invalidator.InvalidateEntityAsync("store", "products", 42, cancellationToken);
if (result.Reach == CacheInvalidationReach.Degraded)
    logger.LogWarning("Other instances may serve the old product: {Errors}", string.Join("; ", result.Errors));
```

- A call with bus distribution turned off, such as an Admin API request without `distribute`, reports only the shared stores.
- FusionCache handles a Redis outage itself: it retries in the background and does not report the failure. During an outage the result can therefore say `Distributed` while other instances still hold the old value. Watch the [health check](observability.md) and the entry TTL limits the delay.
- `Reach` does not include Edge. Edge purges run from a queue after the call returns.
- A custom Output Cache provider counts as shared. A custom Data Cache provider counts as local.

At startup the host logs a warning when a Data Cache instance uses a shared provider while Output Cache is in memory and no bus is registered.

`ICacheInvalidationObserver` receives exactly one before/after pair per public invalidation call. `InvalidateDomainsAsync` reports `CacheInvalidationKind.Domains`; inspect `result.Parts` in the after callback for individual domain, store, and cluster outcomes. Call `InvalidateDomainAsync` separately only when separate observer operations are intentional.

### Isolating concurrent entity reads

Successful invalidation evicts matching entries. A read that started before the invalidation may still hold the old value. Its caller receives that value, but it does not stay in the server caches:

- **Output Cache** does not store a response when one of its tags was invalidated while the response was prepared. If the invalidation arrives during the write, the tag is evicted again.
- **Data Cache** rejects such a value. FusionCache does this itself for values loaded within a request. The provider adds the same rule for refreshes that finish in the background and for HybridCache.

Requests that waited for the rejected response read the source themselves, so expect a few more source reads after a write.

The rule has limits:

- Output Cache and HybridCache follow the invalidations that reach the instance: its own calls and those delivered by the [HTTP bus](cluster-bus.md). When instances share a Redis Output Cache without the bus, a slow read on another instance can still store the old response.
- Eviction directly through `IOutputCacheStore` or the native cache API is not followed.
- Browsers and Edge can keep the old response that was already sent, up to its client or Edge TTL.
- FusionCache can lose an invalidation that coincides with its own check of the same tag ([known issue](https://github.com/ZiggyCreatures/FusionCache/issues/659)). After a background refresh ends, a very short moment before the value is stored also remains.

Use an entity revision when old values are not acceptable at all.

| What the application needs | What to use |
|---|---|
| Evict a product after a write | Call `InvalidateEntityAsync` after commit or use [EF Core invalidation](ef-core-invalidation.md). |
| Never serve the previous price to a new read, on any instance | Bind `AddEntityRevisionContract` to the product route and update the revision with the price. |
| Isolate an entire release of a catalog | Switch every host to a new domain `Version`. Readers using the new version use different keys for the whole domain. |

For frequently updated detail routes, register a named `AddEntityRevisionContract` and bind it with `.WithCacheIdentity(["GET", "HEAD"], "product-revision")`. See the [runnable registration and endpoint](../../samples/CacheOrchestrator.Sample/Program.cs). OC and DC share the revision while the domain, entity kind and resource ID stay unchanged. Switching any of them triggers another read, including after a missing revision. Both OC and HTTP DC include the revision and the contract name. A late fill under the old revision is always unreachable to readers that see the new one. Tag invalidation still helps reclaim entries.

- Use an authoritative revision that changes atomically with every relevant write, including deletion and recreation. All hosts need the same view. A stale replica, a local counter or a timestamp with insufficient precision can defeat this guarantee.
- The resolver runs even on OC hits. Prefer a cheap row version. Return null or blank to bypass both server caches when no revision is available. Exceptions propagate. The contract is a singleton, so resolve request-scoped services from the current context.
- The contract protects new server reads. An in-flight caller can still finish with the earlier value. Methods bound to a revision contract suppress automatic `Version` and `Resource` ETags even when Output Cache is off. The endpoint can set a representation-specific validator that changes with the revision. For immediate reads at the origin set `ClientCache.Cacheability` to `NoStore` and disable Edge.
- When one method needs multiple identity inputs, use a single custom contract that combines them. The revision helper occupies the method's identity binding.

### Tag formats (`CacheTags`)

| Tag | When applied |
|-----|----------------|
| `domain:{name}` | Every Output Cache policy entry and every Data Cache get-or-set entry |
| `entity:{domain}:{entityKind}:{resourceId}` | Data Cache when using `GetOrSetEntityAsync`; Output Cache when `resourceRouteKey` **and** `entityKind` are set on the policy |
| `entitykind:{domain}:{entityKind}` | Same writes, plus entries of collection endpoints; purge all entries of that kind with `InvalidateEntityKindAsync` |
| `entityset:{domain}:{entityKind}` | Collection endpoints (`entityKind` without a resource id) and the entity-set helpers; purge with `InvalidateEntitySetsAsync` |
| Custom | Your tags — purge with `InvalidateTagsAsync`. Edge responses do not carry them, so the result contains a warning when Edge is enabled. |

### Wiring entity tags

Identity is declared once on the endpoint. Data Cache and Output Cache share it; factories may add members, dependencies, and aliases through `EntityCache` or `EntitySet`.

```csharp
// Minimal API — detail
app.MapGet("/api/products/{id:int}", async (HttpContext http, int id, IDomainDataCache cache, CancellationToken cancellationToken) =>
{
    var product = await cache.GetOrSetEntityAsync(http, factory, cancellationToken);
    return product is null ? Results.NotFound() : Results.Ok(product);
})
.CacheOutputWithDomain("store", resourceRouteKey: "id", entityKind: "products");

// MVC
[CacheDomain("store", resourceRouteKey: "id", entityKind: "products")]
public class ProductsController : ControllerBase { }

// Collection (kind-scoped)
[CacheDomain("store", entityKind: "products")]
public async Task<ActionResult<IReadOnlyList<Product>>> List(...) { /* GetOrSetEntitySetAsync */ }
```

### Observers (audit / webhooks)

Register one or more `ICacheInvalidationObserver` implementations. They run in DI registration order on the **same process** that called the invalidator. Exceptions from observers are logged and **do not** fail local eviction. Exceptions from after-observers, including Edge queue timeouts, also appear in `Errors` without their exception messages. Later background delivery failures are visible in logs and metrics only.

For remote invalidations the [HTTP bus](cluster-bus.md) reports after-observer failures separately as `observerWarningCount` when local eviction succeeds. The sender logs the warning. Retrying the same command ID within the deduplication window returns the previous outcome without invoking the observer again.

Simple audit hook:

```csharp
public sealed class AuditInvalidationObserver : ICacheInvalidationObserver
{
    public ValueTask OnBeforeInvalidateAsync(CacheInvalidationContext context, CancellationToken cancellationToken)
    {
        // context.Kind, context.Scope, context.Tags
        return ValueTask.CompletedTask;
    }

    public ValueTask OnAfterInvalidateAsync(CacheInvalidationContext context, CacheInvalidationResult result, CancellationToken cancellationToken)
    {
        // result.Succeeded, result.Errors
        return ValueTask.CompletedTask;
    }
}

// Program.cs
builder.Services.AddSingleton<ICacheInvalidationObserver, AuditInvalidationObserver>();
```

Observers are **audit/webhooks on this process only**. Cross-instance purge is the [cluster bus](cluster-bus.md) or Redis Fusion backplane — see [Multi-instance invalidation](#multi-instance-invalidation).

### Implementation notes

The ASP.NET Core adapter overlaps up to eight Output Cache tag evictions per invalidation call. Cancellation stops new dispatches and waits for started calls. Errors retain tag order. If any calls were interrupted or skipped, `OutputSucceeded` is false and `Errors` ends the Output Cache section with a single count of interrupted and unstarted tags. Custom `IHttpCacheInvalidationSink` implementations are called serially. Pass a cancellation token with an overall time budget to cover all stores and peer calls. For large writes, compare targeted eviction with `EfCoreOnBulk.Kind` or a version change, accounting for the additional cold reads after broader eviction.

1. Normalize domain / resource id  
2. Resolve the Data Cache instance from domain options for domain and entity APIs
3. `IDataCacheProvider.InvalidateAsync` with the complete tag set and target instance
4. `IOutputCacheStore.EvictByTagAsync`  
5. Best-effort failures → warnings + `CacheInvalidationResult.Errors`  
6. Metrics `cache_orchestrator.invalidate` only when **both** layers succeed for that scope  
7. `InvalidateTagsAsync` fans out to **all** configured Data Cache instances

## When to use which

| Scenario | Approach |
|----------|----------|
| Scheduled content release (tiles, catalog cutover) | Bump `Version` |
| Admin updated one product | `InvalidateEntityAsync` |
| Purge whole domain | `InvalidateDomainAsync` |
| Purge several domains after deploy | `InvalidateDomainsAsync` |
| Emergency “everything for products is wrong” | Domain invalidate and/or Version bump |
| Custom multi-tag purge | `InvalidateTagsAsync` |
| Audit / Slack / webhook | `ICacheInvalidationObserver` |
| Multi-instance InMemory, need immediate purge everywhere | **CacheOrchestrator.HttpBus** or Redis backplane |
| Admin Version/TTL on all InMemory nodes | Bus + Admin `distribute: true` (or Admin Console App fan-out) |

---

## EF Core SaveChanges (`CacheOrchestrator.EFCore.Invalidation`)

After a successful `SaveChanges` the package calls the public invalidator (and the Bus, if configured). Mapping lives in code. Full guide: [ef-core-invalidation.md](ef-core-invalidation.md).

```csharp
builder.Services.AddCacheOrchestrator(builder.Configuration);
builder.Services.AddCacheOrchestratorEfCoreInvalidation(builder.Configuration);
builder.Services.AddDbContext<AppDbContext>((sp, opt) =>
{
    opt.UseSqlServer(cs);
    opt.AddCacheOrchestratorInvalidation(sp);
});
```

Map types in **code** (not appsettings): `[CacheEntity]`, Fluent `CacheInvalidate` on the EF model, or `Map<T>` at registration. Full guide: [ef-core-invalidation.md](ef-core-invalidation.md).

`ExecuteUpdate` / `ExecuteDelete` / `ExecuteInsert` do **not** go through `ChangeTracker`:

```csharp
await invalidator.InvalidateEntitiesAsync("store", "products", productIds);
// or, unknown / too many ids:
await invalidator.InvalidateEntityKindAsync("store", "products");
```

List/index endpoints tagged only `domain:{name}` are not refreshed by row invalidation.

---

## Multi-instance invalidation

### What the library does on one call

`ICacheOrchestratorInvalidator` always applies **locally** on the calling process. When **`CacheOrchestrator.HttpBus`** is registered and enabled, it then **publishes** an `InvalidateCommand` to peers (peers ApplyLocal only — no echo).

| Layer | Without Redis | With Redis (Output Cache store and/or Fusion L2 + backplane) |
|-------|---------------|-----------------------------------------------------|
| Data Cache L1 (Fusion memory) | Cleared only here (unless HttpBus peers apply too) | Cleared here; **other nodes** clear L1 via **backplane** |
| Fusion L2 | N/A or local only | Shared store purged |
| Output Cache | In-process only (unless HttpBus peers also apply the command) | Shared when the Output Cache provider is Redis |

For origin caches, without a distributed store, a backplane, or HttpBus, invalidation applies on the calling process only. The optional Edge integration below independently queues external invalidation.

When `CacheOrchestrator.Edge` is enabled for a domain, the initiating process also queues an external tag purge after local invalidation. HttpBus peers apply their local invalidation but do not enqueue duplicate edge requests. The built-in bounded queue coalesces and retries in memory; it is best-effort and can lose pending work on a crash. It drains during graceful host shutdown. See [Edge cache integration](../guide/edge.md).

An Edge-enabled domain is also purged when its `Version` changes. Changing `ClientCache:ScheduledUpdateUtc` does not purge Edge; subsequent origin responses calculate fresh TTL from the new schedule, while existing Edge objects retain their stored TTL until they expire or are invalidated independently. Other Edge and Client Cache setting changes are not policy-change purge triggers.

`CacheInvalidationResult.Succeeded` describes local Data Cache/Output Cache eviction, not successful Edge queueing or completed provider purge. Observe Edge metrics and logs separately.

Cluster **configuration** management (shared `appsettings.cache.json`, ConfigMap, env) does not fan out a physical L1/L2 purge. Each node independently applies the reloaded policy: OC/DC key-shaping changes select a new deterministic key generation, Version selects a new content generation, and enabled Edge domains are purged for Version or Edge-safety changes. Other settings affect new entries while existing entries keep their creation policy until expiration. See [configuration — change activation and invalidation](configuration.md#domain-setting-change-activation-and-invalidation) and [deployment — Shared configuration](deployment.md#shared-configuration-across-instances).

### Approaches

| Approach | Immediate purge on all nodes? | When to use |
|----------|-------------------------------|-------------|
| **1. Bump `Version` (shared config)** | No — new key space; old entries expire by TTL | Snapshot / catalog cutover; simplest multi-node story |
| **2. Redis Fusion L2 + backplane** (+ optional Redis Output Cache) | Yes for Fusion L1 through the backplane, plus shared L2 | **Recommended production multi-instance** |
| **3. CacheOrchestrator.HttpBus** (HTTP + Static / ServiceDiscovery) | Yes if every peer has receive endpoints | Multi-instance **InMemory**; also Version/TTL overlays via Admin `distribute`. Full guide: [cluster-bus.md](cluster-bus.md) |
| **4. Rolling restart of all instances** | Yes (cold process) | Emergency only |
| **5. Custom observer + external bus** | Yes if you implement it | Rare; prefer HttpBus package |

```text
Recommended multi-instance (immediate invalidation):

  Invalidate* on any node
       → local Output Cache / Data Cache
       → Redis L2 + pub/sub backplane
       → other nodes drop L1

Without Redis (optional Bus package):

  Invalidate* on node A
       → local purge on A
       → HttpClusterCommandBus → peers ApplyLocal
  Version/settings Admin with distribute:true → VersionBumpCommand / SettingsPatchCommand
```

### Approach 1 — Version + shared config (no bus)

1. Put domain `Version` in shared config ([deployment.md](deployment.md)).  
2. On cutover, set e.g. `"2026-08"` → `"2026-09"` once and deliver to all instances.  
3. New requests use new keys; old entries age out.

No need to call `InvalidateDomainAsync` on every machine for bulk content releases.

### Approach 2 — Redis backplane (library-supported)

Use `CacheOrchestrator.Redis`, `"Provider": "Redis"` for Fusion (and optionally Output Cache).  
`InvalidateDomainAsync` / entity / tags on **any** instance:

- removes tags from shared L2  
- publishes backplane messages so **other instances clear L1**

Details: [deployment.md](deployment.md), [backends.md](backends.md).

### Approach 3 — CacheOrchestrator.HttpBus (optional package)

Full reference: **[cluster-bus.md](cluster-bus.md)** (install, membership Static/ServiceDiscovery, commands, Admin Console App, metrics, security).

```bash
dotnet add package CacheOrchestrator.HttpBus
```

```csharp
using CacheOrchestrator.HttpBus;

builder.Services.AddCacheOrchestrator(builder.Configuration, o => o.AddHttpClusterBus());
app.UseCacheOrchestrator();
app.MapCacheOrchestratorHttpBus(); // independent of Admin
```

| Behaviour | Detail |
|-----------|--------|
| `Invalidate*` (app code) | Local apply + publish when bus enabled |
| Admin API mutations | `distribute: true` → peers; default is this process only |
| Peers | `POST …/cluster/apply` ApplyLocal only (anti-echo) |

Prefer Redis L2 and the backplane when instances share Fusion data. Use HttpBus when stores are in-memory and you still need commands on every node, including runtime Version and TTL overlays.

Application `ICacheInvalidationObserver` implementations are for **audit/webhooks only** — not a second cluster bus when HttpBus is registered. The Edge package's built-in observer is origin-aware and intentionally skips remote HttpBus application.

### Choosing an approach (multi-instance)

| Goal | Prefer |
|------|--------|
| Monthly data cutover, long TTL | Shared config **Version** bump ([deployment.md](deployment.md)) |
| Many nodes, shared cache, immediate purge | **Redis** L2 + backplane |
| InMemory only, invalidate everywhere | **CacheOrchestrator.HttpBus** |
| Runtime Version/TTL on all InMemory nodes | HttpBus + Admin `distribute: true` (or Admin Console App fan-out to each node) |
| Sticky sessions + TTL-only | Local invalidation may be enough |

## Related

- [Guide — topologies](../guide/topologies.md) — which approach across instances  
- [cache-keys.md](cache-keys.md) — keys vs tags, Version in key material  
- [domain-profiles.md](../guide/domain-profiles.md) — Snapshot vs Dynamic + config recipes  
- [deployment.md](deployment.md) — multi-instance topologies + shared configuration  
- [configuration.md](configuration.md) — Version, TTLs, and domain options  
- [Output Cache](output-cache.md) — tag stamping and `resourceRouteKey`  
- [Data Cache](data-cache.md) — entity keys and footprint tags  
- [backends.md](backends.md) — Redis L2 / backplane packages  
- [cluster-bus.md](cluster-bus.md) — optional multi-instance command bus  

