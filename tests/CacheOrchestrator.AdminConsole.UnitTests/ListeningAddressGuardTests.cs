using CacheOrchestrator.AdminConsole.Options;
using CacheOrchestrator.AdminConsole.Services;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using System.Net;

namespace CacheOrchestrator.AdminConsole.UnitTests;

public class ListeningAddressGuardTests
{
    [Theory]
    [InlineData("http://localhost:5188", false)]
    [InlineData("http://127.0.0.1:5188", false)]
    [InlineData("https://[::1]:5188", false)]
    [InlineData("http://pipe:/console", false)]
    [InlineData("http://+:8080", true)]
    [InlineData("http://*:8080", true)]
    [InlineData("http://0.0.0.0:8080", true)]
    [InlineData("http://[::]:8080", true)]
    [InlineData("http://10.0.0.5:8080", true)]
    [InlineData("http://console.example.com:8080", true)]
    public async Task Start_IsRefusedOnlyWhenOthersCanReachTheConsoleWithoutExplicitPermission(string address, bool refused)
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        using var server = new StubServer(address);

        Func<Task> start = () => Guard(allow: false).StartedAsync(token);
        if (refused)
            (await start.Should().ThrowAsync<InvalidOperationException>()).WithMessage($"*{address}*AllowUnauthenticated*");
        else
            await start.Should().NotThrowAsync();
        await Guard(allow: true).StartedAsync(token);

        ListeningAddressGuard Guard(bool allow) => new(server,
            Microsoft.Extensions.Options.Options.Create(new AdminConsoleOptions { AllowUnauthenticated = allow }));
    }

    [Theory]
    [InlineData("localhost:5188", HttpStatusCode.OK)]
    [InlineData("127.0.0.1:5188", HttpStatusCode.OK)]
    [InlineData("[::1]:5188", HttpStatusCode.OK)]
    [InlineData("rebound.example.com", HttpStatusCode.BadRequest)]
    public async Task Host_AcceptsOnlyLocalNamesByDefault(string host, HttpStatusCode expected)
    {
        await using var factory = new AdminConsoleHostTests.Factory();
        using HttpClient client = factory.CreateClient();
        factory.Services.GetServices<IHostedService>().Should().Contain(s => s is ListeningAddressGuard);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/health");
        request.Headers.Host = host;

        using HttpResponseMessage response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(expected);
    }

    private sealed class StubServer : IServer
    {
        public StubServer(string address)
        {
            var addresses = new ServerAddressesFeature();
            addresses.Addresses.Add(address);
            Features.Set<IServerAddressesFeature>(addresses);
        }

        public IFeatureCollection Features { get; } = new FeatureCollection();
        public Task StartAsync<TContext>(IHttpApplication<TContext> application, CancellationToken cancellationToken)
            where TContext : notnull => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public void Dispose() { }
    }
}
