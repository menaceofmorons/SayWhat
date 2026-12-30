using SayWhat.Core.Engines;

namespace SayWhat.Core.Pipeline;

public sealed record ModelDownload(
    string SourceLanguage,
    string TargetLanguage,
    long SizeBytes,
    Task<PrepareResult> Completion);
