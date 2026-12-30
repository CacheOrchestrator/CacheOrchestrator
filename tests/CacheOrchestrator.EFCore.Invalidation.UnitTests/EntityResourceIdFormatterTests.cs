using CacheOrchestrator.Configuration;
using CacheOrchestrator.EFCore;
using Microsoft.EntityFrameworkCore;

namespace CacheOrchestrator.EFCore.Invalidation.UnitTests;

public class EntityResourceIdFormatterTests
{
    [Fact]
    public void GuidPk_MatchesNormalizedRouteValue()
    {
        var id = Guid.Parse("AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE");
        using GuidDbContext db = Create(id);

        string? formatted = EntityResourceIdFormatter.TryFormat(db.Entry(db.Rows.Single()));
        string fromRoute = DomainName.NormalizeResourceId(id.ToString());
        string fromUpperRoute = DomainName.NormalizeResourceId("AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE");

        formatted.Should().Be(fromRoute);
        formatted.Should().Be(fromUpperRoute);
        formatted.Should().Be("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
    }

    [Fact]
    public void ByteArrayPk_FormatsAsLowerHex()
    {
        byte[] id = [0xAB, 0xCD];
        using ByteDbContext db = CreateBytes(id);

        string? formatted = EntityResourceIdFormatter.TryFormat(db.Entry(db.Rows.Single()));
        formatted.Should().Be("abcd");
    }

    [Fact]
    public void TryFormat_WhenEntryIsNull_Throws()
    {
        Func<string?> act = () => EntityResourceIdFormatter.TryFormat(null!);
        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void TimePk_MatchesTypedDependencyAtTickPrecision()
    {
        using var db = CreateBytes([1]);
        var row = new TimeRow { Id = DateTime.UnixEpoch.AddTicks(1) };
        string? formatted = EntityResourceIdFormatter.TryFormat(db.Entry(row));
        Assert.Equal("1970-01-01T00:00:00.0000001", formatted);
        Assert.Equal(formatted, Assert.Single(Entity.EntityCache.Create("item")
            .DependsOn("times", DateTime.SpecifyKind(row.Id, DateTimeKind.Unspecified)).Footprint.DependsOn).ResourceId);
    }

    [Fact]
    public void ConvertedPk_AlsoFormatsTheStoredValue()
    {
        using ConvertedDbContext db = new(new DbContextOptionsBuilder<ConvertedDbContext>()
            .UseSqlite("DataSource=:memory:").Options);

        // A route value caches "5" and "2"; a typed id caches the model text. Both must be invalidated.
        var typed = db.Entry(new TypedRow { Id = new TypedId(5) });
        EntityResourceIdFormatter.TryFormat(typed).Should().Be(DomainName.NormalizeResourceId(new TypedId(5).ToString()));
        EntityResourceIdFormatter.TryFormatProvider(typed).Should().Be("5");

        var status = db.Entry(new EnumRow { Id = RowStatus.Closed });
        EntityResourceIdFormatter.TryFormat(status).Should().Be(DomainName.NormalizeResourceId("Closed"));
        EntityResourceIdFormatter.TryFormatProvider(status).Should().Be("2");

        EntityResourceIdFormatter.TryFormatProvider(db.Entry(new GuidRow { Id = Guid.NewGuid() })).Should().BeNull();
    }

    public readonly record struct TypedId(int Value);

    public enum RowStatus { Open = 1, Closed = 2 }

    public sealed class TypedRow
    {
        public TypedId Id { get; set; }
    }

    public sealed class EnumRow
    {
        public RowStatus Id { get; set; }
    }

    private sealed class ConvertedDbContext(DbContextOptions<ConvertedDbContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<TypedRow>().Property(row => row.Id)
                .HasConversion(id => id.Value, value => new TypedId(value)).ValueGeneratedNever();
            modelBuilder.Entity<EnumRow>().Property(row => row.Id).ValueGeneratedNever();
            modelBuilder.Entity<GuidRow>();
        }
    }

    public sealed class TimeRow
    {
        public DateTime Id { get; set; }
    }

    private static ByteDbContext CreateBytes(byte[] id)
    {
        DbContextOptions<ByteDbContext> options = new DbContextOptionsBuilder<ByteDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        ByteDbContext db = new(options);
        db.Rows.Add(new ByteRow { Id = id });
        db.SaveChanges();
        return db;
    }

    public sealed class ByteRow
    {
        public byte[] Id { get; set; } = [];
    }

    private sealed class ByteDbContext : DbContext
    {
        public ByteDbContext(DbContextOptions<ByteDbContext> options)
            : base(options)
        {
        }

        public DbSet<ByteRow> Rows => Set<ByteRow>();
        public DbSet<TimeRow> Times => Set<TimeRow>();
    }

    private static GuidDbContext Create(Guid id)
    {
        DbContextOptions<GuidDbContext> options = new DbContextOptionsBuilder<GuidDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        GuidDbContext db = new(options);
        db.Rows.Add(new GuidRow { Id = id });
        db.SaveChanges();
        return db;
    }

    public sealed class GuidRow
    {
        public Guid Id { get; set; }
    }

    private sealed class GuidDbContext : DbContext
    {
        public GuidDbContext(DbContextOptions<GuidDbContext> options)
            : base(options)
        {
        }

        public DbSet<GuidRow> Rows => Set<GuidRow>();
    }
}
