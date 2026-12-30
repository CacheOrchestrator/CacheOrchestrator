using CacheOrchestrator.Configuration;
using CacheOrchestrator.DataCache;
using CacheOrchestrator.Edge.Configuration;
using CacheOrchestrator.Entity;
using CacheOrchestrator.Identity;
using CacheOrchestrator.Invalidation;
using CacheOrchestrator.OutputCache;
using CacheOrchestrator.Sample.Data;
using CacheOrchestrator.Sample.Identity;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Primitives;
using System.Diagnostics;
using System.Text.Json;

namespace CacheOrchestrator.Sample.Endpoints;

public static class DemoEndpoints
{
    /// <summary>
    /// Single compact demo for domain vary: <c>VaryByAccept</c> + <c>VaryByQueryKeys: [lang]</c>
    /// under domain <c>vary-demo</c> (<c>AuthBypassMode: Never</c>).
    /// </summary>
    public static void MapVaryDemoEndpoint(this WebApplication app)
    {
        const string domain = "vary-demo";
        const string note =
            "Change Accept and/or ?lang= — OC/FC should MISS across variants; utm_* and other query keys are ignored (allowlist).";

        app.MapGet("/api/vary-demo", async (HttpContext http, IDomainDataCache cache) =>
        {
            var sw = Stopwatch.StartNew();
            VaryDemoPayload data = await cache.GetOrSetAsync(http, async _ =>
            {
                await Task.Delay(40);
                string lang = http.Request.Query.TryGetValue("lang", out StringValues lv) && lv.Count > 0
                    ? lv.ToString()
                    : "en";
                return new VaryDemoPayload(lang, DateTimeOffset.UtcNow);
            });
            sw.Stop();
            http.Response.Headers["X-Demo-Elapsed-Ms"] = sw.ElapsedMilliseconds.ToString();

            string accept = http.Request.Headers.Accept.ToString();
            bool wantXml = accept.Contains("xml", StringComparison.OrdinalIgnoreCase);
            if (wantXml)
            {
                string xml =
                    $"<varyDemo domain=\"{domain}\" lang=\"{System.Security.SecurityElement.Escape(data.Lang)}\" " +
                    $"generatedAt=\"{data.GeneratedAt:O}\"><note>{System.Security.SecurityElement.Escape(note)}</note></varyDemo>";
                return Results.Content(xml, "application/xml");
            }

            return Results.Json(new
            {
                domain,
                representation = "json",
                lang = data.Lang,
                accept,
                note,
                generatedAt = data.GeneratedAt,
            });
        }).CacheOutputWithDomain(domain);
    }

    private sealed record VaryDemoPayload(string Lang, DateTimeOffset GeneratedAt);

    /// <summary>
    /// POST identity playground: read-only search (named contract + GetOrSet) vs create (same domain, no identity).
    /// </summary>
    public static void MapPostIdentityDemoEndpoints(this WebApplication app)
    {
        const string domain = "product-search";
        const int delayMs = 60;
        int createSeq = 0;

        app.MapPost("/api/demo/search", async (HttpContext http, IDomainDataCache cache) =>
        {
            var sw = Stopwatch.StartNew();
            var search = await ProductSearchIdentityContract.ReadAsync(http.Request, http.RequestAborted);
            if (search is null)
                return Results.BadRequest();

            var data = await cache.GetOrSetAsync(http, async cancellationToken =>
            {
                await Task.Delay(delayMs, cancellationToken);
                return new
                {
                    domain,
                    q = search.Q,
                    sort = search.Sort,
                    page = search.Page,
                    generatedAt = DateTimeOffset.UtcNow
                };
            }, http.RequestAborted);
            sw.Stop();
            http.Response.Headers["X-Demo-Elapsed-Ms"] = sw.ElapsedMilliseconds.ToString();
            return Results.Json(data);
        })
        .CacheOutputWithDomain(domain)
        .WithCacheIdentity(["POST"], "product-search-v1");

        app.MapPost("/api/demo/products", async (HttpContext http) =>
        {
            await Task.Delay(delayMs, http.RequestAborted);
            int id = Interlocked.Increment(ref createSeq);
            http.Response.Headers["X-Demo-Elapsed-Ms"] = delayMs.ToString();
            return Results.Json(new
            {
                domain,
                created = true,
                id,
                note = "Same domain as search, but no identity binding — POST is not Output Cached.",
                generatedAt = DateTimeOffset.UtcNow,
            });
        })
        .CacheOutputWithDomain(domain);
    }

    /// <summary>Studio control APIs for the demo UI.</summary>
    public static void MapDemoStudioEndpoints(this WebApplication app)
    {
        // CacheOrchestrator registers an Output Cache *base* policy for all endpoints.
        // Control APIs must opt out (same pattern as Admin /metrics), or GET /appsettings
        // keeps serving a stale OC body while the file on disk is already updated.
        static TBuilder NoOutputCache<TBuilder>(TBuilder builder)
            where TBuilder : IEndpointConventionBuilder
            => builder.WithMetadata(new Microsoft.AspNetCore.OutputCaching.OutputCacheAttribute { NoStore = true });

        NoOutputCache(app.MapGet("/api/demo/endpoints", (
            IConfiguration config,
            IRequestDomainCacheOptions provider,
            IServiceProvider services) =>
        {
            // Registered only when Cache:EdgeInstances is configured (Lab 06).
            IDomainEdgeOptionsProvider? edgeProvider = services.GetService<IDomainEdgeOptionsProvider>();

            // Effective settings behind the labels and hints in the UI. A TTL of 0 means the layer is off.
            object CacheFor(string domain, bool usesDataCache = true, bool usesEdge = true)
            {
                DomainHttpCacheOptions options = provider.GetOrCreateDomainOptions(domain);
                DomainEdgeOptions? edge = usesEdge ? edgeProvider?.GetDomainOptions(domain) : null;
                string instance = options.DataCacheInstanceName ?? "default";
                return new
                {
                    outputCache = new
                    {
                        provider = config["Cache:OutputCache:Provider"] ?? "InMemory",
                        ttlSeconds = options.OutputCacheEnabled ? options.OutputTtl.TotalSeconds : 0,
                    },
                    dataCache = usesDataCache
                        ? new
                        {
                            provider = config[$"Cache:DataCacheInstances:{instance}:Provider"] ?? "InMemory",
                            ttlSeconds = options.DataCacheEnabled ? options.DataCacheTtl.TotalSeconds : 0,
                        }
                        : null,
                    edge = edge is { Enabled: true }
                        ? new
                        {
                            ttlSeconds = edge.Ttl.TotalSeconds,
                            staleSeconds = (edge.StaleWhileRevalidate ?? TimeSpan.Zero).TotalSeconds,
                        }
                        : null,
                };
            }

            var endpoints = new[]
            {
                new
                {
                    url = "/api/promotions",
                    domain = "promotions",
                    label = "Promotions (Getting started)",
                    cache = CacheFor("promotions", usesDataCache: false),
                    method = "GET",
                    group = "getting-started",
                },
                new
                {
                    url = "/api/vary-demo",
                    domain = "vary-demo",
                    label = "Vary demo (Accept + ?lang=)",
                    cache = CacheFor("vary-demo"),
                    method = "GET",
                    group = "vary",
                },
                new
                {
                    url = "/api/products/{id:int}",
                    domain = "catalog",
                    label = "Product GET/PUT (Getting started)",
                    cache = CacheFor("catalog"),
                    method = "GET",
                    group = "getting-started",
                },
                new
                {
                    url = "/api/demo/search",
                    domain = "product-search",
                    label = "POST search (identity contract)",
                    cache = CacheFor("product-search", usesEdge: false),
                    method = "POST",
                    group = "post",
                },
                new
                {
                    url = "/api/demo/products",
                    domain = "product-search",
                    label = "POST create (no identity)",
                    cache = CacheFor("product-search", usesDataCache: false, usesEdge: false),
                    method = "POST",
                    group = "post",
                },
                new
                {
                    url = "/api/crud/products/{id}",
                    domain = "product-crud",
                    label = "Additional CRUD product",
                    cache = CacheFor("product-crud"),
                    method = "GET",
                    group = "extra",
                },
            };

            return Results.Json(endpoints);
        }));

        // Returns the raw appsettings.json content for the JSON editor.
        NoOutputCache(app.MapGet("/api/demo/appsettings", (IWebHostEnvironment env) =>
        {
            string path = Path.Combine(env.ContentRootPath, "appsettings.json");
            string content = File.ReadAllText(path);
            return Results.Text(content, "application/json");
        }));

        // Saves the appsettings.json from the JSON editor. Validates JSON first.
        NoOutputCache(app.MapPut("/api/demo/appsettings", async (
            HttpRequest request,
            IWebHostEnvironment env,
            IConfiguration config) =>
        {
            using var reader = new StreamReader(request.Body);
            string raw = await reader.ReadToEndAsync();

            // Validate JSON before saving
            try
            {
                JsonDocument.Parse(raw);
            }
            catch (JsonException ex)
            {
                return Results.Problem(
                    title: "Invalid JSON",
                    detail: ex.Message,
                    statusCode: 400);
            }

            string path = Path.Combine(env.ContentRootPath, "appsettings.json");

            try
            {
                var doc = JsonDocument.Parse(raw);
                string formatted = JsonSerializer.Serialize(doc, new JsonSerializerOptions { WriteIndented = true });
                await File.WriteAllTextAsync(path, formatted);
            }
            catch (Exception ex)
            {
                return Results.Problem(
                    title: "Failed to save appsettings.json",
                    detail: ex.Message,
                    statusCode: 500);
            }

            // Multi-instance labs: bind mounts may not raise FileSystemWatcher — apply this write now.
            // Reload only: new TTL/client headers apply on the next request via options snapshot.
            // A changed Version clears that domain's previous generation; any other purge is a separate
            // playground action (Invalidate domain / entity).
            if (config is IConfigurationRoot root)
                root.Reload();

            return Results.Ok(new { saved = true, at = DateTimeOffset.UtcNow });
        }));

        NoOutputCache(app.MapPost("/api/demo/invalidate/{domain}", async (string domain, ICacheOrchestratorInvalidator inv) =>
        {
            await inv.InvalidateDomainAsync(domain);
            return Results.Ok(new { invalidated = domain, at = DateTimeOffset.UtcNow });
        }));

        // Purge one entity tag only (playground CRUD demo) — does not change the in-memory "DB".
        NoOutputCache(app.MapPost("/api/demo/invalidate-entity/{domain}/{entityKind}/{id}", async (
            string domain,
            string entityKind,
            string id,
            ICacheOrchestratorInvalidator inv) =>
        {
            if (DomainName.Normalize(domain) == "product-crud" && DomainName.NormalizeEntityKind(entityKind) == "products")
                id = ProductCache.CanonicalId(id);
            CacheInvalidationResult result = await inv.InvalidateEntityAsync(domain, entityKind, id);
            return Results.Ok(new
            {
                invalidatedEntity = new { domain, entityKind, id },
                result.Tags,
                at = DateTimeOffset.UtcNow,
                tip = "GET the entity again — server MISS if browser cache is off; body still old until PUT updates the store."
            });
        }));

        // --- Dynamic CRUD demo (entity invalidation under a stable Version) ---
        // Same SQLite store as Getting started (/api/products).
        app.MapGet("/api/crud/products/{id}", async (
            HttpContext http,
            string id,
            IDomainDataCache cache,
            PlaygroundProductStore store) =>
        {
            var product = await cache.GetOrSetEntityAsync(http, async ct =>
            {
                await Task.Delay(40, ct).ConfigureAwait(false);
                PlaygroundProduct? row = await store.GetAsync(id, ct).ConfigureAwait(false);
                if (row is null)
                    return null;
                return new
                {
                    row.Id,
                    row.Name,
                    row.Price,
                    row.UpdatedAt,
                    loadedAt = DateTimeOffset.UtcNow
                };
            });

            return product is null ? Results.NotFound() : Results.Json(product);
        }).WithMetadata(new ProductCache.SqliteIdentity())
          .CacheOutputWithDomain("product-crud", resourceRouteKey: "id", entityKind: "products");

        app.MapPut("/api/crud/products/{id}", async (
            string id,
            ProductUpdateDto body,
            PlaygroundProductStore store,
            ICacheOrchestratorInvalidator inv,
            CancellationToken cancellationToken) =>
        {
            PlaygroundProduct updated = new(
                id,
                string.IsNullOrWhiteSpace(body.Name) ? $"Product {id}" : body.Name,
                body.Price,
                DateTimeOffset.UtcNow);

            await store.UpsertAsync(
                updated.Id,
                updated.Name,
                updated.Price,
                updated.UpdatedAt,
                cancellationToken).ConfigureAwait(false);

            if (!await ProductCache.InvalidateAsync(inv, id, app.Logger).ConfigureAwait(false))
                return ProductCache.Incomplete();

            return Results.Json(new
            {
                saved = true,
                product = updated,
                invalidatedEntity = id,
                tip = "GET /api/crud/products/" + id + " again — should be MISS then new price"
            });
        });

        app.MapGet("/api/crud/products", async (PlaygroundProductStore store, CancellationToken cancellationToken) =>
        {
            IReadOnlyList<PlaygroundProduct> products = await store.ListAsync(cancellationToken)
                .ConfigureAwait(false);
            return Results.Json(products);
        });
    }

    private sealed class ProductUpdateDto
    {
        public string? Name { get; set; }
        public decimal Price { get; set; }
    }
}
