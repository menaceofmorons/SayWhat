using System.Globalization;
using Microsoft.Data.Sqlite;

namespace SayWhat.Core.Storage;

public sealed class StateDatabase
{
    private readonly string connectionString;

    private StateDatabase(string path)
    {
        connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ConnectionString;
    }

    public static StateDatabase Open(string path) => Open(path, StateUpgrades.Steps);

    internal static StateDatabase Open(string path, IReadOnlyList<StateUpgrade> steps)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var database = new StateDatabase(path);
        database.Upgrade(steps);
        return database;
    }

    public SqliteConnection Connect()
    {
        var connection = new SqliteConnection(connectionString);
        connection.Open();
        return connection;
    }

    private void Upgrade(IReadOnlyList<StateUpgrade> steps)
    {
        using var connection = Connect();
        while (ApplyNext(connection, steps))
        {
        }
    }

    private static bool ApplyNext(SqliteConnection connection, IReadOnlyList<StateUpgrade> steps)
    {
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA user_version;";
        var version = Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        if (version >= steps.Count)
        {
            return false;
        }

        steps[version](connection, transaction);
        command.CommandText = string.Create(CultureInfo.InvariantCulture, $"PRAGMA user_version = {version + 1};");
        command.ExecuteNonQuery();
        transaction.Commit();
        return true;
    }
}
