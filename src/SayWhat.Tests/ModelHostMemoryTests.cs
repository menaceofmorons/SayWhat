using System.Runtime.InteropServices;
using SayWhat.Core.Models;

namespace SayWhat.Tests;

[Collection(SerialMemoryCollection.Name)]
public class ModelHostMemoryTests
{
    private const long Mb = 1024 * 1024;

    [Fact]
    public async Task The_default_measurement_counts_private_memory_growth()
    {
        using var host = new ModelHost(TimeSpan.FromMinutes(10), 4096 * Mb, TimeProvider.System);
        host.Register("a", 0, 0, _ => Task.FromResult(new LoadedModel(new NativeBlock(256 * Mb))));

        using var lease = await host.AcquireAsync("a", CancellationToken.None);

        Assert.True(host.LoadedBytes > 128 * Mb, $"counted {host.LoadedBytes / Mb} MB");
    }

    private sealed class NativeBlock(long bytes) : IDisposable
    {
        private readonly nint address = Marshal.AllocHGlobal((nint)bytes);

        public void Dispose() => Marshal.FreeHGlobal(address);
    }
}
