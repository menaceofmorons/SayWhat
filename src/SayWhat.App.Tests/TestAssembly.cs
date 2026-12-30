using Xunit.Sdk;
using Xunit.v3;

// REQUIRED: WPF's component loader is not thread-safe; a concurrent first load breaks that XAML for the whole test process.
[assembly: Parallelization(Mode = ParallelMode.None)]
