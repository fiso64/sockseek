using Sockseek.Core.Jobs;
using Sockseek.Core.Settings;

namespace Tests.Core;

[TestClass]
public class BandcampExtractorTests
{
    private const string AlbumPage = """
        <div id="name-section">
          <h2 class="trackTitle">An &amp; Album</h2>
          <h3><span><a>Artist</a></span></h3>
        </div>
        <table id="track_table"><tr><td>First</td></tr><tr><td>Second</td></tr></table>
        """;

    [TestMethod]
    public async Task AlbumPage_ExtractsMetadataAndRequestedTrackCounts()
    {
        var job = Assert.IsInstanceOfType<AlbumJob>(await ExtractAsync(AlbumPage, "album/test", countTracks: true));

        Assert.AreEqual("An & Album", job.Query.Album);
        Assert.AreEqual("Artist", job.Query.Artist);
        Assert.AreEqual(2, job.ExtractorFolderCond?.MinTrackCount);
        Assert.AreEqual(2, job.ExtractorFolderCond?.MaxTrackCount);
    }

    [TestMethod]
    public async Task TrackPage_ExtractsSongAlbumAndArtist()
    {
        var job = Assert.IsInstanceOfType<SongJob>(await ExtractAsync("""
            <div id="name-section">
              <h2 class="trackTitle">A Song</h2>
              <h3 class="albumTitle"><span><a>An Album</a></span><span><a>Artist</a></span></h3>
            </div>
            """, "track/test"));

        Assert.AreEqual("A Song", job.Query.Title);
        Assert.AreEqual("An Album", job.Query.Album);
        Assert.AreEqual("Artist", job.Query.Artist);
    }

    [TestMethod]
    public async Task WishlistPage_LimitsSingleTracksToOneTrack()
    {
        var list = Assert.IsInstanceOfType<JobList>(await ExtractAsync("""
            <ol>
              <li class="collection-item-container" data-itemtype="track">
                <div class="collection-item-title">A Single</div><div class="collection-item-artist">by Artist</div>
              </li>
              <li class="collection-item-container" data-itemtype="album">
                <div class="collection-item-title">An Album</div><div class="collection-item-artist">by Artist</div>
              </li>
            </ol>
            """, "wishlist", countTracks: true));

        var releases = list.Jobs.Cast<AlbumJob>().ToList();
        CollectionAssert.AreEqual(new[] { "A Single", "An Album" }, releases.Select(release => release.Query.Album).ToArray());
        Assert.AreEqual(1, releases[0].ExtractorFolderCond?.MinTrackCount);
        Assert.AreEqual(1, releases[0].ExtractorFolderCond?.MaxTrackCount);
        Assert.IsNull(releases[1].ExtractorFolderCond?.MaxTrackCount);
    }

    [TestMethod]
    [DataRow("<html></html>", "item details")]
    [DataRow("<div id='name-section'><h3><span><a>Artist</a></span></h3></div>", "title")]
    [DataRow("<div id='name-section'><h2 class='trackTitle'>Album</h2></div>", "artist")]
    public async Task IncompletePage_ReportsMissingMetadata(string html, string field)
    {
        var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => ExtractAsync(html, "album/test"));

        StringAssert.Contains(error.Message, "Bandcamp");
        StringAssert.Contains(error.Message, field);
    }

    [TestMethod]
    public async Task AlbumPage_RequestedCountsWithoutTracks_ReportsMissingTrackList()
    {
        var html = AlbumPage[..AlbumPage.IndexOf("<table", StringComparison.Ordinal)];
        var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => ExtractAsync(html, "album/test", countTracks: true));

        StringAssert.Contains(error.Message, "track list");
    }

    private static async Task<Sockseek.Core.Jobs.Job> ExtractAsync(string html, string page, bool countTracks = false)
    {
        var path = Path.Combine(Path.GetTempPath(), "sockseek-bandcamp-" + Guid.NewGuid() + ".html");
        try
        {
            await File.WriteAllTextAsync(path, html);
            var extractor = new BandcampExtractor(new BandcampSettings { HtmlFromFile = path });
            return await extractor.ExtractAsync("https://artist.bandcamp.com/" + page,
                new ExtractionSettings { SetAlbumMinTrackCount = countTracks, SetAlbumMaxTrackCount = countTracks });
        }
        finally
        {
            File.Delete(path);
        }
    }
}
