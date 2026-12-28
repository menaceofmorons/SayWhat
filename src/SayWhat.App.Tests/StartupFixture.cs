using System.IO;
using SayWhat.App.Startup;
using SayWhat.Platform.Windows.LogIngest;
using SayWhat.Platform.Windows.Storage;

namespace SayWhat.App.Tests;

public abstract class StartupFixture : IDisposable
{
    private protected readonly string root = Directory.CreateTempSubdirectory("saywhat-startup-").FullName;
    private protected readonly RecordingDialog dialog = new();
    private protected readonly SteppingClock clock = new();
    private protected readonly WindowsDataLocations locations;
    private protected readonly AppStartup startup;

    protected StartupFixture()
    {
        var localData = Path.Combine(root, "Local");
        var documents = Path.Combine(root, "Documents");
        locations = new WindowsDataLocations(() => localData, () => documents);
        startup = new AppStartup(
            locations,
            new WindowsEveLogFolder(() => documents),
            new FixedLanguage(),
            dialog,
            clock);
    }

    public void Dispose()
    {
        Directory.Delete(root, recursive: true);
        GC.SuppressFinalize(this);
    }
}
