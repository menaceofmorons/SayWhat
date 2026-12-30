namespace SayWhat.Tests;

public class TemporaryDirectoryTests
{
    [Fact]
    public async Task A_directory_holding_a_briefly_locked_file_is_still_deleted()
    {
        var directory = Path.Combine(Path.GetTempPath(), "saywhat-locked-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var held = new FileStream(Path.Combine(directory, "held.bin"), FileMode.CreateNew, FileAccess.Write, FileShare.None);

        var deletion = TemporaryDirectory.DeleteAsync(directory);
        await Task.Delay(600, TestContext.Current.CancellationToken);
        Assert.False(deletion.IsCompleted);
        await held.DisposeAsync();
        await deletion;

        Assert.False(Directory.Exists(directory));
    }
}
