using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;

namespace Sockseek.Server.Lidarr;

/// <summary>
/// The two protocols Lidarr speaks with this server: a Newznab indexer, which it searches, and a SABnzbd
/// download client. Both have their calls at api below the address they are set up with, and tell them
/// apart by parameter: t is a Newznab call and mode a SABnzbd one. An offer travels between the two as a
/// file that looks like an NZB.
/// </summary>
internal static class LidarrEndpoints
{
    public const string ProtocolPath = "/api/lidarr";
    private static readonly XNamespace Newznab = "http://www.newznab.com/DTD/2010/feeds/attributes/";
    private static readonly XNamespace Nzb = "http://www.newzbin.com/DTD/2003/nzb";
    // Names as SABnzbd spells them.
    private static readonly JsonSerializerOptions SabnzbdJson = new();

    public static string DownloadUrl(string baseUrl, LidarrOffer offer, string? apiKey)
        => $"{baseUrl.TrimEnd('/')}/nzb/{offer.Encode()}{(string.IsNullOrEmpty(apiKey) ? "" : $"?apikey={Uri.EscapeDataString(apiKey)}")}";

    public static void Map(IEndpointRouteBuilder app)
    {
        var routes = app.MapGroup(ProtocolPath).ExcludeFromDescription()
            // Both protocols put the key there.
            .WithMetadata(new Authentication.ApiKeyInQuery("apikey"));
        routes.MapMethods("api", ["GET", "POST"], async (HttpContext context, LidarrConnection connection,
            LidarrSearches searches, LidarrDownloads downloads, LidarrImports imports, ILogger<LidarrConnection> logger, CancellationToken ct) =>
        {
            if (context.Request.Query["apikey"].FirstOrDefault() is { Length: > 0 } key) connection.ApiKey = key;
            bool indexer = context.Request.Query.ContainsKey("t");
            try { return indexer ? await NewznabAsync(context.Request, searches, connection.ApiKey, ct) : await SabnzbdAsync(context.Request, downloads, imports, ct); }
            // Lidarr shows its user what either protocol gives as the reason.
            catch (Exception exception) when (!ct.IsCancellationRequested)
            {
                if (exception is not (LidarrException or ArgumentException)) logger.LogError(exception, "A request from Lidarr failed");
                return indexer ? Xml(new XElement("error", new XAttribute("code", 900), new XAttribute("description", exception.Message)))
                    : Results.Json(new { status = false, error = exception.Message }, SabnzbdJson);
            }
        });
        routes.MapGet("nzb/{offer}", (string offer) => Xml(new XElement(Nzb + "nzb",
                new XElement(Nzb + "head", new XElement(Nzb + "meta", new XAttribute("type", "sockseek"), LidarrOffer.Decode(offer).Encode())),
                new XElement(Nzb + "file", new XAttribute("subject", "sockseek"), new XElement(Nzb + "groups"), new XElement(Nzb + "segments"))),
            "application/x-nzb"));
    }

    private static IResult Xml(XElement root, string type = "application/xml")
        => Results.Text($"<?xml version=\"1.0\" encoding=\"UTF-8\"?>{root.ToString(SaveOptions.DisableFormatting)}", type, System.Text.Encoding.UTF8);

    // ── Indexer ───────────────────────────────────────────────────────────────

    private static async Task<IResult> NewznabAsync(HttpRequest request, LidarrSearches searches, string? apiKey, CancellationToken ct)
    {
        string? Value(string name) => request.Query[name].FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
        if (Value("t") == "caps")
            return Xml(new XElement("caps",
                new XElement("limits", new XAttribute("max", 100), new XAttribute("default", 100)),
                new XElement("searching",
                    new XElement("search", new XAttribute("available", "yes"), new XAttribute("supportedParams", "q")),
                    new XElement("audio-search", new XAttribute("available", "yes"), new XAttribute("supportedParams", "q,artist,album,year"),
                        new XAttribute("searchEngine", "raw"))),
                new XElement("categories", new XElement("category", new XAttribute("id", 3000), new XAttribute("name", "Audio"),
                    new XElement("subcat", new XAttribute("id", 3010), new XAttribute("name", "MP3")),
                    new XElement("subcat", new XAttribute("id", 3040), new XAttribute("name", "Lossless"))))));

        IReadOnlyList<LidarrOffer> offers;
        if (Value("artist") is { } artist && Value("album") is { } album)
            // The same album is always found at once: there is no second page.
            offers = Value("offset") is null or "0"
                ? await searches.FindAsync(artist, album, int.TryParse(Value("year"), out int year) ? year : null, ct) : [];
        else if (Value("artist") is { } wholeArtist)
        {
            if (Value("offset") is null or "0") await searches.FindWantedAsync(wholeArtist, ct);
            offers = [];
        }
        // What was not found by artist and album is not found by those words either.
        else if (Value("q") != null) offers = [];
        // The feed of new releases. Finds are pushed to Lidarr instead, but it refuses an indexer whose feed is empty.
        else offers = [new(0, "Sockseek - Connected (2000) [FLAC]", "", "", "", 0, 1)];

        string baseUrl = $"{request.Scheme}://{request.Host}{request.PathBase}{ProtocolPath}";
        return Xml(new XElement("rss", new XAttribute("version", "2.0"), new XAttribute(XNamespace.Xmlns + "newznab", Newznab),
            new XElement("channel", new XElement("title", "Sockseek"), offers.Select(offer =>
            {
                string url = DownloadUrl(baseUrl, offer, apiKey);
                return new XElement("item",
                    new XElement("title", offer.Title), new XElement("guid", url), new XElement("link", url),
                    new XElement("pubDate", LidarrSearches.PublishedAt.ToString("r", CultureInfo.InvariantCulture)),
                    new XElement("enclosure", new XAttribute("url", url), new XAttribute("length", offer.Size), new XAttribute("type", "application/x-nzb")),
                    new XElement(Newznab + "attr", new XAttribute("name", "category"), new XAttribute("value", 3000)),
                    new XElement(Newznab + "attr", new XAttribute("name", "size"), new XAttribute("value", offer.Size)));
            }))), "application/rss+xml");
    }

    // ── Download client ───────────────────────────────────────────────────────

    private static async Task<IResult> SabnzbdAsync(HttpRequest request, LidarrDownloads downloads, LidarrImports imports, CancellationToken ct)
    {
        string? Value(string name) => request.Query[name].FirstOrDefault();
        string mode = Value("mode") ?? "", category = Value("category") is { Length: > 0 } asked ? asked : "music";
        if (mode is "queue" or "history" && Value("name") == "delete")
        {
            foreach (string id in (Value("value") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries))
                if (Guid.TryParse(id, out var download)) await downloads.RemoveAsync(download, deleteFiles: Value("del_files") == "1", ct);
            return Json(new { status = true });
        }
        switch (mode)
        {
            case "version": return Json(new { version = "4.3.3" });
            case "get_config":
                string[] none = [];
                return Json(new
                {
                    config = new
                    {
                        misc = new
                        {
                            complete_dir = downloads.DownloadDirectory, tv_categories = none, movie_categories = none, date_categories = none,
                            enable_tv_sorting = false, enable_movie_sorting = false, enable_date_sorting = false, pre_check = false,
                            history_retention = "0",
                        },
                        // Any category will do: "*" is SABnzbd's for everything without one.
                        categories = new[] { "*", "music" }.Select(name => new { name, dir = "", pp = "", script = "", priority = 0 }),
                        servers = none,
                    },
                });
            case "fullstatus": return Json(new { status = new { completedir = downloads.DownloadDirectory } });
            case "addfile":
                var file = (await request.ReadFormAsync(ct)).Files.FirstOrDefault() ?? throw new ArgumentException("The request has no file.");
                await using (var content = file.OpenReadStream())
                {
                    XDocument nzb;
                    try { nzb = await XDocument.LoadAsync(content, LoadOptions.None, ct); }
                    catch (System.Xml.XmlException exception) { throw new ArgumentException("The file is not an NZB.", exception); }
                    string offer = nzb.Descendants(Nzb + "meta").FirstOrDefault(meta => (string?)meta.Attribute("type") == "sockseek")?.Value
                        ?? throw new ArgumentException("Sockseek downloads only what its own indexer found. Assign this download client to that indexer.");
                    return Json(new { status = true, nzo_ids = new[] { await downloads.DownloadAsync(LidarrOffer.Decode(offer), ct) } });
                }
            case "queue":
                return Json(new
                {
                    queue = new
                    {
                        paused = false,
                        slots = (await downloads.GetDownloadsAsync(ct)).Where(download => download.State is LidarrDownloadState.Queued or LidarrDownloadState.Downloading)
                            .Select((download, index) => new
                            {
                                status = download.State.ToString(), index, timeleft = "0:00:00", mb = Megabytes(download.Offer.Size),
                                mbleft = Megabytes(download.Offer.Size * (1 - download.Percent / 100)), filename = download.Offer.Title,
                                priority = "Normal", cat = category, percentage = ((int)download.Percent).ToString(CultureInfo.InvariantCulture),
                                nzo_id = download.Id,
                            }),
                    },
                });
            case "history":
                var known = await downloads.GetDownloadsAsync(ct);
                imports.Examine(known.Where(download => download.State == LidarrDownloadState.Completed));
                return Json(new
                {
                    history = new
                    {
                        slots = known.Where(download => download.State is LidarrDownloadState.Completed or LidarrDownloadState.Failed)
                            .Select(download => new
                            {
                                status = download.State.ToString(), fail_message = download.Failure ?? "", bytes = download.Offer.Size, category,
                                nzb_name = download.Offer.Title + ".nzb", name = download.Offer.Title, download_time = 1,
                                storage = download.Directory, nzo_id = download.Id,
                            }),
                    },
                });
            default: throw new ArgumentException($"Sockseek does not know the call '{mode}'.");
        }
    }

    private static IResult Json(object value) => Results.Json(value, SabnzbdJson);

    private static string Megabytes(double bytes) => (Math.Max(bytes, 0) / (1024 * 1024)).ToString("0.00", CultureInfo.InvariantCulture);
}
