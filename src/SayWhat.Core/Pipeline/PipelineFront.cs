using System.Threading.Channels;
using SayWhat.Core.LanguageDetection;
using SayWhat.Core.Lines;
using SayWhat.Core.LogIngest;
using SayWhat.Core.Models;
using SayWhat.Core.ReferenceData;
using SayWhat.Core.Settings;
using SayWhat.Core.TermProtection;

namespace SayWhat.Core.Pipeline;

public sealed class PipelineFront : IAsyncDisposable
{
    public const string Component = "PipelineFront";

    private readonly LineHold lines;
    private readonly ReferenceDatabase? reference;
    private readonly string targetLanguage;
    private readonly string shipNameLanguage;
    private readonly double confidenceCutoff;
    private readonly TimeSpan maximumWait;
    private readonly TimeSpan pauseThreshold;
    private readonly Func<long, TimeSpan?>? estimateDownload;
    private readonly Action<PendingTranslation> handOff;
    private readonly TimeProvider clock;
    private readonly Channel<Action> channel = Channel.CreateUnbounded<Action>(
        new UnboundedChannelOptions { SingleReader = true });
    private readonly Task worker;
    private readonly object switching = new();
    private ILanguageDetector detector;
    private ShipNameMatcher? shipNames;
    private (DateTime WriteTime, long Length)? shipNamesStamp;
    private volatile bool translationEnabled;
    private bool disposed;

    public PipelineFront(
        SessionLineStore store,
        ILanguageDetector detector,
        ReferenceDatabase? reference,
        string targetLanguage,
        bool translationEnabled,
        Action<PendingTranslation> handOff,
        TimeProvider? clock = null,
        ThresholdSettings? thresholds = null,
        Func<long, TimeSpan?>? estimateDownload = null,
        string shipNameLanguage = ReferenceDatabase.DefaultShipLanguage)
    {
        lines = LineHold.For(store ?? throw new ArgumentNullException(nameof(store)));
        this.detector = detector ?? throw new ArgumentNullException(nameof(detector));
        this.reference = reference;
        this.targetLanguage = targetLanguage ?? throw new ArgumentNullException(nameof(targetLanguage));
        this.shipNameLanguage = shipNameLanguage ?? throw new ArgumentNullException(nameof(shipNameLanguage));
        this.translationEnabled = translationEnabled;
        this.handOff = handOff ?? throw new ArgumentNullException(nameof(handOff));
        this.clock = clock ?? TimeProvider.System;
        thresholds ??= SettingsDefaults.Thresholds;
        confidenceCutoff = thresholds.DetectionConfidenceCutoff;
        maximumWait = TimeSpan.FromSeconds(thresholds.MaximumWaitSeconds);
        pauseThreshold = TimeSpan.FromSeconds(thresholds.ShortDownloadPauseThresholdSeconds);
        this.estimateDownload = estimateDownload;
        CurrentShipNames();
        worker = Task.Run(RunAsync);
    }

    public event Action<SessionFault>? Faulted;

    public bool TranslationEnabled
    {
        get => translationEnabled;
        set
        {
            lock (switching)
            {
                translationEnabled = value;
                if (!value)
                {
                    lines.Release();
                }
            }
        }
    }

    public bool Submit(ParsedLine line)
    {
        ArgumentNullException.ThrowIfNull(line);
        return channel.Writer.TryWrite(() => Handle(line));
    }

    public void UseDetector(ILanguageDetector replacement)
    {
        ArgumentNullException.ThrowIfNull(replacement);
        if (!channel.Writer.TryWrite(() => Swap(replacement)))
        {
            (replacement as IDisposable)?.Dispose();
        }
    }

    public void Hold(ModelDownload download)
    {
        ArgumentNullException.ThrowIfNull(download);
        lock (switching)
        {
            if (disposed || !translationEnabled)
            {
                return;
            }

            var isShort = estimateDownload?.Invoke(download.SizeBytes) is { } estimate && estimate < pauseThreshold;
            var pair = new LanguagePair(download.SourceLanguage, download.TargetLanguage);
            lines.Hold(pair, download.Completion, isShort, maximumWait, clock);
        }
    }

    public void ReleaseHeld() => lines.Release();

    public async ValueTask DisposeAsync()
    {
        lock (switching)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
        }

        channel.Writer.TryComplete();
        await worker.ConfigureAwait(false);
        lines.Release();
        (detector as IDisposable)?.Dispose();
    }

    private static List<string> LoadShipNames(ReferenceDatabase? reference)
    {
        if (reference is null || !reference.Exists)
        {
            return [];
        }

        return reference.ClientLanguages()
            .SelectMany(language => reference.ShipNames(language))
            .Select(entry => entry.Name)
            .ToList();
    }

    private async Task RunAsync()
    {
        await foreach (var work in channel.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            work();
        }
    }

    private void Handle(ParsedLine parsed)
    {
        try
        {
            Process(parsed);
        }
        catch (Exception exception)
        {
            Recover(parsed);
            RaiseFault(exception);
        }
    }

    private void Swap(ILanguageDetector replacement)
    {
        if (ReferenceEquals(replacement, detector))
        {
            return;
        }

        var replaced = detector;
        detector = replacement;
        try
        {
            (replaced as IDisposable)?.Dispose();
        }
        catch (Exception exception)
        {
            RaiseFault(exception);
        }
    }

    private ShipNameMatcher CurrentShipNames()
    {
        (DateTime, long)? stamp = null;
        if (reference is not null && reference.Exists)
        {
            var file = new FileInfo(reference.Path);
            stamp = (file.LastWriteTimeUtc, file.Length);
        }

        if (shipNames is null || stamp != shipNamesStamp)
        {
            shipNames = new ShipNameMatcher(LoadShipNames(reference));
            shipNamesStamp = stamp;
        }

        return shipNames;
    }

    private void Recover(ParsedLine parsed)
    {
        try
        {
            if (!lines.TryGet(parsed.LineId, out _))
            {
                lines.Add(Line.FromParsed(parsed, LineState.LanguageUnknown));
                return;
            }

            lines.Update(parsed.LineId, line => line.State == LineState.Pending ? line with { State = LineState.Failed } : line);
        }
        catch (Exception)
        {
            return;
        }
    }

    private void Process(ParsedLine parsed)
    {
        if (parsed.Kind != LineKind.OtherPilot)
        {
            lines.Add(Line.FromParsed(parsed, LineState.PassThrough));
            return;
        }

        var enabled = translationEnabled;
        var outcome = DetectionRunner.Run(
            parsed.Text,
            targetLanguage,
            detector,
            enabled,
            enabled ? CurrentShipNames() : shipNames!,
            confidenceCutoff);

        switch (outcome.Kind)
        {
            case DetectionOutcomeKind.NotRun:
                lines.Add(Line.FromParsed(parsed, LineState.PassThroughTranslationOff));
                break;
            case DetectionOutcomeKind.Unknown:
                lines.Add(Line.FromParsed(parsed, LineState.LanguageUnknown));
                break;
            case DetectionOutcomeKind.SameLanguage:
                lines.Add(Line.FromParsed(parsed, LineState.SameLanguage) with
                {
                    LanguageCode = outcome.LanguageCode,
                    LanguageConfidence = outcome.Confidence,
                });
                break;
            default:
                Enqueue(parsed, outcome);
                break;
        }
    }

    private void Enqueue(ParsedLine parsed, DetectionOutcome outcome)
    {
        var language = outcome.LanguageCode!;
        var line = Line.FromParsed(parsed, LineState.Pending) with
        {
            LanguageCode = language,
            LanguageConfidence = outcome.Confidence,
            Deadline = clock.GetUtcNow() + maximumWait,
        };

        if (!lines.Add(line))
        {
            return;
        }

        var protectedLine = TermProtector.Protect(parsed.Text, language, targetLanguage, reference, shipNameLanguage);
        handOff(new PendingTranslation(line, protectedLine, language, targetLanguage));
    }

    private void RaiseFault(Exception exception)
    {
        try
        {
            Faulted?.Invoke(new SessionFault(Component, exception.GetType().Name));
        }
        catch (Exception)
        {
            return;
        }
    }
}
