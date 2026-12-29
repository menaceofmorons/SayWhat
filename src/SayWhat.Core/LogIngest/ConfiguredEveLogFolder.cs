namespace SayWhat.Core.LogIngest;

public sealed class ConfiguredEveLogFolder(Func<string> configuredPath) : IEveLogFolder
{
    public string Path => configuredPath();
}
