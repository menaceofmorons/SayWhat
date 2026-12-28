using System.Diagnostics;
using System.Windows.Threading;
using SayWhat.Core.Diagnostics;

namespace SayWhat.App.Startup;

public sealed class UnhandledExceptions : IDisposable
{
    private readonly Dispatcher dispatcher;
    private readonly DiagnosticsLog diagnostics;
    private bool openingWindow;

    public UnhandledExceptions(Dispatcher dispatcher, DiagnosticsLog diagnostics)
    {
        this.dispatcher = dispatcher;
        this.diagnostics = diagnostics;
        dispatcher.UnhandledException += OnDispatcherException;
        TaskScheduler.UnobservedTaskException += OnTaskException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainException;
    }

    public void Record(Exception exception)
    {
        if (exception is AggregateException aggregate)
        {
            foreach (var inner in aggregate.Flatten().InnerExceptions)
            {
                Record(inner);
            }

            return;
        }

        diagnostics.RecordError(ComponentOf(exception), exception.GetType().Name);
    }

    public void RecordFatal(Exception exception)
    {
        Record(exception);
        diagnostics.Flush();
    }

    public bool TryOpenWindow(Action open)
    {
        openingWindow = true;
        try
        {
            open();
            return true;
        }
        catch (Exception exception)
        {
            RecordFatal(exception);
            return false;
        }
        finally
        {
            openingWindow = false;
        }
    }

    public void Dispose()
    {
        dispatcher.UnhandledException -= OnDispatcherException;
        TaskScheduler.UnobservedTaskException -= OnTaskException;
        AppDomain.CurrentDomain.UnhandledException -= OnDomainException;
    }

    private static string ComponentOf(Exception exception)
    {
        var type = new StackTrace(exception).GetFrames()
            .Select(frame => frame.GetMethod()?.DeclaringType)
            .FirstOrDefault(IsOwnType);
        while (type?.DeclaringType is { } outer)
        {
            type = outer;
        }

        return type?.Name ?? exception.Source ?? "SayWhat";
    }

    private static bool IsOwnType(Type? type) =>
        type?.Namespace?.StartsWith("SayWhat.", StringComparison.Ordinal) == true;

    private void OnDispatcherException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        if (openingWindow)
        {
            return;
        }

        Record(e.Exception);
        e.Handled = true;
    }

    private void OnTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        Record(e.Exception);
        e.SetObserved();
    }

    private void OnDomainException(object sender, System.UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception exception)
        {
            RecordFatal(exception);
        }
    }
}
