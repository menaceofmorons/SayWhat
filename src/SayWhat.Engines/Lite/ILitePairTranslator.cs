namespace SayWhat.Engines.Lite;

public interface ILitePairTranslator : IDisposable
{
    string Translate(string text);

    string Translate(string text, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        return Translate(text);
    }
}
