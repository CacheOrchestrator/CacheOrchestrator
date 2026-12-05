# CacheOrchestrator.FusionCache.Redis

[**CacheOrchestrator**](https://github.com/CacheOrchestrator/CacheOrchestrator) is a multi-tier cache coordination and synchronized invalidation library for .NET.

This package registers **Redis** as FusionCache **L2** and **backplane** for named `DataCacheInstances`. Use it from web hosts or workers **without** referencing ASP.NET.

For Output Cache Redis only, use **CacheOrchestrator.AspNetCore.Redis**. For both surfaces, prefer the meta package **CacheOrchestrator.Redis**.

## Install

```bash
dotnet add package CacheOrchestrator.FusionCache.Redis --version 3.0.0
```

## Configuration

```json
{
  "Cache": {
    "DataCacheInstances": { "default": { "Provider": "Redis" } },
    "Redis": { "Configuration": "localhost:6379" },
    "Domains": {
      "catalog": {
        "Version": "1",
        "DataCache": { "TtlSeconds": 300 }
      }
    }
  }
}
```

Default connection: `Cache:Redis`. Override per instance: `Cache:DataCacheInstances:{name}:Redis`.

## Usage

In an HTTP-free worker, install Core, FusionCache, and this Redis backend:

```bash
dotnet add package CacheOrchestrator.Core --version 3.0.0
dotnet add package CacheOrchestrator.FusionCache --version 3.0.0
dotnet add package CacheOrchestrator.FusionCache.Redis --version 3.0.0
```

```csharp
builder.Services.AddCacheOrchestratorCore(builder.Configuration);
builder.Services.AddCacheOrchestratorFusionCache(builder.Configuration);
builder.Services.AddRedisFusionCacheBackend(builder.Configuration);
```

In an ASP.NET Core host, replace the Core registration with `CacheOrchestrator.AspNetCore`:

```csharp
builder.Services.AddCacheOrchestratorAspNetCore(builder.Configuration);
builder.Services.AddCacheOrchestratorFusionCache(builder.Configuration);
builder.Services.AddRedisFusionCacheBackend(builder.Configuration);
```

For Output Cache **and** Fusion Redis L2 in one reference, use `CacheOrchestrator.Redis`.

## Documentation

- [README](https://github.com/CacheOrchestrator/CacheOrchestrator/blob/main/README.md)
- [Documentation index](https://github.com/CacheOrchestrator/CacheOrchestrator/blob/main/docs/README.md)
- [Repository](https://github.com/CacheOrchestrator/CacheOrchestrator)

## License

MIT — [LICENSE.md](https://github.com/CacheOrchestrator/CacheOrchestrator/blob/main/LICENSE.md)
