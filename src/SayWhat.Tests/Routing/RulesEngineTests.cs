using SayWhat.Core.Routing;
using SayWhat.Core.Settings;

namespace SayWhat.Tests.Routing;

public sealed class RulesEngineTests
{
    private static readonly EngineSettings Lite = new("Built in", EngineType.Lite, 20);
    private static readonly EngineSettings Cloud = new("Cloud", EngineType.CloudTranslation, 10);

    [Fact]
    public void ResolvesTheLiteEntryWhereverItIsListed()
    {
        Assert.Equal("Built in", new RulesEngine([Cloud, Lite]).Resolve());
    }

    [Fact]
    public void RoutingRulesNamingAnotherEngineAreNeverConsulted()
    {
        var settings = SettingsDefaults.FirstRun("en", "eve", "logs", "models") with
        {
            Engines = [Cloud, Lite],
            RoutingRules = new RoutingRules([new LanguageRule(["de"], "Cloud", [])], [], []),
        };

        Assert.Equal("Built in", new RulesEngine(settings.Engines).Resolve());
    }

    [Fact]
    public void NoLiteEntryResolvesNothing()
    {
        Assert.Null(new RulesEngine([Cloud]).Resolve());
        Assert.Null(new RulesEngine([]).Resolve());
    }
}
