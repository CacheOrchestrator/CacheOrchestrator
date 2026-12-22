# CacheOrchestrator EF Core sample

A product list and product details from PostgreSQL. Both are cached for ten minutes, yet every read after a write returns the new data. The application contains no invalidation calls. It maps the entity once and saves as usual.

## Run

You need Docker for the database.

```bash
docker compose -f samples/CacheOrchestrator.EfCore/compose.yml up -d --wait
dotnet run --project samples/CacheOrchestrator.EfCore
```

## Try it

Read the list and a detail twice. The second response shows `oc=hit` in `X-CacheOrchestrator`.

```bash
curl -i http://localhost:5291/products
curl -i http://localhost:5291/products
curl -i http://localhost:5291/products/-1
curl -i http://localhost:5291/products/-1
```

Add a product and read the list. The new row is there although the list was cached.

```bash
curl -i -X POST http://localhost:5291/products -H "Content-Type: application/json" -d '{"name":"Cocoa","price":5.1}'
curl -i http://localhost:5291/products
```

Read the detail of Tea again. It is still a hit, because adding Cocoa did not change it. Now change its price. The detail and the list both return the new price.

```bash
curl -i http://localhost:5291/products/-1
curl -i -X PUT http://localhost:5291/products/-1 -H "Content-Type: application/json" -d '{"name":"Tea","price":4.9}'
curl -i http://localhost:5291/products/-1
curl -i http://localhost:5291/products
```

Remove the database when you finish:

```bash
docker compose -f samples/CacheOrchestrator.EfCore/compose.yml down -v
```

## How it works

| Place | Code |
|-------|------|
| [ShopDbContext.cs](ShopDbContext.cs) | `CacheInvalidate("shop", "products")` maps the entity to a domain and kind |
| [Program.cs](Program.cs) | `AddCacheOrchestratorInvalidation` attaches the interceptors to the `DbContext` |
| [Program.cs](Program.cs) | The two GET endpoints use the same domain and kind |

After a commit the package clears the changed detail and all lists of its kind. It does not see `ExecuteUpdate`, `ExecuteDelete` or changes made by other programs. See [EF Core invalidation](../../docs/reference/ef-core-invalidation.md) for transactions and limits.

The sample runs as one process. With several instances, add [Redis or HttpBus](../../docs/reference/ef-core-invalidation.md#multi-instance) so that a write on one instance also clears the others.
