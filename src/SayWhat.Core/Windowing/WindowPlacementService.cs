using Microsoft.Data.Sqlite;
using SayWhat.Core.Diagnostics;
using SayWhat.Core.Storage;

namespace SayWhat.Core.Windowing;

public sealed class WindowPlacementService(StateDatabase? state, IMonitorList monitors, DiagnosticsLog diagnostics)
{
    public WindowPlacement? Load()
    {
        if (state is null)
        {
            return null;
        }

        try
        {
            var saved = Read(state);
            var screens = monitors.Monitors();
            return saved is null || screens.Count == 0 ? null : VisiblePlacement.Fit(saved, screens);
        }
        catch (Exception exception)
        {
            Record(exception);
            return null;
        }
    }

    public void Save(ScreenRect bounds)
    {
        if (state is null || bounds.Width <= 0 || bounds.Height <= 0)
        {
            return;
        }

        try
        {
            var screens = monitors.Monitors();
            if (screens.Count > 0)
            {
                Write(state, new WindowPlacement(bounds, VisiblePlacement.Holding(bounds, screens).Name));
            }
        }
        catch (Exception exception)
        {
            Record(exception);
        }
    }

    private static WindowPlacement? Read(StateDatabase database)
    {
        using var connection = database.Connect();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT x, y, width, height, monitor FROM window_state;";
        using var reader = command.ExecuteReader();
        if (!reader.Read())
        {
            return null;
        }

        var bounds = new ScreenRect(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3));
        return bounds.Width <= 0 || bounds.Height <= 0 ? null : new WindowPlacement(bounds, reader.GetString(4));
    }

    private static void Write(StateDatabase database, WindowPlacement placement)
    {
        using var connection = database.Connect();
        using var command = connection.CreateCommand();
        command.CommandText =
            "INSERT OR REPLACE INTO window_state (id, x, y, width, height, monitor) "
            + "VALUES (1, $x, $y, $width, $height, $monitor);";
        command.Parameters.AddRange(
        [
            new SqliteParameter("$x", placement.Bounds.X),
            new SqliteParameter("$y", placement.Bounds.Y),
            new SqliteParameter("$width", placement.Bounds.Width),
            new SqliteParameter("$height", placement.Bounds.Height),
            new SqliteParameter("$monitor", placement.Monitor),
        ]);
        command.ExecuteNonQuery();
    }

    private void Record(Exception exception) =>
        diagnostics.RecordError(nameof(WindowPlacementService), exception.GetType().Name);
}
