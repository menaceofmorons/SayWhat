using Xunit.Sdk;
using Xunit.v3;

// WORKAROUND: WPF's component loader is not thread-safe; a concurrent first load breaks that XAML for the process (ArgumentOutOfRangeException or NullReferenceException in PackagePart.GetStream).
[assembly: Parallelization(Mode = ParallelMode.None)]
