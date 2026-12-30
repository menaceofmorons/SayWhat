using SayWhat.Core.Diagnostics;
using SayWhat.Core.Downloads;
using SayWhat.Core.Models;
using SayWhat.Core.Settings;
using SayWhat.Core.Storage;
using SayWhat.Engines.Lite;

namespace SayWhat.Engines;

public sealed class ModelServices : IAsyncDisposable
{
    private const long BytesPerMegabyte = 1024 * 1024;

    private readonly DiagnosticsLog diagnostics;
    private readonly TimeProvider time;

    public ModelServices(
        ModelFolder folder,
        StateDatabase state,
        DiagnosticsLog diagnostics,
        DownloadManager downloads,
        ILiteModelCatalogue publisher,
        Func<string, bool> detectorLoads,
        TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(folder);
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(diagnostics);
        ArgumentNullException.ThrowIfNull(downloads);
        ArgumentNullException.ThrowIfNull(publisher);
        ArgumentNullException.ThrowIfNull(detectorLoads);
        this.diagnostics = diagnostics;
        time = clock ?? TimeProvider.System;
        Folder = folder;
        Downloads = downloads;
        Inventory = new ModelInventory(state, folder, time);
        Catalogue = new LiteCatalogue(publisher, diagnostics, time);
        Pairs = new LitePairDownloader(downloads, Catalogue, folder, Inventory);
        ReferenceData = new ReferenceDataManager(folder, Inventory, downloads, diagnostics, detectorLoads, time);
        NoModelPairs = new NoModelPairs(state, time);
        LiteSupport = new LiteModelSupport(Pairs, NoModelPairs, Inventory, diagnostics);
    }

    public ModelFolder Folder { get; }

    public ModelInventory Inventory { get; }

    public DownloadManager Downloads { get; }

    public LiteCatalogue Catalogue { get; }

    public LitePairDownloader Pairs { get; }

    public ReferenceDataManager ReferenceData { get; }

    public NoModelPairs NoModelPairs { get; }

    public LiteModelSupport LiteSupport { get; }

    public ModelHost? Host { get; private set; }

    private HttpClient? CatalogueClient { get; init; }

    public static ModelServices Create(
        GeneralSettings settings,
        StateDatabase state,
        DiagnosticsLog diagnostics,
        Func<string, bool> detectorLoads,
        TimeProvider? clock = null)
    {
        var folder = ModelFolder.FromSettings(settings, LiteEngine.RequiredFiles);
        var client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });
        return new ModelServices(
            folder,
            state,
            diagnostics,
            new DownloadManager(state, diagnostics, clock),
            new XenovaModelCatalogue(client),
            detectorLoads,
            clock)
        {
            CatalogueClient = client,
        };
    }

    public void Start()
    {
        Inventory.Reconcile();
        ReferenceData.Start();
    }

    public LiteEngine CreateLiteEngine(
        ThresholdSettings thresholds,
        EngineSettings settings,
        Func<string, ILitePairTranslator>? loader = null)
    {
        ArgumentNullException.ThrowIfNull(thresholds);
        ArgumentNullException.ThrowIfNull(settings);
        var host = Host ??= new ModelHost(
            TimeSpan.FromMinutes(thresholds.ModelIdleTimeoutMinutes),
            thresholds.MemoryCeilingMegabytes * BytesPerMegabyte,
            time,
            diagnostics);
        return new LiteEngine(
            Folder,
            Catalogue,
            () => host,
            loader ?? LitePairTranslator.Load,
            TimeSpan.FromSeconds(settings.RequestTimeoutSeconds),
            LiteSupport);
    }

    public async ValueTask DisposeAsync()
    {
        Host?.Dispose();
        await ReferenceData.DisposeAsync().ConfigureAwait(false);
        await Downloads.DisposeAsync().ConfigureAwait(false);
        CatalogueClient?.Dispose();
    }
}
