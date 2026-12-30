using Microsoft.Data.Sqlite;

namespace SayWhat.Core.Storage;

internal delegate void StateUpgrade(SqliteConnection connection, SqliteTransaction transaction);

internal static class StateUpgrades
{
    public static IReadOnlyList<StateUpgrade> Steps { get; } =
    [
        static (_, _) => { },
        AddModelTables,
        CreateWindowState,
        CreateNoModelPairs,
        CreateAppFlags,
    ];

    private static void AddModelTables(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            CREATE TABLE model_item (
                item_id TEXT NOT NULL PRIMARY KEY,
                kind TEXT NOT NULL,
                source_language TEXT,
                target_language TEXT,
                size INTEGER NOT NULL,
                last_used TEXT NOT NULL,
                file_name TEXT NOT NULL
            );
            CREATE TABLE download_state (
                item_id TEXT NOT NULL,
                source TEXT NOT NULL,
                bytes_received INTEGER NOT NULL,
                total_size INTEGER,
                last_failed_at TEXT,
                entity_tag TEXT,
                PRIMARY KEY (item_id, source)
            );
            """;
        command.ExecuteNonQuery();
    }

    private static void CreateWindowState(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            "CREATE TABLE window_state (id INTEGER PRIMARY KEY CHECK (id = 1), x INTEGER NOT NULL, y INTEGER NOT NULL, "
            + "width INTEGER NOT NULL, height INTEGER NOT NULL, monitor TEXT NOT NULL);";
        command.ExecuteNonQuery();
    }

    private static void CreateNoModelPairs(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            "CREATE TABLE no_model_pair (source_language TEXT NOT NULL, target_language TEXT NOT NULL, "
            + "checked_at TEXT NOT NULL, PRIMARY KEY (source_language, target_language));";
        command.ExecuteNonQuery();
    }

    private static void CreateAppFlags(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "CREATE TABLE app_flag (name TEXT NOT NULL PRIMARY KEY, value TEXT NOT NULL, set_at TEXT NOT NULL);";
        command.ExecuteNonQuery();
    }
}
