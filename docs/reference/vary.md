# Domain vary dimensions

> **Reference** — shared vary dimensions for Output Cache and Data Cache (query, headers, auth, contributors).

CacheOrchestrator shares one **vary model** between **Output Cache** and **FusionCache** (where it makes sense). Built-in toggles and allowlists live on the domain; apps can add small custom dimensions via `ICacheVaryContributor` without replacing `IDomainKeyGenerator`.

**Endpoint cache identity** (`.WithCacheIdentity` / `[CacheIdentity]`, content-hash helpers) is **not** domain vary configuration. It is a per-endpoint, per-method binding that can add `co-id:*` material to Output Cache `VaryByValues` and Data Cache keys. See [endpoint cache identity](cache-identity.md) and [cache keys](cache-keys.md).

See also: [cache-keys.md](cache-keys.md), [Output Cache](output-cache.md), [configuration.md](configuration.md).

Admin Console App **Operations → Patch settings** can change these at runtime (bool / enum / numbers and comma-separated string lists). Playground domain **`vary-demo`** (`GET /api/vary-demo`) exercises Accept + `?lang=` allowlisting.

## Table of Contents

- [Built-in settings](#built-in-settings)
- [Authorization](#authorization)
- [Custom vary (`ICacheVaryContributor`)](#custom-vary-icachevarycontributor)
- [Security checklist](#security-checklist)

## Built-in settings

All under `Cache:Domains:{name}:` (and `DomainDefaults`).

| Setting | Default | Output Cache | Data Cache | Notes |
|---------|---------|--------------|------------|-------|
| `VaryByAccept` | `true` | ✓ | if set explicitly | Separates negotiated representations such as JSON and XML. The Data Cache follows only an explicit value; `DataCache.VaryByAccept` overrides it. Disable it only when the endpoint always produces the same representation. |
| `AcceptNormalizationList` | `null` | normalize | normalize | Canonical spellings for single, parameter-free tokens. Default is raw `Accept` (no list). Composite headers, quality factors, wildcards, and parameters remain intact. |
| `VaryByAcceptLanguage` | `false` | ✓ | ✓ | Locale. Stays off — most JSON APIs are language-agnostic; enabling fragments the cache. |
| `AcceptLanguageNormalizationList` | `null` | normalize | normalize | Canonical spellings, e.g. `en`, `sl`, when you opt into language vary. Regional subtags and composite preferences remain distinct. |
| `VaryByHeaders` | `null` | ✓ | ✓ | Case-insensitive names; sensitive values hashed. Never auto-fill. Configured non-secret names are advertised in response `Vary` even when the request omits the header. |
| `VaryByQueryKeys` | `null` | ✓ | ✓ | `null` = all non-tracking; `[]` = none; non-empty = allowlist. The Admin settings patch rejects `null` for `varyByQueryKeys`: a runtime override cannot be unset, restart to return to the configured value |
| `IgnoreQueryKeys` | `null` | ✓ | ✓ | Extra deny list on top of tracking prefixes |
| `VaryByCookies` | `null` | ✓ | ✓ | Cookie **names** only; values always hashed. Opt-in only (CSRF / session risks). |
| `EmitResponseVary` | **`true`** | ✓ | — | Emits HTTP response `Vary` for non-secret headers included in the key. Set `false` to omit the response header without changing server-side key material. |

The layer-specific dimensions live in their nested sections: `DataCache.VaryByAccept`, `DataCache.VaryOnEncoding`, `DataCache.VaryOnPublicAddress`, `OutputCache.EncodingNormalizationList`, and `OutputCache.VaryByHost`.

Configured cookie and sensitive header dimensions force client `no-store` and Edge bypass on every variant, including missing values. Declaring a sensitive header via `AddHeader` also blocks downstream storage. Declare it unconditionally. These dimensions still partition server caches. Both Output Cache and Data Cache hash sensitive header values with their original order and boundaries. A single value containing a comma differs from two separate values.

For raw, non-sensitive headers used in cache keys, Output Cache preserves the order and boundaries of the values received by ASP.NET Core. Two separate `X-Sort` values `name` and `date` select a different entry from the reverse order or a single `name,date` value. The handler sees the original order and the response still advertises `Vary: X-Sort` when enabled.

When Output Cache is off or a cache identity contract returns no material, a cacheable client response still needs `Vary`. With `EmitResponseVary` enabled, the policy merges non-sensitive header names from the domain and `ICacheVaryBuilder.AddHeader` calls with the endpoint's existing `Vary` tokens. Contributors run with the Output Cache surface even when only response header names are needed. The policy skips built-in query, cookie and user key generation on that path.

Normalization changes cache identity, not the request. CacheOrchestrator stores the canonical single token or complete original negotiation as named vary material for both Output Cache and Data Cache while the endpoint handler continues to see the original `Accept`, `Accept-Language`, and `Accept-Encoding` headers. The response `Vary` header advertises configured non-secret header dimensions even when the request omits them, so intermediate caches do not pin a default representation.

The normalization lists do **not** negotiate a representation or enumerate everything an endpoint can produce. They canonicalize the spelling of one exact, parameter-free token (for example `GZIP` to `gzip`). A header such as `br;q=0,gzip;q=1,*;q=0.5`, `application/xml, */*`, or `en-US` is retained completely unless it is itself one exact configured token. This preserves formatter, compression, and localization decisions, including explicit exclusions and region differences. Applications that intentionally share additional representations can supply an `ICacheVaryContributor` with the same identity contract as their endpoint.

> **Note on query parameters:** Native ASP.NET Core Output Cache **does** vary by the full query string by default when you call `.CacheOutput()` with no custom policy. CacheOrchestrator's default (`"VaryByQueryKeys": null`) also varies by query parameters, but **excludes** known tracking keys (`utm_*`, click ids, `_ga` / `_gl` variants). To ignore all query parameters, set `"VaryByQueryKeys": []`.

### Query key examples

**Allowlist** — only listed keys enter the cache key; everything else is ignored:

```json
{
  "catalog": {
    "VaryByQueryKeys": [ "page", "pageSize", "sort" ]
  }
}
```

**Ignore list** — with default `VaryByQueryKeys` (`null`), every non-tracking query key enters the cache key except those listed:

```json
{
  "search": {
    "IgnoreQueryKeys": [ "debug" ]
  }
}
```

**No query vary** — empty allowlist: query string never partitions the key:

```json
{
  "static-asset": {
    "VaryByQueryKeys": []
  }
}
```

## Authorization

| Setting | Default | Notes |
|---------|---------|-------|
| `AuthBypassMode` | `AuthenticatedOrAuthorization` | Controls which authentication signals bypass server caching. |
| `VaryOutputCacheByUser` | `true` | Partition by user / Authorization hash when caching auth |
| `RequireAllAuthClaims` | `false` | Require the full configured identity for both server caches. |
| `VaryByAuthClaims` | `null` | Claim types defining the sharing boundary (e.g. `sub` plus `tenant_id` for per-user caching). |
| `AuthVaryIncludeAuthorizationHash` | `true` | Fallback hash of `Authorization` when no identity |
| `TreatAuthorizationAsAuthSignal` | `true` | `Authorization` counts for OR-mode / vary (API keys / gateways) |
| `DataCacheRespectAuthBypass` | **`true`** | Data Cache skips when Output Cache would bypass for authentication. Set `false` only for [shared Data Cache under Output Cache auth bypass](#shared-data-cache-under-output-cache-auth-bypass). |
| `ClientCache.ForcePrivateWhenAuthenticated` | `true` | Changes a public client policy to private for a signed-in identity or an `Authorization` header counted as an authentication signal. |

There is no inverse “Output Cache respects Data Cache” setting: Output Cache owns the request bypass through `AuthBypassMode`. `DataCacheRespectAuthBypass` only decides whether Data Cache follows the same signal.

HTTP Data Cache includes **auth-user** when user variation is enabled and either `VaryByAuthClaims` is set or the bypass mode allows some authenticated traffic (`Never`, `AuthenticatedIdentityOnly` or `AuthorizationHeaderOnly`). Output Cache still varies by `auth-user` whenever authenticated traffic is cached and `VaryOutputCacheByUser` is true.

### `AuthBypassMode`

| Value | Bypass when |
|-------|-------------|
| `Never` | Never auto-bypass |
| `AuthenticatedIdentityOnly` | Only `User.Identity.IsAuthenticated` |
| `AuthorizationHeaderOnly` | Only `Authorization` header |
| `AuthenticatedOrAuthorization` | Default (Identity **or** Authorization) |

### Authentication warnings at startup

The ASP.NET Core host logs one warning per affected domain under `CacheOrchestrator.Configuration.DomainAuthStartupDiagnostics`. It applies `DomainDefaults` before checking overrides. With no named domains it checks the defaults alone. Domains with both server caches disabled are skipped. The check runs at startup only and leaves cache behavior unchanged.

| Warning | What to check |
|---|---|
| `AuthorizationHeaderOnly` with `RequireAllAuthClaims=false` | Cookie authentication alone allows a cache lookup. Use `AuthenticatedOrAuthorization` to bypass signed-in requests. |
| Partial claims or a name used as a key | Two users can share the same name or tenant. For personalized data, select a unique identifier and every relevant tenant or issuer claim, then enable `RequireAllAuthClaims`. |
| `VaryOutputCacheByUser=false` with a policy that allows sharing | Confirm that all callers sharing the key can receive the same response. |
| `DataCacheRespectAuthBypass=false` | Check that the factory can safely share its result when authentication bypasses Output Cache. Restore the default `true` for personalized data. |
| Strict claims with user variation disabled or no claim types | Both server caches bypass every request. Enable user variation and supply `VaryByAuthClaims`. |

**Private dashboard (cache Output Cache and Data Cache per user):**

For personal data, enable `RequireAllAuthClaims` and select a stable per-user claim plus every relevant tenant or issuer dimension. The primary identity must be authenticated and have exactly one nonblank value per selected type. Missing or ambiguous claims, an empty list, or disabled user variation bypass both server caches even with `DataCacheRespectAuthBypass: false`. Authentication must run first. The application remains responsible for authorization and for choosing claims that uniquely identify the user.

Strict mode computes the identity fingerprint once per request and domain. After identity resolution and vary contribution the pipeline checks the current claims against the snapshot, including uniqueness. A detected change bypasses both caches for that domain for the rest of the request, even if the original claims return. Direct callers of `DomainAuthEvaluator.ResolveAuthenticatedVaryKey` must first check eligibility. An incomplete strict identity raises `InvalidOperationException`. Custom key generators must preserve the authenticated vary dimension.

Give each contributor its own key, for example `app-tenant`. Both server caches keep an `auth-user` contribution separate from the user identity. Strict mode hashes the contribution as well as the required identity. Changing either dimension changes the key.

On endpoints with the domain Output Cache policy, this setting enforces client `NoStore`, disables generated ETags and excludes shared Edge caching even for HTTP methods without a cache identity binding. Data-only calls do not install a response policy. The configured auth bypass mode still applies. Select `Never` to allow eligible requests through. Use the configuration file to change this setting. Drain older hosts and purge previous shared copies when tightening access.

With the default `RequireAllAuthClaims: false`, only available configured claims enter the key. If `sub` is missing from `[ "sub", "tenant_id" ]`, users in the same tenant can share entries.

Default identity selection follows this order.

| Condition | Selected identity material |
|-----------|----------------------------|
| Authenticated identity and at least one nonblank configured claim | Sorted type/value pairs using the first value of each configured claim type; missing claims are omitted. Both fields are length-prefixed so separators inside values cannot alias another identity. |
| No configured claim value was selected, and authenticated `Identity.Name` is nonblank | `Identity.Name`, even when a different `sub` or `NameIdentifier` is present. |
| Authenticated identity has no nonblank name | The `sub` claim, or `ClaimTypes.NameIdentifier` if `sub` is absent; a blank `sub` does not fall through to `NameIdentifier`. |
| No usable identity above, `AuthVaryIncludeAuthorizationHash` is true, and the Authorization header is nonempty | A hash of the complete Authorization header. Different tokens can produce different cache entries for the same user. |
| No material above is available | The shared sentinel `auth`. It does not identify an individual user. |

With user variation enabled, an authentication signal that resolves only to `auth` bypasses Output Cache and, by default, Data Cache. Equal names or partial claim sets can still share entries. Anonymous requests to endpoints carrying authorization metadata bypass both stores unless `AllowAnonymous` applies. Keep authentication and authorization ahead of Output Cache. `Cache-Control: private` affects downstream caches and does not separate users in Output Cache or Data Cache.

Use the claim type names actually present after authentication/claim mapping; `ClaimTypes.NameIdentifier` is a URI, not the literal string `NameIdentifier`. For personalized responses, the application must ensure the selected material is present, stable and unique within the cache's sharing boundary. Enforce that contract in authentication before enabling per-user caching; otherwise retain the default authenticated-request bypass.

```json
{
"user-dashboard": {
  "AuthBypassMode": "Never",
  "VaryOutputCacheByUser": true,
  "RequireAllAuthClaims": true,
  "VaryByAuthClaims": [ "sub", "tenant_id" ],
  "ClientCache": { "Cacheability": "NoStore" }
}
}
```

**Tenant-shared authenticated cache** (same entry for every user in the tenant — only when the payload is intentionally identical):

```json
{
"tenant-catalog": {
  "AuthBypassMode": "Never",
  "VaryOutputCacheByUser": true,
  "RequireAllAuthClaims": true,
  "VaryByAuthClaims": [ "tenant_id" ],
  "ClientCache": { "Cacheability": "NoStore" }
}
}
```

### Shared Data Cache under Output Cache auth bypass

Default `DataCacheRespectAuthBypass: true` means: if Output Cache would auth-bypass, the Data Cache also runs the factory uncached. That is the safe parity default.

Set **`false`** when the HTTP response must not be stored in Output Cache for authenticated traffic, but the **Data Cache payload is shared** (the same for every caller):

```text
Signed-in user (cookie / Identity)
  → AuthBypassMode = AuthenticatedOrAuthorization (default)
  → Output Cache: BYPASS (do not store the full HTTP response)
  → GetOrSet("products"): shared catalogue for everyone

DataCacheRespectAuthBypass = true  → Data Cache also BYPASS → factory on every request
DataCacheRespectAuthBypass = false → Output Cache still bypasses; Data Cache keeps caching shared data
```

```json
{
"products": {
  "DataCacheRespectAuthBypass": false
}
}
```

Use this when a dashboard shell is authenticated but `IDomainDataCache.GetOrSet*` loads public/shared domain data. Prefer **not** using `false` for “public tiles with an API key” — that pattern is better as `AuthBypassMode: Never` (and usually `VaryOutputCacheByUser: false` / `TreatAuthorizationAsAuthSignal: false`) so **both** layers intentionally cache.

### Restrict Accept normalization

```json
{
"DomainDefaults": {
  "VaryByAccept": true,
  "AcceptNormalizationList": [ "application/json", "application/xml" ]
}
}
```

## Custom vary (`ICacheVaryContributor`)

```csharp
public sealed class TenantVaryContributor : ICacheVaryContributor
{
    public int Order => 100;

    public void Contribute(CacheVaryContext context, ICacheVaryBuilder builder)
    {
        string? tenant = context.HttpContext.User.FindFirst("tenant_id")?.Value;
        if (!string.IsNullOrEmpty(tenant))
            builder.AddValue("tenant", tenant);
    }
}

// Registration
services.AddSingleton<ICacheVaryContributor, TenantVaryContributor>();
```

`CacheVaryContext.Surface` tells the contributor which key is being built:

| Value | Consumer |
|-------|----------|
| `CacheVarySurface.OutputCache` | ASP.NET Core Output Cache vary values |
| `CacheVarySurface.DataCache` | HTTP Data Cache key material |

Most contributors should add the same dimension to both surfaces, as the example does. Branch on `Surface` only when the payload or sharing boundary genuinely differs; otherwise the two layers can disagree about request identity.

- Do **not** pass raw secrets to `AddValue` — use `AddHashedValue`.
- Sensitive header names (`Authorization`, `Cookie`, `X-Api-Key`, …) added via `AddHeader` are hashed automatically and never advertised on response `Vary`.
- Full key-shape replacement is still available via `IDomainKeyGenerator`.
- The full application extension-point catalog is in [Extensibility](extensibility.md).

### Reserved vary names

Use stable application names such as `app-tenant` for `AddValue` and `AddHashedValue`. Both server caches reserve `auth-user` and the prefixes `cookie:`, `hdr:`, `normalized:` and `co-app:`. They store matching contributions separately even when the corresponding request input is absent. Existing contributors using these names will see cold reads on both layers after upgrading.

Output Cache also reserves `cache-domain`, `data-version`, `cache-policy` and the prefixes `co-id:` (endpoint identity) and `co-vary:` (escaped names). Detail endpoints combine `cache-entity` with the entity tag. Reserved name matching is case-insensitive. Escaped names preserve the original casing and escape the prefix itself. Reusing the same application key across contributors still gives the last contributor precedence.

## Security checklist

> [!IMPORTANT]
> Vary settings change what enters keys and what browsers see. Before enabling extra dimensions in production:
>
> - [ ] Never put raw secrets in custom vary via `AddValue` — use `AddHashedValue` (or hashed header helpers)
> - [ ] Treat `VaryByCookies` as opt-in only; document CSRF / session-fixation risk if you partition by session cookies
> - [ ] Keep Client Cache `private` (or stricter) when Output Cache varies by authenticated user
> - [ ] Confirm response `Vary` does not advertise secret-bearing headers (library omits those; do not work around it)
> - [ ] Prefer tight `VaryByHeaders` / query allowlists — wide vary multiplies entries and can leak tenancy signals into key cardinality
>
> Library defaults already keep raw `Authorization` / cookie values out of keys, vary dictionaries, logs, and `X-CacheOrchestrator`. Startup validation rejects empty allowlist entries and caps sizes (e.g. max 8 headers / cookies).

## Related

- [Guide — concepts](../guide/concepts.md) — domain model and layer overview  
- [Output Cache](output-cache.md) — auth bypass on the policy  
- [cache-keys.md](cache-keys.md) — how vary material enters Data Cache keys  
- [configuration.md](configuration.md) — domain vary flags  
- [faq.md](../guide/faq.md) — authenticated requests and JSON vs XML  
