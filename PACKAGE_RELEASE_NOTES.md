CacheOrchestrator 3.1.0

Upgrade all packages together. Both Output Cache and Data Cache start cold. The Data Cache prefix changes from co3: to co3.1:. Review integer route IDs and entity ETags before rollout. Enabled Admin APIs require a key unless explicitly opened for isolated development. FusionCache eager refresh is now opt-in. Edge queue admission defaults to two seconds per target.

Upgrade guide: https://github.com/CacheOrchestrator/CacheOrchestrator/blob/v3.1.0/docs/guide/upgrading-to-3.md#moving-from-30-to-31

Full notes: https://github.com/CacheOrchestrator/CacheOrchestrator/releases/tag/v3.1.0
