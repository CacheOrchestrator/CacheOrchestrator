using CacheOrchestrator.Configuration;

namespace CacheOrchestrator.AspNetCore.UnitTests.Configuration;

public class CacheOrchestratorHeaderFormatterTests
{
    [Fact]
    public void Format_OutputMissWithoutDataCache_ReportsNotApplicableAndFactoryRun()
    {
        string header = CacheOrchestratorHeaderFormatter.Format(
            "promotions",
            ClientCacheClass.Public,
            OutputCacheResult.Miss,
            data: null,
            ms: 4,
            version: "1");

        header.Should().Contain("oc=miss")
            .And.Contain("dc=n/a")
            .And.Contain("fa=run")
            .And.Contain("ms=4");
    }

    [Fact]
    public void FormatCore_OutputHit_ReportsWhenTheResponseWasStored()
    {
        CacheOrchestratorHeaderFormatter.FormatCore(
            "catalog", ClientCacheClass.Public, OutputCacheResult.Hit, data: null, ms: null, "v1",
            ClientCacheSchedulePhase.Calm, new DateTimeOffset(2026, 5, 1, 12, 30, 5, TimeSpan.FromHours(2)))
            .Should().Be("domain=catalog; version=v1; client=public; phase=calm; oc=hit; filled=2026-05-01T10:30:05Z");
    }

    [Fact]
    public void Format_IncludesPhase_AfterClient()
    {
        string header = CacheOrchestratorHeaderFormatter.Format(
            "catalog",
            ClientCacheClass.Public,
            OutputCacheResult.Miss,
            DataCacheResult.Hit,
            12,
            "v1",
            ClientCacheSchedulePhase.Calm);

        header.Should().Be("domain=catalog; version=v1; client=public; phase=calm; oc=miss; dc=hit; ms=12");
        header.Should().NotContain("fa=");
    }

    [Fact]
    public void Format_Hit_OmitsFcMsAndFa_StillIncludesPhase()
    {
        string header = CacheOrchestratorHeaderFormatter.Format(
            "products",
            ClientCacheClass.Private,
            OutputCacheResult.Hit,
            DataCacheResult.Miss,
            99,
            "v2",
            ClientCacheSchedulePhase.Approaching);

        header.Should().Be("domain=products; version=v2; client=private; phase=approaching; oc=hit");
        header.Should().NotContain("dc=");
        header.Should().NotContain("fa=");
        header.Should().NotContain("ms=");
    }

    [Theory]
    [InlineData(ClientCacheSchedulePhase.Calm, "calm")]
    [InlineData(ClientCacheSchedulePhase.Approaching, "approaching")]
    [InlineData(ClientCacheSchedulePhase.Hold, "hold")]
    [InlineData(ClientCacheSchedulePhase.NotApplicable, "n/a")]
    public void PhaseToString_MapsAllPhases(ClientCacheSchedulePhase phase, string expected) =>
        CacheOrchestratorHeaderFormatter.PhaseToString(phase).Should().Be(expected);

    [Fact]
    public void Format_DefaultPhase_IsNotApplicable()
    {
        string header = CacheOrchestratorHeaderFormatter.Format(
            "x",
            ClientCacheClass.Public,
            OutputCacheResult.Bypass,
            null,
            null,
            "1");

        header.Should().Contain("phase=n/a");
        header.Should().Contain("version=1");
        header.Should().Contain("oc=bypass");
        header.Should().Contain("dc=n/a");
        header.Should().Contain("fa=run");
    }

    [Fact]
    public void Format_OutputOff_WritesOffToken()
    {
        string header = CacheOrchestratorHeaderFormatter.Format(
            "catalog",
            ClientCacheClass.Public,
            OutputCacheResult.Off,
            DataCacheResult.Off,
            8,
            "1");

        header.Should().Contain("oc=off");
        header.Should().Contain("dc=off");
        header.Should().Contain("fa=run");
        header.Should().Contain("ms=8");
    }

    [Fact]
    public void Format_UnresolvedData_ShowsUnresolvedToken()
    {
        string header = CacheOrchestratorHeaderFormatter.Format(
            "default",
            ClientCacheClass.Public,
            OutputCacheResult.Miss,
            DataCacheResult.Unresolved,
            null,
            "1",
            ClientCacheSchedulePhase.NotApplicable);

        header.Should().Contain("dc=unresolved");
        header.Should().Contain("fa=run");
    }

    [Theory]
    [InlineData(DataCacheResult.Hit, false)]
    [InlineData(DataCacheResult.Miss, true)]
    [InlineData(DataCacheResult.Stale, true)]
    [InlineData(DataCacheResult.Bypass, true)]
    [InlineData(DataCacheResult.Off, true)]
    [InlineData(DataCacheResult.Unresolved, true)]
    public void Format_FaRun_WhenFcPresentAndNotHit(DataCacheResult data, bool expectFa)
    {
        string header = CacheOrchestratorHeaderFormatter.Format(
            "catalog",
            ClientCacheClass.Public,
            OutputCacheResult.Miss,
            data,
            4,
            "1");

        header.Should().Contain("oc=miss");
        header.Should().Contain($"dc={CacheOrchestratorHeaderDataToken(data)}");
        if (expectFa)
            header.Should().Contain("fa=run");
        else
            header.Should().NotContain("fa=");
    }

    private static string CacheOrchestratorHeaderDataToken(DataCacheResult data) => data switch
    {
        DataCacheResult.Hit => "hit",
        DataCacheResult.Miss => "miss",
        DataCacheResult.Stale => "stale",
        DataCacheResult.Bypass => "bypass",
        DataCacheResult.Off => "off",
        DataCacheResult.Unresolved => "unresolved",
        _ => throw new ArgumentOutOfRangeException(nameof(data), data, null)
    };
}
