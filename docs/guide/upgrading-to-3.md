# Upgrading to 3.x

> [!IMPORTANT]
> **Upgrading from 1.x or 2.x to 3.x requires manual migration.** CacheOrchestrator 3.0 redesigned the public API, package structure and configuration. Review your code, settings and custom implementations before deploying. Applications on a v3 beta also need to review the [migration steps](#migrating-from-1x-2x-or-a-v3-beta).

## Moving from 3.1 to 3.2

Update all CacheOrchestrator packages together. Public types keep their 3.1 members. Both server caches start cold because the Data Cache prefix changes from `co3.1:` to `co3.2:` and Output Cache entries gain a new ETag.

### Check this first: values that depend on the host

**The Data Cache key no longer contains the request host.** If you select a tenant by host name, or a factory builds links from `Request.Host`, set this before you deploy:

```json
{
  "Cache": {
    "DomainDefaults": {
      "DataCache": { "VaryOnPublicAddress": true }
    }
  }
}
```

Without the setting, tenants on different hosts can share a cached value. A domain without an explicit setting logs one warning when a second host reads it.

### Other changed defaults

- **Data Cache key.** `Accept` and `Accept-Encoding` are also out of the default [Data Cache key](../reference/cache-keys.md#what-goes-into-the-hash). An explicit `VaryByAccept: true` keeps separating both caches. If a factory returns different data per media type, set `DataCache.VaryByAccept` to `true`.
- **ETags.** `Auto` now identifies the stored Output Cache response for every endpoint, including entity details and collections. In 3.1 a domain-only endpoint kept one ETag until the domain version changed, so a client could receive 304 for changed content. Clients download each response once more after the upgrade. For immutable snapshots that should keep one ETag per version, set `OutputCache.ETagMode` to `Version`.
- **Lists after EF Core writes.** A committed change of a mapped entity now also clears cached lists of its kind. In 3.1 a new row stayed missing from cached lists until the TTL expired. If you called `InvalidateEntityKindAsync` for that purpose, you can remove the call. To keep the 3.1 behavior, set `Cache:EFCore:Invalidation:InvalidateEntitySets` to `false`.
- **Invalidation results.** `CacheInvalidationResult` has two new properties. `Reach` tells whether other instances were covered and `Warnings` lists tags that had no effect on Edge. `Succeeded` keeps its meaning. A host with a shared Data Cache and an in-memory Output Cache without HttpBus now logs a warning at startup, because the other instances keep old responses until their TTL. The setup continues to work as before.
- **Short TTLs.** Default FusionCache jitter is now 10 % of the Data Cache TTL, at most 60 seconds. In 3.1 it was always up to 60 seconds, so data with a TTL of 2 seconds could live for a minute. An explicit `FusionCache.JitterSeconds` still applies as written.
- **Zero TTLs.** `DataCache.TtlSeconds: 0` and `OutputCache.TtlSeconds: 0` now turn that server cache off for the domain. Diagnostics report `off`.
- **Memory cache.** FusionCache no longer shares the application's `IMemoryCache`. A `SizeLimit` on that cache no longer breaks Data Cache writes. If you relied on it to clear or limit cached data, use [invalidation](../reference/invalidation.md) or `MaxMemoryEntries`.
- **Version changes at run time.** Changing a domain Version through the Admin API now removes the entries of the previous Version. In 3.1 they stayed until their TTL and could return after the Version was restored.
- **Reads during a write.** A read that started before an invalidation no longer leaves the old value in Output Cache, in HybridCache or after a background FusionCache refresh. See [concurrent reads](../reference/invalidation.md#isolating-concurrent-entity-reads).
- **Fail-safe values.** Output Cache and Edge no longer store a response built from a fail-safe value. In 3.1 a source that was slow for a moment after a write could leave the old response in these caches for their whole TTL. During a source outage such requests now reach Data Cache. See [Data Cache](../reference/data-cache.md).
- **Dependencies.** FusionCache is now 2.10.0. Its Redis backplane needs StackExchange.Redis 3.4, a new major version. Check your own code if it uses StackExchange.Redis directly. `CacheOrchestrator.HybridCache` now needs `Microsoft.Extensions.Caching.Hybrid` 10.11.1, also on .NET 8. Versions up to 10.3 can reject valid entries with several tags that come from a distributed cache, which causes extra source reads. If your project pins an older version, raise it.
- **Admin API and unknown domains.** Requests for a domain that the instance does not know now return 404 instead of 200. Add domains that are used only from code to `Cache:Domains`. See [Admin API](../reference/admin.md#important-endpoints).
- **Invalid configuration reload.** A mistake in a changed configuration no longer makes cached endpoints fail. The last valid configuration stays in use and an error is logged. See [configuration](../reference/configuration.md#invalid-configuration-while-the-application-runs).
- **Redis outages.** Requests no longer wait for an Output Cache in Redis that is down, and an in-memory Output Cache is cleared even when Redis delays the invalidation. See [backends](../reference/backends.md#when-redis-is-unavailable).
- **Cache identity contracts.** An unknown contract name now stops startup. In 3.1 the application started and the endpoint returned 500.

### Edge copies stored by 3.1

Lists that Cloudflare or Varnish stored before the upgrade do not carry the new tag for lists. Automatic clearing after EF Core writes does not reach them. Purge the affected domains once when all instances run 3.2, or let the Edge TTL expire.

### Admin Console in a container

The Admin Console has no login. From 3.2 it stops at startup when it listens on an address other than localhost, which includes every container. Compose files and `docker run` commands copied from earlier versions need one more line:

```yaml
environment:
  AdminConsole__AllowUnauthenticated: "true"
```

Set it only when the port is published on `127.0.0.1` or when an authenticating gateway is the only way in. If a proxy passes another host name to the Console, also list that name in `AllowedHosts`. See [who can open the Console](../../deploy/admin/README.md#who-can-open-the-console). `dotnet run` on localhost needs no change.

---

## Moving from 3.0 to 3.1

**Most 3.0 applications can keep their existing code and configuration.** Update all CacheOrchestrator packages together, run your usual tests and deploy.

3.1 retains the public types and member signatures from 3.0.0. Output Cache and Data Cache refill automatically under new [cache keys](../reference/cache-keys.md#data-cache-keys). The Data Cache prefix changes from `co3:` to `co3.1:`. You can keep your domain versions. Expect a temporary increase in origin traffic while the caches warm up.

### When to take an extra step

- **Diagnostic response header.** In 3.1 the default for `Cache:EmitDiagnosticsHeaders` changes from `true` to `false` in every environment. If tests, tools or clients rely on `X-CacheOrchestrator`, [enable it explicitly](../reference/observability.md#controlling-emission) on those hosts. Metrics, traces, Admin Console and caching policies keep working without the header.
- **Admin API.** An enabled API requires a nonblank `Cache:Admin:ApiKey` at startup. Only isolated development hosts should set `Cache:Admin:AllowUnauthenticated`. Console and HttpBus clients require direct URLs and no longer follow redirects. Keep HttpBus apply bodies within 1 MiB.
- **Authenticated caching.** Check [per-user variation](../reference/vary.md#authorization). An authentication signal with no usable user key now bypasses per-user caching. Partial bypass modes partition authenticated Data Cache reads by user. Use `RequireAllAuthClaims` for personalized data.
- **FusionCache.** Eager refresh now defaults to off. Set `FusionCache:EagerRefreshRatio` to `0.9` to restore the previous threshold only for factories that can run outside the request.
- **HybridCache across processes.** A peer can retain a [footprint marker in L1](../reference/data-cache.md#hybridcache-provider) until the local TTL expires even with shared L2. Deliver invalidations to every peer through HttpBus or use FusionCache with a backplane when that delay is unacceptable.
- **Edge.** The default queue admission timeout is two seconds per target. Check `CacheInvalidationResult.Errors` for observer failures and monitor delivery failures separately. See [delivery limits](edge.md#invalidation-and-delivery).

- **Rolling deployments or Edge caching.** Drain or isolate older hosts and purge affected Edge copies. Before rollback, invalidate the old pool or give it a fresh namespace.
- **Codes with leading zeroes.** If `004` and `4` are [different IDs](../reference/cache-keys.md#entity-keys-getorsetentityasync), bind a string and remove `:int` or `:long` from the ID parameter.
- **Entity ETags.** In 3.1 `Auto` omits generated ETags for entity details and collections. For immutable snapshots that need the old behavior, set `OutputCache.ETagMode` to `Version`.
- **Content-hash bindings.** Domain endpoints now send client `no-store`, suppress generated ETags and bypass Edge for body-bound methods. Expect cold Output Cache entries after the policy generation change. Purge older Edge copies when deploying and account for previously issued browser lifetimes.
- **MVC cache identity attributes.** Check inherited bindings for duplicates and register named contracts before startup.
- **Custom cache policies.** Review [vary names](../reference/vary.md#reserved-vary-names), [typed IDs](../reference/entity-footprint.md#typed-ids) and [response privacy](../reference/output-cache.md). URL-based Data Cache keys now include `PathBase` and preserve the order of repeated query values.
- **Administration.** Send scheduled updates with a UTC designator or offset. Check [Admin API](../reference/admin.md) settings and [metrics](../reference/observability.md) if you maintain custom clients or dashboards.

---

## Migrating from 1.x, 2.x or a v3 beta

CacheOrchestrator 3.0 introduced a new package and extension model. These earlier versions require manual migration. Review your application code, configuration and custom implementations using the sections below. Upgrade the application and satellite packages together and isolate older cache entries.

### Choose the application composition

Libraries target .NET 8 and .NET 10. Use a serviced .NET 10 runtime for production. The net8.0 asset remains available for compatibility with existing applications. Microsoft ended .NET 8 servicing on November 10, 2026. See the [.NET support policy](https://dotnet.microsoft.com/en-us/platform/support/policy/dotnet-core). Admin Console is a separate .NET 10 application. The [composition recipes](../how-to/composition.md) show complete registrations for web applications, HTTP-free workers, FusionCache, HybridCache, Redis and EF invalidation.

For .NET 8 application builds using the packaged identity analyzer, use .NET SDK 8.0.400 or newer with Roslyn 4.11 or newer. Package-consumer checks exercise the 8.0.4xx servicing line with C# 12 and the .NET 10 SDK with both target frameworks. Building this repository itself uses the SDK policy in `global.json`.

`CacheOrchestrator` is the web + FusionCache convenience package. For HybridCache, use the explicit ASP.NET Core composition with `AddHybridCache` and `AddCacheOrchestratorHybridCache`. Core owns HTTP-free `ICacheOrchestrator`; `IDomainDataCache` belongs to ASP.NET Core. HTTP policy is in `DomainHttpCacheOptions`, which contains the shared Core `DomainCacheOptions`.

Configure engines under `DataCacheInstances` and select them with `DataCache.Instance`. Keep provider-specific Fusion settings under `FusionCache`. Cache durations in JSON use integer `*Seconds` properties. Redis leaf extension methods are in the `CacheOrchestrator.Redis` namespace even when only the corresponding leaf package is installed.

### Changes visible to application code

| Area | 3.0 behavior and migration |
|------|---------------------------|
| HTTP identity | URL-derived Data Cache keys include the HTTP method. Explicit entity keys continue to describe the declared entity. Declare bindings for every method intentionally Output Cached. |
| Negotiation | Default Accept normalization is disabled. A configured normalization list canonicalizes only a single exact token without parameters. Multi-value headers, quality weights, wildcards and regional language variants retain their representation identity. |
| Response `Vary` | Configured non-secret varied headers are advertised even when absent on the current request. Verify compression middleware order and upstream cache policy with the application's formatters. |
| Request body hashing | Identity bypass at a size limit leaves the request body readable, including unknown-length bodies. Existing body size limits remain application policy. |
| Authentication | Opting into caching requires a stable user/tenant identity. A configured claim list defines the sharing boundary; a tenant claim alone permits sharing among that tenant's users. Claim types and values now use unambiguous length-prefixed `claims2:` material, changing keys from earlier betas. `Cache-Control: private` does not partition server caches. See [authenticated vary](../reference/vary.md). |
| Runtime snapshots | HTTP collections are copied, read-only `IReadOnlyList<T>` values. Fusion settings have init-only scalar properties. Initialize new values instead of mutating shared snapshots. Preserve null versus empty query allowlists. |
| Size configuration | Remove `FusionCache.MaxItemBytes`, including `0`, and the `fusionCache.maxItemBytes` runtime key. The setting never enforced bytes and has no replacement. Its size-limit capability and health field are removed. |
| Vary contexts | Replace `CacheVarySurface.Fusion` with `CacheVarySurface.DataCache`; the numeric value remains 1. The name applies to either data engine. |
| Settings catalog | Resolve `DomainSettingCatalog` from DI. Its read methods are instance members. `RegisterSection` now takes the host's `IServiceCollection`; register sections before building the provider. |
| Settings validation | Undefined enums, non-finite ratios, invalid inherited client minima and incompatible effective Fusion timeouts/fail-safe values are rejected before publication. A failed multi-package patch changes no section or revision. |
| EF invalidation | Successful saves in observed explicit or ambient transactions invalidate after commit. Rollback discards work. Register through the existing EF extension to obtain both interceptors; the package now depends on EF Core Relational. |

Fusion `HardTtlSeconds` caps base freshness, not the complete stale lifetime. Jitter and the fail-safe horizon are separate. A long `DataCache.TtlSeconds` requires a matching cap, and an enabled fail-safe horizon must cover the effective base duration. The [domain profiles](domain-profiles.md) include validated snapshot and CRUD configurations.

### Changes for custom implementations

Application consumers usually obtain interfaces through DI. Implementing an interface takes responsibility for the complete behavior below; recompiling a custom provider alone is not sufficient validation.

| Contract | Required implementation change |
|----------|--------------------------------|
| `IDataCacheProvider` | Implement `GetOrCreateWithTagsAsync`: publish each materialization with the final tags selected from its value. This includes eager and background factory completion. A second `SetAsync` after returning is unsafe. |
| `IDomainRuntimeOverrideStore` | Implement typed `GetSettings<T>` and atomic `Update`. Prepare a private copy, publish all sections and the revision together only after success, and advance revisions on clear. Sections must be immutable. |
| `IDomainSettingsPatchContributor` | Replace direct `Apply` mutation with `Prepare` and `Validate` using `DomainSettingsPatchContext`. Validate the complete effective state, including inherited values and changes supplied by other packages. |
| `IClusterCommandHandler` | Return `ClusterCommandResult`. Distinguish applied, already applied, ignored, rejected and failed execution. Do not acknowledge an incomplete local invalidation as successful delivery. |
| `IEdgeInvalidationProvider` | Implement `CaptureTarget`. Deliver using `request.Target`, including its original route and credentials, rather than resolving current configuration again. Capture performs no network I/O and runs outside the response path. |
| Custom Edge outbox | Persist the complete `EdgeInvalidationJob` target and copied tags. Respect provider/target format versions and batch only equal targets. The enqueue-only replacement owns its dispatcher. Protect stored credentials and retain old provider implementations until their jobs drain. |
| Key generators and request extensions | Use the current context-based key-generation contract and complete method/vary material. Never retain `HttpContext` or request-scoped dependencies for background factory completion. |

Low-level store `Update` is an advanced primitive: direct callers own effective-value validation and any resulting invalidation. Management and HttpBus perform coordinated validation and retain unfinished purge plans for retries. EF applications that commit through raw ADO.NET APIs outside EF's observable wrapper must explicitly invalidate after the actual commit. Crash-safe database-to-cache delivery requires an application outbox; see [EF transaction boundaries](../reference/ef-core-invalidation.md).

### Cache, wire and diagnostic compatibility

Cache keys, serialized provider envelopes, cluster messages and public CLR interfaces are separate contracts. The provider-key prefix (`co3:` in 3.0, `co3.1:` in 3.1 and `co3.2:` in 3.2), `coe1-` Edge tags, HttpBus protocol version 1 and Edge target format version 1 describe different formats. A matching prefix or wire version does not establish compatibility with older beta behavior.

Fusion footprint materializations assign tags before native publication. Hybrid footprint envelopes also contain a tagged validity-marker reference; readers must honor that marker. Do not share a data-cache namespace between older beta envelope readers and 3.0 readers. Ordinary and footprint APIs can share entries within the compatible 3.0 deployment.

HttpBus returns 400 for rejected commands and 503 for incomplete execution. Successful duplicate delivery is explicitly already applied. In-flight duplicates share completion, and failed commands can retry unfinished local invalidation without replaying an old settings mutation over newer state. This state is process-local and bounded by the deduplication window; the bus makes one attempt per peer and provides no durable exactly-once guarantee. See [cluster delivery](../reference/cluster-bus.md).

Admin Version and settings writes can return 503 with `localApplied=true` and `result.localInvalidationErrors` after a local observer or purge failure. Check `result.clusterPublish` for peer failures. Repair the failing layer and invalidate the domain explicitly. To retry a Version update, verify that `result.effective.version` is still current and reuse it. Omitting it generates a new stamp. Update custom clients that previously treated every non-200 response as proof that nothing changed.

Redis health probe names are now `redis:output-cache` and `redis:data-cache:{instance}`. Update dashboards that match the previous names. The removed size-limit health field must not be treated as an active capability. Existing schedule/header and metric semantics are documented in [observability](../reference/observability.md); schedule freshness also applies to enabled Edge caching.

### Deployment and rollback

The local Admin Console examples bind to loopback.

> [!IMPORTANT]
> For a shared Admin Console, provision the OIDC client, operator group and TLS certificate. Expose only the authenticated gateway. Verify that an operator can read and write and that a signed-in nonmember is denied. [Production deployment](../../deploy/admin/README.md#production-with-oidc)

1. Build and test the complete application against one 3.0 package set. Check custom implementations, formatter/compression behavior, authentication claims, entity footprints, transaction boundaries and Admin clients.
2. Allocate fresh origin cache namespaces. Changing `Cache:Namespace` changes derived defaults, but explicit `OutputCache.Namespace` and `DataCacheInstances:{name}:Namespace` must also be changed. Keep old and new HttpBus memberships/namespace scopes separate.
3. Warm the new deployment against current data. While both pools can serve writes, invalidate both pools through an application-owned bridge or quiesce writes during cutover; a new namespace does not propagate invalidation between versions.
4. Purge old Edge placements at cutover. Edge namespace changes affect tags, not the URL cache key, so they do not by themselves remove CDN objects. Preserve old credentials until pending purges finish. Browser caches require expiry, revalidation, or application-owned versioned URLs.
5. Route traffic to the new pool, verify origin/cache behavior, then drain the old pool. Graceful Edge shutdown attempts remaining batches until the host deadline; expired deadlines and process crashes can leave work undelivered. Observe queue failures and external purge completion.
6. Retain a tested rollback artifact and its configuration. Before routing back, purge or advance the old pool's cache generation against current data; its retained entries may have missed writes while it was inactive. Purge affected Edge placements again. Database/schema rollback is application-owned.

Do not use a shared live namespace as the rollback mechanism. Keep old cache data only for bounded cleanup after the rollback window, and keep control-plane credentials out of logs and release artifacts.

### Release acceptance

The repository's release gates cover both library TFMs, unit and Docker integration tests, all packaged libraries, and external package consumers including analyzer-positive and analyzer-negative cases. Passing those gates establishes the shipped contracts; it does not replace the application's load test, its own database transaction models, or verification against a live Edge account.

See the [release procedure](../contributor/releasing.md) for API baseline promotion, package versioning and publication. MinVer continues to derive versions from Git tags; creating a release tag and publishing packages are separate maintainer actions.
