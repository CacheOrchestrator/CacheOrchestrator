using CacheOrchestrator.Edge.Tags;
using System.Security.Cryptography;
using System.Text;

namespace CacheOrchestrator.Edge.UnitTests;

public class EdgeTagProjectorTests
{
    [Fact]
    public void Project_IsStableOpaqueAndNamespaceScoped()
    {
        var sut = new EdgeTagProjector();

        string first = sut.Project("shop", "entity:catalog:products:Customer-42");
        string again = sut.Project("shop", "entity:catalog:products:Customer-42");
        string otherNamespace = sut.Project("other", "entity:catalog:products:Customer-42");

        first.Should().Be(again);
        first.Should().StartWith("coe1-");
        first.Should().NotContain("Customer-42");
        first.Should().NotBe(otherNamespace);
        first.Should().MatchRegex("^[a-z0-9-]+$");
    }

    [Fact]
    public void Project_FormatMatchesResponsesStoredByEarlierVersions() =>
        new EdgeTagProjector().Project("shop", "domain:catalog").Should().Be("coe1-" +
            Sha("shop")[..16] + "-" + Sha("domain:catalog"));

    [Fact]
    public void ProjectAll_KeepsOrderReusesTheResultAndSeparatesNamespacesAndLists()
    {
        var sut = new EdgeTagProjector();
        string[] tags = ["domain:c", "entity:c:p:1", "entity:c:p:2"];

        EdgeTagList first = sut.ProjectAll("shop", tags);
        first.Should().Equal(tags.Select(tag => sut.Project("shop", tag)));
        first.HeaderBytes.Should().Be(string.Join(',', first).Length);
        sut.ProjectAll("shop", tags.ToArray()).Should().BeSameAs(first);
        EdgeTagList.Join(first, ',').Should().Be(string.Join(',', first)).And.BeSameAs(EdgeTagList.Join(first, ','));
        EdgeTagList.Join(first, ' ').Should().Be(string.Join(' ', first));

        sut.ProjectAll("other", tags).Should().NotEqual(first);
        sut.ProjectAll("shop", tags[..2]).Should().HaveCount(2);

        // The caller's list may change after the call.
        tags[2] = "entity:c:p:3";
        sut.ProjectAll("shop", tags)[2].Should().Be(sut.Project("shop", "entity:c:p:3"));
        sut.ProjectAll("shop", ["domain:c", "entity:c:p:1", "entity:c:p:2"]).Should().BeSameAs(first);
    }

    [Fact]
    public async Task Project_ConcurrentHighCardinality_StaysBoundedAndCorrect()
    {
        var sut = new EdgeTagProjector();
        await Parallel.ForAsync(0, 40_000, TestContext.Current.CancellationToken, (i, _) =>
        {
            string tag = "entity:c:p:" + (i % 20_000);
            sut.ProjectAll("shop", [tag])[0].Should().EndWith(Sha(tag));
            return ValueTask.CompletedTask;
        });

        sut.CachedTagCount.Should().BeInRange(1, 2 * EdgeTagProjector.TagGenerationSize + Environment.ProcessorCount);
        sut.CachedListCount.Should().BeInRange(1, 2 * EdgeTagProjector.ListGenerationSize + Environment.ProcessorCount);
        sut.Project("shop", new string('x', 5_000)).Should().EndWith(Sha(new string('x', 5_000)));
    }

    private static string Sha(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}
