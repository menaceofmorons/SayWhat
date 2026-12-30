using SayWhat.Core.Diagnostics;
using SayWhat.Core.Models;

namespace SayWhat.Engines.Lite;

public sealed record LiteModelSupport(
    LitePairDownloader Downloader,
    NoModelPairs NoModelPairs,
    ModelInventory Inventory,
    DiagnosticsLog Diagnostics);
