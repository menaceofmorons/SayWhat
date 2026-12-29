namespace SayWhat.App.Shell;

public sealed class ShellCommands
{
    private readonly Dictionary<ShellCommand, Action> actions = [];

    public void Connect(ShellCommand command, Action action) => actions[command] = action;

    public bool IsConnected(ShellCommand command) => actions.ContainsKey(command);

    public bool Invoke(ShellCommand command)
    {
        if (!actions.TryGetValue(command, out var action))
        {
            return false;
        }

        action();
        return true;
    }
}
