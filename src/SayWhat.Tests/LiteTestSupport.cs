using System.Net;
using System.Text;
using SayWhat.Engines.Lite;

namespace SayWhat.Tests;

internal static class LiteTestSupport
{
    public static void Install(string root, string pair)
    {
        foreach (var file in LiteEngine.RequiredFiles)
        {
            var path = Path.Combine(root, "lite", pair, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "x");
        }
    }

    public static string ListingJson(long size) =>
        "{\"siblings\":[" + string.Join(",", LiteEngine.RequiredFiles.Select(f => $"{{\"rfilename\":\"{f}\",\"size\":{size}}}")) + "]}";

    public sealed class RoutingHandler(Func<string, (HttpStatusCode Status, string Body)> route) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var (status, body) = route(request.RequestUri!.AbsoluteUri);
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }
}
