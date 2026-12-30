using System.Globalization;
using SayWhat.Core.Storage;

namespace SayWhat.Core.Models;

public sealed class NoModelPairs
{
    public static readonly TimeSpan RecheckInterval = TimeSpan.FromDays(1);

    private readonly StateDatabase state;
    private readonly TimeProvider clock;
    private readonly HashSet<LanguagePair> recorded = [];
    private readonly HashSet<LanguagePair> skipped = [];
    private readonly object gate = new();

    public NoModelPairs(StateDatabase state, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(clock);
        this.state = state;
        this.clock = clock;
        Load();
    }

    public bool IsSkipped(LanguagePair pair)
    {
        lock (gate)
        {
            return skipped.Contains(pair);
        }
    }

    public void Record(LanguagePair pair)
    {
        lock (gate)
        {
            recorded.Add(pair);
            skipped.Add(pair);
            Execute(
                "INSERT OR REPLACE INTO no_model_pair (source_language, target_language, checked_at) VALUES ($source, $target, $checked)",
                pair,
                clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture));
        }
    }

    public void Remove(LanguagePair pair)
    {
        lock (gate)
        {
            skipped.Remove(pair);
            if (recorded.Remove(pair))
            {
                Execute("DELETE FROM no_model_pair WHERE source_language = $source AND target_language = $target", pair, null);
            }
        }
    }

    private void Load()
    {
        using var connection = state.Connect();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT source_language, target_language, checked_at FROM no_model_pair";
        using var reader = command.ExecuteReader();
        var now = clock.GetUtcNow();
        while (reader.Read())
        {
            var pair = new LanguagePair(reader.GetString(0), reader.GetString(1));
            var checkedAt = DateTimeOffset.Parse(reader.GetString(2), CultureInfo.InvariantCulture);
            recorded.Add(pair);
            if (now - checkedAt < RecheckInterval)
            {
                skipped.Add(pair);
            }
        }
    }

    private void Execute(string sql, LanguagePair pair, string? checkedAt)
    {
        using var connection = state.Connect();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$source", pair.Source);
        command.Parameters.AddWithValue("$target", pair.Target);
        if (checkedAt is not null)
        {
            command.Parameters.AddWithValue("$checked", checkedAt);
        }

        command.ExecuteNonQuery();
    }
}
