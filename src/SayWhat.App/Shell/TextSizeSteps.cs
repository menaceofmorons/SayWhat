namespace SayWhat.App.Shell;

public static class TextSizeSteps
{
    public static IReadOnlyList<int> Percentages { get; } = [69, 85, 100, 123];

    public static int Larger(int percent) =>
        Percentages.Where(step => step > percent).DefaultIfEmpty(percent).First();

    public static int Smaller(int percent) =>
        Percentages.Where(step => step < percent).DefaultIfEmpty(percent).Last();
}
