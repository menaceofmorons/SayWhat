using System.Globalization;
using Microsoft.Data.Sqlite;

namespace SayWhat.Core.Storage;

internal sealed class AppFlagStore(StateDatabase state)
{
    public bool IsSet(string name)
    {
        using var connection = state.Connect();
        using var command = Command(connection, "SELECT 1 FROM app_flag WHERE name = $name", name);
        return command.ExecuteScalar() is not null;
    }

    public void Set(string name, DateTimeOffset setAt)
    {
        using var connection = state.Connect();
        using var command = Command(
            connection,
            "INSERT INTO app_flag (name, value, set_at) VALUES ($name, '1', $time) "
                + "ON CONFLICT (name) DO UPDATE SET value = '1', set_at = $time",
            name);
        command.Parameters.AddWithValue("$time", setAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        command.ExecuteNonQuery();
    }

    public void Clear(string name)
    {
        using var connection = state.Connect();
        using var command = Command(connection, "DELETE FROM app_flag WHERE name = $name", name);
        command.ExecuteNonQuery();
    }

    private static SqliteCommand Command(SqliteConnection connection, string sql, string name)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$name", name);
        return command;
    }
}
