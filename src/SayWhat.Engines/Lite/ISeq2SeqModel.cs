namespace SayWhat.Engines.Lite;

public interface ISeq2SeqModel
{
    ISeq2SeqDecoding Encode(IReadOnlyList<int> inputIds, CancellationToken cancellation = default);
}

public interface ISeq2SeqDecoding : IDisposable
{
    ReadOnlyMemory<float> Step(int tokenId, CancellationToken cancellation = default);
}
