using CacheOrchestrator.DataCache;
using CacheOrchestrator.DependencyInjection;
using CacheOrchestrator.Diagnostics;
using CacheOrchestrator.Edge.DependencyInjection;
using CacheOrchestrator.Edge.Varnish;
using CacheOrchestrator.HttpBus;
using CacheOrchestrator.Identity;
using CacheOrchestrator.OutputCache;
using CacheOrchestrator.Redis;
using CacheOrchestrator.Sample.Data;
using CacheOrchestrator.Sample.Endpoints;
using CacheOrchestrator.Sample.Identity;
using CacheOrchestrator.Sample.Services;
using OpenTelemetry.Metrics;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

// Peers in multi-instance labs share appsettings.json; poll so B reloads when A saves.
builder.Services.AddHostedService<AppSettingsPeerReloadService>();

builder.Services.Configure<SampleSqliteOptions>(builder.Configuration.GetSection(SampleSqliteOptions.SectionName));
builder.Services.AddSingleton<PlaygroundProductStore>();

builder.Services.AddFusionCache("http-output");
builder.Services.AddCacheOrchestratorAspNetCore(builder.Configuration, o =>
{
    o.AddFusionCacheOutputCacheBackend("http-output");
    o.AddRedisBackend();
    o.AddHttpClusterBus();
});
builder.Services.AddCacheOrchestratorFusionCache(builder.Configuration);
if (builder.Configuration.GetSection("Cache:EdgeInstances").Exists())
{
    // Optional provider used by Docker Lab 06; the default playground stays edge-free.
    builder.Services.AddCacheOrchestratorEdge(
        builder.Configuration,
        edge => edge.AddVarnish());
}
builder.Services.AddCacheIdentityContract<ProductSearchIdentityContract>();
builder.Services.AddEntityRevisionContract("product-revision", async (context, cancellationToken) =>
{
    HttpContext http = context.HttpContext;
    string? id = http.Features.Get<CacheOrchestrator.Configuration.ICacheOrchestratorFeature>()?.ResourceId;
    if (id is null)
        return null;
    var store = http.RequestServices.GetRequiredService<PlaygroundProductStore>();
    var row = await store.GetAsync(id, cancellationToken).ConfigureAwait(false);
    // The sample has no rowversion column. Derive a stable revision from the complete snapshot.
    http.Items[typeof(PlaygroundProduct)] = row;
    return row is null ? null : Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
        System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(row)));
});

// Prometheus scrape endpoint for Admin Console App Metrics (compose labs or host scrape).
builder.Services.AddOpenTelemetry()
    .WithMetrics(metrics =>
    {
        metrics.AddMeter(CacheOrchestratorMetrics.MeterName);
        metrics.AddPrometheusExporter();
    });

WebApplication app = builder.Build();

await app.Services.GetRequiredService<PlaygroundProductStore>()
    .EnsureCreatedAndSeedAsync()
    .ConfigureAwait(false);

app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions
{
    // Browsers check for a new version of the UI, so a rebuilt sample never shows an old page.
    OnPrepareResponse = context => context.Context.Response.Headers.CacheControl = "no-cache",
});

// The UI uses this echo to distinguish a real server request from a response
// replayed by the browser HTTP cache. Register outside Output Cache so every
// network request gets its own value, including Output Cache hits.
const string demoRequestIdHeader = "X-Demo-Request-Id";
app.Use(async (http, next) =>
{
    string requestId = http.Request.Headers[demoRequestIdHeader].ToString();
    if (!string.IsNullOrWhiteSpace(requestId))
    {
        http.Response.OnStarting(() =>
        {
            http.Response.Headers[demoRequestIdHeader] = requestId;
            return Task.CompletedTask;
        });
    }

    await next(http);
});

app.UseRouting();
app.UseProductIdentity();
app.UseCacheOrchestrator();

app.MapCacheOrchestratorAdmin(); // no-op unless Cache:Admin:Enabled
app.MapCacheOrchestratorHttpBus(); // no-op when Cache:Cluster:Bus:Enabled is false
// Base Output Cache policy would otherwise cache /metrics; Prometheus needs live samples.
app.MapPrometheusScrapingEndpoint() // GET /metrics
    .WithMetadata(new Microsoft.AspNetCore.OutputCaching.OutputCacheAttribute { NoStore = true });

app.MapControllers();
app.MapGettingStartedEndpoints();
app.MapGet("/api/revisioned-products/{id:int}", async (
    int id, HttpContext http, IDomainDataCache cache, PlaygroundProductStore store, CancellationToken cancellationToken) =>
{
    var product = await cache.GetOrSetEntityAsync<PlaygroundProduct>(http, token =>
        http.Items.TryGetValue(typeof(PlaygroundProduct), out object? snapshot)
            ? Task.FromResult((PlaygroundProduct?)snapshot)
            : store.GetAsync(id.ToString(System.Globalization.CultureInfo.InvariantCulture), token), cancellationToken);
    return product is null ? Results.NotFound() : Results.Json(product);
}).CacheOutputWithDomain("revisioned-products", resourceRouteKey: "id", entityKind: "products")
  .WithCacheIdentity(["GET", "HEAD"], "product-revision");
app.MapVaryDemoEndpoint();
app.MapPostIdentityDemoEndpoints();
app.MapDemoStudioEndpoints();

// Config reload only (no purge). Invalidation is a separate user action.
// DomainCacheOptionsProvider already refreshes options on IOptions change.

app.MapFallbackToFile("index.html");
app.Run();
