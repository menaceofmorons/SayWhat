using Microsoft.Data.Sqlite;
using SayWhat.Core.Storage;

namespace SayWhat.Tests.Storage;

public sealed class StateDatabaseTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("saywhat-state-").FullName;

    private static readonly StateUpgrade CreateNotes = (connection, transaction) =>
        Execute(connection, transaction, "CREATE TABLE note (text TEXT NOT NULL);");

    private static readonly StateUpgrade AddNote = (connection, transaction) =>
        Execute(connection, transaction, "INSERT INTO note VALUES ('upgraded');");

    private string DatabasePath => Path.Combine(root, "state.db");

    public void Dispose() => Directory.Delete(root, recursive: true);

    [Fact]
    public void Open_CreatesTheDatabaseAtTheLatestSchemaVersion()
    {
        var database = StateDatabase.Open(DatabasePath);

        Assert.True(File.Exists(DatabasePath));
        Assert.Equal(2, Scalar(database, "PRAGMA user_version;"));
        Assert.Equal(1, Scalar(database, "SELECT COUNT(*) FROM sqlite_master WHERE name = 'window_state';"));
        Assert.Equal(1, Scalar(database, "SELECT COUNT(*) FROM sqlite_master;"));
    }

    [Fact]
    public void Open_ReopensTheDatabaseWithItsContent()
    {
        var database = StateDatabase.Open(DatabasePath, [CreateNotes]);
        using (var connection = database.Connect())
        {
            Execute(connection, null, "INSERT INTO note VALUES ('kept');");
        }

        var reopened = StateDatabase.Open(DatabasePath, [CreateNotes]);

        Assert.Equal(1, Scalar(reopened, "SELECT COUNT(*) FROM note WHERE text = 'kept';"));
    }

    [Fact]
    public void Open_AppliesEachUpgradeStepOnceAndInOrder()
    {
        StateDatabase.Open(DatabasePath, [CreateNotes]);
        StateDatabase.Open(DatabasePath, [CreateNotes, AddNote]);
        var database = StateDatabase.Open(DatabasePath, [CreateNotes, AddNote]);

        Assert.Equal(2, Scalar(database, "PRAGMA user_version;"));
        Assert.Equal(1, Scalar(database, "SELECT COUNT(*) FROM note;"));
    }

    [Fact]
    public void Open_FailedStepLeavesThePreviousVersionAndCanBeRetried()
    {
        var first = StateDatabase.Open(DatabasePath, [CreateNotes]);
        StateUpgrade failing = (connection, transaction) =>
        {
            AddNote(connection, transaction);
            Execute(connection, transaction, "INSERT INTO missing VALUES (1);");
        };

        Assert.Throws<SqliteException>(() => StateDatabase.Open(DatabasePath, [CreateNotes, failing]));
        Assert.Equal(1, Scalar(first, "PRAGMA user_version;"));
        Assert.Equal(0, Scalar(first, "SELECT COUNT(*) FROM note;"));

        var retried = StateDatabase.Open(DatabasePath, [CreateNotes, AddNote]);
        Assert.Equal(2, Scalar(retried, "PRAGMA user_version;"));
        Assert.Equal(1, Scalar(retried, "SELECT COUNT(*) FROM note;"));
    }

    [Fact]
    public void Open_CreatesAMissingFolder()
    {
        var path = Path.Combine(root, "missing", "nested", "state.db");

        StateDatabase.Open(path);

        Assert.True(File.Exists(path));
    }

    private static void Execute(SqliteConnection connection, SqliteTransaction? transaction, string sql)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static long Scalar(StateDatabase database, string sql)
    {
        using var connection = database.Connect();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return (long)command.ExecuteScalar()!;
    }
}
