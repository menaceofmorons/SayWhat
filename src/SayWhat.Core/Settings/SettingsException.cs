namespace SayWhat.Core.Settings;

public enum SettingsProblem
{
    SyntaxError,
    UnknownField,
    MissingField,
    InvalidValue,
}

public sealed class SettingsException : Exception
{
    public SettingsException(SettingsProblem problem, int line, string? field, Exception? inner = null)
        : base($"Settings file line {line}, field '{field}': {problem}", inner)
    {
        Problem = problem;
        Line = line;
        Field = field;
    }

    public SettingsProblem Problem { get; }

    public int Line { get; }

    public string? Field { get; }
}
