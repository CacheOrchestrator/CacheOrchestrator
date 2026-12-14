using CacheOrchestrator.Admin;
using CacheOrchestrator.AdminConsole.Models;
using CacheOrchestrator.AdminConsole.Options;
using CacheOrchestrator.AdminConsole.Services;
using CacheOrchestrator.Invalidation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using System.Net;
using System.Text;

namespace CacheOrchestrator.AdminConsole.UnitTests;

public class AdminApiClientTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AppliedSettings503_PreservesLocalAndPeerErrors(bool applied, bool peer)
    {
        string payload = applied ? """
            {"localApplied":true,"result":{"domain":"catalog","localInvalidationErrors":["output-cache"],
            "effective":{"name":"catalog","version":"v2","dataCacheInstanceName":"default"},
            "clusterPublish":{"peers":[{"peerId":"b","succeeded":false,"error":"timeout"}]}}}
            """ : """{"error":"unavailable"}""";
        if (!peer)
            payload = payload.Replace("""{"peerId":"b","succeeded":false,"error":"timeout"}""", "");
        var client = CreateSut(new RecordingHandler((_, _) => JsonResponse(payload, HttpStatusCode.ServiceUnavailable)), "key");
        var target = new AdminInstanceOptions { Id = "a", Url = "http://a" };
        var result = await client.PatchSettingsAsync(target, "catalog", new() { Settings = [] }, TestContext.Current.CancellationToken);
        Assert.False(result.Succeeded);
        Assert.Equal(503, result.StatusCode);
        Assert.Equal(applied, result.LocalApplied);
        Assert.Equal(peer ? 1 : 0, result.PeerFailures.Count);

        var options = Microsoft.Extensions.Options.Options.Create(new AdminConsoleOptions { Instances = [target] });
        var reachability = new InstanceReachabilityCache(options, TimeProvider.System);
        var fanOut = new AdminFanOutService(client, options, reachability);
        var write = await fanOut.PatchSettingsAsync("catalog", new()
        {
            Settings = new() { ["outputCache.ttlSeconds"] = System.Text.Json.JsonSerializer.SerializeToElement(10) }
        }, TestContext.Current.CancellationToken);
        Assert.Equal(!applied, reachability.ShouldSkipUnreachable(target.Id));
        if (applied)
        {
            Assert.Equal(WriteOutcomes.PartialFailure, write.Outcome);
            Assert.Contains("invalidate", write.Warning);
            Assert.Equal("v2", Assert.IsType<AdminDomainMutationResultDto>(write.Data).Effective.Version);
        }
        if (!applied)
            return;
        Assert.Equal("v2", result.Value!.Effective.Version);
        var rows = AdminFanOutService.ExpandWriteResults([result]);
        Assert.False(rows[0].Succeeded);
        Assert.Contains("output-cache", rows[0].Error);
        if (peer)
            Assert.Equal("timeout", rows[1].Error);
    }

    [Fact]
    public async Task GetHealthAsync_SendsApiKey_AndDeserializes()
    {
        RecordingHandler handler = new((req, _) =>
        {
            req.Method.Should().Be(HttpMethod.Get);
            req.RequestUri!.ToString().Should().Be("http://app-1:8080/cache-admin/local/health");
            req.Headers.Contains("X-CacheOrchestrator-Admin-Key").Should().BeTrue();
            req.Headers.GetValues("X-CacheOrchestrator-Admin-Key").Should().ContainSingle("secret-key");

            return JsonResponse("""{"healthy":true,"instanceId":"app-1","utcNow":"2026-01-01T00:00:00Z","adminEnabled":true}""");
        });

        AdminApiClient sut = CreateSut(handler, apiKey: "secret-key");
        InstanceCallOutcome<AdminHealthDto> outcome = await sut.GetHealthAsync(
            new AdminInstanceOptions { Id = "app-1", Url = "http://app-1:8080" },
            TestContext.Current.CancellationToken);

        outcome.Succeeded.Should().BeTrue();
        outcome.Value!.Healthy.Should().BeTrue();
        outcome.Value.InstanceId.Should().Be("app-1");
        outcome.StatusCode.Should().Be(200);
    }

    [Fact]
    public async Task GetDomainsAsync_UsesConfiguredPathPrefix()
    {
        RecordingHandler handler = new((req, _) =>
        {
            req.RequestUri!.ToString().Should().Be("http://app-1:8080/custom/local/domains");
            return JsonResponse("""[{"name":"catalog","version":"1","dataCacheInstanceName":"default"}]""");
        });

        AdminApiClient sut = CreateSut(handler, apiKey: "k", adminApiPathPrefix: "/custom/local");
        InstanceCallOutcome<IReadOnlyList<AdminDomainConfigDto>> outcome = await sut.GetDomainsAsync(
            new AdminInstanceOptions { Id = "app-1", Url = "http://app-1:8080/" },
            TestContext.Current.CancellationToken);

        outcome.Succeeded.Should().BeTrue();
        outcome.Value.Should().ContainSingle(d => d.Name == "catalog");
    }

    [Fact]
    public async Task GetHealthAsync_HtmlResponse_FailsWithGuidance()
    {
        RecordingHandler handler = new((_, _) =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("<html>spa</html>", Encoding.UTF8, "text/html"),
            });

        AdminApiClient sut = CreateSut(handler, apiKey: "k");
        InstanceCallOutcome<AdminHealthDto> outcome = await sut.GetHealthAsync(
            new AdminInstanceOptions { Id = "app-1", Url = "http://app-1:8080" },
            TestContext.Current.CancellationToken);

        outcome.Succeeded.Should().BeFalse();
        outcome.Error.Should().Contain("Non-JSON");
    }

    [Fact]
    public async Task SendAsync_ConflictClusterPublishIncomplete_ExposesPeerFailures()
    {
        RecordingHandler handler = new((_, _) => JsonResponse(
            """{"error":"Cluster publish incomplete.","localApplied":true,"peerFailures":[{"peerId":"b","error":"timeout"}]}""",
            HttpStatusCode.Conflict));

        AdminApiClient sut = CreateSut(handler, apiKey: "k");
        InstanceCallOutcome<CacheInvalidationResult> outcome = await sut.InvalidateAsync(
            new AdminInstanceOptions { Id = "a", Url = "http://a" },
            new AdminInvalidateRequest { Scope = "domain", Domain = "catalog", Distribute = true },
            TestContext.Current.CancellationToken);

        outcome.Succeeded.Should().BeFalse();
        outcome.StatusCode.Should().Be(409);
        outcome.LocalApplied.Should().BeTrue();
        outcome.PeerFailures.Should().ContainSingle(p => p.PeerId == "b" && p.Error == "timeout");
        outcome.Error.Should().Contain("incomplete");
    }

    [Fact]
    public async Task InvalidateAsync_ConflictWithoutLocalResultCannotConfirmSuccess()
    {
        RecordingHandler handler = new((_, _) => JsonResponse(
            """{"localApplied":true,"peerFailures":[{"peerId":"b","error":"timeout"}]}""",
            HttpStatusCode.Conflict));
        var outcome = await CreateSut(handler, "k").InvalidateAsync(
            new() { Id = "a", Url = "http://a" }, new() { Domain = "catalog" },
            TestContext.Current.CancellationToken);

        var rows = AdminFanOutService.ExpandWriteResults([outcome]);
        rows.Should().HaveCount(2).And.OnlyContain(r => !r.Succeeded);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InvalidateAsync_ConflictPreservesLocalResultAndPeerFailure(bool localSuccess)
    {
        string json = System.Text.Json.JsonSerializer.Serialize(new
        {
            localApplied = true,
            result = new CacheInvalidationResult("catalog", [], true, localSuccess),
            peerFailures = new[] { new { peerId = "b", error = "timeout" } }
        });
        RecordingHandler handler = new((_, _) => JsonResponse(json, HttpStatusCode.Conflict));
        var outcome = await CreateSut(handler, "k").InvalidateAsync(
            new() { Id = "a", Url = "http://a" }, new() { Domain = "catalog" },
            TestContext.Current.CancellationToken);

        var rows = AdminFanOutService.ExpandWriteResults([outcome]);
        rows.Single(r => r.InstanceId == "a").Succeeded.Should().Be(localSuccess);
        rows.Single(r => r.InstanceId == "b").Succeeded.Should().BeFalse();
    }

    [Fact]
    public async Task GetHealthAsync_JsonErrorProperty_IsReturned()
    {
        RecordingHandler handler = new((_, _) => JsonResponse(
            """{"error":"bad api key"}""",
            HttpStatusCode.Unauthorized));

        AdminApiClient sut = CreateSut(handler, apiKey: "wrong");
        InstanceCallOutcome<AdminHealthDto> outcome = await sut.GetHealthAsync(
            new AdminInstanceOptions { Id = "a", Url = "http://a" },
            TestContext.Current.CancellationToken);

        outcome.Succeeded.Should().BeFalse();
        outcome.Error.Should().Be("bad api key");
        outcome.StatusCode.Should().Be(401);
    }

    [Fact]
    public async Task GetHealthAsync_WhenApiKeyEmpty_DoesNotSendHeader()
    {
        RecordingHandler handler = new((req, _) =>
        {
            req.Headers.Contains("X-CacheOrchestrator-Admin-Key").Should().BeFalse();
            return JsonResponse("""{"healthy":true,"instanceId":"a","utcNow":"2026-01-01T00:00:00Z","adminEnabled":true}""");
        });

        AdminApiClient sut = CreateSut(handler, apiKey: "");
        InstanceCallOutcome<AdminHealthDto> outcome = await sut.GetHealthAsync(
            new AdminInstanceOptions { Id = "a", Url = "http://a" },
            TestContext.Current.CancellationToken);
        outcome.Succeeded.Should().BeTrue();
    }

    [Fact]
    public async Task GetHealthAsync_InvalidJson_Fails()
    {
        RecordingHandler handler = new((_, _) => JsonResponse("{not-json"));
        AdminApiClient sut = CreateSut(handler, apiKey: "k");
        InstanceCallOutcome<AdminHealthDto> outcome = await sut.GetHealthAsync(
            new AdminInstanceOptions { Id = "a", Url = "http://a" },
            TestContext.Current.CancellationToken);

        outcome.Succeeded.Should().BeFalse();
        outcome.Error.Should().Contain("Invalid JSON");
    }

    [Fact]
    public async Task PatchSettingsAsync_EscapesDomainInUri()
    {
        RecordingHandler handler = new((req, _) =>
        {
            req.Method.Should().Be(HttpMethod.Patch);
            req.RequestUri!.ToString().Should().Be("http://a/cache-admin/local/domains/catalog%2Fv2/settings");
            return JsonResponse("""{"domain":"catalog/v2","effective":{"name":"catalog/v2","version":"1","dataCacheInstanceName":"default"}}""");
        });

        AdminApiClient sut = CreateSut(handler, apiKey: "k");
        InstanceCallOutcome<AdminDomainMutationResultDto> outcome = await sut.PatchSettingsAsync(
            new AdminInstanceOptions { Id = "a", Url = "http://a" },
            "catalog/v2",
            new AdminSettingsPatchRequest
            {
                Settings = new Dictionary<string, System.Text.Json.JsonElement>
                {
                    ["version"] = System.Text.Json.JsonSerializer.SerializeToElement("2"),
                },
            },
            TestContext.Current.CancellationToken);

        outcome.Succeeded.Should().BeTrue();
    }

    [Fact]
    public async Task GetHealthAsync_MissingInstanceId_Throws()
    {
        AdminApiClient sut = CreateSut(new RecordingHandler((_, _) => JsonResponse("{}")), apiKey: "k");
        Func<Task> act = () => sut.GetHealthAsync(
            new AdminInstanceOptions { Id = "", Url = "http://a" },
            TestContext.Current.CancellationToken);
        await act.Should().ThrowAsync<ArgumentException>().WithParameterName("instance");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetDomainsAsync_TimeoutCoversHeadersAndBody(bool delayHeaders)
    {
        AdminApiClient sut = CreateSut(new DelayedHandler(delayHeaders), "k", timeoutMs: 100);
        var outcome = await sut.GetDomainsAsync(
            new() { Id = "a", Url = "http://a" }, TestContext.Current.CancellationToken);

        outcome.Succeeded.Should().BeFalse();
        outcome.Error.Should().Be("Request timed out.");
    }

    [Fact]
    public async Task GetDomainsAsync_LatencyIncludesSuccessfulBodyRead()
    {
        AdminApiClient sut = CreateSut(new DelayedHandler(false, 60), "k");
        var outcome = await sut.GetDomainsAsync(
            new() { Id = "a", Url = "http://a" }, TestContext.Current.CancellationToken);

        outcome.Succeeded.Should().BeTrue();
        outcome.LatencyMs.Should().BeGreaterThan(30);
    }

    [Fact]
    public async Task GetDomainsAsync_CallerCancellationDuringBodyReadPropagates()
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        DelayedHandler handler = new(false);
        AdminApiClient sut = CreateSut(handler, "k");
        var pending = sut.GetDomainsAsync(new() { Id = "a", Url = "http://a" }, caller.Token);
        await handler.BodyStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), caller.Token);
        await caller.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    }

    private sealed class DelayedHandler(bool delayHeaders, int delayMs = 1000) : HttpMessageHandler
    {
        public TaskCompletionSource BodyStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (delayHeaders)
                await Task.Delay(delayMs, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new DelayedContent(BodyStarted, delayMs) };
        }
    }

    private sealed class DelayedContent(TaskCompletionSource started, int delayMs) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(
            Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            started.TrySetResult();
            await Task.Delay(delayMs, cancellationToken);
            await stream.WriteAsync("[]"u8.ToArray(), cancellationToken);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 2;
            return true;
        }
    }

    private static AdminApiClient CreateSut(
        HttpMessageHandler handler,
        string apiKey,
        string adminApiPathPrefix = "/cache-admin/local",
        int timeoutMs = 5000)
    {
        ServiceCollection services = new();
        services.AddHttpClient(AdminApiClient.HttpClientName)
            .ConfigureHttpClient(client => client.Timeout = TimeSpan.FromMilliseconds(timeoutMs))
            .ConfigurePrimaryHttpMessageHandler(() => handler);
        ServiceProvider sp = services.BuildServiceProvider();

        AdminConsoleOptions opts = new()
        {
            ApiKey = apiKey,
            AdminApiPathPrefix = adminApiPathPrefix,
            RequestTimeoutMs = timeoutMs,
        };

        return new AdminApiClient(
            sp.GetRequiredService<IHttpClientFactory>(),
            Microsoft.Extensions.Options.Options.Create(opts));
    }

    private static HttpResponseMessage JsonResponse(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };

    private sealed class RecordingHandler(
        Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> responder)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(responder(request, cancellationToken));
    }
}
