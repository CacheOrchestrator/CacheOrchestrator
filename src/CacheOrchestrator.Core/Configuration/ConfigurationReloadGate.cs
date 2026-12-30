using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace CacheOrchestrator.Configuration;

/// <summary>
/// Accepts a reloaded configuration only when every CacheOrchestrator options type can use it.
/// Otherwise all of them keep the last valid values, so a mistake in one setting cannot fail requests.
/// </summary>
internal sealed class ConfigurationReloadGate(
    IConfiguration configuration, IServiceProvider services, ILoggerFactory? loggerFactory = null)
{
#if NET9_0_OR_GREATER
    private readonly Lock _lock = new();
#else
    private readonly object _lock = new();
#endif
    private IReloadedOptions[]? _parts;
    private IChangeToken? _evaluated;
    private bool _rejected;
    private string? _loggedError;

    /// <summary>Returns the value for the current configuration, or the last valid one.</summary>
    public T Resolve<T>(ReloadedOptions<T> part) where T : class
    {
        ResolveParts();
        lock (_lock)
        {
            EvaluateIfChanged();
            return part.Take(_rejected);
        }
    }

    /// <summary>Whether the current configuration is invalid and therefore not in use.</summary>
    public bool IsRejected()
    {
        ResolveParts();
        lock (_lock)
        {
            EvaluateIfChanged();
            return _rejected;
        }
    }

    // Called before taking the lock, because creating a service may wait for another thread.
    private void ResolveParts() => _parts ??= [.. services.GetServices<IReloadedOptions>()];

    private void EvaluateIfChanged()
    {
        IChangeToken token = configuration.GetReloadToken();
        if (_evaluated is null)
            _evaluated = token;
        else if (!ReferenceEquals(_evaluated, token))
            Evaluate(token);
    }

    private void Evaluate(IChangeToken token)
    {
        bool wasRejected = _rejected;
        try
        {
            foreach (IReloadedOptions part in _parts!)
                part.Prepare();
            foreach (IReloadedOptions part in _parts)
                part.Accept();
            _rejected = false;
            _loggedError = null;
            if (wasRejected)
                Logger?.LogInformation("The cache configuration is valid again and has been applied.");
        }
        catch (Exception ex)
        {
            // Options validation, or a value that cannot be converted to its type.
            _rejected = true;
            // One change can raise several reload tokens; the same mistake is reported once.
            if (_loggedError != ex.Message)
            {
                _loggedError = ex.Message;
                Logger?.LogError(
                    "The changed cache configuration is invalid and was not applied. The last valid configuration stays in use: {Error}",
                    ex.Message);
            }
        }
        _evaluated = token;
    }

    private ILogger? Logger => loggerFactory?.CreateLogger<ConfigurationReloadGate>();
}

/// <summary>One options type that takes part in the common decision.</summary>
internal interface IReloadedOptions
{
    /// <summary>Creates and validates a candidate from the current configuration.</summary>
    void Prepare();

    /// <summary>Makes the prepared candidate the current value.</summary>
    void Accept();
}

/// <summary>Creates default-named options through <see cref="ConfigurationReloadGate"/>.</summary>
internal sealed class ReloadedOptions<T>(
    ConfigurationReloadGate gate, Func<string, T> create) : IOptionsFactory<T>, IReloadedOptions
    where T : class
{
    private T? _candidate;
    private T? _last;
    private bool _fresh;

    public T Create(string name) => name == Options.DefaultName ? gate.Resolve(this) : create(name);

    void IReloadedOptions.Prepare() => _candidate = create(Options.DefaultName);

    void IReloadedOptions.Accept()
    {
        _last = _candidate;
        _candidate = null;
        _fresh = true;
    }

    internal T Take(bool rejected)
    {
        // Without a previous value the application is still starting, so the error must surface.
        if (_last is null || (!rejected && !_fresh))
            _last = create(Options.DefaultName);
        _fresh = false;
        return _last;
    }
}

internal static class ReloadedOptionsExtensions
{
    /// <summary>Keeps the last valid value when a configuration reload is invalid.</summary>
    public static OptionsBuilder<T> KeepLastValid<T>(this OptionsBuilder<T> builder, IConfiguration configuration)
        where T : class, new()
    {
        IServiceCollection services = builder.Services;
        if (services.Any(static d => d.ServiceType == typeof(ReloadedOptions<T>)))
            return builder;
        if (!services.Any(static d => d.ServiceType == typeof(ConfigurationReloadGate)))
        {
            services.AddSingleton(sp =>
                new ConfigurationReloadGate(configuration, sp, sp.GetService<ILoggerFactory>()));
        }

        services.AddSingleton(sp =>
        {
            var inner = new OptionsFactory<T>(
                sp.GetServices<IConfigureOptions<T>>(),
                sp.GetServices<IPostConfigureOptions<T>>(),
                sp.GetServices<IValidateOptions<T>>());
            return new ReloadedOptions<T>(sp.GetRequiredService<ConfigurationReloadGate>(), inner.Create);
        });
        services.AddSingleton<IOptionsFactory<T>>(static sp => sp.GetRequiredService<ReloadedOptions<T>>());
        services.AddSingleton<IReloadedOptions>(static sp => sp.GetRequiredService<ReloadedOptions<T>>());
        return builder;
    }
}
