using System.Globalization;
using System.Text.Json;

namespace SayWhat.Core.Settings;

internal sealed class SettingsField
{
    public SettingsField(SettingsNode node, string path)
    {
        Node = node;
        Path = path;
    }

    public SettingsNode Node { get; }

    public string Path { get; }

    public SettingsException Invalid() => new(SettingsProblem.InvalidValue, Node.Line, Path);

    public string Text()
    {
        if (Node.Kind != JsonValueKind.String || string.IsNullOrWhiteSpace(Node.Text) || Node.Text.Contains('\0'))
        {
            throw Invalid();
        }

        return Node.Text;
    }

    public bool Flag() => Node.Kind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => throw Invalid(),
    };

    public long PositiveLong()
    {
        if (Node.Kind != JsonValueKind.Number
            || !long.TryParse(Node.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            || value <= 0)
        {
            throw Invalid();
        }

        return value;
    }

    public int Positive()
    {
        var value = PositiveLong();
        return value <= int.MaxValue ? (int)value : throw Invalid();
    }

    public double Fraction()
    {
        if (Node.Kind != JsonValueKind.Number
            || !double.TryParse(Node.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            || value is < 0 or > 1)
        {
            throw Invalid();
        }

        return value;
    }

    public string OneOf(IReadOnlyList<string> allowed)
    {
        var value = Text();
        return allowed.Contains(value) ? value : throw Invalid();
    }

    public T Choice<T>()
        where T : struct, Enum
    {
        var value = Text();
        foreach (var candidate in Enum.GetValues<T>())
        {
            if (JsonNamingPolicy.CamelCase.ConvertName(candidate.ToString()) == value)
            {
                return candidate;
            }
        }

        throw Invalid();
    }

    public IReadOnlyList<SettingsField> Items()
    {
        if (Node.Kind != JsonValueKind.Array)
        {
            throw Invalid();
        }

        return Node.Items.Select((item, index) => new SettingsField(item, $"{Path}[{index}]")).ToList();
    }

    public SettingsObject Object(params string[] allowed)
    {
        var result = Object();
        result.Allow(allowed);
        return result;
    }

    public SettingsObject Object() =>
        Node.Kind == JsonValueKind.Object ? new SettingsObject(Node, Path) : throw Invalid();
}

internal sealed class SettingsObject
{
    private readonly SettingsNode _node;
    private readonly string _path;

    public SettingsObject(SettingsNode node, string path)
    {
        _node = node;
        _path = path;
    }

    public void Allow(params string[] allowed)
    {
        var unknown = _node.Members.FirstOrDefault(member => !allowed.Contains(member.Name));
        if (unknown is not null)
        {
            throw new SettingsException(SettingsProblem.UnknownField, unknown.Line, SettingsNode.Child(_path, unknown.Name));
        }
    }

    public SettingsField Required(string name) =>
        Optional(name)
        ?? throw new SettingsException(SettingsProblem.MissingField, _node.Line, SettingsNode.Child(_path, name));

    public SettingsField? Optional(string name)
    {
        var member = _node.Members.FirstOrDefault(candidate => candidate.Name == name);
        return member is null ? null : new SettingsField(member.Value, SettingsNode.Child(_path, name));
    }
}
