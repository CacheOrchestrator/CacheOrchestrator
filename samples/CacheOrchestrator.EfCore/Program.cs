using CacheOrchestrator.DataCache;
using CacheOrchestrator.DependencyInjection;
using CacheOrchestrator.EfCore;
using CacheOrchestrator.EFCore;
using CacheOrchestrator.Entity;
using CacheOrchestrator.OutputCache;
using Microsoft.EntityFrameworkCore;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

builder.Services.AddCacheOrchestrator(builder.Configuration);
builder.Services.AddCacheOrchestratorEfCoreInvalidation(builder.Configuration);
builder.Services.AddDbContext<ShopDbContext>((services, options) =>
{
    options.UseNpgsql(builder.Configuration.GetConnectionString("Shop"));
    options.AddCacheOrchestratorInvalidation(services);
});

WebApplication app = builder.Build();

await using (AsyncServiceScope scope = app.Services.CreateAsyncScope())
{
    // Enough for a demo. Use migrations in an application.
    await scope.ServiceProvider.GetRequiredService<ShopDbContext>().Database.EnsureCreatedAsync();
}

app.UseCacheOrchestrator();

// A list: a kind without an id.
app.MapGet("/products", async (HttpContext http, IDomainDataCache cache, ShopDbContext db) =>
    Results.Ok(await cache.GetOrSetEntitySetAsync(http, async token => EntitySet.Create(
        await db.Products.AsNoTracking().OrderBy(p => p.Name).ToListAsync(token), p => p.Id))))
    .CacheOutputWithDomain("shop", "products");

// A detail: the id comes from the route.
app.MapGet("/products/{id:int}", async (int id, HttpContext http, IDomainDataCache cache, ShopDbContext db) =>
    await cache.GetOrSetEntityAsync(http, token =>
        db.Products.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id, token)) is { } product
        ? Results.Ok(product)
        : Results.NotFound())
    .CacheOutputWithDomain("shop", resourceRouteKey: "id", entityKind: "products");

// Writes only save. The interceptor clears the changed detail and the lists of its kind after the commit.
app.MapPost("/products", async (ProductInput input, ShopDbContext db, CancellationToken cancellationToken) =>
{
    var product = new Product { Name = input.Name, Price = input.Price };
    db.Products.Add(product);
    await db.SaveChangesAsync(cancellationToken);
    return Results.Created($"/products/{product.Id}", product);
});

app.MapPut("/products/{id:int}", async (int id, ProductInput input, ShopDbContext db, CancellationToken cancellationToken) =>
{
    if (await db.Products.FindAsync([id], cancellationToken) is not { } product)
        return Results.NotFound();
    product.Name = input.Name;
    product.Price = input.Price;
    await db.SaveChangesAsync(cancellationToken);
    return Results.Ok(product);
});

app.MapDelete("/products/{id:int}", async (int id, ShopDbContext db, CancellationToken cancellationToken) =>
{
    if (await db.Products.FindAsync([id], cancellationToken) is not { } product)
        return Results.NotFound();
    db.Products.Remove(product);
    await db.SaveChangesAsync(cancellationToken);
    return Results.NoContent();
});

app.Run();

internal sealed record ProductInput(string Name, decimal Price);
