using Panlingo.LanguageIdentification.FastText;
using SayWhat.Core.LanguageDetection;

namespace SayWhat.Platform.Windows;

public sealed class FastTextLanguageDetector : ILanguageDetector, IDisposable
{
    private const string LabelPrefix = "__label__";
    private const int PredictionCount = 200;
    private const string EndOfLine = "\n";

    private readonly object gate = new();
    private FastTextDetector? detector;

    public FastTextLanguageDetector(string modelPath)
    {
        if (!File.Exists(modelPath))
        {
            return;
        }

        var loaded = new FastTextDetector();
        try
        {
            loaded.LoadModel(modelPath);
            detector = loaded;
        }
        catch
        {
            loaded.Dispose();
        }
    }

    public bool IsReady
    {
        get
        {
            lock (gate)
            {
                return detector is not null;
            }
        }
    }

    public DetectionResult Detect(string text)
    {
        var script = ScriptCheck.Check(text).DominantScript;
        if (string.IsNullOrWhiteSpace(text))
        {
            return DetectionResult.Unknown(script);
        }

        var line = text.ReplaceLineEndings(" ");
        var candidates = ScriptCandidates.For(script);
        lock (gate)
        {
            if (detector is null)
            {
                return DetectionResult.Unknown(script);
            }

            var remaining = detector.Predict(line + EndOfLine, PredictionCount, 0f)
                .Select(prediction => (LanguageCode: CodeOf(prediction.Label), Score: (double)prediction.Probability))
                .Where(prediction => candidates is null || candidates.Contains(prediction.LanguageCode));
            var best = script == TextScript.Latin && ShortLatinLines.Includes(line)
                ? ShortLatinLines.Rank(remaining)
                : remaining
                    .Select(prediction => ((string LanguageCode, double Share, double RawScore)?)(prediction.LanguageCode, prediction.Score, prediction.Score))
                    .FirstOrDefault();

            return best is { } top
                ? new DetectionResult(top.LanguageCode, Math.Clamp(top.Share, 0d, 1d), script) { RawScore = Math.Clamp(top.RawScore, 0d, 1d) }
                : DetectionResult.Unknown(script);
        }
    }

    private static string CodeOf(string label) =>
        label.StartsWith(LabelPrefix, StringComparison.Ordinal) ? label[LabelPrefix.Length..] : label;

    public void Dispose()
    {
        lock (gate)
        {
            detector?.Dispose();
            detector = null;
        }
    }
}
