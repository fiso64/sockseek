using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Sockseek.Server.SearchCompletions;

namespace Sockseek.Server.Tests;

[TestClass]
public sealed class SearchCompletionServiceTests
{
    private const string Cover = "05a186e0a859a36f9cd51cdae2158fe1";

    [TestMethod]
    public async Task SuggestsDistinctReleasesWithDaemonCoversAndCachesThem()
    {
        var handler = new StubHandler(_ => Json($$$"""
            {"data":[
              {"title":"OK Computer","artist":{"name":"Radiohead"},"md5_image":"{{{Cover}}}","nb_tracks":12},
              {"title":"OK Computer","artist":{"name":"Radiohead"},"md5_image":"{{{Cover}}}"},
              {"title":"Unsafe","artist":{"name":"Peer"},"md5_image":"../../etc"},
              {"title":"","artist":{"name":"Nobody"}}
            ],"next":"https://api.deezer.com/search/album?index=16"}
            """));
        using var service = new SearchCompletionService(NullLogger<SearchCompletionService>.Instance, handler);

        var page = await service.CompleteAsync(tracks: false, " ok comp ", 0, CancellationToken.None);
        await service.CompleteAsync(tracks: false, "OK COMP", 0, CancellationToken.None);
        var found = page.Items;
        Assert.AreEqual(16, page.NextOffset);

        Assert.AreEqual(2, found.Count);
        Assert.AreEqual($"/api/search-completions/covers/{Cover}", found[0].CoverUrl);
        Assert.IsNull(found[1].CoverUrl);
        Assert.AreEqual(12, found[0].TrackCount);
        Assert.IsNull(found[0].LengthSeconds);
        Assert.AreEqual(1, handler.Requests.Count, "A repeated query is answered from the cache.");
        StringAssert.Contains(handler.Requests[0].ToString(), "search/album");
        Assert.IsNull(await service.GetCoverAsync("../not-a-cover", CancellationToken.None));
    }

    [TestMethod]
    public async Task DeezerErrorsAndShortQueriesYieldNoSuggestions()
    {
        var handler = new StubHandler(_ => Json("""{"error":{"type":"Exception","message":"Quota limit exceeded","code":4}}"""));
        using var service = new SearchCompletionService(NullLogger<SearchCompletionService>.Instance, handler);

        Assert.AreEqual(0, (await service.CompleteAsync(tracks: true, "a", 0, CancellationToken.None)).Items.Count);
        Assert.AreEqual(0, handler.Requests.Count);
        Assert.AreEqual(0, (await service.CompleteAsync(tracks: true, "paranoid", 0, CancellationToken.None)).Items.Count);
        // A failure is not cached: the next keystroke may succeed.
        await service.CompleteAsync(tracks: true, "paranoid", 0, CancellationToken.None);
        Assert.AreEqual(2, handler.Requests.Count);
    }

    private static HttpResponseMessage Json(string body)
        => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class StubHandler(Func<Uri, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!);
            return Task.FromResult(respond(request.RequestUri!));
        }
    }
}
