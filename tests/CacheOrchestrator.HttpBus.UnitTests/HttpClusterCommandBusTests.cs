using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.ServiceDiscovery;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using CacheOrchestrator.Cluster;
using CacheOrchestrator.HttpBus;
using CacheOrchestrator.Invalidation;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using System.Net;

namespace CacheOrchestrator.HttpBus.UnitTests;

public class HttpClusterCommandBusTests
{
    [Fact]
    public void BuildApplyUri_CombinesBaseAndPrefix()
    {
        Uri uri = HttpClusterCommandBus.BuildApplyUri(
            new Uri("http://10.0.0.1:8080/"),
            "/cache-admin/local");

        uri.ToString().Should().Be("http://10.0.0.1:8080/cache-admin/local/cluster/apply");
    }

    [Fact]
    public async Task PublishAsync_SkipsSelfAndPostsToPeers()
    {
        List<HttpRequestMessage> seen = [];
        RecordingHandler handler = new(seen, HttpStatusCode.OK);

        IHttpClientFactory factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(HttpClusterCommandBus.HttpClientName)
            .Returns(new HttpClient(handler) { BaseAddress = null });

        IClusterMembership membership = Substitute.For<IClusterMembership>();
        membership.Kind.Returns("Static");
        membership.GetPeersAsync(Arg.Any<CancellationToken>()).Returns(
        [
            new ClusterPeer("a", new Uri("http://127.0.0.1:5001")),
            new ClusterPeer("b", new Uri("http://127.0.0.1:5002"))
        ]);

        IInstanceIdProvider instanceId = Substitute.For<IInstanceIdProvider>();
        instanceId.InstanceId.Returns("a");

        IOptionsMonitor<HttpBusOptions> options = new FixedOptionsMonitor<HttpBusOptions>(new HttpBusOptions
        {
            Admin = { RoutePrefix = "/cache-admin/local", ApiKey = "k" },
            Cluster =
            {
                Bus =
                {
                    Enabled = true,
                    PeerTimeoutMs = 2000,
                    MaxParallelism = 8,
                    Membership = "Static"
                }
            }
        });

        HttpClusterCommandBus bus = new(
            factory,
            membership,
            instanceId,
            options,
            NullLogger<HttpClusterCommandBus>.Instance);

        InvalidateCommand command = new()
        {
            CommandId = Guid.NewGuid(),
            OriginInstanceId = "a",
            Namespace = "app1",
            TimestampUtc = DateTimeOffset.UtcNow,
            Kind = CacheInvalidationKind.Domain,
            Scope = "products",
            Tags = ["domain:products"],
            Domain = "products"
        };

        ClusterPublishResult published = await bus.PublishAsync(command, TestContext.Current.CancellationToken);

        published.AllSucceeded.Should().BeTrue();
        published.Peers.Should().ContainSingle(p => p.PeerId == "b" && p.Succeeded);
        seen.Should().ContainSingle();
        seen[0].Method.Should().Be(HttpMethod.Post);
        seen[0].RequestUri!.ToString().Should().Be("http://127.0.0.1:5002/cache-admin/local/cluster/apply");
        seen[0].Headers.Contains(ClusterEndpointAuth.HeaderName).Should().BeTrue();
    }

    [Fact]
    public async Task PublishAsync_PeerHttpFailure_ReportsIncomplete()
    {
        List<HttpRequestMessage> seen = [];
        RecordingHandler handler = new(seen, HttpStatusCode.ServiceUnavailable);

        IHttpClientFactory factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(HttpClusterCommandBus.HttpClientName)
            .Returns(new HttpClient(handler) { BaseAddress = null });

        IClusterMembership membership = Substitute.For<IClusterMembership>();
        membership.Kind.Returns("Static");
        membership.GetPeersAsync(Arg.Any<CancellationToken>()).Returns(
        [
            new ClusterPeer("a", new Uri("http://127.0.0.1:5001")),
            new ClusterPeer("b", new Uri("http://127.0.0.1:5002"))
        ]);

        IInstanceIdProvider instanceId = Substitute.For<IInstanceIdProvider>();
        instanceId.InstanceId.Returns("a");

        IOptionsMonitor<HttpBusOptions> options = new FixedOptionsMonitor<HttpBusOptions>(new HttpBusOptions
        {
            Admin = { RoutePrefix = "/cache-admin/local", ApiKey = "k" },
            Cluster =
            {
                Bus =
                {
                    Enabled = true,
                    PeerTimeoutMs = 2000,
                    MaxParallelism = 8,
                    Membership = "Static"
                }
            }
        });

        HttpClusterCommandBus bus = new(
            factory,
            membership,
            instanceId,
            options,
            NullLogger<HttpClusterCommandBus>.Instance);

        InvalidateCommand command = new()
        {
            CommandId = Guid.NewGuid(),
            OriginInstanceId = "a",
            Namespace = "app1",
            TimestampUtc = DateTimeOffset.UtcNow,
            Kind = CacheInvalidationKind.Domain,
            Scope = "products",
            Tags = ["domain:products"],
            Domain = "products"
        };

        ClusterPublishResult published = await bus.PublishAsync(command, TestContext.Current.CancellationToken);

        published.AllSucceeded.Should().BeFalse();
        published.Peers.Should().ContainSingle(p => p.PeerId == "b" && !p.Succeeded && p.Error != null);
    }

    [Fact]
    public async Task PublishAsync_DisabledAfterProbe_ReportsSkippedDelivery()
    {
        IClusterMembership membership = Substitute.For<IClusterMembership>();
        var options = new HttpBusOptions { Cluster = { Bus = { Enabled = true } } };
        var monitor = new FixedOptionsMonitor<HttpBusOptions>(options);
        var bus = new HttpClusterCommandBus(Substitute.For<IHttpClientFactory>(), membership,
            Substitute.For<IInstanceIdProvider>(), monitor, NullLogger<HttpClusterCommandBus>.Instance);

        bus.IsEnabled.Should().BeTrue();
        options.Cluster.Bus.Enabled = false;
        ClusterPublishResult published = await bus.PublishAsync(CreateCommand("a"), TestContext.Current.CancellationToken);

        published.AllSucceeded.Should().BeFalse();
        published.Failures.Single().Error.Should().Contain("disabled");
        await membership.DidNotReceive().GetPeersAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PublishAsync_SuccessfulEmptyMembershipRemainsSuccessful()
    {
        IClusterMembership membership = Substitute.For<IClusterMembership>();
        membership.GetPeersAsync(Arg.Any<CancellationToken>()).Returns(Array.Empty<ClusterPeer>());
        var bus = CreateBus(membership, "a", true, new ThrowingHandler());

        var result = await bus.PublishAsync(CreateCommand("a"), TestContext.Current.CancellationToken);

        result.AllSucceeded.Should().BeTrue();
        result.Peers.Should().BeEmpty();
    }

    [Fact]
    public async Task PublishAsync_CancellationDuringDiscoveryPropagates()
    {
        using var source = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        IClusterMembership membership = Substitute.For<IClusterMembership>();
        membership.GetPeersAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            source.Cancel();
            return Task.FromCanceled<IReadOnlyList<ClusterPeer>>(source.Token);
        });
        var bus = CreateBus(membership, "a", true, new ThrowingHandler());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => bus.PublishAsync(CreateCommand("a"), source.Token));
    }

    [Fact]
    public async Task PublishAsync_WhenOnlySelf_ReturnsEmpty()
    {
        IClusterMembership membership = Substitute.For<IClusterMembership>();
        membership.GetPeersAsync(Arg.Any<CancellationToken>()).Returns(
            [new ClusterPeer("a", new Uri("http://127.0.0.1:5001"))]);

        HttpClusterCommandBus bus = CreateBus(
            membership,
            instanceId: "a",
            enabled: true,
            new RecordingHandler([], HttpStatusCode.OK));

        ClusterPublishResult published = await bus.PublishAsync(CreateCommand("a"), TestContext.Current.CancellationToken);
        published.Peers.Should().BeEmpty();
    }

    [Fact]
    public async Task PublishAsync_WhenTransportFails_ReportsError()
    {
        IClusterMembership membership = Substitute.For<IClusterMembership>();
        membership.GetPeersAsync(Arg.Any<CancellationToken>()).Returns(
            [new ClusterPeer("b", new Uri("http://127.0.0.1:5002"))]);

        HttpClusterCommandBus bus = CreateBus(
            membership,
            instanceId: "a",
            enabled: true,
            new ThrowingHandler());

        ClusterPublishResult published = await bus.PublishAsync(CreateCommand("a"), TestContext.Current.CancellationToken);

        published.AllSucceeded.Should().BeFalse();
        published.Peers.Should().ContainSingle(p => p.PeerId == "b" && !p.Succeeded && p.Error == "boom");
    }

    [Fact]
    public async Task PublishAsync_WhenCallerCancels_PropagatesCancellation()
    {
        IClusterMembership membership = Substitute.For<IClusterMembership>();
        membership.GetPeersAsync(Arg.Any<CancellationToken>()).Returns(
            [new ClusterPeer("b", new Uri("http://127.0.0.1:5002"))]);
        var handler = new WaitingHandler();
        HttpClusterCommandBus bus = CreateBus(membership, "a", true, handler);
        using var canceled = new CancellationTokenSource();
        Task<ClusterPublishResult> pending = bus.PublishAsync(CreateCommand("a"), canceled.Token);
        await handler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        canceled.Cancel();
        Func<Task> wait = async () => await pending;
        await wait.Should().ThrowAsync<OperationCanceledException>();
    }

    private sealed class WaitingHandler : HttpMessageHandler
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Entered.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("Cancellation should end the request.");
        }
    }

    [Fact]
    public async Task PublishAsync_WhenCommandIsNull_Throws()
    {
        HttpClusterCommandBus bus = CreateBus(
            Substitute.For<IClusterMembership>(),
            "a",
            enabled: true,
            new RecordingHandler([], HttpStatusCode.OK));

        Func<Task<ClusterPublishResult>> act = () => bus.PublishAsync(null!, TestContext.Current.CancellationToken);
        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public void IsEnabled_FollowsOptions()
    {
        HttpClusterCommandBus bus = CreateBus(
            Substitute.For<IClusterMembership>(),
            "a",
            enabled: true,
            new RecordingHandler([], HttpStatusCode.OK));
        bus.IsEnabled.Should().BeTrue();
    }

    [Theory]
    [InlineData(null, "/cache-admin/local")]
    [InlineData("", "/cache-admin/local")]
    [InlineData("   ", "/cache-admin/local")]
    [InlineData("/custom/", "/custom")]
    [InlineData("no-slash", "no-slash")]
    public void ResolveRoutePrefix_UsesAdminPrefixOrDefault(string? prefix, string expected)
    {
        HttpBusOptions options = new();
        options.Admin.RoutePrefix = prefix!;
        HttpClusterCommandBus.ResolveRoutePrefix(options).Should().Be(expected);
    }

    [Fact]
    public void ResolveApiKey_PrefersBusKeyOverAdmin()
    {
        HttpBusOptions options = new();
        options.Admin.ApiKey = "admin";
        options.Cluster.Bus.ApiKey = "bus";
        HttpClusterCommandBus.ResolveApiKey(options).Should().Be("bus");
    }

    [Fact]
    public void ResolveApiKey_FallsBackToAdminThenNull()
    {
        HttpBusOptions adminOnly = new();
        adminOnly.Admin.ApiKey = "admin";
        HttpClusterCommandBus.ResolveApiKey(adminOnly).Should().Be("admin");

        HttpClusterCommandBus.ResolveApiKey(new HttpBusOptions()).Should().BeNull();
    }

    [Fact]
    public void BuildApplyUri_AddsLeadingSlashWhenMissing()
    {
        Uri uri = HttpClusterCommandBus.BuildApplyUri(new Uri("http://10.0.0.1:8080"), "cache-admin/local");
        uri.ToString().Should().Be("http://10.0.0.1:8080/cache-admin/local/cluster/apply");
    }

    [Fact]
    public async Task PublishAsync_ListedPeerWithThisInstanceId_IsAFailure()
    {
        IClusterMembership membership = Substitute.For<IClusterMembership>();
        membership.GetPeersAsync(Arg.Any<CancellationToken>()).Returns(
            [new ClusterPeer("b", new Uri("http://127.0.0.1:5002"))]);
        var bus = CreateBus(membership, "a", true,
            new RecordingHandler([], HttpStatusCode.OK, """{"applied":false,"reason":"origin-is-self"}"""));

        var result = await bus.PublishAsync(CreateCommand("a"), TestContext.Current.CancellationToken);

        // The peer evicted nothing: two hosts share Cache:InstanceId.
        result.AllSucceeded.Should().BeFalse();
        result.Failures.Single().Error.Should().Contain("same InstanceId");
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, false)]
    public async Task PublishAsync_DiscoveredSet_AllowsOneSelfReply(int endpoints, bool expected)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<IServiceEndpointProviderFactory>(new FixedEndpoints(endpoints));
        services.AddServiceDiscovery();
        await using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptionsMonitor<HttpBusOptions>>();
        options.CurrentValue.Cluster.Bus.ServiceDiscovery.ServiceName = "http://svc";
        var membership = new ServiceDiscoveryClusterMembership(
            provider.GetRequiredService<ServiceEndpointResolver>(), options,
            NullLogger<ServiceDiscoveryClusterMembership>.Instance);
        var bus = CreateBus(membership, "a", true,
            new RecordingHandler([], HttpStatusCode.OK, """{"applied":false,"reason":"origin-is-self"}"""));

        var result = await bus.PublishAsync(CreateCommand("a"), TestContext.Current.CancellationToken);

        // A discovered set contains this instance once. A second self reply is another host with our ID.
        result.Peers.Should().HaveCount(endpoints);
        result.AllSucceeded.Should().Be(expected);
    }

    private sealed class FixedEndpoints(int count) : IServiceEndpointProviderFactory
    {
        public bool TryCreateProvider(ServiceEndpointQuery query, [NotNullWhen(true)] out IServiceEndpointProvider? provider)
        {
            provider = new Provider(count);
            return true;
        }

        private sealed class Provider(int count) : IServiceEndpointProvider
        {
            public ValueTask PopulateAsync(IServiceEndpointBuilder builder, CancellationToken cancellationToken)
            {
                for (int i = 0; i < count; i++)
                    builder.Endpoints.Add(ServiceEndpoint.Create(new IPEndPoint(IPAddress.Loopback, 5001 + i)));
                return ValueTask.CompletedTask;
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task PublishAsync_UnreachablePeer_IsSkippedUntilThePauseEnds()
    {
        IClusterMembership membership = Substitute.For<IClusterMembership>();
        membership.GetPeersAsync(Arg.Any<CancellationToken>()).Returns(
            [new ClusterPeer("b", new Uri("http://127.0.0.1:5002"))]);
        List<HttpRequestMessage> seen = [];
        var bus = CreateBus(membership, "a", true, new RefusingHandler(seen));

        (await bus.PublishAsync(CreateCommand("a"), TestContext.Current.CancellationToken)).AllSucceeded.Should().BeFalse();
        var skipped = await bus.PublishAsync(CreateCommand("a"), TestContext.Current.CancellationToken);

        // One dead peer costs one attempt, not one per command.
        skipped.AllSucceeded.Should().BeFalse();
        skipped.Failures.Single().Error.Should().Contain("skipped");
        seen.Should().HaveCount(1);

        // Once the pause has ended the peer is called again.
        var retrying = CreateBus(membership, "a", true, new RefusingHandler(seen));
        retrying.UnreachablePeerSkip = TimeSpan.Zero;
        await retrying.PublishAsync(CreateCommand("a"), TestContext.Current.CancellationToken);
        await retrying.PublishAsync(CreateCommand("a"), TestContext.Current.CancellationToken);
        seen.Should().HaveCount(3);
    }

    private sealed class RefusingHandler(List<HttpRequestMessage> seen) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            seen.Add(request);
            throw new HttpRequestException("connection refused");
        }
    }

    private static HttpClusterCommandBus CreateBus(
        IClusterMembership membership,
        string instanceId,
        bool enabled,
        HttpMessageHandler handler)
    {
        IHttpClientFactory factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(HttpClusterCommandBus.HttpClientName)
            .Returns(new HttpClient(handler) { BaseAddress = null });

        IInstanceIdProvider instance = Substitute.For<IInstanceIdProvider>();
        instance.InstanceId.Returns(instanceId);

        IOptionsMonitor<HttpBusOptions> options = new FixedOptionsMonitor<HttpBusOptions>(new HttpBusOptions
        {
            Admin = { RoutePrefix = "/cache-admin/local", ApiKey = "k" },
            Cluster = { Bus = { Enabled = enabled, PeerTimeoutMs = 2000, MaxParallelism = 8 } }
        });

        return new HttpClusterCommandBus(
            factory,
            membership,
            instance,
            options,
            NullLogger<HttpClusterCommandBus>.Instance);
    }

    private static InvalidateCommand CreateCommand(string origin) => new()
    {
        CommandId = Guid.NewGuid(),
        OriginInstanceId = origin,
        Namespace = "app1",
        TimestampUtc = DateTimeOffset.UtcNow,
        Kind = CacheInvalidationKind.Domain,
        Scope = "products",
        Tags = ["domain:products"],
        Domain = "products"
    };

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            throw new HttpRequestException("boom");
    }

    private sealed class RecordingHandler(List<HttpRequestMessage> seen, HttpStatusCode status,
        string body = """{"status":"Applied","applied":true,"succeeded":true}""") : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            seen.Add(request);
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("<html>fallback</html>", false)]
    [InlineData("{}", false)]
    [InlineData("null", false)]
    [InlineData("""{"status":"Failed","applied":false,"succeeded":false}""", false)]
    [InlineData("""{"status":"Applied","applied":false,"succeeded":true}""", false)]
    [InlineData("""{"status":"Applied","applied":true,"succeeded":true,"commandId":"00000000-0000-0000-0000-000000000000"}""", false)]
    [InlineData("""{"status":"Applied","applied":true,"succeeded":true,"commandType":"Other"}""", false)]
    [InlineData("""{"status":"AlreadyApplied","applied":false,"succeeded":true}""", true)]
    [InlineData("""{"applied":false,"reason":"origin-is-self"}""", false)]
    [InlineData("""{"status":"Applied","applied":true,"succeeded":true,"CommandId":"00000000-0000-0000-0000-000000000000"}""", false)]
    [InlineData("""{"status":"Applied","applied":true,"succeeded":true,"errors":["failure"]}""", false)]
    [InlineData("""{"status":"Applied","applied":true,"succeeded":true,"invalidation":{"succeeded":false}}""", false)]
    [InlineData("""{"status":"Applied","applied":true,"succeeded":true,"invalidation":{"outputSucceeded":false}}""", false)]
    [InlineData("""{"status":"Applied","applied":true,"succeeded":true,"invalidation":{"parts":[{"isSkipped":true}]}}""", false)]
    [InlineData("""{"status":"AlreadyApplied","succeeded":true,"reason":"already-applied"}""", true)]
    [InlineData("""{"reason":"origin-is-self"}""", false)]
    [InlineData("""{"status":"Applied","applied":true,"succeeded":false,"Succeeded":true}""", false)]
    [InlineData("""{"status":"Applied","applied":true,"Succeeded":true,"succeeded":false}""", false)]
    [InlineData("""{"status":"Failed","Status":"Applied","applied":true,"succeeded":true}""", false)]
    [InlineData("""{"status":"Applied","applied":true,"succeeded":true,"invalidation":{"succeeded":false,"succeeded":true}}""", false)]
    [InlineData("""{"status":"Applied","applied":true,"succeeded":true,"invalidation":{"parts":[{"isSkipped":true,"IsSkipped":false}]}}""", false)]
    [InlineData("""{"Status":"Applied","Applied":true,"Succeeded":true,"Invalidation":{"Succeeded":true,"Parts":[{"Succeeded":true},{"Succeeded":true}]}}""", true)]
    public async Task PublishAsync_RequiresAcknowledgement(string body, bool expected)
    {
        IClusterMembership membership = Substitute.For<IClusterMembership>();
        membership.GetPeersAsync(Arg.Any<CancellationToken>()).Returns(
            [new ClusterPeer("b", new Uri("http://127.0.0.1:5002"))]);
        var bus = CreateBus(membership, "a", true, new RecordingHandler([],
            body.Length == 0 ? HttpStatusCode.NoContent : HttpStatusCode.OK, body));
        var result = await bus.PublishAsync(CreateCommand("a"), TestContext.Current.CancellationToken);
        result.AllSucceeded.Should().Be(expected);
    }

    [Theory]
    [InlineData(1, true, "products", "[]", true)]
    [InlineData(1, false, "products", "[]", false)]
    [InlineData(1, true, "other", "[]", false)]
    [InlineData(1, true, "products", """["unclassified"]""", false)]
    [InlineData(-1, true, "products", "[]", false)]
    public async Task PublishAsync_ObserverWarningsRequireConfirmedEviction(
        int count, bool data, string domain, string errors, bool expected)
    {
        var command = CreateCommand("a");
        string body = $$$"""
            {"status":"Applied","commandId":"{{{command.CommandId}}}","commandType":"InvalidateCommand",
             "succeeded":true,"applied":true,"observerWarningCount":{{{count}}},
             "invalidation":{"succeeded":true,"dataCacheSucceeded":{{{data.ToString().ToLowerInvariant()}}},
              "outputSucceeded":true,"tags":["domain:{{{domain}}}"],"scope":"products","errors":{{{errors}}}}}
            """;
        var membership = Substitute.For<IClusterMembership>();
        membership.GetPeersAsync(Arg.Any<CancellationToken>()).Returns(
            [new ClusterPeer("b", new Uri("http://127.0.0.1:5002"))]);
        var bus = CreateBus(membership, "a", true, new RecordingHandler([], HttpStatusCode.OK, body));
        var result = await bus.PublishAsync(command, TestContext.Current.CancellationToken);
        Assert.Equal(expected, result.AllSucceeded);
    }

    [Fact]
    public async Task PublishAsync_IncompleteBodyHonorsPeerTimeout()
    {
        IClusterMembership membership = Substitute.For<IClusterMembership>();
        membership.GetPeersAsync(Arg.Any<CancellationToken>()).Returns(
            [new ClusterPeer("b", new Uri("http://127.0.0.1:5002"))]);
        var bus = CreateBus(membership, "a", true, new IncompleteHandler());
        var result = await bus.PublishAsync(CreateCommand("a"), TestContext.Current.CancellationToken);
        result.Peers.Single().Error.Should().Contain("Timed out");
    }

    private sealed class IncompleteHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StalledStream()) });
    }

    private sealed class StalledStream : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);
            return 0;
        }
    }

    [Theory]
    [InlineData("""{"scope":"other","tags":["domain:products"]}""", false)]
    [InlineData("""{"scope":"products","tags":["domain:other"]}""", false)]
    [InlineData("""{"scope":"products","tags":null}""", false)]
    [InlineData("""{"scope":null}""", false)]
    [InlineData("""{"scope":"products","tags":[]}""", false)]
    [InlineData("""{"parts":[{"scope":"other"}]}""", false)]
    [InlineData("""{"scope":"products","tags":["domain:products"]}""", true)]
    [InlineData("""{"succeeded":true}""", true)]
    public async Task PublishAsync_ValidatesAcknowledgedTarget(string target, bool valid)
    {
        var command = CreateCommand("a");
        string body = $$$"""
            {"status":"Applied","commandId":"{{{command.CommandId}}}","succeeded":true,"applied":true,"invalidation":{{{target}}}}
            """;
        var membership = Substitute.For<IClusterMembership>();
        membership.GetPeersAsync(Arg.Any<CancellationToken>()).Returns(
            [new ClusterPeer("b", new Uri("http://127.0.0.1:5002"))]);
        var bus = CreateBus(membership, "a", true, new RecordingHandler([], HttpStatusCode.OK, body));
        var result = await bus.PublishAsync(command, TestContext.Current.CancellationToken);
        Assert.Equal(valid, result.AllSucceeded);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("A", true)]
    [InlineData("other", false)]
    public async Task PublishAsync_SingleIdBatchAcceptsReceiverEntityScope(string? entityId, bool expected)
    {
        var command = CreateCommand("a") with
        {
            Kind = CacheInvalidationKind.Entity, EntityKind = "item", Scope = "products/item",
            EntityId = entityId, ResourceIds = ["A"], Tags = ["entity:products:item:A"]
        };
        var membership = Substitute.For<IClusterMembership>();
        membership.GetPeersAsync(Arg.Any<CancellationToken>()).Returns(
            [new ClusterPeer("b", new Uri("http://127.0.0.1:5002"))]);
        var bus = CreateBus(membership, "a", true, new RecordingHandler([], HttpStatusCode.OK, """
            {"status":"Applied","applied":true,"succeeded":true,
             "invalidation":{"scope":"products/item/A","tags":["entity:products:item:A"]}}
            """));
        Assert.Equal(expected, (await bus.PublishAsync(command, TestContext.Current.CancellationToken)).AllSucceeded);
    }

    [Fact]
    public async Task PublishAsync_StaticSkipsOnlyExactSelf()
    {
        List<HttpRequestMessage> sent = [];
        var membership = Substitute.For<IClusterMembership>();
        membership.Kind.Returns("Static");
        membership.GetPeersAsync(Arg.Any<CancellationToken>()).Returns(
            [new ClusterPeer("a", new Uri("http://127.0.0.1:5001")),
             new ClusterPeer("A", new Uri("http://127.0.0.1:5002"))]);
        var bus = CreateBus(membership, "a", true, new RecordingHandler(sent, HttpStatusCode.OK));
        var result = await bus.PublishAsync(CreateCommand("a"), TestContext.Current.CancellationToken);
        Assert.True(result.AllSucceeded);
        Assert.Equal(5002, Assert.Single(sent).RequestUri!.Port);
        Assert.Equal("A", Assert.Single(result.Peers).PeerId);
    }
}
