namespace SayWhat.Core.Downloads;

public static class DownloadSources
{
    private const string ContentDeliverySuffix = ".cdn.hf.co";

    private static readonly string[] PublisherHosts = ["sde.evetech.net", "dl.fbaipublicfiles.com", "huggingface.co"];

    public static bool IsAllowed(Uri source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return source.IsAbsoluteUri
            && source.Scheme == Uri.UriSchemeHttps
            && (PublisherHosts.Contains(source.IdnHost, StringComparer.OrdinalIgnoreCase)
                || source.IdnHost.EndsWith(ContentDeliverySuffix, StringComparison.OrdinalIgnoreCase));
    }
}
