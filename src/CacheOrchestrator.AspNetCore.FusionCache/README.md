# CacheOrchestrator.AspNetCore.FusionCache

[**CacheOrchestrator**](https://github.com/CacheOrchestrator/CacheOrchestrator) is a multi-tier cache coordination and synchronized invalidation library for .NET.

This package registers **FusionCache** as the ASP.NET Core **Output Cache** store. HTTP responses are stored in a named FusionCache instance. For application objects, use the **CacheOrchestrator.FusionCache** Data Cache provider.

## Install

> **Available from source.** The first NuGet release of `CacheOrchestrator.AspNetCore.FusionCache` is pending. Use a checkout containing the adapter.

Run this command from the web project directory, replacing `<repo>` with the checkout path.

```bash
dotnet add reference "<repo>/src/CacheOrchestrator.AspNetCore.FusionCache/CacheOrchestrator.AspNetCore.FusionCache.csproj"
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
