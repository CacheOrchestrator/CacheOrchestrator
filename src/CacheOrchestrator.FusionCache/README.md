# CacheOrchestrator.FusionCache

[**CacheOrchestrator**](https://github.com/CacheOrchestrator/CacheOrchestrator) is a multi-tier cache coordination and synchronized invalidation library for .NET.

This package registers ZiggyCreatures **FusionCache** as the **`IDataCacheProvider`**. It wires named engines from `DataCacheInstances` and owns nested JSON **`FusionCache`** settings (hard TTL, fail-safe, factory timeouts, …). Portable TTL stays under **`DataCache`**.

## Install

```bash
dotnet add package CacheOrchestrator.FusionCache --version 3.0.0
```

## Configuration

```json
{
  "Cache": {
    "DataCacheInstances": { "default": { "Provider": "InMemory" } },
    "Domains": {
      "catalog": {
        "Version": "1",
        "DataCache": { "TtlSeconds": 300 },
        "FusionCache": {
          "HardTtlSeconds": 600,
          "FailSafeSeconds": 3600
        }
      }
    }
  }
}
```

## Usage

In an HTTP-free worker, pair it with Core:

```bash
dotnet add package CacheOrchestrator.Core --version 3.0.0
dotnet add package CacheOrchestrator.FusionCache --version 3.0.0
```

```csharp
builder.Services.AddCacheOrchestratorCore(builder.Configuration);
builder.Services.AddCacheOrchestratorFusionCache(builder.Configuration);
```

In an ASP.NET Core host, pair with `CacheOrchestrator.AspNetCore` for Output Cache and HTTP helpers:

```bash
dotnet add package CacheOrchestrator.AspNetCore --version 3.0.0
dotnet add package CacheOrchestrator.FusionCache --version 3.0.0
```

```csharp
builder.Services.AddCacheOrchestratorAspNetCore(builder.Configuration);
builder.Services.AddCacheOrchestratorFusionCache(builder.Configuration);
```

For a typical web app, the `CacheOrchestrator` meta package already includes `CacheOrchestrator.AspNetCore` and `CacheOrchestrator.FusionCache`.

## Documentation

- [README](https://github.com/CacheOrchestrator/CacheOrchestrator/blob/main/README.md)
- [Documentation index](https://github.com/CacheOrchestrator/CacheOrchestrator/blob/main/docs/README.md)
- [Repository](https://github.com/CacheOrchestrator/CacheOrchestrator)

## License

MIT — [LICENSE.md](https://github.com/CacheOrchestrator/CacheOrchestrator/blob/main/LICENSE.md)
