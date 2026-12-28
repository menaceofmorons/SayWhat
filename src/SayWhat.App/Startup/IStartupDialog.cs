namespace SayWhat.App.Startup;

public interface IStartupDialog
{
    void ShowError(string title, string message);
}
