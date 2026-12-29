using System.Globalization;
using Microsoft.Data.Sqlite;
using SayWhat.Core.Storage;

namespace SayWhat.Core.Models;

public sealed class ModelInventory(StateDatabase state, ModelFolder folder, TimeProvider clock)
{
    private const string DateFormat = "yyyy-MM-dd";

    private const string SelectItems =
        "SELECT item_id, kind, source_language, target_language, size, last_used, file_name FROM model_item";

    private DateOnly Today => DateOnly.FromDateTime(clock.GetLocalNow().DateTime);

    public ModelItem AddDetector() => Add(Detector());

    public ModelItem AddReferenceData() => Add(ReferenceData());

    public ModelItem AddLitePair(LanguagePair pair)
    {
        if (!folder.IsComplete(pair))
        {
            throw new FileNotFoundException("The language pair is not complete in the model folder.", folder.PathFor(pair));
        }

        return Add(LitePair(pair));
    }

    public IReadOnlyList<ModelItem> Items()
    {
        using var connection = state.Connect();
        return Read(connection, null, $"{SelectItems} ORDER BY item_id");
    }

    public ModelItem? Find(string id)
    {
        using var connection = state.Connect();
        return Read(connection, null, $"{SelectItems} WHERE item_id = $id", ("$id", id)).SingleOrDefault();
    }

    public bool MarkUsed(string id)
    {
        using var connection = state.Connect();
        return Execute(
            connection,
            null,
            "UPDATE model_item SET last_used = $used WHERE item_id = $id",
            ("$used", Format(Today)),
            ("$id", id)) > 0;
    }

    public bool Remove(string id)
    {
        using var connection = state.Connect();
        return Delete(connection, null, id);
    }

    public void Reconcile()
    {
        using var connection = state.Connect();
        using var transaction = connection.BeginTransaction();
        var recorded = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in Read(connection, transaction, SelectItems))
        {
            if (IsOnDisk(item))
            {
                recorded.Add(item.Id);
            }
            else
            {
                Delete(connection, transaction, item.Id);
            }
        }

        foreach (var item in Found().Where(item => !recorded.Contains(item.Id)))
        {
            Write(connection, transaction, item);
        }

        transaction.Commit();
    }

    private IEnumerable<ModelItem> Found()
    {
        if (File.Exists(folder.DetectorPath))
        {
            yield return Detector();
        }

        if (File.Exists(folder.ReferenceDatabasePath))
        {
            yield return ReferenceData();
        }

        foreach (var pair in folder.CompletePairs())
        {
            yield return LitePair(pair);
        }
    }

    private bool IsOnDisk(ModelItem item) =>
        item.Pair is { } pair
            ? folder.IsComplete(pair)
            : File.Exists(Path.Combine(folder.Root, item.FileName));

    private ModelItem Detector() => new(
        ModelItem.DetectorId,
        ModelItemKind.Detector,
        null,
        new FileInfo(folder.DetectorPath).Length,
        Today,
        ModelFolder.DetectorFile);

    private ModelItem ReferenceData() => new(
        ModelItem.ReferenceDataId,
        ModelItemKind.ReferenceData,
        null,
        new FileInfo(folder.ReferenceDatabasePath).Length,
        Today,
        ModelFolder.ReferenceDatabaseFile);

    private ModelItem LitePair(LanguagePair pair) => new(
        ModelItem.LitePairId(pair),
        ModelItemKind.LitePair,
        pair,
        folder.SizeOf(pair),
        Today,
        ModelFolder.RelativePathFor(pair));

    private ModelItem Add(ModelItem item)
    {
        using var connection = state.Connect();
        Write(connection, null, item);
        return item;
    }

    private static void Write(SqliteConnection connection, SqliteTransaction? transaction, ModelItem item) =>
        Execute(
            connection,
            transaction,
            "INSERT OR REPLACE INTO model_item (item_id, kind, source_language, target_language, size, last_used, file_name) "
                + "VALUES ($id, $kind, $source, $target, $size, $used, $file)",
            ("$id", item.Id),
            ("$kind", item.Kind.ToString()),
            ("$source", item.Pair?.Source),
            ("$target", item.Pair?.Target),
            ("$size", item.SizeBytes),
            ("$used", Format(item.LastUsed)),
            ("$file", item.FileName));

    private static bool Delete(SqliteConnection connection, SqliteTransaction? transaction, string id) =>
        Execute(connection, transaction, "DELETE FROM model_item WHERE item_id = $id", ("$id", id)) > 0;

    private static List<ModelItem> Read(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string sql,
        params (string Name, object? Value)[] parameters)
    {
        using var command = Command(connection, transaction, sql, parameters);
        using var reader = command.ExecuteReader();
        var items = new List<ModelItem>();
        while (reader.Read())
        {
            items.Add(new ModelItem(
                reader.GetString(0),
                Enum.Parse<ModelItemKind>(reader.GetString(1)),
                reader.IsDBNull(2) ? null : new LanguagePair(reader.GetString(2), reader.GetString(3)),
                reader.GetInt64(4),
                DateOnly.ParseExact(reader.GetString(5), DateFormat, CultureInfo.InvariantCulture),
                reader.GetString(6)));
        }

        return items;
    }

    private static int Execute(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string sql,
        params (string Name, object? Value)[] parameters)
    {
        using var command = Command(connection, transaction, sql, parameters);
        return command.ExecuteNonQuery();
    }

    private static SqliteCommand Command(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string sql,
        (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return command;
    }

    private static string Format(DateOnly date) => date.ToString(DateFormat, CultureInfo.InvariantCulture);
}
