using System.Runtime.ExceptionServices;
using SayWhat.App.Resources;

namespace SayWhat.App.Tests;

public class MainWindowTests
{
    [Fact]
    public void Title_ComesFromTheResourceFile()
    {
        var title = OnStaThread(() => new MainWindow().Title);

        Assert.Equal("SayWhat", Strings.MainWindowTitle);
        Assert.Equal(Strings.MainWindowTitle, title);
    }

    private static T OnStaThread<T>(Func<T> action)
    {
        T result = default!;
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                result = action();
            }
            catch (Exception exception)
            {
                failure = ExceptionDispatchInfo.Capture(exception);
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        failure?.Throw();
        return result;
    }
}
