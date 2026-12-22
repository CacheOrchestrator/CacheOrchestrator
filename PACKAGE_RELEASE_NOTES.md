CacheOrchestrator 3.2.0

Cached lists stay current after EF Core saves. ETags identify the stored response, so clients no longer receive 304 for changed content. A read that runs during a write no longer leaves the old value in the server caches. Output Cache and Edge no longer store responses built from a fail-safe value. Invalidation results tell which instances were covered. Responses with many Edge tags allocate far less memory.

Upgrade all CacheOrchestrator packages together. Both server caches start cold. The Data Cache key no longer contains the request host, so applications that select a tenant by host must set DataCache.VaryOnPublicAddress first. CacheOrchestrator.Redis and CacheOrchestrator.FusionCache.Redis now use StackExchange.Redis 3. An Admin Console in a container needs AdminConsole__AllowUnauthenticated=true.

[Upgrade guide](https://github.com/CacheOrchestrator/CacheOrchestrator/blob/v3.2.0/docs/guide/upgrading-to-3.md#moving-from-31-to-32)

[Full release notes](https://github.com/CacheOrchestrator/CacheOrchestrator/releases/tag/v3.2.0)
