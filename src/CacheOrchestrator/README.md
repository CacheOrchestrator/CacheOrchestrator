# CacheOrchestrator

[**CacheOrchestrator**](https://github.com/CacheOrchestrator/CacheOrchestrator) coordinates cache policies and invalidation across .NET applications.

This **meta** package is the usual starting point for web apps: it includes **`CacheOrchestrator.AspNetCore`** + **`CacheOrchestrator.FusionCache`**.

Targets **.NET 8** and **.NET 10**.

## Install

```bash
dotnet add package CacheOrchestrator
```

## Configuration

```json
{
  "Cache": {
    "OutputCache": { "Provider": "InMemory" },
    "DataCacheInstances": { "default": { "Provider": "InMemory" } },
    "Domains": {
      "catalog": {
        "Version": "1",
        "DataCache": { "TtlSeconds": 300 },
        "OutputCache": { "TtlSeconds": 60, "ETagMode": "None" },
        "ClientCache": { "Cacheability": "Public", "TtlSeconds": 30, "TtlMinSeconds": 30 }
      }
    }
  }
}
```

## Usage

```csharp
using CacheOrchestrator.DataCache;
using CacheOrchestrator.DependencyInjection;
using CacheOrchestrator.OutputCache;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddCacheOrchestrator(builder.Configuration);

var app = builder.Build();
app.UseCacheOrchestrator();

app.MapGet("/api/products/{id:int}", async (HttpContext http, int id, IDomainDataCache cache) =>
{
    var data = await cache.GetOrSetEntityAsync(http, token => LoadProductAsync(id, token));
    return Results.Json(data);
})
.CacheOutputWithDomain("catalog", entityKind: "products", resourceRouteKey: "id")
.WithIntegerEntityId<int>();

app.Run();
```

Supply your own `LoadProductAsync` method. See the [complete product read and update example](https://github.com/CacheOrchestrator/CacheOrchestrator/blob/main/docs/guide/getting-started.md) for a runnable application and post-write invalidation.

More layouts (Redis, Hybrid, libraries, EF): [packages.md](https://github.com/CacheOrchestrator/CacheOrchestrator/blob/main/docs/guide/packages.md) · [composition how-to](https://github.com/CacheOrchestrator/CacheOrchestrator/blob/main/docs/how-to/composition.md).

## Documentation

- [README](https://github.com/CacheOrchestrator/CacheOrchestrator/blob/main/README.md)
- [Documentation index](https://github.com/CacheOrchestrator/CacheOrchestrator/blob/main/docs/README.md)
- [Repository](https://github.com/CacheOrchestrator/CacheOrchestrator)

## License

MIT — [LICENSE.md](https://github.com/CacheOrchestrator/CacheOrchestrator/blob/main/LICENSE.md)
