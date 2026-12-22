using CacheOrchestrator.Invalidation;

namespace CacheOrchestrator.Core.UnitTests.Invalidation;

public class InvalidationJournalTests
{
    [Fact]
    public void Only_later_evictions_of_the_same_tag_count()
    {
        var sut = new InvalidationJournal();
        sut.Mark("a");
        long position = sut.Position;
        sut.IsInvalidatedSince(position, ["a", "b"]).Should().BeFalse();

        sut.Mark("b");

        sut.IsInvalidatedSince(position, ["a"]).Should().BeFalse();
        sut.IsInvalidatedSince(position, ["a", "b"]).Should().BeTrue();
        sut.InvalidatedSince(position, ["a", "b"]).Should().Equal("b");
        sut.IsInvalidatedSince(sut.Position, ["b"]).Should().BeFalse();
    }

    [Fact]
    public void Work_older_than_the_remembered_evictions_counts_as_invalidated()
    {
        var sut = new InvalidationJournal(capacity: 2);
        long old = sut.Position;
        sut.Mark("a");
        long recent = sut.Position;
        sut.Mark("a");
        sut.Mark("b");

        sut.IsInvalidatedSince(old, ["unrelated"]).Should().BeTrue();
        sut.InvalidatedSince(old, ["unrelated"]).Should().Equal("unrelated");
        sut.IsInvalidatedSince(recent, ["unrelated"]).Should().BeFalse();
        sut.IsInvalidatedSince(recent, ["a"]).Should().BeTrue();
    }
}
