using CacheOrchestrator.HttpBus;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.ServiceDiscovery;
using System.Diagnostics.CodeAnalysis;
using System.Net;

namespace CacheOrchestrator.HttpBus.UnitTests;

public class ServiceDiscoveryMembershipTests
{
    [Fact]
    public async Task GetPeersAsync_LateResultCannotReplaceNewServiceOrScheme()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        var delayed = new DelayedEndpoint();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<IServiceEndpointProviderFactory>(delayed);
        services.AddServiceDiscovery();
        await using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptionsMonitor<HttpBusOptions>>();
        var sd = options.CurrentValue.Cluster.Bus.ServiceDiscovery;
        sd.ServiceName = "previous";
        var membership = new ServiceDiscoveryClusterMembership(
            provider.GetRequiredService<ServiceEndpointResolver>(), options,
            NullLogger<ServiceDiscoveryClusterMembership>.Instance);

        var previous = membership.GetPeersAsync(cancellationToken);
        await delayed.Started.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
        sd.ServiceName = "http://current";
        var current = await membership.GetPeersAsync(cancellationToken);
        current.Single().BaseUrl.Scheme.Should().Be("http");
        delayed.Release.SetResult();
        (await previous).Single().Id.Should().Be("previous-0");
        (await membership.GetPeersAsync(cancellationToken)).Should().BeSameAs(current);

        // The resolver query stays the same, but the scheme used to build the peer URL changes.
        sd.DefaultScheme = "https";
        var secure = await membership.GetPeersAsync(cancellationToken);
        secure.Single().BaseUrl.Scheme.Should().Be("https");
        (await membership.GetPeersAsync(cancellationToken)).Should().BeSameAs(secure);
        sd.CacheSeconds = 0;
        (await membership.GetPeersAsync(cancellationToken)).Should().NotBeSameAs(secure);
        sd.CacheSeconds = 15;
        (await membership.GetPeersAsync(cancellationToken)).Should().NotBeSameAs(secure);
    }

    private sealed class DelayedEndpoint : IServiceEndpointProviderFactory
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool TryCreateProvider(ServiceEndpointQuery query, [NotNullWhen(true)] out IServiceEndpointProvider? provider)
        {
            provider = new Endpoint(query.ServiceName == "previous" ? this : null);
            return true;
        }

        private sealed class Endpoint(DelayedEndpoint? delay) : IServiceEndpointProvider
        {
            public async ValueTask PopulateAsync(IServiceEndpointBuilder builder, CancellationToken cancellationToken)
            {
                if (delay is not null)
                {
                    delay.Started.TrySetResult();
                    await delay.Release.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
                }
                builder.Endpoints.Add(ServiceEndpoint.Create(new IPEndPoint(IPAddress.Loopback, 5001)));
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    [Fact]
    public void TryCreateBaseUrl_FromDnsEndPoint()
    {
        bool ok = ServiceDiscoveryClusterMembership.TryCreateBaseUrl(
            new DnsEndPoint("10.0.0.5", 8080),
            "http",
            out Uri? uri);

        ok.Should().BeTrue();
        uri!.ToString().Should().Be("http://10.0.0.5:8080/");
    }

    [Fact]
    public void TryCreateBaseUrl_FromIPEndPoint()
    {
        bool ok = ServiceDiscoveryClusterMembership.TryCreateBaseUrl(
            new IPEndPoint(IPAddress.Parse("127.0.0.1"), 5001),
            "https",
            out Uri? uri);

        ok.Should().BeTrue();
        uri!.ToString().Should().Be("https://127.0.0.1:5001/");
    }

    [Theory]
    [InlineData("app1", "http", "http://app1")]
    [InlineData("http://app1", "http", "http://app1")]
    [InlineData("https+http://app1", "http", "https+http://app1")]
    public void NormalizeServiceQuery_AddsSchemeWhenMissing(string input, string scheme, string expected)
    {
        ServiceDiscoveryClusterMembership.NormalizeServiceQuery(input, scheme).Should().Be(expected);
    }

    [Fact]
    public void TryCreateBaseUrl_FromIPv6EndPoint()
    {
        bool ok = ServiceDiscoveryClusterMembership.TryCreateBaseUrl(
            new IPEndPoint(IPAddress.Parse("::1"), 8080),
            "http",
            out Uri? uri);

        ok.Should().BeTrue();
        uri!.ToString().Should().Be("http://[::1]:8080/");
    }

    [Fact]
    public void TryCreateBaseUrl_WhenEndPointIsNull_ReturnsFalse()
    {
        ServiceDiscoveryClusterMembership.TryCreateBaseUrl(null!, "http", out Uri? uri).Should().BeFalse();
        uri.Should().BeNull();
    }
}
