<img src="docs/assets/logo-small.png" height="100" alt="CacheOrchestrator logo" />

# CacheOrchestrator

[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg?style=flat-square)](https://opensource.org/licenses/MIT)
[![.NET](https://img.shields.io/badge/.NET-8.0%20%7C%2010.0-blueviolet.svg?style=flat-square)](https://www.nuget.org/packages/CacheOrchestrator)
[![Build Status](https://img.shields.io/github/actions/workflow/status/CacheOrchestrator/CacheOrchestrator/build.yml?branch=main&style=flat-square)](https://github.com/CacheOrchestrator/CacheOrchestrator/actions)
[![NuGet](https://img.shields.io/nuget/vpre/CacheOrchestrator.svg?style=flat-square)](https://www.nuget.org/packages/CacheOrchestrator)

**CacheOrchestrator is a multi-tier cache coordination and synchronized invalidation library for .NET.**

**CacheOrchestrator** defines **Client Cache**, **Edge Cache**, **Output Cache**, and **Data Cache** policies through a **single domain** model. Each cache keeps its own responsibility, while the domain coordinates lifetimes, cache identity, and server-side invalidation.

<img src="docs/assets/drawing-01.svg" height="350" alt="A request passing through Client Cache, Edge Cache, Output Cache, and Data Cache" />

A request can pass through the following cache layers:

* **Client Cache (CC)** — prevents unnecessary requests from leaving the client.
* **Edge Cache (EC)** — serves the stored HTTP response from an edge node (a CDN or a reverse proxy) so the request need not hit your server.
* **Output Cache (OC)** — serves the stored HTTP response so the server endpoint need not run.
* **Data Cache (L1/L2)** — serves the stored object so the factory (your database or service) need not run.


In real-world applications, caching layers are often fragmented. You might have an in-memory Output Cache on one end, a Redis-backed Data Cache on the other, and optionally an Edge Cache—each operating with different TTLs. When these isolated layers aren't synchronized, they easily work against each other. CacheOrchestrator unifies them under a single domain model to coordinate their lifecycles and policies. This is especially critical for cache invalidation: clearing the Data Cache is pointless if the Output Cache or Edge Cache continues serving stale HTTP responses. CacheOrchestrator applies the same logical invalidation to Output Cache and Data Cache and, when the optional Edge integration is configured, queues a provider-specific tag purge. Edge delivery is asynchronous and best-effort; responses already cached by browsers remain subject to their client cache policy.

---

## Table of Contents

- [Why CacheOrchestrator](#why-cacheorchestrator)
- [Quick start](#quick-start)
- [Why domains](#why-domains)
- [Playground topology labs](#playground-topology-labs)
- [Packages and applications](#packages-and-applications)
- [Upgrading to 3.x](#upgrading-to-3x)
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

The first response is an Output Cache miss (the sample waits about 200 ms). The second is a hit. The sample enables `X-CacheOrchestrator` so you can see `oc=miss`, then `oc=hit`.

Sample notes: [samples/CacheOrchestrator.Minimal](samples/CacheOrchestrator.Minimal/README.md)

### Add it to your app

Install the `CacheOrchestrator` meta package (`CacheOrchestrator.AspNetCore` + `CacheOrchestrator.FusionCache`). The example uses the defaults in 3.1 and later.

```bash
dotnet add package CacheOrchestrator
```

Configure a domain in `appsettings.json`.

```json
{
  "Cache": {
    "EmitDiagnosticsHeaders": true,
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
        "OutputCache": { "TtlSeconds": 120 },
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
.CacheOutputWithDomain("catalog", entityKind: "products", resourceRouteKey: "id");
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
using CacheOrchestrator.DependencyInjection;
using CacheOrchestrator.Redis;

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
| [CacheOrchestrator.AspNetCore.FusionCache](src/CacheOrchestrator.AspNetCore.FusionCache/README.md) | FusionCache Output Cache store for ASP.NET Core. [Installation and configuration for 3.1](docs/how-to/composition.md#fusioncache-output-store). |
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

## Upgrading to 3.x

> [!IMPORTANT]
> CacheOrchestrator 3.x is a full redesign. Applications using 1.x, 2.x or a v3 beta require manual migration.

For [3.0 to 3.1](docs/guide/upgrading-to-3.md#moving-from-30-to-31), plan for cold reads in both Output Cache and Data Cache. All Data Cache keys move from `co3:` to `co3.1:`.

See the [3.x upgrade guide](docs/guide/upgrading-to-3.md) for version-specific changes, deployment steps and rollback guidance.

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

