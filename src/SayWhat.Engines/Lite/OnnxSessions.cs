using Microsoft.ML.OnnxRuntime;

namespace SayWhat.Engines.Lite;

internal static class OnnxSessions
{
    public static InferenceSession Create(string modelPath, SessionOptions options)
    {
        OrtEnv.Instance().DisableTelemetryEvents();
        return new InferenceSession(modelPath, options);
    }
}
