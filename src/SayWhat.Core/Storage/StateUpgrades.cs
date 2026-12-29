using Microsoft.Data.Sqlite;

namespace SayWhat.Core.Storage;

internal delegate void StateUpgrade(SqliteConnection connection, SqliteTransaction transaction);

internal static class StateUpgrades
{
    public static IReadOnlyList<StateUpgrade> Steps { get; } =
    [
        static (_, _) => { },
        CreateWindowState,
    ];

    private static void CreateWindowState(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            "CREATE TABLE window_state (id INTEGER PRIMARY KEY CHECK (id = 1), x INTEGER NOT NULL, y INTEGER NOT NULL, "
            + "width INTEGER NOT NULL, height INTEGER NOT NULL, monitor TEXT NOT NULL);";
        command.ExecuteNonQuery();
    }
}
