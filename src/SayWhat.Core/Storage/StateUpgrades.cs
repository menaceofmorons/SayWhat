using Microsoft.Data.Sqlite;

namespace SayWhat.Core.Storage;

internal delegate void StateUpgrade(SqliteConnection connection, SqliteTransaction transaction);

internal static class StateUpgrades
{
    public static IReadOnlyList<StateUpgrade> Steps { get; } =
    [
        static (_, _) => { },
    ];
}
