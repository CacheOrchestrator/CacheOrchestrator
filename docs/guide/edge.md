# Edge cache integration

> **Guide** — extend domain cache policy and invalidation to a tag-native edge cache.

`CacheOrchestrator.Edge` projects the domain and entity tags already used by Output Cache and Data Cache into opaque edge tags. Provider packages write the appropriate origin metadata and invalidate matching objects in the background. Endpoint code and invalidation calls do not change. Built-in providers are `CacheOrchestrator.Edge.Cloudflare` and `CacheOrchestrator.Edge.Varnish`.

## Scope

The first provider contract is deliberately tag-native. It requires an edge cache that can attach several tags to a response and invalidate all objects carrying any of those tags. This preserves the existing semantics for domains, entities, entity kinds, collection members, `DependsOn`, and aliases without maintaining a second URL index.

[Azure Front Door](https://learn.microsoft.com/en-us/azure/frontdoor/front-door-caching#cache-purge) is not included. Its path/wildcard purge cannot represent arbitrary entity footprints. A correct automatic fallback would purge an entire domain for every entity change; selective parity would require a durable tag-to-public-URL reverse index, which is outside CacheOrchestrator's store-free boundary.

## Packages and registration

Install the normal web package plus one or both provider packages:

```bash
dotnet add package CacheOrchestrator
dotnet add package CacheOrchestrator.Edge.Cloudflare
dotnet add package CacheOrchestrator.Edge.Varnish
```

```csharp
using CacheOrchestrator.Edge.Cloudflare;
using CacheOrchestrator.Edge.DependencyInjection;
using CacheOrchestrator.Edge.Varnish;

builder.Services.AddCacheOrchestrator(builder.Configuration);
builder.Services.AddCacheOrchestratorEdge(
    builder.Configuration,
    edge =>
    {
        edge.AddCloudflare();
        edge.AddVarnish();
    });
```

The Edge call is a sibling registration so the existing meta package does not acquire provider dependencies. Register only providers referenced by configuration.

## Configuration

```json
{
  "Cache": {
    "Namespace": "store-production",
    "EdgeInstances": {
      "public-edge": {
        "Provider": "Cloudflare",
        "Cloudflare": {
          "ZoneId": "from-secret-configuration",
          "ApiToken": "from-secret-configuration"
        }
      },
      "private-varnish": {
        "Provider": "Varnish",
        "Varnish": {
          "PurgeUrl": "http://varnish-internal/cache-orchestrator/purge",
          "ApiKey": "from-secret-configuration",
          "ApiKeyHeaderName": "X-CacheOrchestrator-Key"
        }
      }
    },
    "EdgeQueue": {
      "Capacity": 1024,
      "MaxAttempts": 3,
      "FlushIntervalSeconds": 1,
      "RetryBaseDelaySeconds": 1
    },
    "DomainDefaults": {
      "Edge": {
        "Enabled": false,
        "Instance": "public-edge",
        "TtlSeconds": 300,
        "StaleWhileRevalidateSeconds": 30,
        "StaleIfErrorSeconds": 300
      }
    },
    "Domains": {
      "catalog": {
        "Edge": {
          "Enabled": true,
          "PurgeOnStartup": false,
          "TtlSeconds": 600
        }
      }
    }
  }
}
```

Supply Cloudflare and Varnish credentials through environment variables, user secrets, or another secret provider. Do not commit production credentials. The Cloudflare token must be able to purge cache content for its zone; a Varnish purge URL must be internal and protected by an ACL, mTLS, an authenticating proxy, or the configured API-key header.

Edge TTL is independent of Output Cache and Data Cache. It is normally also independent of browser TTL, but an active [Client Cache Schedule](client-cache-schedule.md) applies the same cutover date and client minimum TTL to the Edge fresh TTL. Edge keeps its configured `TtlSeconds` as its maximum, so its Approaching phase begins independently of the client phase. Cloudflare receives `Cloudflare-CDN-Cache-Control`; Varnish receives private origin-to-VCL headers. Neither provider replaces the ordinary browser `Cache-Control` header. The common model offers TTL, `stale-while-revalidate`, and `stale-if-error`, but each provider declares which stale semantics it can preserve and unsupported combinations fail startup validation. Edge stale windows are not changed by the schedule. It intentionally omits `no-transform`, `s-maxage`, and arbitrary directives because their behavior is not safely portable and some combinations disable stale serving.

## Cloudflare zone setup

Headers and tags are not enough for an API. The zone needs two settings that CacheOrchestrator cannot make for you.

1. **Make the paths cacheable.** Cloudflare chooses what to cache [by file extension](https://developers.cloudflare.com/cache/concepts/default-cache-behavior/) and does not cache JSON or HTML by default. Create a [Cache Rule](https://developers.cloudflare.com/cache/how-to/cache-rules/settings/) for the paths of your Edge-enabled domains with **Eligible for cache**. For Edge TTL choose **Use cache-control header if present, bypass cache if not**, so that responses without a policy stay out.
2. **Tell the rule about `Vary`.** Cloudflare acts on the origin `Vary` header only through the [Vary setting](https://developers.cloudflare.com/cache/concepts/vary/) of a Cache Rule. CacheOrchestrator sends `Vary: Accept` by default. Without the setting, a client can receive another client's format or language. List every header that your endpoints vary by. If an endpoint returns a single format, set `VaryByAccept` to `false` for its domain instead.

Check the result with two identical requests through Cloudflare. The second must show `CF-Cache-Status: HIT`. Then repeat it with a different `Accept` header.

**Purge limits.** Cloudflare [limits tag purges per account](https://developers.cloudflare.com/cache/how-to/purge-cache/). The Free plan allows 5 requests per minute after an initial burst of 25, the Pro plan 5 per second. The default queue sends as often as once per second. On the Free plan set `EdgeQueue:FlushIntervalSeconds` to about 15, so that changes within that time share one request. Changes then reach the Edge up to 15 seconds later.

## Response flow

For an eligible public response, the Cloudflare provider emits:

- `Cloudflare-CDN-Cache-Control` with the configured edge TTL and optional stale windows;
- `Cache-Tag` containing deterministic opaque keys for the domain and complete entity footprint.

The Varnish provider emits the same projected footprint in `xkey`, plus `X-CacheOrchestrator-Edge-Ttl`, optional `X-CacheOrchestrator-Edge-Grace`, and a cacheability marker consumed and removed by the required VCL.

Canonical IDs are never written directly. The stable `coe1-...` projection hashes both the edge namespace and the canonical tag, preserving case-sensitive identity on providers whose tags are case-insensitive and isolating applications that share an edge service.

Edge storage is limited to `GET` and `HEAD`. `CacheIdentity` can opt a read-only `POST` into ASP.NET Core Output Cache, but it does not make that response edge-cacheable; POST and all other methods receive provider-specific bypass metadata and no edge tags.

A response built from a [fail-safe value](../reference/data-cache.md#fusioncache-provider) also receives bypass metadata. Otherwise a source that is slow or down right after a purge could put the old response back on the Edge for its whole TTL. While the source is down, such requests reach the application. Copies already stored on the Edge stay in use for their TTL and stale windows. Reads that start after the response headers were sent cannot change them.

Private and no-store responses, responses with `Set-Cookie` or `Authorization`, and non-cacheable status codes receive provider-specific bypass metadata and no tags. By default an authentication signal also prevents sharing, even with server caching enabled. [Endpoint restrictions](../reference/output-cache.md) cover immediate revalidation and unsupported `Vary` fields. If the complete tag set would exceed the provider header limit, edge storage is disabled for that response.

CacheOrchestrator retains the original route identity and each entity read before the response starts. For example, a product response that reads a price and then stock keeps all three identities. A change to any of them can invalidate the response. On a hit it removes the internal staging header and regenerates the provider headers from the stored tag set. Response tags belong to the endpoint domain. If a dependency lives in a different domain, invalidate the dependent response in its own domain too.

Collect all Edge dependencies before the first response write. Later entity reads still contribute to server-side invalidation, but cannot change headers already sent. If a streaming response depends on data discovered after the first write, set `Cache-Control: no-store` before writing or disable Edge storage for that domain.

If `Response.Clear()` removes the tag snapshot before the response starts, CacheOrchestrator rebuilds the tags from the request and skips Output Cache storage for that response. On a cache hit without a stored tag snapshot, such as a conditional `304 Not Modified`, the provider receives bypass metadata and no partial tags. The client still receives the status and validator.

## Invalidation and delivery

All existing invalidation entry points continue to be authoritative. After local invalidation, the edge observer projects the same canonical tags and enqueues them. Edge responses carry only tags for domains, entities, kinds and lists. A custom tag passed to `InvalidateTagsAsync` therefore clears the server caches and leaves Edge copies in place. `CacheInvalidationResult.Warnings` names such tags. A bounded background worker coalesces duplicates, respects the provider batch limit, and retries transient errors and rate limits with exponential backoff, jitter, and `Retry-After`.

Set `EdgeQueue:MaxParallelism` above 1 to let other targets progress while a provider waits for a retry. The default is serial. Each captured target has at most one active delivery. A retry occupies one slot. The worker continues to read and coalesce up to one additional capacity of pending jobs even when all slots are busy. Custom providers must support concurrent calls across targets when enabled. Exponential backoff is capped at one day before jitter. Provider `Retry-After` delays are capped at 60 seconds before jitter.

By default producers wait up to two seconds per target. Set `EdgeQueue:EnqueueTimeoutSeconds` to `0` to wait until cancellation or shutdown. A positive `EdgeQueue:EnqueueTimeoutSeconds` bounds each enqueue attempt. Expiry records a `queue-timeout` failure and raises `TimeoutException` in the queue. The startup and configuration monitor continues with other targets, then retries each timed-out target once using its original destination. A second timeout logs a warning identifying the domain and instance for reconciliation. Ordinary purges can be lost on the first timeout. A failed after-observer adds an entry to `CacheInvalidationResult.Errors`. `Succeeded` still measures local eviction. Later permanent failures and exhausted retries are counted and logged, then discarded. Use a durable queue when losing a purge is unacceptable. Each Cloudflare or Varnish purge call has a fixed 10-second timeout and counts as a transient failure, so a provider that accepts the connection but never answers costs one attempt of 10 seconds, not the HTTP client default of 100.

A runtime Version update takes effect before queue admission. If enqueueing fails, management returns `LocalInvalidationErrors` and the [Admin API](../reference/admin.md) returns HTTP 503 with the applied stamp. Restore queue capacity, then invalidate the domain or reapply the same current stamp. HTTP 200 confirms admission when a purge was required. Monitor worker logs and metrics for delivery.

The channel and worker each use the startup value of `EdgeQueue:Capacity`. The worker counts pending jobs before tag deduplication and frees their slots when it dispatches the target. Restart the host after changing capacity.

With `CacheOrchestrator.HttpBus`, only the process that initiated a runtime Version change or logical invalidation queues the external call. Peers still apply their local mutation, but remote application does not duplicate provider calls. Local-only Admin invalidation still invalidates the edge cache.

Changing a domain `Version` through the Management/Admin API or configuration reload automatically enqueues a domain-tag purge when Edge is enabled for that domain. Configuration comparison is sequential and runs outside the request path. Each process observes its own configuration reload and may therefore enqueue the same idempotent purge in a multi-instance deployment.

Policy changes that affect authentication, representation identity, or restrict public cacheability automatically purge Edge entries. Enabling response `Vary` or authenticated-private protection also purges. With `applyImmediately=true`, runtime settings additionally purge Edge when the schedule moves earlier, the client TTL floor decreases, client caching changes from disabled to enabled, or ETag mode changes. Otherwise schedule and freshness changes affect subsequent origin responses; stored Edge objects retain their original TTL. Configuration reload applies the same mandatory safety rules, without the optional immediate settings purges.

When configuration changes Edge from enabled to disabled, removes the domain, or changes its instance, provider, tag namespace, Cloudflare zone, or Varnish PURGE URL, CacheOrchestrator purges the previous Edge placement. A simultaneous Version and placement change purges both the old placement and the new enabled placement. Edge-disabled domains do not purge for Version-only changes.

`PurgeOnStartup` defaults to `false`. When enabled for an Edge-enabled, explicitly configured domain, the host enqueues its domain purge on every startup. This covers Version changes made while an instance was stopped, but every starting replica may enqueue the same idempotent purge. Use it deliberately in large rolling deployments to avoid unnecessary provider traffic. Dynamic domains that are not present in `Cache:Domains` or the Edge domain configuration cannot be enumerated at startup.

`CacheInvalidationResult.Succeeded` reports local Data Cache/Output Cache success, not successful Edge queueing or provider completion. Inspect Edge metrics and logs for those outcomes. Edge invalidation does not remove responses already cached by browsers.

The built-in queue is in-memory and best-effort. Graceful shutdown stops accepting jobs and attempts to drain pending jobs and unfinished batches. An active provider call continues until the host's shutdown deadline; expiry cancels delivery and reports undelivered tag counts in logs and failure metrics. A process crash can lose queued work. Invalidations are idempotent. Applications requiring crash-safe delivery can register their own `IEdgeInvalidationQueue` before `AddCacheOrchestratorEdge` and persist `EdgeInvalidationJob` records in an outbox. Because the replacement contract is enqueue-only, that application also owns the durable outbox dispatcher; the built-in worker drains only its built-in channel.

Each job owns an immutable `EdgeInvalidationTarget`: provider, logical instance, routing key, format version and copied provider parameters. Queued work retains its original destination and credentials after configuration reload or instance removal. Jobs only coalesce when their complete targets match. Keep the old provider implementation and credentials usable until outstanding jobs have drained. Target parameters can contain secrets: durable dispatchers must protect their stored records and must not log those parameters. `RoutingKey` identifies the cache location independently of credentials, so credential rotation alone does not purge a placement.

Varnish uses [8 KiB per header line by default](https://www.varnish.org/docs/reference/varnishd/). A purge carries at most 94 projected tags. Responses exceeding the `xkey` budget disable Edge caching instead of dropping individual tags.

Cloudflare currently documents a 16 KB aggregate `Cache-Tag` header limit and up to 100 tag operations per purge request. The provider encodes those limits and the worker splits batches accordingly. See [Cloudflare cache-tag limits](https://developers.cloudflare.com/cache/how-to/purge-cache/purge-by-tags/), [purge availability and rate limits](https://developers.cloudflare.com/cache/how-to/purge-cache/), and [CDN cache-control precedence](https://developers.cloudflare.com/cache/concepts/cdn-cache-control/).

## Custom providers

General contracts and models live in `CacheOrchestrator.Edge`. A custom tag-native integration registers a response provider and an invalidation provider with the same `Name`:

```csharp
services.AddSingleton<IEdgeResponseProvider, MyEdgeResponseProvider>();
services.AddSingleton<IEdgeInvalidationProvider, MyEdgeInvalidationProvider>();
services.AddCacheOrchestratorEdge(configuration);
```

`IEdgeResponseProvider` performs only synchronous response-header work. `IEdgeInvalidationProvider.CaptureTarget` captures destination and credentials from the instance configuration during invalidation or reload, outside the response path. `InvalidateAsync` uses that captured target and performs the remote operation and returns a structured transient/permanent result; batching and retries remain in the neutral package. Both providers declare limits and stale capabilities through `EdgeProviderCapabilities`, and startup rejects a configured policy that the selected response provider cannot preserve.

### Minimal custom provider

A normal provider does **not** need its own worker. Implement both provider interfaces on one singleton. The response method runs in the HTTP response path and must only write headers; the invalidation method may perform network I/O because the built-in Edge worker calls it after invalidation has been queued.

Install the neutral package alongside the application's normal web composition:

```bash
dotnet add package CacheOrchestrator.Edge
```

The following deliberately small provider targets an imaginary proxy that consumes `X-Example-Edge-Control` and `X-Example-Edge-Tags`, and accepts tag purges at `POST /purge/tags`:

```csharp
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using CacheOrchestrator.Edge.Providers;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;

public sealed class ExampleEdgeProvider : IEdgeResponseProvider, IEdgeInvalidationProvider
{
    public const string ProviderName = "Example";
    public const string HttpClientName = ProviderName;

    private readonly IHttpClientFactory _httpClientFactory;

    public ExampleEdgeProvider(IHttpClientFactory httpClientFactory)
    {
        ArgumentNullException.ThrowIfNull(httpClientFactory);
        _httpClientFactory = httpClientFactory;
    }

    public string Name => ProviderName;

    public EdgeProviderCapabilities Capabilities { get; } = new()
    {
        SupportsTagInvalidation = true,
        MaxResponseTagBytes = 8 * 1024,
        MaxInvalidationBatchSize = 50,
        SupportsStaleWhileRevalidate = false,
        SupportsStaleIfError = false
    };

    // HTTP/Output Cache path: headers only. Never call the provider API here.
    public void ApplyResponseMetadata(HttpResponse response, EdgeResponseMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentNullException.ThrowIfNull(metadata);

        if (!metadata.IsCacheable)
        {
            response.Headers.Remove("X-Example-Edge-Tags");
            response.Headers["X-Example-Edge-Control"] = "no-store";
            return;
        }

        response.Headers["X-Example-Edge-Control"] =
            $"max-age={Math.Max(0, (long)metadata.Ttl.TotalSeconds)}";
        response.Headers["X-Example-Edge-Tags"] = string.Join(' ', metadata.Tags);
    }

    // Control path: capture the destination before configuration can change.
    public EdgeInvalidationTarget CaptureTarget(string instanceName, IConfigurationSection instanceConfiguration)
    {
        string url = instanceConfiguration["Example:PurgeUrl"]
            ?? throw new InvalidOperationException("Example:PurgeUrl is required.");
        Uri destination = new(url, UriKind.Absolute);
        if (destination.Scheme is not ("http" or "https"))
            throw new InvalidOperationException("Example:PurgeUrl must use HTTP or HTTPS.");
        return new(instanceName, Name, destination.AbsoluteUri,
            new Dictionary<string, string> { ["purgeUrl"] = destination.AbsoluteUri });
    }

    // Background worker path: network I/O is expected here.
    public async ValueTask<EdgeInvalidationResult> InvalidateAsync(
        EdgeInvalidationRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        try
        {
            HttpClient client = _httpClientFactory.CreateClient(HttpClientName);
            using HttpResponseMessage response = await client.PostAsJsonAsync(
                request.Target.Parameters["purgeUrl"],
                new { tags = request.Tags },
                cancellationToken).ConfigureAwait(false);

            if (response.IsSuccessStatusCode)
                return EdgeInvalidationResult.Success;

            bool transient = response.StatusCode == HttpStatusCode.TooManyRequests
                || (int)response.StatusCode >= 500;
            return new EdgeInvalidationResult
            {
                IsTransient = transient,
                RetryAfter = response.Headers.RetryAfter?.Delta,
                Error = $"Example Edge returned HTTP {(int)response.StatusCode}."
            };
        }
        catch (HttpRequestException)
        {
            return new EdgeInvalidationResult
            {
                IsTransient = true,
                Error = "Example Edge transport request failed."
            };
        }
    }
}
```

Register the same singleton for both roles, then register the neutral Edge integration:

```csharp
using CacheOrchestrator.DependencyInjection;
using CacheOrchestrator.Edge.DependencyInjection;
using CacheOrchestrator.Edge.Providers;
using Microsoft.Extensions.DependencyInjection;

builder.Services.AddHttpClient(ExampleEdgeProvider.HttpClientName);
builder.Services.AddSingleton<ExampleEdgeProvider>();
builder.Services.AddSingleton<IEdgeResponseProvider>(services =>
    services.GetRequiredService<ExampleEdgeProvider>());
builder.Services.AddSingleton<IEdgeInvalidationProvider>(services =>
    services.GetRequiredService<ExampleEdgeProvider>());

builder.Services.AddCacheOrchestrator(builder.Configuration);
builder.Services.AddCacheOrchestratorEdge(builder.Configuration);
```

The example deliberately uses `Example` for the provider's `Name`, named `HttpClient`, and settings section. The `Provider` value must match `Name`; `public-edge` is only the independently chosen Edge instance name:

```json
{
  "Cache": {
    "EdgeInstances": {
      "public-edge": {
        "Provider": "Example",
        "Example": { "PurgeUrl": "https://edge-control.internal/purge/tags" }
      }
    },
    "Domains": {
      "catalog": {
        "Edge": {
          "Enabled": true,
          "Instance": "public-edge",
          "TtlSeconds": 300
        }
      }
    }
  }
}
```

The runtime path is intentionally split:

1. A cacheable `GET`/`HEAD` response calls `ApplyResponseMetadata`; this is the only provider code on the response and Output Cache path.
2. A domain/entity invalidation projects tags, captures the provider target once per instance, and enqueues an `EdgeInvalidationJob`; it does not call the provider network API.
3. The built-in hosted worker coalesces jobs with equal targets, applies `MaxInvalidationBatchSize`, and calls `InvalidateAsync`; transient results are retried according to `Cache:EdgeQueue`.

The response path is not zero-cost: neutral tag projection, string formatting, and header writes still occur. The important boundary is that it performs no provider network I/O and starts no detached work, so provider latency is kept out of Output Cache response processing.

Do not start background work with `Task.Run` from `ApplyResponseMetadata` or `InvalidateAsync`. Let `InvalidateAsync` represent one awaited provider batch. Use `request.Target` throughout delivery; resolving current instance configuration at this point would redirect old jobs after a reload. A production package should also add startup validation, authentication, sanitized errors, timeout handling, and provider-focused tests. Those details are omitted here to keep the execution boundary visible.

## Varnish VCL contract

The Varnish provider uses the official `xkey` VMOD convention: origin responses contain space-separated `xkey` values and invalidation sends `PURGE` with `xkey-purge`. The VMOD is an additional Varnish module and its current documentation calls out maintenance-mode scalability limitations, so validate it against the expected object and key count before a large deployment. See the [official xkey contract](https://github.com/varnish/varnish-modules/blob/master/src/vmod_xkey.vcc) and [Varnish grace behavior](https://varnish-cache.org/docs/6.5/users-guide/vcl-grace.html).

The application emits edge-only TTL headers so browser `Cache-Control` remains unchanged. Adapt the following minimum VCL to your ACL and topology:

```vcl
vcl 4.1;
import std;
import xkey;

acl edge_purgers {
    "127.0.0.1";
    # Add only the application network that may call PurgeUrl.
}

sub vcl_recv {
    if (req.method == "PURGE" && req.url == "/cache-orchestrator/purge") {
        if (client.ip !~ edge_purgers) {
            return (synth(403, "Forbidden"));
        }
        if (!req.http.xkey-purge) {
            return (synth(400, "Missing xkey-purge"));
        }
        set req.http.n-gone = xkey.purge(req.http.xkey-purge);
        return (synth(200, "Invalidated"));
    }

    if (req.method != "GET" && req.method != "HEAD") {
        return (pass);
    }
}

sub vcl_backend_response {
    if (beresp.http.X-CacheOrchestrator-Edge-Cacheable == "0") {
        set beresp.uncacheable = true;
        set beresp.ttl = 0s;
    } else if (beresp.http.X-CacheOrchestrator-Edge-Cacheable == "1") {
        set beresp.ttl = std.duration(
            beresp.http.X-CacheOrchestrator-Edge-Ttl + "s", 0s);
        if (beresp.http.X-CacheOrchestrator-Edge-Grace) {
            set beresp.grace = std.duration(
                beresp.http.X-CacheOrchestrator-Edge-Grace + "s", 0s);
        }
    }
    unset beresp.http.X-CacheOrchestrator-Edge-Cacheable;
    unset beresp.http.X-CacheOrchestrator-Edge-Ttl;
    unset beresp.http.X-CacheOrchestrator-Edge-Grace;
}

sub vcl_deliver {
    if (req.method != "GET" && req.method != "HEAD") {
        set resp.http.Cache-Status = "Varnish; fwd=method";
    } else if (obj.hits > 0 && obj.ttl < 0s) {
        set resp.http.Cache-Status = "Varnish; hit; detail=stale";
    } else if (obj.hits > 0) {
        set resp.http.Cache-Status = "Varnish; hit";
    } else {
        set resp.http.Cache-Status = "Varnish; fwd=uri-miss";
    }
    unset resp.http.xkey;
}
```

[`Cache-Status`](https://www.rfc-editor.org/rfc/rfc9211.html) is the standard RFC 9211 response field and lets diagnostics distinguish a Varnish hit from an origin response. Varnish does not use Cloudflare's proprietary status names; the VCL reports a grace delivery as `hit; detail=stale`, which the Playground maps to `EDGE-REFRESH`, and a method bypass as `fwd=method`. `StaleWhileRevalidateSeconds` maps to `beresp.grace`. `StaleIfErrorSeconds` is rejected at startup for Varnish because `grace` does not provide the same portable, independently configurable stale-if-error contract. Cloudflare supports both settings.

## Integration test

The integration suite starts the pinned official `varnish:9.0.3-5` image with the `xkey` VMOD and an nginx origin. `VarnishEdgeDockerTests` verifies both direct provider invalidation and the complete `MISS` → `HIT` → runtime Version change → automatic tag `PURGE` → `MISS` flow, and verifies that origin-only edge headers do not reach the client. Docker must be running; execute:

```bash
dotnet test tests/CacheOrchestrator.IntegrationTests/CacheOrchestrator.IntegrationTests.csproj \
  --filter FullyQualifiedName~VarnishEdgeDockerTests
```

For an interactive version of the same flow, run [Playground Lab 06](../../samples/CacheOrchestrator.Sample/labs/README.md#stage-06--varnish-edge). It places Varnish in front of the Stage 02 single-origin/Redis-L2 topology; the origin remains internal to the Compose network.

## Operational signals

The `CacheOrchestrator.Edge` meter exposes five live gauges for the built-in queue and worker. Collectors can attach during a stall and see pending work without waiting for another enqueue.

| Gauge | Meaning |
|---|---|
| `cache_orchestrator.edge.queue.pending` | Jobs waiting in the channel plus jobs grouped by the worker, before tag deduplication. Excludes active deliveries. |
| `cache_orchestrator.edge.queue.pending.oldest` | Seconds since creation of the older of the channel head and the oldest job grouped by the worker. Zero when empty. |
| `cache_orchestrator.edge.worker.pending.jobs` | Jobs already read from the channel and awaiting dispatch, including the coalescing interval. |
| `cache_orchestrator.edge.worker.pending.targets` | Distinct captured destinations for those grouped jobs. |
| `cache_orchestrator.edge.worker.active.targets` | Current deliveries, including targets waiting for a retry. |

For example, two jobs for a busy destination can wait in one worker group while a third job remains in the channel. The total pending count is three, the worker reports two pending jobs and one pending target, and the original delivery remains active. Values are sampled independently and can briefly differ during handoff. Check the failure counter as well, since an empty queue alone cannot confirm successful delivery.

The same meter also emits these histograms and counters.

- `cache_orchestrator.edge.queue.wait`, `.depth` and `.oldest` sample enqueue duration (seconds), channel depth and age of the channel head (seconds since creation) at enqueue completion. They exclude worker groups and active deliveries.
- `cache_orchestrator.edge.invalidation.queued`;
- `cache_orchestrator.edge.invalidation.keys`;
- `cache_orchestrator.edge.invalidation.failures`;
- `cache_orchestrator.edge.tags.fallback` (the response was made edge `no-store`).

Labels contain domain, instance, provider, and bounded reason values where applicable. Raw resource IDs, projected tags, URLs, and credentials are not metric labels or log fields.
