using System.Globalization;
using Microsoft.Data.Sqlite;
using SayWhat.Core.Storage;

namespace SayWhat.Core.Downloads;

internal sealed record SavedDownload(long? TotalSize, string? Validator);

internal sealed class DownloadStateStore(StateDatabase state)
{
    private const string TimeFormat = "O";

    public DateTimeOffset? LastFailure(string itemId)
    {
        using var connection = state.Connect();
        using var command = Command(
            connection,
            "SELECT MAX(last_failed_at) FROM download_state WHERE item_id = $id",
            ("$id", itemId));
        return command.ExecuteScalar() is string time
            ? DateTimeOffset.ParseExact(time, TimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)
            : null;
    }

    public SavedDownload? Find(string itemId, Uri source)
    {
        using var connection = state.Connect();
        using var command = Command(
            connection,
            "SELECT total_size, entity_tag FROM download_state WHERE item_id = $id AND source = $source",
            ("$id", itemId),
            ("$source", source.AbsoluteUri));
        using var reader = command.ExecuteReader();
        return reader.Read()
            ? new SavedDownload(
                reader.IsDBNull(0) ? null : reader.GetInt64(0),
                reader.IsDBNull(1) ? null : reader.GetString(1))
            : null;
    }

    public void Save(string itemId, Uri source, long bytesReceived, long? totalSize, string? validator) =>
        Execute(
            "INSERT INTO download_state (item_id, source, bytes_received, total_size, entity_tag) "
                + "VALUES ($id, $source, $received, $total, $tag) "
                + "ON CONFLICT (item_id, source) DO UPDATE SET "
                + "bytes_received = $received, total_size = $total, entity_tag = $tag",
            ("$id", itemId),
            ("$source", source.AbsoluteUri),
            ("$received", bytesReceived),
            ("$total", totalSize),
            ("$tag", validator));

    public void SaveReceived(string itemId, Uri source, long bytesReceived) =>
        Execute(
            "UPDATE download_state SET bytes_received = $received WHERE item_id = $id AND source = $source",
            ("$id", itemId),
            ("$source", source.AbsoluteUri),
            ("$received", bytesReceived));

    public void RecordFailure(string itemId, IEnumerable<Uri> sources, DateTimeOffset time)
    {
        foreach (var source in sources)
        {
            Execute(
                "INSERT INTO download_state (item_id, source, bytes_received, last_failed_at) "
                    + "VALUES ($id, $source, 0, $time) "
                    + "ON CONFLICT (item_id, source) DO UPDATE SET last_failed_at = $time",
                ("$id", itemId),
                ("$source", source.AbsoluteUri),
                ("$time", time.ToUniversalTime().ToString(TimeFormat, CultureInfo.InvariantCulture)));
        }
    }

    public void KeepOnly(string itemId, IEnumerable<Uri> sources)
    {
        var kept = sources.Select(source => source.AbsoluteUri).ToHashSet(StringComparer.Ordinal);
        var stale = new List<string>();
        using (var connection = state.Connect())
        {
            using var command = Command(
                connection,
                "SELECT source FROM download_state WHERE item_id = $id",
                ("$id", itemId));
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                if (!kept.Contains(reader.GetString(0)))
                {
                    stale.Add(reader.GetString(0));
                }
            }
        }

        foreach (var source in stale)
        {
            Execute(
                "DELETE FROM download_state WHERE item_id = $id AND source = $source",
                ("$id", itemId),
                ("$source", source));
        }
    }

    public void Clear(string itemId) =>
        Execute("DELETE FROM download_state WHERE item_id = $id", ("$id", itemId));

    private void Execute(string sql, params (string Name, object? Value)[] parameters)
    {
        using var connection = state.Connect();
        using var command = Command(connection, sql, parameters);
        command.ExecuteNonQuery();
    }

    private static SqliteCommand Command(
        SqliteConnection connection,
        string sql,
        params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return command;
    }
}
