using CacheOrchestrator.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace CacheOrchestrator.Core.UnitTests.Configuration;

public sealed class ConfigurationReloadGateTests
{
    private sealed class First
    {
        public int Value { get; set; }
    }

    private sealed class Second
    {
        public int Other { get; set; }
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("soon")]
    public void Invalid_reload_keeps_all_options_until_the_configuration_is_valid(string invalid)
    {
        (IConfigurationRoot configuration, ServiceProvider services) = Build("1", "1");
        using ServiceProvider owned = services;
        IOptionsMonitor<First> first = services.GetRequiredService<IOptionsMonitor<First>>();
        IOptionsMonitor<Second> second = services.GetRequiredService<IOptionsMonitor<Second>>();
        ConfigurationReloadGate gate = services.GetRequiredService<ConfigurationReloadGate>();
        First accepted = first.CurrentValue;
        second.CurrentValue.Other.Should().Be(1);

        Change(configuration, "2", invalid);
        first.CurrentValue.Should().BeSameAs(accepted);
        second.CurrentValue.Other.Should().Be(1);
        gate.IsRejected().Should().BeTrue();

        Change(configuration, "3", invalid);
        first.CurrentValue.Value.Should().Be(1);

        Change(configuration, "4", "5");
        first.CurrentValue.Value.Should().Be(4);
        second.CurrentValue.Other.Should().Be(5);
        gate.IsRejected().Should().BeFalse();
    }

    [Fact]
    public void Invalid_startup_configuration_still_fails()
    {
        (_, ServiceProvider services) = Build("1", "-1");
        using ServiceProvider owned = services;
        services.GetRequiredService<IOptionsMonitor<First>>().CurrentValue.Value.Should().Be(1);
        Action read = () => _ = services.GetRequiredService<IOptionsMonitor<Second>>().CurrentValue;
        read.Should().Throw<OptionsValidationException>();
    }

    private static void Change(IConfigurationRoot configuration, string first, string second)
    {
        configuration["Value"] = first;
        configuration["Other"] = second;
        configuration.Reload();
    }

    private static (IConfigurationRoot, ServiceProvider) Build(string first, string second)
    {
        IConfigurationRoot configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Value"] = first, ["Other"] = second })
            .Build();
        ServiceCollection services = new();
        services.AddOptions<First>().Bind(configuration).KeepLastValid(configuration);
        services.AddOptions<Second>().Bind(configuration).KeepLastValid(configuration)
            .Validate(static o => o.Other >= 0, "Other cannot be negative.");
        return (configuration, services.BuildServiceProvider());
    }
}
