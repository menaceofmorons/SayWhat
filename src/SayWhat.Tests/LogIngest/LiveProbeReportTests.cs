using SayWhat.Core.LogIngest;

namespace SayWhat.Tests.LogIngest;

public sealed class LiveProbeReportTests
{
    [Fact]
    public void Write_LogsEveryProbedFileWithoutAnyPartOfItsName()
    {
        var files = Enumerable.Range(0, 50).Select(i => $"SecretChannel_20261123_100000_{i}.txt").ToList();
        var probe = new FakeLogLockProbe();
        probe.Set(files[30], LogLockState.Held);
        var written = new List<string>();

        var held = LiveProbeReport.Write(files, probe, (key, value) => written.Add($"{key} = {value}"));

        Assert.Equal(1, held);
        Assert.Equal(files.Count, written.Count(line => line.StartsWith("file#", StringComparison.Ordinal)));
        Assert.DoesNotContain(written, line => line.Contains("SecretChannel", StringComparison.OrdinalIgnoreCase));
    }
}
