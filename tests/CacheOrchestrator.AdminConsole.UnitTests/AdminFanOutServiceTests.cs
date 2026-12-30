using CacheOrchestrator.Admin;
using CacheOrchestrator.AdminConsole.Models;
using CacheOrchestrator.AdminConsole.Options;
using CacheOrchestrator.AdminConsole.Services;
using CacheOrchestrator.Cluster;
using CacheOrchestrator.DependencyInjection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Net.Http.Json;
using System.Text.Json;
using CacheOrchestrator.Configuration;
using CacheOrchestrator.Invalidation;
using Microsoft.Extensions.Options;

namespace CacheOrchestrator.AdminConsole.UnitTests;

public class AdminFanOutServiceTests
{
    [Fact]
    public async Task GetOverviewAsync_HealthOnly_NoTrafficCounters()
    {
        FakeAdminApiClient client = new();
        AdminFanOutService sut = CreateSut(client,
            new AdminInstanceOptions { Id = "a", Url = "http://a" },
            new AdminInstanceOptions { Id = "b", Url = "http://b" });

        OverviewDto overview = await sut.GetOverviewAsync(TestContext.Current.CancellationToken);

        overview.Instances.Should().HaveCount(2);
        overview.HealthyCount.Should().Be(2);
        overview.TopDomains.Should().BeEmpty();
        overview.TopEndpoints.Should().BeEmpty();
        overview.TotalRequests.Should().Be(0);
        overview.StatsWindow.Should().Be("metrics-store");
    }

    [Fact]
    public async Task GetInstancesAsync_SkipsKnownDownInstance_OnSecondCall()
    {
        FakeAdminApiClient client = new();
        client.FailHealth.Add("b");

        AdminFanOutService sut = CreateSut(client,
            new AdminInstanceOptions { Id = "a", Url = "http://a" },
            new AdminInstanceOptions { Id = "b", Url = "http://b" });

        await sut.GetInstancesAsync(TestContext.Current.CancellationToken);
        int afterFirst = client.HealthCallCountById.GetValueOrDefault("b");
        afterFirst.Should().Be(1);

        await sut.GetInstancesAsync(TestContext.Current.CancellationToken);
        client.HealthCallCountById.GetValueOrDefault("b").Should().Be(1, "down instance is skipped until re-probe");
        client.HealthCallCountById.GetValueOrDefault("a").Should().Be(2);
    }

    [Fact]
    public async Task GetInstancesAsync_ReprobesDownInstance_AfterDownReprobeSeconds()
    {
        FakeAdminApiClient client = new();
        client.FailHealth.Add("b");
        TestMutableTimeProvider time = new(DateTimeOffset.Parse("2026-01-01T00:00:00Z"));

        AdminFanOutService sut = CreateSut(
            client,
            time,
            downReprobeSeconds: 15,
            new AdminInstanceOptions { Id = "a", Url = "http://a" },
            new AdminInstanceOptions { Id = "b", Url = "http://b" });

        await sut.GetInstancesAsync(TestContext.Current.CancellationToken);
        client.HealthCallCountById.GetValueOrDefault("b").Should().Be(1);

        await sut.GetInstancesAsync(TestContext.Current.CancellationToken);
        client.HealthCallCountById.GetValueOrDefault("b").Should().Be(1);

        time.Advance(TimeSpan.FromSeconds(16));
        await sut.GetInstancesAsync(TestContext.Current.CancellationToken);
        client.HealthCallCountById.GetValueOrDefault("b").Should().Be(2, "re-probe after DownReprobeSeconds");
    }

    [Theory]
    [InlineData("invalidate")]
    [InlineData("version")]
    [InlineData("settings")]
    public async Task Writes_ContactAnInstanceThatWasDownAMomentAgo(string operation)
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        FakeAdminApiClient client = new();
        client.FailHealth.Add("b");
        AdminFanOutService sut = CreateSut(client,
            new AdminInstanceOptions { Id = "a", Url = "http://a" },
            new AdminInstanceOptions { Id = "b", Url = "http://b" });
        await sut.GetInstancesAsync(token);
        client.FailHealth.Clear();

        FanOutResultDto<object?> result = operation switch
        {
            "invalidate" => await sut.InvalidateAsync(new() { Scope = "domain", Domain = "catalog" }, token),
            "version" => await sut.SetVersionAsync("catalog", new() { Version = "v2" }, token),
            _ => await sut.PatchSettingsAsync("catalog", new()
            {
                Settings = new() { ["dataCache.ttlSeconds"] = JsonSerializer.SerializeToElement(30) }
            }, token)
        };

        result.Results.Select(r => r.InstanceId).Should().BeEquivalentTo("a", "b");
        IReadOnlyList<string> contacted = operation switch
        {
            "invalidate" => client.InvalidateCalls,
            "version" => client.VersionCalls,
            _ => client.SettingsCalls
        };
        contacted.Select(c => c.Split(':')[0]).Should().BeEquivalentTo("a", "b");
    }

    [Fact]
    public async Task InvalidateAsync_WhenNoBus_FansOutWithDistributeFalse()
    {
        FakeAdminApiClient client = new();
        AdminFanOutService sut = CreateSut(client,
            new AdminInstanceOptions { Id = "a", Url = "http://a" },
            new AdminInstanceOptions { Id = "b", Url = "http://b" });

        FanOutResultDto<object?> result = await sut.InvalidateAsync(
            new AdminConsoleInvalidateRequest
            {
                Scope = "domain",
                Domain = "catalog",
            },
            TestContext.Current.CancellationToken);

        result.DistributionMode.Should().Be(DistributionModes.FanOut);
        result.Distribute.Should().BeFalse();
        result.Outcome.Should().Be(WriteOutcomes.Success);
        result.FailedInstanceIds.Should().BeEmpty();
        result.Results.Should().HaveCount(2);
        client.InvalidateCalls.Should().BeEquivalentTo(["a", "b"]);
        client.LastInvalidateBody!.Distribute.Should().BeFalse();
    }

    [Fact]
    public async Task InvalidateAsync_LocalFailureIsVisibleAndDoesNotMarkTheInstanceDown()
    {
        FakeAdminApiClient client = new();
        client.Invalidations["b"] = new("catalog", [], true, false);
        AdminFanOutService sut = CreateSut(client,
            new AdminInstanceOptions { Id = "a", Url = "http://a" },
            new AdminInstanceOptions { Id = "b", Url = "http://b" });
        AdminConsoleInvalidateRequest request = new() { Domain = "catalog" };

        var partial = await sut.InvalidateAsync(request, TestContext.Current.CancellationToken);

        partial.Outcome.Should().Be(WriteOutcomes.PartialFailure);
        partial.FailedInstanceIds.Should().Equal("b");
        partial.Results.Single(r => r.InstanceId == "b").Error.Should().Contain("Output Cache");
        client.Invalidations.Clear();
        var retry = await sut.InvalidateAsync(request, TestContext.Current.CancellationToken);
        retry.Outcome.Should().Be(WriteOutcomes.Success);
        client.InvalidateCalls.Count(id => id == "b").Should().Be(2);
    }

    [Theory]
    [InlineData("data", "Data Cache")]
    [InlineData("both", "Data Cache and Output Cache")]
    [InlineData("skipped", "skipped")]
    [InlineData("missing", "missing")]
    public async Task InvalidateAsync_RequiresConfirmedLocalSuccess(string scenario, string expected)
    {
        FakeAdminApiClient client = new();
        client.Invalidations["a"] = scenario switch
        {
            "data" => new("catalog", [], false, true),
            "both" => new("catalog", [], false, false),
            "skipped" => CacheInvalidationResult.Skipped("nothing to evict"),
            _ => null
        };
        AdminFanOutService sut = CreateSut(client, new AdminInstanceOptions { Id = "a", Url = "http://a" });

        var result = await sut.InvalidateAsync(new() { Domain = "catalog" }, TestContext.Current.CancellationToken);

        result.Outcome.Should().Be(WriteOutcomes.Failed);
        result.FailedInstanceIds.Should().Equal("a");
        result.Results.Single().Error.Should().Contain(expected);
    }

    [Fact]
    public void ExpandWriteResults_ClusterPublishIncomplete_MarksOriginAppliedAndPeersFailed()
    {
        InstanceCallOutcome<object?> origin = new()
        {
            InstanceId = "playground-a",
            Succeeded = false,
            StatusCode = 409,
            Error = "Cluster publish incomplete.",
            LatencyMs = 2000,
            LocalApplied = true,
            PeerFailures =
            [
                new AdminApiPeerFailureDto
                {
                    PeerId = "playground-b",
                    Error = "Timed out after 2000ms",
                },
            ],
        };

        IReadOnlyList<InstanceCallResultDto> results = AdminFanOutService.ExpandWriteResults([origin]);
        FanOutResultDto<object?> aggregate = new FanOutResultDto<object?>
        {
            Results = results,
            DistributionMode = DistributionModes.BusDistribute,
            Distribute = true,
            BusOriginInstanceId = "playground-a",
        }.WithWriteOutcome();

        results.Should().HaveCount(2);
        results.Should().ContainSingle(r => r.InstanceId == "playground-a" && r.Succeeded);
        results.Should().ContainSingle(r =>
            r.InstanceId == "playground-b" && !r.Succeeded && r.Error!.Contains("Timed out"));
        aggregate.Outcome.Should().Be(WriteOutcomes.PartialFailure);
        aggregate.FailedInstanceIds.Should().Equal("playground-b");
    }

    [Fact]
    public async Task InvalidateAsync_WhenOneInstanceSkippedDown_PartialFailure()
    {
        FakeAdminApiClient client = new();
        client.FailHealth.Add("b");
        AdminFanOutService sut = CreateSut(client,
            new AdminInstanceOptions { Id = "a", Url = "http://a" },
            new AdminInstanceOptions { Id = "b", Url = "http://b" });

        // Seed reachability so write fan-out skips b without HTTP.
        await sut.GetInstancesAsync(TestContext.Current.CancellationToken);

        FanOutResultDto<object?> result = await sut.InvalidateAsync(
            new AdminConsoleInvalidateRequest
            {
                Scope = "domain",
                Domain = "catalog",
            },
            TestContext.Current.CancellationToken);

        result.Outcome.Should().Be(WriteOutcomes.PartialFailure);
        result.FailedInstanceIds.Should().ContainSingle(id => id == "b");
        result.Warning.Should().NotBeNullOrWhiteSpace();
        client.InvalidateCalls.Should().ContainSingle(c => c == "a");
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("self")]
    [InlineData("full")]
    [InlineData("reload")]
    [InlineData("discovery")]
    [InlineData("bad-gateway")]
    [InlineData("disabled-before-write")]
    [InlineData("unavailable")]
    [InlineData("empty-version")]
    [InlineData("null-version")]
    [InlineData("wrong-version")]
    [InlineData("wrong-domain")]
    [InlineData("empty-settings")]
    public async Task KnownHosts_ApplySameVersionOnBothProcesses(string membership)
    {
        var token = TestContext.Current.CancellationToken;
        Dictionary<string, WebApplication> hosts = [];
        TestMutableTimeProvider clock = new(DateTimeOffset.Parse("2026-01-01T00:00:00Z"));
        int writes = 0;
        bool single = membership is "bad-gateway" or "unavailable" or "disabled-before-write";
        bool invalidReceipt = membership.Contains('-') && !single;
        async Task<WebApplication> Start(string id)
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Cache:InstanceId"] = id, ["Cache:Admin:Enabled"] = "true", ["Cache:Admin:ApiKey"] = "key",
                ["Cache:Domains:catalog:Version"] = "v1", ["Cache:OutputCache:Provider"] = "InMemory"
            });
            builder.Services.AddSingleton<TimeProvider>(clock);
            builder.Services.AddCacheOrchestratorAspNetCore(builder.Configuration);
            var members = Substitute.For<IClusterMembership>();
            members.Kind.Returns(membership == "discovery" ? "ServiceDiscovery" : "Static");
            members.GetPeersAsync(Arg.Any<CancellationToken>()).Returns(_ =>
            {
                bool selfOnly = membership == "self" || (membership == "reload" && Volatile.Read(ref writes) > 0);
                return Task.FromResult<IReadOnlyList<ClusterPeer>>(hosts
                    .Where(h => membership != "empty" && (!selfOnly || h.Key == id))
                    .Select(h => new ClusterPeer(membership == "discovery" ? id : h.Key, new Uri(h.Value.Urls.Single())))
                    .ToList());
            });
            var bus = Substitute.For<IClusterCommandBus>();
            bus.IsEnabled.Returns(_ => membership != "disabled-before-write" || Volatile.Read(ref writes) == 0);
            bus.PublishAsync(Arg.Any<ClusterCommand>(), Arg.Any<CancellationToken>()).Returns(async call =>
            {
                foreach (var member in await members.GetPeersAsync(token))
                {
                    if (member.Id != id)
                        await hosts[member.Id].Services.GetRequiredService<IClusterCommandHandler>()
                            .ApplyLocalAsync(call.Arg<ClusterCommand>(), token);
                }
                return ClusterPublishResult.Empty;
            });
            builder.Services.AddSingleton(members);
            builder.Services.AddSingleton(bus);
            var app = builder.Build();
            // The probe sees both hosts. Reload static membership just before the write.
            app.Use(async (http, next) =>
            {
                if (membership is "bad-gateway" or "unavailable" && http.Request.Path.Value!.EndsWith("/cluster/info"))
                {
                    http.Response.StatusCode = membership == "bad-gateway" ? 502 : 503;
                    return;
                }
                if (id == "b" && invalidReceipt && http.Request.Method is "POST" or "PATCH")
                {
                    if (membership.StartsWith("empty"))
                    {
                        http.Response.StatusCode = 204;
                        return;
                    }
                    http.Response.ContentType = "application/json";
                    string domain = membership == "wrong-domain" ? "other" : "catalog";
                    string json = membership == "null-version" ? "null" : System.Text.Json.JsonSerializer.Serialize(new
                    {
                        domain,
                        effective = new { name = domain, version = "unexpected", dataCacheInstanceName = "default" }
                    });
                    await http.Response.Body.WriteAsync(System.Text.Encoding.UTF8.GetBytes(json), token);
                    return;
                }
                if (http.Request.Method == "POST")
                    Interlocked.Increment(ref writes);
                await next();
            });
            app.MapCacheOrchestratorAdmin();
            await app.StartAsync(token);
            return hosts[id] = app;
        }

        await using var a = await Start("a");
        await using var b = await Start("b");
        using var http = new HttpClient();
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(http);
        var client = new AdminApiClient(factory, Microsoft.Extensions.Options.Options.Create(
            new AdminConsoleOptions { ApiKey = "key" }));
        async Task<string> Bump(WebApplication host) => (await host.Services
            .GetRequiredService<ICacheOrchestratorManagement>().SetVersionAsync("catalog", new(), token)).Effective.Version;
        string? previous = membership == "full" ? await Bump(a) : null;
        var sut = CreateSut(client, clock, 15, hosts.Take(single ? 1 : 2).Select(h => new AdminInstanceOptions { Id = h.Key, Url = h.Value.Urls.Single() }).ToArray());
        var result = membership == "empty-settings"
            ? await sut.PatchSettingsAsync("catalog", new()
            {
                Settings = new Dictionary<string, System.Text.Json.JsonElement>
                {
                    ["outputCache.ttlSeconds"] = System.Text.Json.JsonSerializer.SerializeToElement(90)
                }
            }, token)
            : await sut.SetVersionAsync("catalog", new(), token);
        Assert.Equal(single || invalidReceipt ? WriteOutcomes.PartialFailure : WriteOutcomes.Success, result.Outcome);
        http.DefaultRequestHeaders.Add("X-CacheOrchestrator-Admin-Key", "key");
        async Task<string> Version(WebApplication host) => (await http.GetFromJsonAsync<AdminDomainConfigDto>(
            host.Urls.Single() + "/cache-admin/local/domains/catalog", token))!.Version;
        string version = await Version(a);
        if (single || invalidReceipt)
        {
            Assert.NotNull(result.Data);
            Assert.Equal("v1", await Version(b));
            if (membership != "empty-settings")
                Assert.NotEqual("v1", version);
            Assert.Single(result.FailedInstanceIds);
            if (invalidReceipt)
                Assert.Contains("b", result.FailedInstanceIds);
            return;
        }
        Assert.NotEqual("v1", version);
        Assert.Equal(version, await Version(b));
        Assert.False(result.Distribute);
        Assert.Equal(2, writes);
        if (previous is not null)
        {
            string next = await Bump(b);
            Assert.Equal(3, new[] { previous, version, next }.Distinct().Count());
        }
    }

    [Theory]
    [InlineData("Static", "http://a", "http://other")]
    [InlineData("ServiceDiscovery", "http://b", "http://other")]
    public async Task IncompleteCoverage_UsesOneDirectVersion(string kind, string first, string second)
    {
        var client = new FakeAdminApiClient();
        client.ClusterInfo["a"] = System.Text.Json.JsonSerializer.Deserialize<AdminApiClusterInfoDto>($$"""
            {"InstanceId":"a","BusEnabled":true,"Membership":"{{kind}}","PeerCount":2,
             "Peers":[{"Id":"b","Url":"{{first}}"},{"Id":"c","Url":"{{second}}"}]}
            """)!;
        var sut = CreateSut(client, new AdminInstanceOptions { Id = "a", Url = "http://a" },
            new AdminInstanceOptions { Id = "b", Url = "http://b" }, new AdminInstanceOptions { Id = "c", Url = "http://c" });
        var result = await sut.SetVersionAsync("catalog", new(), TestContext.Current.CancellationToken);
        Assert.Equal(DistributionModes.FanOut, result.DistributionMode);
        Assert.Equal(3, client.Versions.Count);
        Assert.StartsWith("rt-", client.Versions.Distinct().Single());
    }

    [Fact]
    public async Task InvalidateAsync_WhenBusAvailable_UsesSingleOriginDistribute()
    {
        FakeAdminApiClient client = new();
        client.ClusterInfo["a"] = new AdminApiClusterInfoDto
        {
            InstanceId = "a",
            BusEnabled = true,
            Membership = "Static",
            Peers = [new() { Id = "a", Url = "http://a/" }, new() { Id = "b", Url = "http://b/" }],
            PeerCount = 2
        };
        AdminFanOutService sut = CreateSut(client, new AdminInstanceOptions { Id = "a", Url = "http://a" });

        FanOutResultDto<object?> result = await sut.InvalidateAsync(
            new AdminConsoleInvalidateRequest
            {
                Scope = "domain",
                Domain = "catalog",
            },
            TestContext.Current.CancellationToken);

        result.DistributionMode.Should().Be(DistributionModes.BusDistribute);
        result.Distribute.Should().BeTrue();
        result.BusOriginInstanceId.Should().Be("a");
        result.Results.Should().ContainSingle(r => r.InstanceId == "a");
        client.InvalidateCalls.Should().ContainSingle(c => c == "a");
        client.LastInvalidateBody!.Distribute.Should().BeTrue();
    }

    [Theory]
    [InlineData(503)]
    [InlineData(null)]
    public async Task DiscoveryOutage_DirectFanOutCannotConfirmClusterSuccess(int? statusCode)
    {
        FakeAdminApiClient client = new();
        client.ProbeFailureStatus = statusCode;
        client.DiscoveryUnavailable.Add("a");
        var sut = CreateSut(client, new AdminInstanceOptions { Id = "a", Url = "http://a" });

        var invalidation = await sut.InvalidateAsync(new() { Domain = "catalog" }, TestContext.Current.CancellationToken);
        var version = await sut.SetVersionAsync("catalog", new(), TestContext.Current.CancellationToken);
        foreach (var write in new[] { invalidation, version })
        {
            write.Distribute.Should().BeFalse();
            write.Results.Should().ContainSingle(r => r.InstanceId == "a" && r.Succeeded);
            write.FailedInstanceIds.Should().Equal("(discovery)");
            write.Outcome.Should().Be(WriteOutcomes.PartialFailure);
        }

        client.DiscoveryUnavailable.Clear();
        var retry = await sut.InvalidateAsync(new() { Domain = "catalog" }, TestContext.Current.CancellationToken);
        retry.Outcome.Should().Be(WriteOutcomes.Success);
    }

    [Fact]
    public async Task GetDistributionCapabilityAsync_ReportsBusPreferredOrigin()
    {
        FakeAdminApiClient client = new();
        client.ClusterInfo["b"] = new AdminApiClusterInfoDto
        {
            InstanceId = "b",
            BusEnabled = true,
            Membership = "Static",
            Peers = [new() { Id = "a", Url = "http://a/" }],
            PeerCount = 1
        };

        AdminFanOutService sut = CreateSut(client, new AdminInstanceOptions { Id = "b", Url = "http://b" });

        ClusterDistributionCapabilityDto cap =
            await sut.GetDistributionCapabilityAsync(TestContext.Current.CancellationToken);

        cap.BusAvailable.Should().BeTrue();
        cap.RecommendedMode.Should().Be(DistributionModes.BusDistribute);
        cap.PreferredBusOriginId.Should().Be("b");
    }

    [Fact]
    public async Task GetDomainsAsync_MergesConfigsFromReachableInstances()
    {
        FakeAdminApiClient client = new();
        client.DomainsById["a"] =
        [
            new AdminDomainConfigDto
            {
                Name = "catalog",
                Version = "1",
                DataCacheInstanceName = "default",
                LastInvalidationUtc = DateTimeOffset.UnixEpoch.AddHours(1),
            },
        ];
        client.DomainsById["b"] =
        [
            new AdminDomainConfigDto
            {
                Name = "catalog",
                Version = "other",
                DataCacheInstanceName = "default",
                DataCacheEnabled = true,
                DataCacheTtlSeconds = 300,
                LastInvalidationUtc = DateTimeOffset.UnixEpoch.AddHours(2),
            },
            new AdminDomainConfigDto
            {
                Name = "maps",
                Version = "2",
                DataCacheInstanceName = "default",
            },
        ];

        AdminFanOutService sut = CreateSut(client,
            new AdminInstanceOptions { Id = "a", Url = "http://a" },
            new AdminInstanceOptions { Id = "b", Url = "http://b" });

        FanOutResultDto<IReadOnlyList<AdminDomainConfigDto>> result =
            await sut.GetDomainsAsync(TestContext.Current.CancellationToken);

        result.Results.Should().HaveCount(2);
        result.Results.Should().OnlyContain(r => r.Succeeded);
        result.Data.Should().NotBeNull();
        result.Data.Select(d => d.Name).Should().BeEquivalentTo(["catalog", "maps"]);
        result.Results.Select(r => r.DomainVersions!["catalog"]).Should().BeEquivalentTo(["1", "other"]);
        // The page shows the first answer as effective, so a patch that reached one instance must stay visible.
        result.Results.Select(r => r.DomainSettings!["catalog"]).Distinct().Should().HaveCount(2);
        result.Results[1].DomainSettings!["catalog"].Should().Contain("Data 300 s");
        result.Data[0].LastInvalidationUtc.Should().Be(DateTimeOffset.UnixEpoch.AddHours(2), "the latest instance wins");
    }

    [Theory]
    [InlineData(200)]
    [InlineData(400)]
    public async Task Application_failure_does_not_skip_the_next_write(int statusCode)
    {
        var client = Substitute.For<IAdminApiClient>();
        client.GetClusterInfoAsync(Arg.Any<AdminInstanceOptions>(), Arg.Any<CancellationToken>())
            .Returns(new InstanceCallOutcome<AdminApiClusterInfoDto> { InstanceId = "a", Succeeded = true,
                Value = new AdminApiClusterInfoDto { InstanceId = "a", Membership = "Null" } });
        client.SetVersionAsync(Arg.Any<AdminInstanceOptions>(), "catalog", Arg.Any<AdminVersionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new InstanceCallOutcome<AdminDomainMutationResultDto> { InstanceId = "a",
                Succeeded = statusCode == 200, StatusCode = statusCode });
        var service = CreateSut(client, new AdminInstanceOptions { Id = "a", Url = "http://a" });
        for (int i = 0; i < 2; i++)
        {
            var result = await service.SetVersionAsync("catalog", new(), TestContext.Current.CancellationToken);
            result.Results.Single().Succeeded.Should().BeFalse();
            result.Results.Single().StatusCode.Should().Be(statusCode);
        }
    }

    [Fact]
    public async Task SetVersionAsync_AutomaticVersionIsSharedAcrossTargetsAndUniquePerOperation()
    {
        FakeAdminApiClient client = new();
        TestMutableTimeProvider time = new(DateTimeOffset.Parse("2026-01-01T00:00:00Z"));
        AdminFanOutService sut = CreateSut(client, time, 15,
            new AdminInstanceOptions { Id = "a", Url = "http://a" },
            new AdminInstanceOptions { Id = "b", Url = "http://b" });

        await sut.SetVersionAsync("catalog", new(), TestContext.Current.CancellationToken);
        await sut.SetVersionAsync("catalog", new() { Version = "  " }, TestContext.Current.CancellationToken);

        string first = client.Versions[0]!;
        client.Versions.Should().HaveCount(4);
        client.Versions.Take(2).Should().Equal(first, first);
        client.Versions[2].Should().StartWith("rt-").And.NotBe(first);
        client.Versions[3].Should().Be(client.Versions[2]);
        var restarted = CreateSut(client, time, 15, new AdminInstanceOptions { Id = "a", Url = "http://a" });
        await restarted.SetVersionAsync("catalog", new(), TestContext.Current.CancellationToken);
        client.Versions.Distinct().Should().HaveCount(3);
    }

    [Fact]
    public async Task SetVersionAsync_PartialFanOutReturnsStampForExplicitRetry()
    {
        FakeAdminApiClient client = new();
        client.FailHealth.Add("b");
        AdminFanOutService sut = CreateSut(client,
            new AdminInstanceOptions { Id = "a", Url = "http://a" },
            new AdminInstanceOptions { Id = "b", Url = "http://b" });
        await sut.GetInstancesAsync(TestContext.Current.CancellationToken);

        var partial = await sut.SetVersionAsync("catalog", new(), TestContext.Current.CancellationToken);

        partial.Outcome.Should().Be(WriteOutcomes.PartialFailure);
        var applied = Assert.IsType<AdminDomainMutationResultDto>(partial.Data);
        applied.Effective.Version.Should().StartWith("rt-").And.Be(client.Versions.Single());
    }

    [Fact]
    public async Task SetVersionAsync_FansOutWithDistributeFalse_WhenNoBus()
    {
        FakeAdminApiClient client = new();
        AdminFanOutService sut = CreateSut(client,
            new AdminInstanceOptions { Id = "a", Url = "http://a" },
            new AdminInstanceOptions { Id = "b", Url = "http://b" });

        FanOutResultDto<object?> result = await sut.SetVersionAsync(
            "catalog",
            new AdminConsoleVersionRequest { Version = "bump" },
            TestContext.Current.CancellationToken);

        result.DistributionMode.Should().Be(DistributionModes.FanOut);
        result.Distribute.Should().BeFalse();
        client.VersionCalls.Should().BeEquivalentTo(["a:catalog", "b:catalog"]);
        client.LastVersionBody!.Version.Should().Be("bump");
        client.LastVersionBody.Distribute.Should().BeFalse();
    }

    [Fact]
    public async Task GetInstancesAsync_HttpOkButHealthyFalse_IsDegraded()
    {
        FakeAdminApiClient client = new();
        client.Unhealthy.Add("a");
        AdminFanOutService sut = CreateSut(client,
            new AdminInstanceOptions { Id = "a", Url = "http://a" });

        IReadOnlyList<InstanceStatusDto> instances =
            await sut.GetInstancesAsync(TestContext.Current.CancellationToken);

        instances.Should().ContainSingle();
        instances[0].Status.Should().Be(InstanceHealthStatus.Degraded,
            "Admin API 200 + Healthy:false maps to Console Degraded");
        OverviewDto overview = await sut.GetOverviewAsync(TestContext.Current.CancellationToken);
        overview.DegradedCount.Should().Be(1);
        overview.HealthyCount.Should().Be(0);
        overview.Alerts.Should().Contain(a => a.Contains("degraded", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void GetConfiguredInstances_SkipsBlankIdOrUrl()
    {
        AdminFanOutService sut = CreateSut(
            new AdminInstanceOptions { Id = " ", Url = "http://a" },
            new AdminInstanceOptions { Id = "ok", Url = "http://ok" },
            new AdminInstanceOptions { Id = "empty-url", Url = "" });

        sut.GetConfiguredInstances().Select(i => i.Id).Should().Equal("ok");
    }

    [Fact]
    public async Task GetDistributionCapabilityAsync_NullMembership_IsNotBus()
    {
        FakeAdminApiClient client = new();
        client.ClusterInfo["a"] = new AdminApiClusterInfoDto
        {
            InstanceId = "a",
            BusEnabled = true,
            Membership = "Null",
            PeerCount = 0,
        };
        AdminFanOutService sut = CreateSut(client,
            new AdminInstanceOptions { Id = "a", Url = "http://a" });

        ClusterDistributionCapabilityDto cap =
            await sut.GetDistributionCapabilityAsync(TestContext.Current.CancellationToken);

        cap.BusAvailable.Should().BeFalse();
        cap.RecommendedMode.Should().Be(DistributionModes.FanOut);
    }

    [Fact]
    public async Task PatchSettingsAsync_FansOutWithDistributeFalse_WhenNoBus()
    {
        FakeAdminApiClient client = new();
        AdminFanOutService sut = CreateSut(client,
            new AdminInstanceOptions { Id = "a", Url = "http://a" },
            new AdminInstanceOptions { Id = "b", Url = "http://b" });

        FanOutResultDto<object?> result = await sut.PatchSettingsAsync(
            "catalog",
            new AdminConsoleSettingsPatchRequest
            {
                Settings = new Dictionary<string, System.Text.Json.JsonElement>
                {
                    ["outputCacheTtlSeconds"] = System.Text.Json.JsonSerializer.SerializeToElement(90),
                },
                ApplyImmediately = true,
            },
            TestContext.Current.CancellationToken);

        result.DistributionMode.Should().Be(DistributionModes.FanOut);
        result.Outcome.Should().Be(WriteOutcomes.Success);
        client.SettingsCalls.Should().BeEquivalentTo(["a:catalog", "b:catalog"]);
        client.LastSettingsBody!.Distribute.Should().BeFalse();
        client.LastSettingsBody.ApplyImmediately.Should().BeTrue();
        client.LastSettingsBody.Settings!["outputCacheTtlSeconds"].GetInt32().Should().Be(90);
    }

    [Fact]
    public async Task InvalidateAsync_WhenNoInstances_IsFailed()
    {
        AdminFanOutService sut = CreateSut();
        FanOutResultDto<object?> result = await sut.InvalidateAsync(
            new AdminConsoleInvalidateRequest { Scope = "domain", Domain = "catalog" },
            TestContext.Current.CancellationToken);

        result.Outcome.Should().Be(WriteOutcomes.Failed);
        result.Results.Should().BeEmpty();
        result.AllSucceeded.Should().BeFalse();
    }

    [Fact]
    public async Task InvalidateAsync_WhenEveryTargetFails_IsFailed()
    {
        FakeAdminApiClient client = new();
        client.FailHealth.Add("a");
        client.FailHealth.Add("b");
        AdminFanOutService sut = CreateSut(client,
            new AdminInstanceOptions { Id = "a", Url = "http://a" },
            new AdminInstanceOptions { Id = "b", Url = "http://b" });

        FanOutResultDto<object?> result = await sut.InvalidateAsync(
            new AdminConsoleInvalidateRequest { Scope = "domain", Domain = "catalog" },
            TestContext.Current.CancellationToken);

        result.Outcome.Should().Be(WriteOutcomes.Failed);
        result.FailedInstanceIds.Should().BeEquivalentTo(["a", "b"]);
    }

    [Fact]
    public async Task GetDomainSettingsCatalogAsync_UsesFirstSuccessfulInstance()
    {
        FakeAdminApiClient client = new();
        client.FailCatalog.Add("a");
        client.CatalogById["b"] = new AdminDomainSettingsCatalogDto
        {
            Settings =
            [
                new DomainSettingCatalogEntry
                {
                    Id = "outputCacheTtlSeconds",
                    PropertyName = "OutputCacheTtlSeconds",
                    DisplayName = "Output TTL",
                },
            ],
        };
        AdminFanOutService sut = CreateSut(client,
            new AdminInstanceOptions { Id = "a", Url = "http://a" },
            new AdminInstanceOptions { Id = "b", Url = "http://b" });

        AdminDomainSettingsCatalogDto catalog =
            await sut.GetDomainSettingsCatalogAsync(TestContext.Current.CancellationToken);

        catalog.Settings.Should().ContainSingle(s => s.Id == "outputCacheTtlSeconds");
    }

    [Fact]
    public async Task GetDomainSettingsCatalogAsync_WhenAllInstancesFail_DoesNotInventSettings()
    {
        FakeAdminApiClient client = new();
        client.FailCatalog.UnionWith(["a", "b"]);
        AdminFanOutService sut = CreateSut(client,
            new AdminInstanceOptions { Id = "a", Url = "http://a" },
            new AdminInstanceOptions { Id = "b", Url = "http://b" });
        AdminDomainSettingsCatalogDto catalog =
            await sut.GetDomainSettingsCatalogAsync(TestContext.Current.CancellationToken);
        catalog.Settings.Should().BeEmpty();
    }

    [Theory]
    [InlineData("v9")]
    [InlineData(null)]
    public async Task SetVersionAsync_WhenBusAvailable_UsesSingleOriginDistribute(string? version)
    {
        FakeAdminApiClient client = new();
        client.ClusterInfo["a"] = new AdminApiClusterInfoDto
        {
            InstanceId = "a",
            BusEnabled = true,
            Membership = "Static",
            Peers = [new() { Id = "a", Url = "http://a/" }, new() { Id = "b", Url = "http://b/" }],
            PeerCount = 2,
        };
        AdminFanOutService sut = CreateSut(client, new AdminInstanceOptions { Id = "a", Url = "http://a" });

        FanOutResultDto<object?> result = await sut.SetVersionAsync(
            "catalog",
            new AdminConsoleVersionRequest { Version = version },
            TestContext.Current.CancellationToken);

        result.DistributionMode.Should().Be(DistributionModes.BusDistribute);
        result.Distribute.Should().BeTrue();
        client.VersionCalls.Should().Equal("a:catalog");
        client.LastVersionBody!.Distribute.Should().BeTrue();
        if (version is null)
            client.LastVersionBody.Version.Should().StartWith("rt-");
        else
            client.LastVersionBody.Version.Should().Be(version);
    }

    private static AdminFanOutService CreateSut(params AdminInstanceOptions[] instances) =>
        CreateSut(new FakeAdminApiClient(), instances);

    private static AdminFanOutService CreateSut(IAdminApiClient client, params AdminInstanceOptions[] instances) =>
        CreateSut(client, TimeProvider.System, downReprobeSeconds: 15, instances);

    private static AdminFanOutService CreateSut(
        IAdminApiClient client,
        TimeProvider time,
        int downReprobeSeconds,
        params AdminInstanceOptions[] instances)
    {
        AdminConsoleOptions opts = new()
        {
            Instances = instances.ToList(),
            Parallelism = 4,
            RequestTimeoutMs = 1000,
            DownReprobeSeconds = downReprobeSeconds
        };
        Microsoft.Extensions.Options.IOptions<AdminConsoleOptions> options = Microsoft.Extensions.Options.Options.Create(opts);
        InstanceReachabilityCache reachability = new(options, time);
        return new AdminFanOutService(client, options, reachability, time);
    }

    private sealed class FakeAdminApiClient : IAdminApiClient
    {
        public HashSet<string> FailHealth { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Unhealthy { get; } = new(StringComparer.Ordinal);
        public HashSet<string> FailCatalog { get; } = new(StringComparer.Ordinal);
        public int? ProbeFailureStatus { get; set; } = 503;
        public HashSet<string> DiscoveryUnavailable { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, int> HealthCallCountById { get; } = new(StringComparer.Ordinal);
        public List<string> InvalidateCalls { get; } = [];
        public Dictionary<string, CacheInvalidationResult?> Invalidations { get; } = [];
        public List<string?> Versions { get; } = [];
        public List<string> VersionCalls { get; } = [];
        public List<string> SettingsCalls { get; } = [];
        public Dictionary<string, AdminApiClusterInfoDto> ClusterInfo { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, IReadOnlyList<AdminDomainConfigDto>> DomainsById { get; } =
            new(StringComparer.Ordinal);
        public Dictionary<string, AdminDomainSettingsCatalogDto> CatalogById { get; } =
            new(StringComparer.Ordinal);
        public AdminInvalidateRequest? LastInvalidateBody { get; private set; }
        public AdminVersionRequest? LastVersionBody { get; private set; }
        public AdminSettingsPatchRequest? LastSettingsBody { get; private set; }

        public Task<InstanceCallOutcome<AdminHealthDto>> GetHealthAsync(
            AdminInstanceOptions instance,
            CancellationToken cancellationToken = default)
        {
            HealthCallCountById[instance.Id] = HealthCallCountById.GetValueOrDefault(instance.Id) + 1;
            if (FailHealth.Contains(instance.Id))
                return Task.FromResult(Fail<AdminHealthDto>(instance.Id, "down"));

            return Task.FromResult(Ok(instance.Id, new AdminHealthDto
            {
                Healthy = !Unhealthy.Contains(instance.Id),
                InstanceId = instance.Id,
                UtcNow = DateTimeOffset.UtcNow,
                AdminEnabled = true
            }));
        }

        public Task<InstanceCallOutcome<IReadOnlyList<AdminDomainConfigDto>>> GetDomainsAsync(
            AdminInstanceOptions instance,
            CancellationToken cancellationToken = default)
        {
            if (FailHealth.Contains(instance.Id))
                return Task.FromResult(Fail<IReadOnlyList<AdminDomainConfigDto>>(instance.Id, "down"));
            if (!DomainsById.TryGetValue(instance.Id, out IReadOnlyList<AdminDomainConfigDto>? list))
                list = [];
            return Task.FromResult(Ok(instance.Id, list));
        }

        public Task<InstanceCallOutcome<CacheInvalidationResult>> InvalidateAsync(
            AdminInstanceOptions instance,
            AdminInvalidateRequest body,
            CancellationToken cancellationToken = default)
        {
            if (FailHealth.Contains(instance.Id))
                return Task.FromResult(Fail<CacheInvalidationResult>(instance.Id, "down"));
            InvalidateCalls.Add(instance.Id);
            LastInvalidateBody = body;
            if (!Invalidations.TryGetValue(instance.Id, out CacheInvalidationResult? result))
                result = new("catalog", [], true, true, clusterPublish: body.Distribute ? ClusterPublishResult.Empty : null);
            return Task.FromResult(Ok<CacheInvalidationResult>(instance.Id, result!));
        }

        public Task<InstanceCallOutcome<AdminDomainMutationResultDto>> SetVersionAsync(
            AdminInstanceOptions instance,
            string domain,
            AdminVersionRequest body,
            CancellationToken cancellationToken = default)
        {
            if (FailHealth.Contains(instance.Id))
                return Task.FromResult(Fail<AdminDomainMutationResultDto>(instance.Id, "down"));
            VersionCalls.Add(instance.Id + ":" + domain);
            Versions.Add(body.Version);
            LastVersionBody = body;
            return Task.FromResult(Ok(instance.Id, new AdminDomainMutationResultDto
            {
                Domain = domain,
                ClusterPublish = body.Distribute ? ClusterPublishResult.Empty : null,
                Effective = new AdminDomainConfigDto
                {
                    Name = domain,
                    Version = body.Version ?? "generated",
                    DataCacheInstanceName = "default",
                },
            }));
        }

        public Task<InstanceCallOutcome<AdminDomainMutationResultDto>> PatchSettingsAsync(
            AdminInstanceOptions instance,
            string domain,
            AdminSettingsPatchRequest body,
            CancellationToken cancellationToken = default)
        {
            if (FailHealth.Contains(instance.Id))
                return Task.FromResult(Fail<AdminDomainMutationResultDto>(instance.Id, "down"));
            SettingsCalls.Add(instance.Id + ":" + domain);
            LastSettingsBody = body;
            return Task.FromResult(Ok(instance.Id, new AdminDomainMutationResultDto
            {
                Domain = domain,
                ClusterPublish = body.Distribute ? ClusterPublishResult.Empty : null,
                Effective = new AdminDomainConfigDto
                {
                    Name = domain,
                    Version = "1",
                    DataCacheInstanceName = "default",
                },
            }));
        }

        public Task<InstanceCallOutcome<AdminDomainSettingsCatalogDto>> GetDomainSettingsCatalogAsync(
            AdminInstanceOptions instance,
            CancellationToken cancellationToken = default)
        {
            if (FailCatalog.Contains(instance.Id))
                return Task.FromResult(Fail<AdminDomainSettingsCatalogDto>(instance.Id, "catalog down"));
            if (CatalogById.TryGetValue(instance.Id, out AdminDomainSettingsCatalogDto? catalog))
                return Task.FromResult(Ok(instance.Id, catalog));
            return Task.FromResult(Ok(instance.Id, new AdminDomainSettingsCatalogDto { Settings = [] }));
        }

        public Task<InstanceCallOutcome<AdminApiClusterInfoDto>> GetClusterInfoAsync(
            AdminInstanceOptions instance,
            CancellationToken cancellationToken = default)
        {
            if (DiscoveryUnavailable.Contains(instance.Id))
            {
                return Task.FromResult(new InstanceCallOutcome<AdminApiClusterInfoDto>
                {
                    InstanceId = instance.Id,
                    StatusCode = ProbeFailureStatus,
                    Error = "Cluster discovery unavailable."
                });
            }
            if (ClusterInfo.TryGetValue(instance.Id, out AdminApiClusterInfoDto? info))
                return Task.FromResult(Ok(instance.Id, info));

            return Task.FromResult(Ok(instance.Id, new AdminApiClusterInfoDto
            {
                InstanceId = instance.Id, BusEnabled = false, Membership = "Null"
            }));
        }

        private static InstanceCallOutcome<T> Ok<T>(string id, T value) =>
            new()
            {
                InstanceId = id,
                Succeeded = true,
                Value = value,
                StatusCode = 200,
                LatencyMs = 1
            };

        private static InstanceCallOutcome<T> Fail<T>(string id, string error) =>
            new()
            {
                InstanceId = id,
                Succeeded = false,
                Error = error,
                LatencyMs = 1
            };
    }

    [Theory]
    [InlineData("Null", true, 0, false, WriteOutcomes.Success)]
    [InlineData("Null", false, 0, false, WriteOutcomes.Success)]
    [InlineData("Null", true, 1, false, WriteOutcomes.PartialFailure)]
    [InlineData("Static", true, 0, true, WriteOutcomes.Success)]
    [InlineData("Static", false, 0, false, WriteOutcomes.Success)]
    public async Task EmptyMembership_ConfirmsLocalWriteExactlyOnce(
        string membership, bool enabled, int count, bool distribute, string expected)
    {
        FakeAdminApiClient client = new();
        client.ClusterInfo["a"] = new AdminApiClusterInfoDto
        {
            InstanceId = "a", BusEnabled = enabled, Membership = membership, PeerCount = count
        };
        var service = CreateSut(client, new AdminInstanceOptions { Id = "a", Url = "http://a" });
        var result = await service.SetVersionAsync("catalog", new() { Version = "abc" }, TestContext.Current.CancellationToken);
        var capability = await service.GetDistributionCapabilityAsync(TestContext.Current.CancellationToken);
        Assert.Equal(enabled, Assert.Single(capability.Instances).BusEnabled);
        Assert.Equal(distribute, capability.BusAvailable);
        Assert.Equal(distribute, result.Distribute);
        Assert.Equal(expected, result.Outcome);
        Assert.Equal("abc", Assert.Single(client.Versions));
        Assert.Equal("abc", Assert.IsType<AdminDomainMutationResultDto>(result.Data).Effective.Version);
    }
}
