using System.Diagnostics;
using Microsoft.ML.Tokenizers;
using SayWhat.Engines.Lite;

namespace SayWhat.Tests;

public class LiteInferenceTests
{
    private const int EndId = 0;
    private const int PadId = 99;
    private const int VocabularySize = 100;

    private static readonly string[] ModelFiles =
    [
        "source.spm",
        "target.spm",
        "vocab.json",
        "onnx/encoder_model_quantized.onnx",
        "onnx/decoder_model_merged_quantized.onnx",
    ];

    public static TheoryData<string, string, string[]> FixedLines => new()
    {
        { "ru-en", "Привет, как дела?", ["hello", "hi", "how"] },
        { "ru-en", "Сегодня очень хорошая погода.", ["weather"] },
        { "zh-en", "你好,今天天气很好.", ["hello", "day"] },
        { "zh-en", "我想预订一间明天晚上的双人房.", ["room"] },
        { "de-en", "Das Wetter ist heute sehr schön.", ["weather"] },
        { "de-en", "Wir gehen morgen ins Kino.", ["cinema", "movie"] },
        { "en-de", "Good morning, how are you?", ["Morgen", "Guten"] },
        { "en-de", "The weather is very nice today.", ["Wetter"] },
    };

    [Fact]
    public void Greedy_decoding_follows_the_highest_logit_until_end_of_sentence()
    {
        var model = new StubModel([30, 31, 32, EndId]);
        var inference = new LiteInference(Tokeniser(), model);

        Assert.Equal([30, 31, 32], inference.GenerateIds([10, EndId], TestContext.Current.CancellationToken));
        Assert.Equal([PadId, 30, 31, 32], model.StepInputs);
    }

    [Fact]
    public void Greedy_decoding_never_selects_the_pad_token()
    {
        var model = new StubModel([PadId, EndId], padIsHighest: true);
        var inference = new LiteInference(Tokeniser(), model);

        Assert.Empty(inference.GenerateIds([EndId], TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Output_reaching_the_maximum_length_is_rejected_instead_of_truncated()
    {
        var model = new StubModel(Enumerable.Repeat(30, 50).ToArray());
        var inference = new LiteInference(Tokeniser(), model, maxLength: 5);

        Assert.Throws<InvalidDataException>(() => inference.GenerateIds([EndId], TestContext.Current.CancellationToken));
        Assert.Equal(5, model.StepInputs.Count);
        Assert.True(model.Disposed);
    }

    [Fact]
    public void Output_ending_just_below_the_maximum_length_is_returned_whole()
    {
        var model = new StubModel([30, 30, 30, 30, EndId]);
        var inference = new LiteInference(Tokeniser(), model, maxLength: 5);

        Assert.Equal([30, 30, 30, 30], inference.GenerateIds([EndId], TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(5, true)]
    [InlineData(6, false)]
    public void Input_longer_than_the_maximum_length_never_reaches_the_model(int inputLength, bool accepted)
    {
        var model = new StubModel([EndId]);
        var inference = new LiteInference(Tokeniser(), model, maxLength: 5);
        var input = Enumerable.Repeat(10, inputLength - 1).Append(EndId).ToArray();

        var error = Record.Exception(() => inference.GenerateIds(input, TestContext.Current.CancellationToken));

        Assert.Equal(accepted, error is null);
        Assert.Equal(accepted, model.Encoded);
        Assert.True(accepted || error is InvalidDataException);
    }

    [Fact]
    public void Cancellation_during_decoding_stops_before_the_next_step()
    {
        using var cancellation = new CancellationTokenSource();
        var model = new StubModel(Enumerable.Repeat(30, 50).ToArray(), onStep: steps =>
        {
            if (steps == 3)
            {
                cancellation.Cancel();
            }
        });
        var inference = new LiteInference(Tokeniser(), model);

        Assert.ThrowsAny<OperationCanceledException>(() => inference.Translate("hello", cancellation.Token));
        Assert.Equal(3, model.StepInputs.Count);
        Assert.True(model.Disposed);
    }

    [Fact]
    public void An_already_cancelled_request_never_reaches_the_model()
    {
        var model = new StubModel([EndId]);
        var inference = new LiteInference(Tokeniser(), model);

        Assert.ThrowsAny<OperationCanceledException>(() => inference.Translate("hello", new CancellationToken(canceled: true)));
        Assert.False(model.Encoded);
    }

    [Fact]
    public void Translate_detokenises_the_generated_ids()
    {
        var model = new StubModel([30, 31, 32, EndId]);
        var inference = new LiteInference(Tokeniser(), model);

        Assert.Equal("hi there!", inference.Translate("hello", TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Decoding_is_released_after_generation()
    {
        var model = new StubModel([EndId]);
        new LiteInference(Tokeniser(), model).GenerateIds([EndId], TestContext.Current.CancellationToken);

        Assert.True(model.Disposed);
    }

    [Fact]
    public void Constructor_rejects_a_non_positive_maximum_length()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new LiteInference(Tokeniser(), new StubModel([EndId]), maxLength: 0));
    }

    [Fact]
    public void Model_construction_fails_cleanly_for_unreadable_model_files()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var encoderPath = Path.Combine(directory.FullName, "encoder.onnx");
            var decoderPath = Path.Combine(directory.FullName, "decoder.onnx");
            File.WriteAllText(encoderPath, "not a model");
            File.WriteAllText(decoderPath, "not a model");

            Assert.ThrowsAny<Exception>(() => new OnnxSeq2SeqModel(encoderPath, decoderPath));
            Assert.ThrowsAny<Exception>(() => new OnnxSeq2SeqModel(Path.Combine(directory.FullName, "missing.onnx"), decoderPath));
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Theory]
    [MemberData(nameof(FixedLines))]
    public async Task Live_translation_is_deterministic_and_contains_the_expected_words(string pair, string line, string[] expected)
    {
        var files = await ModelTestCache.TryGetAllAsync(pair, ModelFiles);
        Assert.SkipUnless(files is not null, "model files not in the local test cache");

        var tokeniser = LiteTokeniser.Load(files["source.spm"], files["target.spm"], files["vocab.json"]);
        using var model = new OnnxSeq2SeqModel(
            files["onnx/encoder_model_quantized.onnx"],
            files["onnx/decoder_model_merged_quantized.onnx"]);
        var inference = new LiteInference(tokeniser, model);

        var first = inference.Translate(line, TestContext.Current.CancellationToken);
        var second = inference.Translate(line, TestContext.Current.CancellationToken);

        Assert.False(string.IsNullOrWhiteSpace(first));
        Assert.Equal(first, second);
        Assert.True(expected.Any(word => first.Contains(word, StringComparison.OrdinalIgnoreCase)), $"{pair}: {first}");
    }

    [Fact]
    public async Task Live_line_longer_than_the_model_takes_is_rejected_and_the_model_stays_usable()
    {
        using var translator = await LiveTranslator("de-en");
        var line = string.Join(' ', Enumerable.Repeat("Das Wetter ist heute sehr schön.", 200));

        Assert.Throws<InvalidDataException>(() => translator.Translate(line, TestContext.Current.CancellationToken));
        Assert.False(string.IsNullOrWhiteSpace(translator.Translate("Guten Morgen", TestContext.Current.CancellationToken)));
    }

    [Theory]
    [InlineData("de-en", "Ｇｕｔｅｎ　Ｍｏｒｇｅｎ！", true)]
    [InlineData("zh-en", "你好，今天天气很好。", true)]
    [InlineData("ja-en", "ｺﾝﾆﾁﾊ　１２３", true)]
    [InlineData("de-en", "🚀🛸 ᚠᚢᚦ 𓀀", false)]
    [InlineData("ru-en", "Привет 🚀 \uD800 мир", true)]
    public async Task Live_unusual_input_gives_its_expected_outcome(string pair, string line, bool translated)
    {
        using var translator = await LiveTranslator(pair);

        var output = translator.Translate(line, TestContext.Current.CancellationToken);

        Assert.True(translated != string.IsNullOrWhiteSpace(output), $"{pair}: [{output}]");
    }

    [Fact]
    public async Task Live_line_at_the_maximum_input_length_returns_a_translation_or_is_rejected_by_the_length_rule()
    {
        var files = await ModelTestCache.TryGetAllAsync("de-en", LiteEngine.RequiredFiles.ToArray());
        Assert.SkipUnless(files is not null, "model files not in the local test cache");
        var tokeniser = LiteTokeniser.Load(files["source.spm"], files["target.spm"], files["vocab.json"]);
        using var model = new OnnxSeq2SeqModel(files[LiteEngine.EncoderFile], files[LiteEngine.DecoderFile]);
        var inference = new LiteInference(tokeniser, model);
        var word = tokeniser.Encode("Haus").SkipLast(1).ToArray();
        var input = Enumerable.Range(0, LiteInference.DefaultMaxLength - 1)
            .Select(index => word[index % word.Length])
            .Append(tokeniser.EndOfSentenceId)
            .ToArray();

        var error = Record.Exception(() => inference.GenerateIds(input, TestContext.Current.CancellationToken));

        Assert.True(error is null or InvalidDataException, $"{error}");
    }

    [Fact]
    public async Task Live_full_width_text_encodes_like_its_half_width_form()
    {
        var files = await ModelTestCache.TryGetAllAsync("de-en", LiteEngine.RequiredFiles.ToArray());
        Assert.SkipUnless(files is not null, "model files not in the local test cache");
        var tokeniser = LiteTokeniser.Load(files["source.spm"], files["target.spm"], files["vocab.json"]);

        Assert.Equal(tokeniser.Encode("Guten Morgen! 123"), tokeniser.Encode("Ｇｕｔｅｎ　Ｍｏｒｇｅｎ！　１２３"));
    }

    internal static async Task<ILitePairTranslator> LiveTranslator(string pair)
    {
        var files = await ModelTestCache.TryGetAllAsync(pair, LiteEngine.RequiredFiles.ToArray());
        Assert.SkipUnless(files is not null, "model files not in the local test cache");
        return LitePairTranslator.Load(Path.GetDirectoryName(files[LiteEngine.SourceTokeniserFile])!);
    }

    private static LiteTokeniser Tokeniser()
    {
        (string Piece, float Score)[] source =
        [
            ("<unk>", 0f), ("<s>", 0f), ("</s>", 0f), ("▁hello", -1f), ("▁", -4f),
        ];
        (string Piece, float Score)[] target =
        [
            ("<unk>", 0f), ("<s>", 0f), ("</s>", 0f), ("▁hi", -1f), ("▁there", -1f), ("!", -2f),
        ];
        var vocabulary = new Dictionary<string, int>
        {
            ["</s>"] = EndId,
            ["<unk>"] = 1,
            ["<pad>"] = PadId,
            ["▁hello"] = 10,
            ["▁hi"] = 30,
            ["▁there"] = 31,
            ["!"] = 32,
        };

        return new LiteTokeniser(Create(source), Create(target), vocabulary);
    }

    private static SentencePieceTokenizer Create((string Piece, float Score)[] pieces) =>
        SentencePieceTokenizer.Create(pieces, unkId: 0, addBeginningOfSentence: false, addEndOfSentence: false);

    private sealed class StubModel(int[] script, bool padIsHighest = false, Action<int>? onStep = null) : ISeq2SeqModel
    {
        public int[] Script { get; } = script;

        public bool PadIsHighest { get; } = padIsHighest;
        public List<int> StepInputs { get; } = [];

        public bool Disposed { get; private set; }

        public bool Encoded { get; private set; }

        private Action<int>? OnStep { get; } = onStep;

        public ISeq2SeqDecoding Encode(IReadOnlyList<int> inputIds, CancellationToken cancellation = default)
        {
            Encoded = true;
            return new Decoding(this);
        }

        private sealed class Decoding(StubModel owner) : ISeq2SeqDecoding
        {
            public ReadOnlyMemory<float> Step(int tokenId, CancellationToken cancellation = default)
            {
                var logits = new float[VocabularySize];
                var target = owner.Script[owner.StepInputs.Count];
                owner.StepInputs.Add(tokenId);
                owner.OnStep?.Invoke(owner.StepInputs.Count);
                logits[target] = 1f;
                if (owner.PadIsHighest)
                {
                    logits[PadId] = 5f;
                }

                return logits;
            }

            public void Dispose() => owner.Disposed = true;
        }
    }
}

[Collection(SerialTimingCollection.Name)]
public class LiteInferenceTimingTests
{
    [Fact]
    public async Task Live_cancelling_a_long_decode_stops_it_early()
    {
        using var translator = await LiteInferenceTests.LiveTranslator("de-en");
        var line = string.Join(' ', Enumerable.Repeat("Das Wetter ist heute sehr schön, wir gehen morgen ins Kino.", 20));
        var full = Stopwatch.StartNew();
        translator.Translate(line, TestContext.Current.CancellationToken);
        full.Stop();

        using var cancellation = new CancellationTokenSource(full.Elapsed / 10);
        var cancelled = Stopwatch.StartNew();
        Assert.ThrowsAny<OperationCanceledException>(() => translator.Translate(line, cancellation.Token));
        cancelled.Stop();

        Assert.True(cancelled.Elapsed < full.Elapsed / 2, $"cancelled {cancelled.Elapsed}, full {full.Elapsed}");
        Assert.False(string.IsNullOrWhiteSpace(translator.Translate("Guten Morgen", TestContext.Current.CancellationToken)));
    }
}

[Collection(SerialMemoryCollection.Name)]
public class LiteInferenceMemoryTests
{
    private const int WarmUpCycles = 30;
    private const int Window = 15;
    private const long AllowedGrowthBytes = 30L * 1024 * 1024;

    [Fact]
    public async Task Live_repeated_load_and_dispose_levels_off()
    {
        var files = await ModelTestCache.TryGetAllAsync("de-en", LiteEngine.RequiredFiles.ToArray());
        Assert.SkipUnless(files is not null, "model files not in the local test cache");
        var folder = Path.GetDirectoryName(files[LiteEngine.SourceTokeniserFile])!;

        var samples = new long[WarmUpCycles + (2 * Window)];
        for (var cycle = 0; cycle < samples.Length; cycle++)
        {
            using (var translator = LitePairTranslator.Load(folder))
            {
                translator.Translate("Das Wetter ist heute sehr schön, wir gehen morgen ins Kino.");
            }

            samples[cycle] = PrivateBytesAfterCollection();
        }

        var early = samples.Skip(WarmUpCycles).Take(Window).Max();
        var late = samples.TakeLast(Window).Max();
        var report = string.Join(", ", samples.Select(bytes => bytes / (1024 * 1024)));
        if (Environment.GetEnvironmentVariable("SAYWHAT_LIVE_REPORT") is { Length: > 0 } path)
        {
            await File.AppendAllTextAsync(path, $"private MB per cycle: {report}{Environment.NewLine}", TestContext.Current.CancellationToken);
        }

        Assert.True(late - early < AllowedGrowthBytes, $"private MB per cycle: {report}");
    }

    private static long PrivateBytesAfterCollection()
    {
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        using var process = Process.GetCurrentProcess();
        return process.PrivateMemorySize64;
    }
}
