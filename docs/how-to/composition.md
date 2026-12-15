# Package composition

> **How-to** — install, register, and configure CacheOrchestrator by scenario.

Use packages from the same CacheOrchestrator release when combining them in a host. Place imports at the top of each file. The web excerpts assume the standard ASP.NET Core implicit usings and the [getting started pipeline](../guide/getting-started.md). Supply your own product types and loaders. The SQL Server excerpts also require `Microsoft.EntityFrameworkCore.SqlServer` matching your EF Core version. The examples show the packages, registration, and configuration for each stack.

The local web examples enable `Cache:EmitDiagnosticsHeaders` to show [cache outcomes](../reference/observability.md#controlling-emission). For development-only diagnostics, move that setting to `appsettings.Development.json`. The library leaves it off by default. Data-only endpoints without a domain response policy and HTTP-free workers do not emit response diagnostics.

Without `.CacheOutputWithDomain` / `[CacheDomain]`, the base Output Cache policy is `NoCache` — there is no Output Cache entry. EF mapping and SaveChanges rules: [EF Core invalidation](../reference/ef-core-invalidation.md).

Decision tables: [packages](../guide/packages.md) · [topologies](../guide/topologies.md).

## Table of Contents

- [1. Typical web app](#scenario-1)
- [2. FusionCache for Output Cache and Data Cache](#fusioncache-output-store)
- [3. Output Cache only](#scenario-2)
- [4. Data Cache only](#scenario-3)
- [5. Redis Data Cache L2](#scenario-4)
- [6. HybridCache](#scenario-5)
- [7. Class library + host](#scenario-6)
- [8. EF invalidation in a web app](#scenario-7)
- [9. EF in a library + web host](#scenario-8)
- [10. Edge cache: Cloudflare or Varnish](#scenario-9)

---
<a id="scenario-1"></a>
## 1. Typical web app

**Layers:** Output Cache, Data Cache (Fusion), Client Cache — all InMemory.

**Packages:** meta `CacheOrchestrator` (`CacheOrchestrator.AspNetCore` + `CacheOrchestrator.FusionCache`).

```bash
dotnet add package CacheOrchestrator
```

Alternatively install the two packages separately and call `AddCacheOrchestratorAspNetCore` then `AddCacheOrchestratorFusionCache`. Per-domain `OutputCache:Enabled` / `DataCache:Enabled` turn layers on or off without changing endpoint code (see also 3 / 4 for fewer packages).

**Registration**

```csharp
using CacheOrchestrator.DependencyInjection;

builder.Services.AddCacheOrchestrator(builder.Configuration);
```

**Config**

```json
{
  "Cache": {
    "EmitDiagnosticsHeaders": true,
    "OutputCache": { "Provider": "InMemory" },
    "DataCacheInstances": { "default": { "Provider": "InMemory" } },
    "Domains": {
      "catalog": {
        "Version": "1",
        "DataCache": { "Enabled": true, "TtlSeconds": 300 },
        "OutputCache": { "Enabled": true, "TtlSeconds": 60 },
        "ClientCache": { "Cacheability": "Public", "TtlSeconds": 30 }
      }
    }
  }
}
```

**Code**

```csharp
using CacheOrchestrator.DataCache;
using CacheOrchestrator.OutputCache;

app.MapGet("/api/products/{id:int}", async (HttpContext http, int id, IDomainDataCache cache) =>
{
    var product = await cache.GetOrSetAsync(http, cancellationToken => LoadProductAsync(id, cancellationToken));
    return Results.Json(product);
})
.CacheOutputWithDomain("catalog");
```

---

<a id="fusioncache-output-store"></a>
<a id="scenario-10"></a>
## 2. FusionCache for Output Cache and Data Cache

Use FusionCache to store both HTTP responses and application objects. The web host uses the `CacheOrchestrator` meta package for the data layer and `CacheOrchestrator.AspNetCore.FusionCache` for responses. Both instances use process-local memory in this example.

Install the adapter from the same 3.1 release as the host. For a prerelease build, use the matching packages from your local feed.

```bash
dotnet add package CacheOrchestrator
dotnet add package CacheOrchestrator.AspNetCore.FusionCache
```

Start with the [typical web app configuration](#scenario-1) and change `Cache:OutputCache:Provider` to `FusionCache`. Keep `Cache:DataCacheInstances:default:Provider` set to `InMemory` for the data instance. The catalog domain caches responses for 60 seconds and products for 300 seconds.

Register a dedicated FusionCache instance for HTTP responses. Pass its name to the backend registration.

```csharp
using CacheOrchestrator.DataCache;
using CacheOrchestrator.DependencyInjection;
using CacheOrchestrator.OutputCache;
using Microsoft.Extensions.DependencyInjection;

builder.Services.AddFusionCache("http-output");
builder.Services.AddCacheOrchestrator(builder.Configuration,
    options => options.AddFusionCacheOutputCacheBackend("http-output"));

var app = builder.Build();
app.UseCacheOrchestrator();
app.MapGet("/api/products/{id:int}", async (HttpContext http, int id, IDomainDataCache cache) =>
{
    var product = await cache.GetOrSetEntityAsync(http, cancellationToken => LoadProductAsync(id, cancellationToken));
    return Results.Json(product);
})
.CacheOutputWithDomain("catalog", resourceRouteKey: "id", entityKind: "products");
```

After updating product 42, call `await invalidator.InvalidateEntityAsync("catalog", "products", "42", cancellationToken)` through `ICacheOrchestratorInvalidator`. Both the response and the product carry the same entity tag. CO invalidates the product in the data instance and sends the tag to the Output Cache store. The store forwards it to `RemoveByTagAsync` on the named FusionCache instance. The next request for product 42 reloads the product and rebuilds the response, while other products stay cached. [Integration test](../../tests/CacheOrchestrator.IntegrationTests/OutputCaching/FusionOutputCacheTests.cs)

---

<a id="scenario-2"></a>
## 3. Output Cache only

**Layers:** Output Cache and Client Cache — InMemory. No Data Cache provider; the handler does not use `IDomainDataCache`.

**Packages:** `CacheOrchestrator.AspNetCore`.

```bash
dotnet add package CacheOrchestrator.AspNetCore
```

**Registration**

```csharp
using CacheOrchestrator.DependencyInjection;

builder.Services.AddCacheOrchestratorAspNetCore(builder.Configuration);
```

**Config**

```json
{
  "Cache": {
    "EmitDiagnosticsHeaders": true,
    "OutputCache": { "Provider": "InMemory" },
    "Domains": {
      "catalog": {
        "Version": "1",
        "OutputCache": { "Enabled": true, "TtlSeconds": 60 },
        "ClientCache": { "Cacheability": "Public", "TtlSeconds": 30 }
      }
    }
  }
}
```

**Code**

```csharp
using CacheOrchestrator.OutputCache;

app.MapGet("/api/products/{id:int}", async (int id, CancellationToken cancellationToken) =>
{
    var product = await LoadProductAsync(id, cancellationToken);
    return Results.Json(product);
})
.CacheOutputWithDomain("catalog");
```

---

<a id="scenario-3"></a>
## 4. Data Cache only

**Layers:** Data Cache (Fusion) via `IDomainDataCache`. No Output Cache on endpoints (base policy `NoCache`; do not use `.CacheOutputWithDomain`).

**Packages:** `CacheOrchestrator.AspNetCore` + `CacheOrchestrator.FusionCache` (not the meta package).

```bash
dotnet add package CacheOrchestrator.AspNetCore
dotnet add package CacheOrchestrator.FusionCache
```

**Registration**

```csharp
using CacheOrchestrator.DependencyInjection;

builder.Services.AddCacheOrchestratorAspNetCore(builder.Configuration);
builder.Services.AddCacheOrchestratorFusionCache(builder.Configuration);
```

**Config**

```json
{
  "Cache": {
    "DataCacheInstances": { "default": { "Provider": "InMemory" } },
    "Domains": {
      "catalog": {
        "Version": "1",
        "DataCache": { "Enabled": true, "TtlSeconds": 300 }
      }
    }
  }
}
```

**Code** — same `GetOrSetAsync` shape as 1; pass the domain because the route has no Output Cache domain metadata:

```csharp
using CacheOrchestrator.DataCache;

app.MapGet("/api/products/{id:int}", async (HttpContext http, int id, IDomainDataCache cache) =>
{
    var product = await cache.GetOrSetAsync(http, "catalog", cancellationToken => LoadProductAsync(id, cancellationToken));
    return Results.Json(product);
});
```

---

<a id="scenario-4"></a>
## 5. Redis Data Cache L2

**Layers:** Output Cache InMemory; Data Cache (Fusion) with Redis L2 and backplane; Client Cache as in 1.

**Packages:** `CacheOrchestrator` + `CacheOrchestrator.Redis`.

```bash
dotnet add package CacheOrchestrator
dotnet add package CacheOrchestrator.Redis
```

**Registration**

```csharp
using CacheOrchestrator.DependencyInjection;
using CacheOrchestrator.Redis;

builder.Services.AddCacheOrchestrator(builder.Configuration, options => options.AddRedisBackend());
```

**Config**

```json
{
  "Cache": {
    "EmitDiagnosticsHeaders": true,
    "OutputCache": { "Provider": "InMemory" },
    "DataCacheInstances": { "default": { "Provider": "Redis" } },
    "Redis": { "Configuration": "localhost:6379" },
    "Domains": {
      "catalog": {
        "Version": "1",
        "DataCache": { "Enabled": true, "TtlSeconds": 300 },
        "OutputCache": { "Enabled": true, "TtlSeconds": 60 },
        "ClientCache": { "Cacheability": "Public", "TtlSeconds": 30 }
      }
    }
  }
}
```

**Code** (same as 1)

```csharp
using CacheOrchestrator.DataCache;
using CacheOrchestrator.OutputCache;

app.MapGet("/api/products/{id:int}", async (HttpContext http, int id, IDomainDataCache cache) =>
{
    var product = await cache.GetOrSetAsync(http, cancellationToken => LoadProductAsync(id, cancellationToken));
    return Results.Json(product);
})
.CacheOutputWithDomain("catalog");
```

For Redis as the Output Cache store as well, set `"OutputCache": { "Provider": "Redis" }` (same packages and registration).

---

<a id="scenario-5"></a>
## 6. HybridCache

**Layers:** Output Cache and Client Cache — InMemory; Data Cache via Microsoft HybridCache.

**Packages:** `CacheOrchestrator.AspNetCore` + `CacheOrchestrator.HybridCache` (+ `Microsoft.Extensions.Caching.Hybrid`).

```bash
dotnet add package CacheOrchestrator.AspNetCore
dotnet add package CacheOrchestrator.HybridCache
dotnet add package Microsoft.Extensions.Caching.Hybrid
```

**Registration**

```csharp
using CacheOrchestrator.DependencyInjection;

builder.Services.AddHybridCache();
builder.Services.AddCacheOrchestratorAspNetCore(builder.Configuration);
builder.Services.AddCacheOrchestratorHybridCache();
```

**Config**

```json
{
  "Cache": {
    "EmitDiagnosticsHeaders": true,
    "OutputCache": { "Provider": "InMemory" },
    "DataCacheInstances": { "default": { "Provider": "InMemory" } },
    "Domains": {
      "catalog": {
        "Version": "1",
        "DataCache": { "Enabled": true, "TtlSeconds": 300 },
        "OutputCache": { "Enabled": true, "TtlSeconds": 60 },
        "ClientCache": { "Cacheability": "Public", "TtlSeconds": 30 }
      }
    }
  }
}
```

**Code** (same as 1)

```csharp
using CacheOrchestrator.DataCache;
using CacheOrchestrator.OutputCache;

app.MapGet("/api/products/{id:int}", async (HttpContext http, int id, IDomainDataCache cache) =>
{
    var product = await cache.GetOrSetAsync(http, cancellationToken => LoadProductAsync(id, cancellationToken));
    return Results.Json(product);
})
.CacheOutputWithDomain("catalog");
```

---

<a id="scenario-6"></a>
## 7. Class library + host

**Layers:** Library uses Core Data Cache (`ICacheOrchestrator`). Web host adds Output Cache and Client Cache; worker stays HTTP-free.

**Packages:** library `CacheOrchestrator.Core`; web host same as 1; worker `CacheOrchestrator.Core` + `CacheOrchestrator.FusionCache`.

**Library packages**

```bash
dotnet add package CacheOrchestrator.Core
```

**Library**

```csharp
using CacheOrchestrator.Orchestration;

public sealed class CatalogService(ICacheOrchestrator cache)
{
    public ValueTask<ProductDto?> GetProductAsync(CacheDomainContext cacheDomain, int id, CancellationToken cancellationToken) =>
        cache.GetOrCreateAsync(cacheDomain, logicalKey: $"product:{id}", async factoryCancellationToken => await LoadProductAsync(id, factoryCancellationToken), cancellationToken);
}
```

**Host packages** (web — same as 1)

```bash
dotnet add package CacheOrchestrator
```

**Registration** (web host)

```csharp
using CacheOrchestrator.DependencyInjection;

builder.Services.AddCacheOrchestrator(builder.Configuration);
builder.Services.AddScoped<CatalogService>();
```

**Config** (same shape as 1)

```json
{
  "Cache": {
    "EmitDiagnosticsHeaders": true,
    "OutputCache": { "Provider": "InMemory" },
    "DataCacheInstances": { "default": { "Provider": "InMemory" } },
    "Domains": {
      "catalog": {
        "Version": "1",
        "DataCache": { "Enabled": true, "TtlSeconds": 300 },
        "OutputCache": { "Enabled": true, "TtlSeconds": 60 },
        "ClientCache": { "Cacheability": "Public", "TtlSeconds": 30 }
      }
    }
  }
}
```

**Code** (static domain)

```csharp
using CacheOrchestrator.Orchestration;
using CacheOrchestrator.OutputCache;

var catalogDomain = new CacheDomainContext("catalog");

app.MapGet("/api/products/{id:int}", async (int id, CatalogService catalog, CancellationToken cancellationToken) =>
{
    var product = await catalog.GetProductAsync(catalogDomain, id, cancellationToken);
    return Results.Json(product);
})
.CacheOutputWithDomain(catalogDomain.Domain);
```

**Code** (per-request domain name — same library; see [Output Cache — domain name templates](../reference/output-cache.md#domain-name-templates))

```csharp
using CacheOrchestrator.Orchestration;
using CacheOrchestrator.OutputCache;

CacheDomainContext CatalogDomain(HttpContext http) => new($"tenant-{http.Request.RouteValues["tenant"]}");

app.MapGet("/t/{tenant}/products/{id:int}", async (HttpContext http, int id, CatalogService catalog, CancellationToken cancellationToken) =>
{
    var product = await catalog.GetProductAsync(CatalogDomain(http), id, cancellationToken);
    return Results.Json(product);
})
.CacheOutputWithDomain(http => CatalogDomain(http).Domain);
```

**Worker** (same library)

```bash
dotnet add package CacheOrchestrator.Core
dotnet add package CacheOrchestrator.FusionCache
```

```csharp
using CacheOrchestrator.DependencyInjection;
using CacheOrchestrator.Orchestration;

builder.Services.AddCacheOrchestratorCore(builder.Configuration);
builder.Services.AddCacheOrchestratorFusionCache(builder.Configuration);
builder.Services.AddScoped<CatalogService>();

var domain = new CacheDomainContext($"tenant-{job.TenantId}");
await catalog.GetProductAsync(domain, job.ProductId, cancellationToken);
```

This composition is HTTP-free. `AddCacheOrchestratorCore` registers domain options, `ICacheOrchestrator`, invalidation, and cluster contracts; FusionCache supplies `IDataCacheProvider`. The worker has no middleware or endpoint setup.

---

<a id="scenario-7"></a>
## 8. EF invalidation in a web app

**Layers:** Same as 1, plus SaveChanges → automatic entity tag purge. Domain and `entityKind` on the GET must match the EF mapping (`[CacheEntity]`, Fluent `CacheInvalidate`, or `Map<T>`). Details: [ef-core-invalidation.md](../reference/ef-core-invalidation.md).

**Packages:** `CacheOrchestrator` + `CacheOrchestrator.EFCore.Invalidation`.

```bash
dotnet add package CacheOrchestrator
dotnet add package CacheOrchestrator.EFCore.Invalidation
```

**Registration**

```csharp
using CacheOrchestrator.DependencyInjection;
using CacheOrchestrator.EFCore;
using Microsoft.EntityFrameworkCore;

builder.Services.AddCacheOrchestrator(builder.Configuration);
builder.Services.AddCacheOrchestratorEfCoreInvalidation(builder.Configuration);

builder.Services.AddDbContextFactory<AppDbContext>((services, options) =>
{
    options.UseSqlServer(connectionString);
    options.AddCacheOrchestratorInvalidation(services);
});
```

**Config** (same shape as 1)

```json
{
  "Cache": {
    "EmitDiagnosticsHeaders": true,
    "OutputCache": { "Provider": "InMemory" },
    "DataCacheInstances": { "default": { "Provider": "InMemory" } },
    "Domains": {
      "catalog": {
        "Version": "1",
        "DataCache": { "Enabled": true, "TtlSeconds": 300 },
        "OutputCache": { "Enabled": true, "TtlSeconds": 60 },
        "ClientCache": { "Cacheability": "Public", "TtlSeconds": 30 }
      }
    }
  }
}
```

**Code**

```csharp
using CacheOrchestrator.EFCore;

[CacheEntity("catalog", "products")]
public class Product { public int Id { get; set; } public decimal Price { get; set; } }
```

In `Program.cs`, the read factory owns its context so it can safely finish after a timeout.

```csharp
using CacheOrchestrator.DataCache;
using CacheOrchestrator.OutputCache;
using Microsoft.EntityFrameworkCore;

app.MapGet("/api/products/{id:int}", async (HttpContext http, int id, IDomainDataCache cache, IDbContextFactory<AppDbContext> contexts) =>
{
    var product = await cache.GetOrSetEntityAsync(http, async cancellationToken =>
    {
        await using var readDb = await contexts.CreateDbContextAsync(cancellationToken);
        Product? productEntity = await readDb.Products.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        return productEntity is null ? null : new ProductDto(productEntity.Id, productEntity.Price);
    });
    return product is null ? Results.NotFound() : Results.Json(product);
})
.CacheOutputWithDomain("catalog", resourceRouteKey: "id", entityKind: "products");

app.MapPut("/api/products/{id:int}", async (int id, UpdatePriceBody body, AppDbContext db, CancellationToken cancellationToken) =>
{
    Product product = await db.Products.SingleAsync(x => x.Id == id, cancellationToken);
    product.Price = body.Price;
    await db.SaveChangesAsync(cancellationToken); // invalidation follows the owning transaction's commit
    return Results.NoContent();
});
```

---

<a id="scenario-8"></a>
## 9. EF in a library + web host

**Layers:** Library owns DbContext and Core Data Cache reads/writes; web host adds Output Cache, Client Cache, and the EF interceptor. Keep the same domain / `entityKind` in mapping, `CacheDomainContext`, and `.CacheOutputWithDomain`.

**Packages:** library `CacheOrchestrator.Core` + `CacheOrchestrator.EFCore.Invalidation` (+ EF Core); host same as 1 plus EF invalidation registration.

**Library packages**

```bash
dotnet add package CacheOrchestrator.Core
dotnet add package CacheOrchestrator.EFCore.Invalidation
dotnet add package Microsoft.EntityFrameworkCore
```

**Library**

```csharp
using CacheOrchestrator.EFCore;
using CacheOrchestrator.Orchestration;
using Microsoft.EntityFrameworkCore;

[CacheEntity("catalog", "products")]
public class Product { public int Id { get; set; } public decimal Price { get; set; } }

public sealed class CatalogService(ICacheOrchestrator cache, IDbContextFactory<AppDbContext> contexts)
{
    public ValueTask<ProductDto?> GetProductAsync(CacheDomainContext cacheDomain, int id, CancellationToken cancellationToken) =>
        cache.GetOrCreateEntityAsync(cacheDomain, logicalKey: $"product:{id}", resourceId: id, async factoryCancellationToken =>
            {
                await using var readDb = await contexts.CreateDbContextAsync(factoryCancellationToken);
                Product? productEntity = await readDb.Products.AsNoTracking()
                    .FirstOrDefaultAsync(x => x.Id == id, factoryCancellationToken);
                return productEntity is null ? null : new ProductDto(productEntity.Id, productEntity.Price);
            },
            defaultEntityKind: "products",
            cancellationToken);

    public async Task UpdatePriceAsync(int id, decimal price, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        Product product = await db.Products.SingleAsync(x => x.Id == id, cancellationToken);
        product.Price = price;
        await db.SaveChangesAsync(cancellationToken);
    }
}
```

Map the entity in the library model (or let the host call `Map<Product>`):

```csharp
using CacheOrchestrator.EFCore;

modelBuilder.Entity<Product>().CacheInvalidate("catalog", "products");
```

**Host packages**

```bash
dotnet add package CacheOrchestrator
dotnet add package CacheOrchestrator.EFCore.Invalidation
```

**Registration**

```csharp
using CacheOrchestrator.DependencyInjection;
using CacheOrchestrator.EFCore;
using Microsoft.EntityFrameworkCore;

builder.Services.AddCacheOrchestrator(builder.Configuration);
builder.Services.AddCacheOrchestratorEfCoreInvalidation(builder.Configuration);
builder.Services.AddDbContextFactory<AppDbContext>((services, options) =>
{
    options.UseSqlServer(connectionString);
    options.AddCacheOrchestratorInvalidation(services);
});
builder.Services.AddScoped<CatalogService>();
```

**Config** (same shape as 1 / 7)

```json
{
  "Cache": {
    "EmitDiagnosticsHeaders": true,
    "OutputCache": { "Provider": "InMemory" },
    "DataCacheInstances": { "default": { "Provider": "InMemory" } },
    "Domains": {
      "catalog": {
        "Version": "1",
        "DataCache": { "Enabled": true, "TtlSeconds": 300 },
        "OutputCache": { "Enabled": true, "TtlSeconds": 60 },
        "ClientCache": { "Cacheability": "Public", "TtlSeconds": 30 }
      }
    }
  }
}
```

**Code**

```csharp
using CacheOrchestrator.Orchestration;
using CacheOrchestrator.OutputCache;

var catalogDomain = new CacheDomainContext("catalog", entityKind: "products");

app.MapGet("/api/products/{id:int}", async (int id, CatalogService catalog, CancellationToken cancellationToken) =>
{
    var product = await catalog.GetProductAsync(catalogDomain, id, cancellationToken);
    return product is null ? Results.NotFound() : Results.Json(product);
})
.CacheOutputWithDomain(catalogDomain.Domain, resourceRouteKey: "id", entityKind: "products");

app.MapPut("/api/products/{id:int}", async (int id, UpdatePriceBody body, CatalogService catalog, CancellationToken cancellationToken) =>
{
    await catalog.UpdatePriceAsync(id, body.Price, cancellationToken);
    return Results.NoContent();
});
```

---

<a id="scenario-9"></a>
## 10. Edge cache: Cloudflare or Varnish

**Layers:** your existing web composition plus Cloudflare edge freshness and tag invalidation.

**Packages:** the normal web host package plus `CacheOrchestrator.Edge.Cloudflare` (which brings the neutral Edge package transitively).

```bash
dotnet add package CacheOrchestrator
dotnet add package CacheOrchestrator.Edge.Cloudflare
```

**Registration**

```csharp
using CacheOrchestrator.DependencyInjection;
using CacheOrchestrator.Edge.Cloudflare;
using CacheOrchestrator.Edge.DependencyInjection;

builder.Services.AddCacheOrchestrator(builder.Configuration);
builder.Services.AddCacheOrchestratorEdge(
    builder.Configuration,
    edge => edge.AddCloudflare());
```

**Config**

```json
{
  "Cache": {
    "Namespace": "my-app-production",
    "EdgeInstances": {
      "edge": {
        "Provider": "Cloudflare",
        "Cloudflare": {
          "ZoneId": "from-secret-configuration",
          "ApiToken": "from-secret-configuration"
        }
      }
    },
    "DomainDefaults": {
      "Edge": { "Enabled": false, "Instance": "edge", "TtlSeconds": 300 }
    },
    "Domains": {
      "catalog": {
        "OutputCache": { "Enabled": true, "TtlSeconds": 60 },
        "ClientCache": { "Cacheability": "Public", "TtlSeconds": 30 },
        "Edge": {
          "Enabled": true,
          "TtlSeconds": 600,
          "StaleWhileRevalidateSeconds": 30,
          "StaleIfErrorSeconds": 300
        }
      }
    }
  }
}
```

Endpoint identity, footprints, EF invalidation, and explicit `Invalidate*Async` calls automatically drive the edge tags and purge queue. Keep credentials in environment variables or a secret provider. Full behavior and delivery guarantees: [Edge cache integration](../guide/edge.md).

For Varnish, install `CacheOrchestrator.Edge.Varnish`, call `edge.AddVarnish()`, and configure the protected xkey endpoint:

```json
{
  "Cache": {
    "EdgeInstances": {
      "edge": {
        "Provider": "Varnish",
        "Varnish": {
          "PurgeUrl": "http://varnish-internal/cache-orchestrator/purge"
        }
      }
    }
  }
}
```

The required `xkey` VMOD and VCL are in the [Edge cache guide](../guide/edge.md#varnish-vcl-contract). Varnish supports `TtlSeconds` and `StaleWhileRevalidateSeconds`; use Cloudflare when the domain also requires the portable `StaleIfErrorSeconds` contract.

---

## Related

- [Packages](../guide/packages.md) — which package to choose for your stack
- [Topologies](../guide/topologies.md) — InMemory, Redis, HttpBus, and when to combine them
- [Configuration](../reference/configuration.md) — `Cache` schema, defaults, and ownership
- [Output Cache](../reference/output-cache.md) — domain binding, including domain name templates
- [Data Cache](../reference/data-cache.md) — `IDomainDataCache`, providers, and domain resolution
- [EF Core invalidation](../reference/ef-core-invalidation.md) — SaveChanges mapping and purge rules
- [Root README — Packages and applications](../../README.md#packages-and-applications) — NuGet catalog and Admin Console App
