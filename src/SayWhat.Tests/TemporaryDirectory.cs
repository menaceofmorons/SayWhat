namespace SayWhat.Tests;

internal static class TemporaryDirectory
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan RetryLimit = TimeSpan.FromSeconds(30);

    // WORKAROUND: another process can briefly hold a newly written file (virus scanner, inherited handle): "being used by another process".
    public static async Task DeleteAsync(string directory)
    {
        var waited = TimeSpan.Zero;
        while (Directory.Exists(directory))
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (IOException) when (waited < RetryLimit)
            {
                await Task.Delay(RetryDelay);
                waited += RetryDelay;
            }
        }
    }
}
