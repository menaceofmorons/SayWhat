using System.Reflection;
using Xunit.Sdk;
using Xunit.v3;

namespace SayWhat.App.Tests;

public sealed class TestHarnessTests
{
    [Fact]
    public void Tests_RunOneAtATime()
    {
        var parallelization = typeof(TestHarnessTests).Assembly.GetCustomAttribute<ParallelizationAttribute>();

        Assert.Equal(ParallelMode.None, parallelization?.GetMode());
    }
}
