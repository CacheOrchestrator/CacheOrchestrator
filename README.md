<img src="docs/assets/logo-small.png" height="100" alt="CacheOrchestrator logo" />

# CacheOrchestrator

[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg?style=flat-square)](https://opensource.org/licenses/MIT)
[![.NET](https://img.shields.io/badge/.NET-8.0%20%7C%2010.0-blueviolet.svg?style=flat-square)](https://www.nuget.org/packages/CacheOrchestrator)
[![Build Status](https://img.shields.io/github/actions/workflow/status/CacheOrchestrator/CacheOrchestrator/build.yml?branch=main&style=flat-square)](https://github.com/CacheOrchestrator/CacheOrchestrator/actions)
[![NuGet](https://img.shields.io/nuget/vpre/CacheOrchestrator.svg?style=flat-square)](https://www.nuget.org/packages/CacheOrchestrator)

**CacheOrchestrator coordinates caching and invalidation across .NET applications.** Define a domain once, then apply its policies to endpoints. Each layer keeps its own lifetime.

<img src="docs/assets/drawing-01.svg" height="350" alt="A request passing through Client Cache, Edge Cache, Output Cache, and Data Cache" />

When a product price changes, one call can evict both the cached object and the HTTP responses tagged for that product. Optional Edge purges run asynchronously. Browsers keep existing copies until their freshness policy requires another request.

---

## Table of Contents

- [Why CacheOrchestrator](#why-cacheorchestrator)
- [Quick start](#quick-start)
- [Why domains](#why-domains)
- [Playground topology labs](#playground-topology-labs)
- [Packages and applications](#packages-and-applications)
- [Upgrading from 3.0 to 3.1](#upgrading-from-30-to-31)
- [Upgrading to 3.0](#upgrading-to-30)
- [Documentation](#documentation)

---

## Why CacheOrchestrator

- **One domain, four cache layers** — Define caching policy once per domain and coordinate Client Cache, Edge Cache, Output Cache, and Data Cache with independent lifetimes.

- **Coordinated invalidation** — Invalidate related entries in one call and check the outcome for each store and peer. For concurrent writes, see [how to isolate late reads](docs/reference/invalidation.md#isolating-concurrent-entity-reads).

- **Entity-aware caching** — Associate cached resources with logical entities and invalidate only the affected entries instead of flushing an entire domain.

- **Planned cache cutovers** — Change cache policies and versions through controlled domain generations, avoiding disruptive global cache flushes.

- **Distributed topologies** — Scale from a single in-memory instance to multi-instance deployments with shared caches and distributed invalidation.

- **Observable and extensible** — Expose cache and orchestration behavior through diagnostics and metrics, while keeping cache engines, transports, and integrations replaceable.

---

## Quick start

### Try it in one minute

The checkout uses .NET SDK 10.0.403 or a later patch in the same feature band (see [global.json](global.json)). For a new app without cloning, follow [Getting started](docs/guide/getting-started.md). To try the sample, run this from the repository root.

```bash
dotnet run --project samples/CacheOrchestrator.Minimal
```

In another terminal, test the endpoint:

```bash
curl -i http://localhost:5290/hello
curl -i http://localhost:5290/hello
```

The first response is an Output Cache miss (the sample waits about 200 ms). The second is a hit. Look at the `X-CacheOrchestrator` header: `oc=miss`, then `oc=hit`.

Sample notes: [samples/CacheOrchestrator.Minimal](samples/CacheOrchestrator.Minimal/README.md)

### Add it to your app

Install the `CacheOrchestrator` meta package (`CacheOrchestrator.AspNetCore` + `CacheOrchestrator.FusionCache`). The integer route helper below requires version 3.1 or later.

```bash
dotnet add package CacheOrchestrator
```

Configure a domain in `appsettings.json`:

```json
{
  "Cache": {
    "Namespace": "my-app",
    "OutputCache": { "Provider": "InMemory" },
    "DataCacheInstances": { "default": { "Provider": "InMemory" } },
    "Domains": {
      "promotions": {
        "Version": "1",
        "OutputCache": { "TtlSeconds": 120 },
        "ClientCache": { "Cacheability": "Public", "TtlSeconds": 60 }
      },
      "catalog": {
        "Version": "1",
        "DataCache": { "TtlSeconds": 300 },
        "OutputCache": { "TtlSeconds": 120, "ETagMode": "None" },
        "ClientCache": { "Cacheability": "Public", "TtlSeconds": 60 }
      }
    }
  }
}
```

Register the library in your `Program.cs`:

```csharp
builder.Services.AddCacheOrchestrator(builder.Configuration);

var app = builder.Build();
app.UseCacheOrchestrator();
```

Start with an Output Cache endpoint:

```csharp
app.MapGet("/api/promotions", () => new
{
    Title = "Summer sale",
    DiscountPercent = 20,
    GeneratedAtUtc = DateTimeOffset.UtcNow
})
.CacheOutputWithDomain("promotions");
```

Next, apply the `catalog` domain to a product endpoint. Declare entity identity once on the route (`entityKind` + `resourceRouteKey`); `IDomainDataCache` reuses the same domain policies:

```csharp
app.MapGet("/api/products/{id:int}", async (HttpContext http, int id, IDomainDataCache cache) =>
{
    // Caches the object and HTTP response, and applies Client Cache headers.
    var product = await cache.GetOrSetEntityAsync(http, token => LoadProductAsync(id, token));
    return product is null ? Results.NotFound() : Results.Json(product);
})
.CacheOutputWithDomain("catalog", entityKind: "products", resourceRouteKey: "id")
.WithIntegerEntityId<int>();
```

When that product changes, invalidate only that entity across Output Cache and Data Cache:

```csharp
app.MapPut("/api/products/{id:int}", async (int id, Product updatedProduct, ICacheOrchestratorInvalidator invalidator) =>
{
    await UpdateProductAsync(id, updatedProduct);
    using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    var result = await invalidator.InvalidateEntityAsync("catalog", "products", id, budget.Token);
    if (!result.Succeeded || result.ClusterPublish?.AllSucceeded == false)
        app.Logger.LogWarning("Product {Id} saved. Check cache invalidation for {Scope}", id, result.Scope);
    return Results.NoContent();
});
```

> **Note for Controllers & Class Libraries:**
> On a traditional controller, use the `[CacheDomain("catalog", "id", "products")]` attribute and inject `IDomainDataCache` in the same way. Class libraries can depend directly on `ICacheOrchestrator` from the Core package instead, using the exact same domain policies, without needing an `HttpContext`.

> **Tip for Entity Framework Core users:**
> For tracked changes saved through `SaveChanges`, the EF Core integration can eliminate manual invalidation.

See [samples/CacheOrchestrator.Sample](samples/CacheOrchestrator.Sample/README.md)
for a playground with TTLs, scheduling, and CRUD.

### Scale it with Redis

To add Redis-backed caching, install `CacheOrchestrator.Redis`, register its backends, and update the configuration. Your endpoint code stays completely **unchanged**.

Install the Redis meta package:

```bash
dotnet add package CacheOrchestrator.Redis
```

Register the library in your `Program.cs`:
```csharp
builder.Services.AddCacheOrchestrator(builder.Configuration, o => o.AddRedisBackend());
```

Merge these settings into `appsettings.json` to use Redis for Fusion Data Cache L2 and its backplane:

```json
{
  "Cache": {
    "OutputCache": { "Provider": "InMemory" },
    "DataCacheInstances": {
      "default": { "Provider": "Redis" }
    },
    "Redis": { "Configuration": "localhost:6379" }
  }
}
```

This keeps Output Cache in memory and moves the Fusion Data Cache L2 and backplane to Redis. Set `OutputCache:Provider` to `Redis` when instances should share complete HTTP responses as well.

---

## Why domains

A domain is a named set of cache rules: lifetimes, which layers to use, and how they are backed. For example, in a fleet tracking application, different types of data require different cache configurations:

- **Static mapping assets** may change once a year. Long Output Cache and Client Cache lifetimes are enough; Data Cache is optional.

- **Map tiles and batched datasets** change on a published schedule. Client and enabled Edge lifetimes can stay long during the calm period and automatically shorten as the cutover approaches. The [Client Cache Schedule](docs/guide/client-cache-schedule.md) coordinates that countdown without changing Output Cache or Data Cache TTLs.

- **Fleet telemetry** ages in minutes. A short lifetime, in-memory Output Cache, and a shared Redis Data Cache with a backplane keep several instances consistent.

- **Live vehicle positions** age in seconds. FusionCache locking and fail-safe stop a stampede when many callers miss at once; Output Cache stays off or very short.

The endpoint code is the same shape in every case. The domain is what differs.

Domains are the unit of configuration. Within a domain you can optionally use **entity identity** (`entityKind` + id, and related footprints) so per-entity keys and invalidation are possible.

---

## Playground topology labs

To try **multi-layer layouts** (Admin Console App, Prometheus, Redis L2, multiple instances, cluster bus, and Varnish Edge) without wiring Docker yourself, use the playground **topology labs** — one Compose command per stage.

The Admin Console has no operator login. Its API key authenticates calls to application instances. Follow the [deployment and access control guide](deploy/admin/README.md) before sharing the console.

```bash
docker compose -f samples/CacheOrchestrator.Sample/labs/compose/01-observability.yml up --build
```

Stages climb from a single in-memory playground to a dual Redis + HTTP bus architecture, then add a focused Varnish Edge exercise.

**Full guide & diagrams:** [samples/CacheOrchestrator.Sample/labs/README.md](samples/CacheOrchestrator.Sample/labs/README.md) — See what each stage teaches and how they evolve.

---

## Packages and applications

The library is **modular**. `CacheOrchestrator.Core` provides the foundational policies, `ICacheOrchestrator`, and the transport-independent Management API. From there, you can opt into specific packages to match your stack: Data Cache providers, ASP.NET Core, Redis, HttpBus, EF invalidation, and tag-native Edge cache integration. See the [Packages and composition](docs/guide/packages.md) guide to learn how to wire them together.

| Package | Purpose |
|---------|---------|
| [CacheOrchestrator](https://www.nuget.org/packages/CacheOrchestrator) | Meta package combining the ASP.NET Core host and the FusionCache Data Cache provider. |
| [CacheOrchestrator.Core](https://www.nuget.org/packages/CacheOrchestrator.Core) | HTTP-independent domain models, orchestration, invalidation, and management contracts. |
| [CacheOrchestrator.AspNetCore](https://www.nuget.org/packages/CacheOrchestrator.AspNetCore) | ASP.NET Core host for Output Cache, client Cache-Control, HTTP Data Cache helpers, and the Admin API. |
| [CacheOrchestrator.FusionCache](https://www.nuget.org/packages/CacheOrchestrator.FusionCache) | FusionCache Data Cache provider. |
| [CacheOrchestrator.HybridCache](https://www.nuget.org/packages/CacheOrchestrator.HybridCache) | HybridCache Data Cache provider. |
| [CacheOrchestrator.Redis](https://www.nuget.org/packages/CacheOrchestrator.Redis) | Meta package combining the Redis Output Cache store and the Redis L2 cache and backplane for FusionCache. |
| [CacheOrchestrator.AspNetCore.FusionCache](src/CacheOrchestrator.AspNetCore.FusionCache/README.md) | FusionCache Output Cache store for ASP.NET Core. [Available from source](docs/how-to/composition.md#fusioncache-output-store) pending its first NuGet release. |
| [CacheOrchestrator.AspNetCore.Redis](https://www.nuget.org/packages/CacheOrchestrator.AspNetCore.Redis) | Redis Output Cache store for ASP.NET Core. |
| [CacheOrchestrator.FusionCache.Redis](https://www.nuget.org/packages/CacheOrchestrator.FusionCache.Redis) | Redis L2 cache and backplane for the FusionCache Data Cache provider. |
| [CacheOrchestrator.HttpBus](https://www.nuget.org/packages/CacheOrchestrator.HttpBus) | HTTP cluster bus for distributing invalidations and domain configuration changes across instances. |
| [CacheOrchestrator.EFCore.Invalidation](https://www.nuget.org/packages/CacheOrchestrator.EFCore.Invalidation) | EF Core integration for invalidating entity tags after committed writes. |
| [CacheOrchestrator.Edge](https://www.nuget.org/packages/CacheOrchestrator.Edge) | Shared Edge Cache contracts, response metadata, and queued tag invalidation. |
| [CacheOrchestrator.Edge.Cloudflare](https://www.nuget.org/packages/CacheOrchestrator.Edge.Cloudflare) | Cloudflare Edge Cache provider for response tags, freshness headers, and tag purges. |
| [CacheOrchestrator.Edge.Varnish](https://www.nuget.org/packages/CacheOrchestrator.Edge.Varnish) | Varnish Edge Cache provider for xkey tags, TTL and grace metadata, and tag purges. |


| Application | Purpose |
|-------------|---------|
| [CacheOrchestrator.AdminConsole](src/CacheOrchestrator.AdminConsole/) | Standalone Admin Console App for live stats, domain configuration, triggering invalidations, and adjusting Versions or TTLs on the fly. Available as a Docker image. See [Admin Console README](src/CacheOrchestrator.AdminConsole/) · [Deploy Admin Console App](deploy/admin/README.md). |

---

## Upgrading from 3.0 to 3.1

Upgrade the packages together and plan for a cold Output Cache. A new key generation separates older responses. [Endpoint restrictions](docs/reference/output-cache.md) now prevent unsafe reuse of private responses, responses requiring immediate revalidation and responses with uncovered `Vary` headers. Applications contributing [reserved vary names](docs/reference/vary.md#reserved-vary-names) may also see cold Data Cache reads.

With the default privacy settings, an `Authorization` header keeps responses private even when server caching is explicitly allowed. Drain older hosts and purge affected Edge copies when tightening access. Browser copies retain their original lifetime.

Check the [Admin API reload rules](docs/reference/admin.md) before rotating keys. Update [invalidation dashboards](docs/reference/observability.md) to use the tag count and domain fields. For ordered filters and sorting, [repeated query values](docs/reference/cache-keys.md#tracking-query-parameters) now retain their order.

Existing API calls remain valid. Opt in to [integer entity IDs](docs/reference/cache-keys.md), [revision-aware reads](docs/reference/invalidation.md#isolating-concurrent-entity-reads), [required identity claims](docs/reference/vary.md) and [concurrent Edge delivery](docs/guide/edge.md) per use case.

## Upgrading to 3.0

> [!IMPORTANT]
> CacheOrchestrator v3 is a **full redesign**, not an incremental evolution of 1.x / 2.x. Previously published versions (v1.0.0 and v2.1.x) remain available for existing applications. v3 does not preserve API compatibility or offer a drop-in upgrade path; please treat it as a new architectural surface under the same name.
>
> **Upgrading from 2.x or an earlier v3 beta** requires manual adaptation. Start with [Upgrading to 3.0](docs/guide/upgrading-to-3.md). It explains package composition, breaking API and configuration changes, cache namespaces, deployment, and rollback. Existing configurations and custom implementations will require review.

---

## Documentation

- [Getting started](docs/guide/getting-started.md) — first endpoint, `X-CacheOrchestrator`, what to read next
- [Guide](docs/guide/README.md) — concepts, topologies, operations
- [Documentation index](docs/README.md) — configuration, keys, deployment, architecture
- [FAQ](docs/guide/faq.md) — common mistakes and limits
- [Comparison](docs/guide/comparison.md) — the usual stack versus CacheOrchestrator
- [CONTRIBUTING](CONTRIBUTING.md)
- [SECURITY](SECURITY.md)
- [LICENSE](LICENSE.md) (MIT)

