namespace SayWhat.Engines.Lite;

public sealed class LiteInference
{
    public const int DefaultMaxLength = 512;

    private readonly LiteTokeniser tokeniser;
    private readonly ISeq2SeqModel model;
    private readonly int maxLength;

    public LiteInference(LiteTokeniser tokeniser, ISeq2SeqModel model, int maxLength = DefaultMaxLength)
    {
        ArgumentNullException.ThrowIfNull(tokeniser);
        ArgumentNullException.ThrowIfNull(model);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxLength, 1);
        this.tokeniser = tokeniser;
        this.model = model;
        this.maxLength = maxLength;
    }

    public string Translate(string text, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        cancellation.ThrowIfCancellationRequested();
        return tokeniser.Decode(GenerateIds(tokeniser.Encode(text), cancellation));
    }

    public IReadOnlyList<int> GenerateIds(IReadOnlyList<int> inputIds, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(inputIds);
        if (inputIds.Count > maxLength)
        {
            throw new InvalidDataException("Line is longer than the model can take");
        }

        var generated = new List<int>();
        using var decoding = model.Encode(inputIds, cancellation);
        var current = tokeniser.PadId;
        while (generated.Count < maxLength)
        {
            cancellation.ThrowIfCancellationRequested();
            var next = ArgMaxExcludingPad(decoding.Step(current, cancellation).Span);
            if (next == tokeniser.EndOfSentenceId)
            {
                return generated;
            }

            generated.Add(next);
            current = next;
        }

        throw new InvalidDataException("Translation reached the model's output limit");
    }

    private int ArgMaxExcludingPad(ReadOnlySpan<float> logits)
    {
        var best = -1;
        var bestValue = float.NegativeInfinity;
        for (var i = 0; i < logits.Length; i++)
        {
            if (i != tokeniser.PadId && logits[i] > bestValue)
            {
                best = i;
                bestValue = logits[i];
            }
        }

        return best >= 0 ? best : throw new InvalidOperationException("Decoder returned no logits");
    }
}
