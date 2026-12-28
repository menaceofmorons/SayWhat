using System.Text;
using System.Text.Json;

namespace SayWhat.Core.Settings;

internal sealed record SettingsMember(string Name, int Line, SettingsNode Value);

internal sealed class SettingsNode
{
    public const string Document = "(document)";

    private SettingsNode(JsonValueKind kind, int line, string text = "")
    {
        Kind = kind;
        Line = line;
        Text = text;
    }

    public JsonValueKind Kind { get; }

    public int Line { get; }

    public string Text { get; }

    public List<SettingsMember> Members { get; } = [];

    public List<SettingsNode> Items { get; } = [];

    public static SettingsNode Number(long value, int line) =>
        new(JsonValueKind.Number, line, value.ToString(System.Globalization.CultureInfo.InvariantCulture));

    public static SettingsNode Parse(string json)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        var parser = new Parser(bytes);
        var reader = new Utf8JsonReader(bytes);
        try
        {
            reader.Read();
            var root = parser.ReadValue(ref reader, string.Empty);
            reader.Read();
            return root;
        }
        catch (JsonException exception)
        {
            var line = (int)(exception.LineNumber ?? 0) + 1;
            var field = parser.Path.Length == 0 ? Document : parser.Path;
            throw new SettingsException(SettingsProblem.SyntaxError, line, field, exception);
        }
    }

    public static string Child(string path, string name) => path.Length == 0 ? name : $"{path}.{name}";

    private sealed class Parser
    {
        private readonly List<long> _newlines = [];

        public Parser(byte[] bytes)
        {
            for (var index = 0; index < bytes.Length; index++)
            {
                if (bytes[index] == (byte)'\n')
                {
                    _newlines.Add(index);
                }
            }
        }

        public string Path { get; private set; } = string.Empty;

        public SettingsNode ReadValue(ref Utf8JsonReader reader, string path)
        {
            Path = path;
            var line = LineAt(reader.TokenStartIndex);
            switch (reader.TokenType)
            {
                case JsonTokenType.StartObject:
                    return ReadObject(ref reader, path, line);
                case JsonTokenType.StartArray:
                    return ReadArray(ref reader, path, line);
                case JsonTokenType.String:
                    return new SettingsNode(JsonValueKind.String, line, ReadText(ref reader, path, line));
                case JsonTokenType.Number:
                    return new SettingsNode(JsonValueKind.Number, line, Encoding.UTF8.GetString(reader.ValueSpan));
                case JsonTokenType.True:
                    return new SettingsNode(JsonValueKind.True, line);
                case JsonTokenType.False:
                    return new SettingsNode(JsonValueKind.False, line);
                default:
                    return new SettingsNode(JsonValueKind.Null, line);
            }
        }

        private SettingsNode ReadObject(ref Utf8JsonReader reader, string path, int line)
        {
            var node = new SettingsNode(JsonValueKind.Object, line);
            var names = new HashSet<string>(StringComparer.Ordinal);
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                var nameLine = LineAt(reader.TokenStartIndex);
                var name = ReadText(ref reader, path, nameLine);
                var childPath = Child(path, name);
                if (!names.Add(name))
                {
                    throw new SettingsException(SettingsProblem.SyntaxError, nameLine, childPath);
                }

                Path = childPath;
                reader.Read();
                node.Members.Add(new SettingsMember(name, nameLine, ReadValue(ref reader, childPath)));
                Path = path;
            }

            return node;
        }

        private SettingsNode ReadArray(ref Utf8JsonReader reader, string path, int line)
        {
            var node = new SettingsNode(JsonValueKind.Array, line);
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                var childPath = $"{path}[{node.Items.Count}]";
                node.Items.Add(ReadValue(ref reader, childPath));
                Path = path;
            }

            return node;
        }

        private static string ReadText(ref Utf8JsonReader reader, string path, int line)
        {
            try
            {
                return reader.GetString()!;
            }
            catch (InvalidOperationException exception)
            {
                throw new SettingsException(SettingsProblem.SyntaxError, line, path.Length == 0 ? Document : path, exception);
            }
        }

        private int LineAt(long offset)
        {
            var index = _newlines.BinarySearch(offset);
            return (index < 0 ? ~index : index) + 1;
        }
    }
}
