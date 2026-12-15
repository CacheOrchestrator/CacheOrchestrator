# CacheOrchestrator.HybridCache

[**CacheOrchestrator**](https://github.com/CacheOrchestrator/CacheOrchestrator) is a multi-tier cache coordination and synchronized invalidation library for .NET.

This package registers Microsoft **HybridCache** as the **`IDataCacheProvider`**. It uses portable **`DataCache.TtlSeconds`** and the resolved Data Cache namespace. Fusion-specific options (fail-safe, hard TTL, factory timeouts) are not applied. HybridCache supports only `DataCacheInstances:default`; startup validation rejects named instances.

## Install

```bash
dotnet add package CacheOrchestrator.HybridCache
dotnet add package Microsoft.Extensions.Caching.Hybrid
```

## Configuration

```json
{
  "Cache": {
    "DataCacheInstances": { "default": { "Provider": "InMemory" } },
    "Domains": {
      "catalog": {
        "Version": "1",
        "DataCache": { "TtlSeconds": 300 }
      }
    }
  }
}
```

## Usage

In an ASP.NET Core host:

```bash
dotnet add package CacheOrchestrator.AspNetCore
dotnet add package CacheOrchestrator.HybridCache
dotnet add package Microsoft.Extensions.Caching.Hybrid
```

```csharp
builder.Services.AddHybridCache();
builder.Services.AddCacheOrchestratorAspNetCore(builder.Configuration);
builder.Services.AddCacheOrchestratorHybridCache();
```

Optional L2: configure HybridCache / `IDistributedCache` as usual (outside this package). Prefer **CacheOrchestrator.FusionCache** when you need fail-safe and the full Fusion surface.

Keys and tags are namespaced before they reach HybridCache, so applications can safely share a distributed store when their `Cache:Namespace` values differ.

In a multi-instance deployment, a shared L2 does not clear other instances' L1 entries. This includes footprint markers for dependencies and aliases. A peer can serve stale data until its local TTL expires. For prompt refresh, deliver invalidations to all peers via HttpBus and verify delivery, or use FusionCache with a backplane.

At startup the host warns when a distributed cache is present without an enabled bus and peer membership. A single instance needs no bus. For multiple instances, see [HybridCache with HttpBus](https://github.com/CacheOrchestrator/CacheOrchestrator/blob/main/docs/reference/data-cache.md#hybridcache-provider) for registration and delivery checks.

## Documentation

- [README](https://github.com/CacheOrchestrator/CacheOrchestrator/blob/main/README.md)
- [Documentation index](https://github.com/CacheOrchestrator/CacheOrchestrator/blob/main/docs/README.md)
- [Repository](https://github.com/CacheOrchestrator/CacheOrchestrator)

## License

MIT — [LICENSE.md](https://github.com/CacheOrchestrator/CacheOrchestrator/blob/main/LICENSE.md)
