# CacheOrchestrator.AspNetCore.FusionCache

[**CacheOrchestrator**](https://github.com/CacheOrchestrator/CacheOrchestrator) is a multi-tier cache coordination and synchronized invalidation library for .NET.

This package registers **FusionCache** as the ASP.NET Core **Output Cache** store. HTTP responses are stored in a named FusionCache instance. For application objects, use the **CacheOrchestrator.FusionCache** Data Cache provider.

## Install

Install the adapter from the same 3.1 release as the host. For a prerelease build, use the matching packages from your local feed.

```bash
dotnet add package CacheOrchestrator.AspNetCore.FusionCache
```

## Configuration

```json
{
  "Cache": {
    "OutputCache": { "Provider": "FusionCache" }
  }
}
```

## Usage

Register a named FusionCache instance for HTTP responses and pass its name to the backend registration.

```csharp
using CacheOrchestrator.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;

builder.Services.AddFusionCache("http-output");
builder.Services.AddCacheOrchestratorAspNetCore(builder.Configuration,
    options => options.AddFusionCacheOutputCacheBackend("http-output"));
```

Each domain supplies its Output Cache TTL and tags. Tag eviction goes directly to `RemoveByTagAsync` on the selected instance. When using the `CacheOrchestrator` meta package for Data Cache, pass the same callback to `AddCacheOrchestrator`.

## Documentation

- [FusionCache for Output Cache and Data Cache](https://github.com/CacheOrchestrator/CacheOrchestrator/blob/main/docs/how-to/composition.md#fusioncache-output-store)
- [Documentation index](https://github.com/CacheOrchestrator/CacheOrchestrator/blob/main/docs/README.md)
- [Repository](https://github.com/CacheOrchestrator/CacheOrchestrator)

## License

MIT — [LICENSE.md](https://github.com/CacheOrchestrator/CacheOrchestrator/blob/main/LICENSE.md)
