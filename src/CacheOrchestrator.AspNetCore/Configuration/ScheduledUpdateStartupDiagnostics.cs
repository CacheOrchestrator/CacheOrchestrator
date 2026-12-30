using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CacheOrchestrator.Configuration;

/// <summary>
/// Reports a configured <c>ScheduledUpdateUtc</c> without <c>Z</c> or an offset once at host startup.
/// The configuration binder reads such a value in the server's local time zone.
/// </summary>
internal sealed class ScheduledUpdateStartupDiagnostics(
    IConfigurationSection section,
    ILogger<ScheduledUpdateStartupDiagnostics> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        foreach (IConfigurationSection value in section.GetSection("Domains").GetChildren()
            .Append(section.GetSection("DomainDefaults"))
            .Select(static domain => domain.GetSection("ClientCache:ScheduledUpdateUtc")))
        {
            if (value.Value is { Length: > 0 } text && !HasOffset(text))
            {
                logger.LogWarning(
                    "{Path} = '{Value}' has no 'Z' or UTC offset and is read in the server's local time zone. " +
                    "Write it as UTC, for example '{Value}Z'. A later version will reject the value.",
                    value.Path, text, text);
            }
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    internal static bool HasOffset(string text)
    {
        text = text.Trim();
        return text.EndsWith('Z') || text.EndsWith('z')
            || (text.Length >= 6 && text[^6] is '+' or '-' && text[^3] == ':');
    }
}
