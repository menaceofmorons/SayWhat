using SayWhat.App.Resources;

namespace SayWhat.App.Tests;

public class MainWindowTests
{
    [Fact]
    public void Title_ComesFromTheResourceFile()
    {
        var title = StaThread.Run(() => new MainWindow().Title);

        Assert.Equal("SayWhat", Strings.MainWindowTitle);
        Assert.Equal(Strings.MainWindowTitle, title);
    }

}
