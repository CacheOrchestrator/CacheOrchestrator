using CacheOrchestrator.EFCore;
using Microsoft.EntityFrameworkCore;

namespace CacheOrchestrator.EfCore;

public sealed class Product
{
    public int Id { get; set; }
    public required string Name { get; set; }
    public decimal Price { get; set; }
}

public sealed class ShopDbContext(DbContextOptions<ShopDbContext> options) : DbContext(options)
{
    public DbSet<Product> Products => Set<Product>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        // The same domain and kind as on the endpoints. This is all the invalidation code in the sample.
        modelBuilder.Entity<Product>().CacheInvalidate("shop", "products");
        modelBuilder.Entity<Product>().HasData(
            new Product { Id = -1, Name = "Tea", Price = 4.50m },
            new Product { Id = -2, Name = "Coffee", Price = 7.20m });
    }
}
