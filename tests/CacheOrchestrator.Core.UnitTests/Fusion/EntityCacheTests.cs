using CacheOrchestrator.Entity;

namespace CacheOrchestrator.Core.UnitTests.Fusion;

public class EntityCacheTests
{
    [Fact]
    public void DependsOn_ExpandsCollectionsEvenWhenBoundToScalarOverload()
    {
        int[] ids = [7, 19];
        IReadOnlyList<int> view = ids;
        var item = EntityCache.Create("item");
        foreach (var result in new[]
        {
            item.DependsOn("tags", ids), item.DependsOn<int[]>("tags", ids),
            item.DependsOn("tags", new[] { "7", "19" }), item.DependsOn("tags", ids.ToList()),
            item.DependsOn("tags", view), item.DependsOn("tags", ids.Where(i => i > 0)),
            item.DependsOn<int>("tags", ids)
        })
            Assert.Equal(["7", "19"], result.Footprint.DependsOn.Select(r => r.ResourceId));

        byte[] binary = [0, 0xab];
        Assert.Equal("00ab", Assert.Single(item.DependsOn("tags", binary).Footprint.DependsOn).ResourceId);
        var set = EntitySet.Create(new[] { ids }, _ => binary)
            .DependsOn("shared", ids).DependsOn(_ => "row", row => row)
            .DependsOn("bin", binary).BuildFootprint("items");
        Assert.Equal("00ab", Assert.Single(set.Members).ResourceId);
        Assert.Equal(["7", "19", "7", "19", "00ab"], set.DependsOn.Select(r => r.ResourceId));
    }

    [Fact]
    public void TemporalIds_PreserveTicksAndNormalizeOffsets()
    {
        var instant = DateTimeOffset.UnixEpoch.AddTicks(1);
        var item = EntityCache.Create("item").Alias("instant", instant.ToOffset(TimeSpan.FromHours(2)))
            .DependsOn("times", new TimeOnly(1));
        Assert.Equal("1970-01-01T00:00:00.0000001Z", Assert.Single(item.Footprint.Aliases).ResourceId);
        Assert.Equal("00:00:00.0000001", Assert.Single(item.Footprint.DependsOn).ResourceId);
    }

    [Fact]
    public void DependsOn_WithGenericId_FormatsCorrectly()
    {
        // Arrange
        var cache = EntityCache.Create("val");
        int id = 42;

        // Act
        EntityCache<string> updated = cache.DependsOn("category", id);

        // Assert
        Assert.Contains(updated.Footprint.DependsOn, r => r.EntityKind == "category" && r.ResourceId == "42");
    }

    [Fact]
    public void Members_WithGenericIds_FormatsCorrectly()
    {
        // Arrange
        var cache = EntityCache.Create("val");
        Guid[] ids = [Guid.Parse("11111111-1111-1111-1111-111111111111")];

        // Act
        EntityCache<string> updated = cache.Members("user", ids);

        // Assert
        Assert.Contains(updated.Footprint.Members, r => r.EntityKind == "user" && r.ResourceId == "11111111-1111-1111-1111-111111111111");
    }

    [Fact]
    public void Alias_WithGenericId_FormatsCorrectly()
    {
        // Arrange
        var cache = EntityCache.Create("val");
        long id = 123456789;

        // Act
        EntityCache<string> updated = cache.Alias("sku", id);

        // Assert
        Assert.Contains(updated.Footprint.Aliases, r => r.EntityKind == "sku" && r.ResourceId == "123456789");
    }
}
