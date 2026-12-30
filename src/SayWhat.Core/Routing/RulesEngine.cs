using SayWhat.Core.Settings;

namespace SayWhat.Core.Routing;

public sealed class RulesEngine
{
    private readonly IReadOnlyList<EngineSettings> engines;

    public RulesEngine(IReadOnlyList<EngineSettings> engines)
    {
        this.engines = engines ?? throw new ArgumentNullException(nameof(engines));
    }

    public string? Resolve() => engines.FirstOrDefault(engine => engine.Type == EngineType.Lite)?.Name;
}
