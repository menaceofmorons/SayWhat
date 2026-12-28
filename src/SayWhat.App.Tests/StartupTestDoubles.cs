using SayWhat.App.Startup;
using SayWhat.Core.Settings;

namespace SayWhat.App.Tests;

internal sealed class RecordingDialog : IStartupDialog
{
    public List<(string Title, string Message)> Errors { get; } = [];

    public void ShowError(string title, string message) => Errors.Add((title, message));
}

internal sealed class FixedLanguage : IDisplayLanguage
{
    public string Name => "en-GB";
}

internal sealed class SteppingClock : TimeProvider
{
    private DateTimeOffset now = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);

    public void Advance(TimeSpan by) => now += by;

    public override DateTimeOffset GetUtcNow() => now;
}
