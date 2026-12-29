using SayWhat.Core.Models;

namespace SayWhat.Core.Downloads;

public interface ILiteModelCatalogue
{
    Task<long?> FindSizeAsync(LanguagePair pair, CancellationToken cancellation);
}
