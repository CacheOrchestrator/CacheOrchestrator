using CacheOrchestrator.AdminConsole.Options;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Options;
using System.Net;

namespace CacheOrchestrator.AdminConsole.Services;

/// <summary>
/// Stops the start of a console that others could reach, because the console has no login of its own.
/// Addresses are known only after the server has bound them, which includes Kestrel endpoints from configuration.
/// </summary>
internal sealed class ListeningAddressGuard(IServer server, IOptions<AdminConsoleOptions> options) : IHostedLifecycleService
{
    public Task StartedAsync(CancellationToken cancellationToken)
    {
        if (options.Value.AllowUnauthenticated)
            return Task.CompletedTask;

        string[] reachable = [.. (server.Features.Get<IServerAddressesFeature>()?.Addresses ?? []).Where(IsReachable)];
        return reachable.Length == 0
            ? Task.CompletedTask
            : throw new InvalidOperationException(
                $"The Admin Console has no login and listens on {string.Join(", ", reachable)}, where others can reach it. " +
                "Bind it to localhost, or set AdminConsole:AllowUnauthenticated=true " +
                "(environment variable AdminConsole__AllowUnauthenticated) when an authenticating proxy, a private network " +
                "or a container port published only on 127.0.0.1 protects it.");
    }

    internal static bool IsReachable(string address)
    {
        BindingAddress binding = BindingAddress.Parse(address);
        if (binding.IsUnixPipe || binding.IsNamedPipe)
            return false;
        return !binding.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            && !(IPAddress.TryParse(binding.Host, out IPAddress? ip) && IPAddress.IsLoopback(ip));
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
