using System.Collections.Concurrent;
using System.Net;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Sockseek.Api;
using Sockseek.Core.Settings;
using Sockseek.Server.Lidarr;
using Sockseek.Server.Persistence;
using Sockseek.Server.Wishlists;

namespace Sockseek.Server.Tests;

[TestClass]
public sealed class LidarrTests
{
    [TestMethod]
    public Task AnAlbumIsOfferedDownloadedAndRemoved_AndARefusedImportIsMatched()
        => RunAsync(async (lidarr, directory) =>
        {
            await using var server = await Server.StartAsync(directory, lidarr);
            Assert.AreEqual("caps", (await server.NewznabAsync("t=caps")).Name.LocalName);
            Assert.HasCount(1, Titles(await server.NewznabAsync("t=music")), "Lidarr refuses an indexer whose feed is empty.");
            // The key counts in the address for Lidarr's calls alone.
            Assert.AreEqual(HttpStatusCode.Unauthorized, await server.AnonymousAsync("/api/lidarr/api?t=caps"));
            Assert.AreEqual(HttpStatusCode.Unauthorized, await server.AnonymousAsync("/api/lidarr/api?t=caps&apikey=wrong"));
            Assert.AreEqual(HttpStatusCode.Unauthorized, await server.AnonymousAsync($"/api/jobs?apikey={server.Key}"));

            // Lidarr leaves out accents and a leading "The". Neither a folder with a track missing
            // nor one with a track of another format is offered.
            var found = await server.NewznabAsync("t=music&artist=Artist&album=Found%20Album");
            CollectionAssert.AreEqual(new[] { "The Ártist - Found Album (2001) [FLAC]" }, Titles(found), found.ToString());
            Assert.IsEmpty(Titles(await server.NewznabAsync("t=music&artist=Artist&album=Incomplete%20Album")));

            // A search for the whole artist offers what Lidarr wants of it. The same offer keeps its date,
            // by which Lidarr knows one that failed.
            lidarr.Wanted = true;
            var answer = await server.NewznabAsync("t=music&artist=Artist");
            Assert.AreEqual("rss", answer.Name.LocalName, answer.ToString());
            Assert.IsEmpty(Titles(answer));
            var pushed = await lidarr.PushedAsync();
            Assert.AreEqual("The Ártist - Found Album (2001) [FLAC]", (string)pushed["title"]!);
            Assert.AreEqual(DateTimeOffset.Parse((string)found.Descendants("pubDate").Single()!, System.Globalization.CultureInfo.InvariantCulture),
                (DateTimeOffset)pushed["publishDate"]!);
            lidarr.Wanted = false;

            Assert.AreEqual(HttpStatusCode.Unauthorized, await server.AnonymousAsync("/api/lidarr/nzb/x"));
            string id = await server.GrabAsync((string)found.Descendants("enclosure").Single().Attribute("url")!);
            var slot = await server.FinishedAsync(id);
            Assert.AreEqual("Completed", (string)slot["status"]!, (string)slot["fail_message"]!);
            string folder = (string)slot["storage"]!;
            string downloads = (string)(await server.SabnzbdAsync("mode=get_config"))["config"]!["misc"]!["complete_dir"]!;
            Assert.AreEqual(Path.Combine(directory, "output"), downloads);
            Assert.AreEqual(downloads, Path.GetDirectoryName(folder));
            Assert.HasCount(2, Directory.GetFiles(folder, "*.flac", SearchOption.AllDirectories));

            // A rule of Lidarr's own stands; when it only cannot tell the tracks, it is told.
            lidarr.Refuse(id, folder, "Not enough free space");
            await server.PollUntilAsync(lidarr.ExaminedAsync());
            Assert.IsEmpty(lidarr.Imports);
            string second = await server.GrabAsync((string)found.Descendants("enclosure").Single().Attribute("url")!);
            lidarr.Refuse(second, (string)(await server.FinishedAsync(second))["storage"]!, "Couldn't find similar album for [x]");
            await server.PollUntilAsync(lidarr.ExaminedAsync());
            var files = (await lidarr.ImportedAsync())["files"]!.AsArray();
            CollectionAssert.AreEquivalent(new[] { "01 One.flac:11", "02 Two.flac:12" },
                files.Select(file => $"{Path.GetFileName((string)file!["path"]!)}:{(int)file["trackIds"]![0]!}").ToArray());

            foreach (string download in new[] { id, second })
                await server.SabnzbdAsync($"mode=history&name=delete&value={download}&del_files=1");
            Assert.IsEmpty((await server.SabnzbdAsync("mode=history"))["history"]!["slots"]!.AsArray());
            Assert.IsFalse(Directory.Exists(folder));
        });

    [TestMethod]
    public Task WantedAlbumsAreSearchedForAndPushed_AndAnInterruptedDownloadStartsAgain()
        => RunAsync(async (lidarr, directory) =>
        {
            string id;
            lidarr.Wanted = true;
            await using (var server = await Server.StartAsync(directory, lidarr, slow: true, checkInterval: TimeSpan.FromMilliseconds(200)))
            {
                // Found with nobody searching for it, once Lidarr has called with the key its addresses need.
                // Until then no album loses its place in the queue to a search whose finds could not be pushed.
                for (int turn = 0; turn < 2; turn++) await lidarr.WantedReadAsync();
                Assert.IsEmpty(await server.CheckedAlbumsAsync());
                await server.SabnzbdAsync("mode=queue");
                var pushed = await lidarr.PushedAsync();
                Assert.AreEqual("Sockseek", (string)pushed["indexer"]!);
                id = await server.GrabAsync((string)pushed["downloadUrl"]!);
                lidarr.Wanted = false;
                // Stopped in the middle of a file.
                await server.TransferringAsync(id);
            }
            await using (var server = await Server.StartAsync(directory, lidarr))
            {
                var slot = await server.FinishedAsync(id);
                Assert.AreEqual("Completed", (string)slot["status"]!, (string)slot["fail_message"]!);
            }
        });

    [TestMethod]
    public Task AFailedDownloadSaysWhy()
        => RunAsync(async (lidarr, directory) =>
        {
            await using var server = await Server.StartAsync(directory, lidarr, failDownloads: 100);
            Assert.IsTrue(Directory.Exists((string)(await server.SabnzbdAsync("mode=get_config"))["config"]!["misc"]!["complete_dir"]!),
                "Lidarr checks the directory before anything is downloaded.");
            server.Options.Lidarr = server.Options.Lidarr with { OutputDir = Path.Combine(directory, "for lidarr") };
            Assert.AreEqual(Path.Combine(directory, "for lidarr"), (string)(await server.SabnzbdAsync("mode=get_config"))["config"]!["misc"]!["complete_dir"]!);
            var found = await server.NewznabAsync("t=music&artist=Artist&album=Found%20Album");
            var slot = await server.FinishedAsync(await server.GrabAsync((string)found.Descendants("enclosure").Single().Attribute("url")!));
            Assert.AreEqual("Failed", (string)slot["status"]!);
            Assert.AreNotEqual("", (string)slot["fail_message"]!);
        });

    [TestMethod]
    [DataRow("F♯ A", "F♯ A♯ ∞", false)]
    [DataRow("Sound and the Fury", "Sound & Fury", true)]
    [DataRow("Ágætis byrjun", "Agaetis Byrjun", false)]
    [DataRow("Beyonce", "Beyoncé", true)]
    public void ATitleAnswersASearchWhenLidarrThinksSo(string read, string title, bool answers)
        => Assert.AreEqual(answers, LidarrMatching.IsAnswer(read, title));

    private static string[] Titles(XElement rss) => [.. rss.Descendants("item").Select(item => (string)item.Element("title")!)];

    private static async Task RunAsync(Func<FakeLidarr, string, Task> test)
    {
        string directory = Path.Combine(Path.GetTempPath(), "sockseek-lidarr", Guid.NewGuid().ToString("N"));
        foreach (string file in new[] { "Found Album/00 Cover.jpg", "Found Album/01 One.flac", "Found Album/02 Two.flac", "Incomplete Album/01 One.flac",
            "Incomplete Album (Mixed)/01 One.flac", "Incomplete Album (Mixed)/02 Two.ogg" })
        {
            string path = Path.Combine(directory, "mock-files", "The Ártist", file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, "audio");
        }
        try
        {
            await using var lidarr = await FakeLidarr.StartAsync();
            await test(lidarr, directory);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    /// <summary>Sockseek, called as Lidarr calls it.</summary>
    private sealed class Server(WebApplication app, HttpClient http, SemaphoreSlim changed, string key, FakeLidarr lidarr) : IAsyncDisposable
    {
        public string Key => key;
        public ServerOptions Options => app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<ServerOptions>>().Value;

        public static async Task<Server> StartAsync(string directory, FakeLidarr lidarr, bool slow = false, int failDownloads = 0, TimeSpan? checkInterval = null)
        {
            var app = global::Tests.TestServerHost.Build([], new ServerOptions
            {
                ConfigDir = directory,
                Engine = new EngineSettings { MockFilesDir = Path.Combine(directory, "mock-files"), MockFilesReadTags = false, MockFilesSlow = slow,
                    MockFilesFailDownloads = failDownloads, SearchesPerTime = 10_000, LogLevel = LogLevel.None },
                // Lidarr decides about quality, whatever other downloads must have.
                DefaultDownload = new DownloadSettings { Search = { NecessaryCond = { Formats = ["mp3"] } } },
                // As the configuration file sets it.
                Profiles = new ProfileCatalog { AutoProfiles = [new SettingsProfile { Name = "for-lidarr", Condition = "input-type == \"lidarr\"",
                    Download = new SettingsPatch([new("Output.ParentDir", Path.Combine(directory, "output"))]) }] },
                Persistence = new ServerPersistenceOptions { Enabled = true, DataDirectory = Path.Combine(directory, "data") },
                Lidarr = new(lidarr.Url, "lidarr-key"),
            }, "http://127.0.0.1:0");
            var changed = new SemaphoreSlim(0);
            app.Services.GetRequiredService<EngineStateStore>().StateBatchPublished += _ => changed.Release();
            app.Services.GetRequiredService<WishlistService>().CheckInterval = checkInterval ?? TimeSpan.FromHours(1);
            await app.StartAsync();
            lidarr.IndexerUrl = app.Urls.Single() + "/api/lidarr";
            var server = new Server(app, new HttpClient { BaseAddress = new(app.Urls.Single()) }, changed,
                await global::Tests.TestServerHost.GetApiKeyAsync(app), lidarr);
            await server.UntilAsync(() => Task.FromResult(app.Services.GetRequiredService<DaemonRuntime>().SoulseekSession?.IsConnectedAndLoggedIn == true));
            return server;
        }

        public async Task<XElement> NewznabAsync(string query) => XElement.Parse(await http.GetStringAsync($"/api/lidarr/api?{query}&apikey={key}"));
        public async Task<JsonNode> SabnzbdAsync(string query) => JsonNode.Parse(await http.GetStringAsync($"/api/lidarr/api?{query}&apikey={key}&output=json"))!;
        public async Task<HttpStatusCode> AnonymousAsync(string path)
        {
            using var response = await http.GetAsync(path);
            return response.StatusCode;
        }

        public async Task<string> GrabAsync(string url)
        {
            using var form = new MultipartFormDataContent { { new ByteArrayContent(await http.GetByteArrayAsync(url)), "name", "album.nzb" } };
            using var response = await http.PostAsync($"/api/lidarr/api?mode=addfile&cat=music&apikey={key}", form);
            return (string)JsonNode.Parse(await response.Content.ReadAsStringAsync())!["nzo_ids"]![0]!;
        }

        public async Task<JsonNode> FinishedAsync(string id)
        {
            JsonNode? slot = null;
            await UntilAsync(async () => (slot = (await SabnzbdAsync("mode=history"))["history"]!["slots"]!.AsArray()
                .FirstOrDefault(slot => (string)slot!["nzo_id"]! == id)) != null);
            return slot!;
        }

        public Task TransferringAsync(string id) => UntilAsync(async () =>
            (await SabnzbdAsync("mode=queue"))["queue"]!["slots"]!.AsArray().Any(slot => (string)slot!["nzo_id"]! == id && (string)slot["percentage"]! != "0"));

        public async Task<IEnumerable<int>> CheckedAlbumsAsync()
            => (await app.Services.GetRequiredService<PersistenceCoordinator>().Lidarr!.ReadChecksAsync(CancellationToken.None)).Keys;

        /// <summary>Asks for the downloads again and again, as Lidarr does: one answer may come too early to act on.</summary>
        public async Task PollUntilAsync(Task reached)
        {
            do await SabnzbdAsync("mode=history");
            while (await Task.WhenAny(reached, Task.Delay(50)) != reached);
            await reached;
        }

        private async Task UntilAsync(Func<Task<bool>> reached)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            while (!await reached()) await changed.WaitAsync(deadline.Token);
        }

        public async ValueTask DisposeAsync()
        {
            lidarr.IndexerUrl = null;
            http.Dispose();
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    /// <summary>The part of Lidarr's API that is used, about one artist.</summary>
    private sealed class FakeLidarr(WebApplication app) : IAsyncDisposable
    {
        private readonly BlockingQueue pushes = new(), imports = new(), examined = new(), wantedReads = new();
        private JsonObject? refused;
        private string refusal = "";

        public string Url => app.Urls.Single();
        public string? IndexerUrl { get; set; }
        public bool Wanted { get; set; }
        public ConcurrentQueue<JsonNode> Imports => imports.Seen;

        public Task<JsonNode> PushedAsync() => pushes.TakeAsync();
        public Task<JsonNode> ImportedAsync() => imports.TakeAsync();
        public Task WantedReadAsync() => wantedReads.TakeAsync();
        public Task ExaminedAsync() => examined.TakeAsync();
        public void Refuse(string downloadId, string folder, string reason)
        {
            refusal = reason;
            refused = new() { ["downloadId"] = downloadId, ["albumId"] = 1, ["outputPath"] = folder, ["trackedDownloadState"] = "importFailed" };
        }

        public static async Task<FakeLidarr> StartAsync()
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            var app = builder.Build();
            var fake = new FakeLidarr(app);
            fake.Map();
            await app.StartAsync();
            return fake;
        }

        private static JsonObject Album(int id, string title) => new()
        {
            ["id"] = id, ["artistId"] = 1, ["title"] = title, ["releaseDate"] = "2001-02-03T00:00:00Z", ["monitored"] = true, ["anyReleaseOk"] = true,
            ["releases"] = new JsonArray(new JsonObject { ["id"] = 5, ["trackCount"] = 9, ["monitored"] = true },
                new JsonObject { ["id"] = 6, ["trackCount"] = 2, ["monitored"] = false }),
            ["artist"] = Artist(),
        };

        private static JsonObject Artist() => new() { ["id"] = 1, ["artistName"] = "The Ártist" };

        private void Map()
        {
            var api = app.MapGroup("/api/v1");
            api.AddEndpointFilter(async (context, next) => context.HttpContext.Request.Headers["X-Api-Key"] == "lidarr-key"
                ? await next(context) : Results.Unauthorized());
            static IResult Json(JsonNode node) => Results.Text(node.ToJsonString(), "application/json");
            static JsonObject Page(params JsonNode[] records) => new() { ["records"] = new JsonArray(records) };
            api.MapGet("artist", () => Json(new JsonArray(Artist())));
            api.MapGet("album", () => Json(new JsonArray(Album(1, "Found Album"), Album(2, "Incomplete Album"))));
            api.MapGet("album/1", () => Json(Album(1, "Found Album")));
            api.MapGet("indexer", () => Json(IndexerUrl == null ? new JsonArray() : new JsonArray(new JsonObject
            {
                ["id"] = 1, ["name"] = "Sockseek", ["fields"] = new JsonArray(new JsonObject { ["name"] = "baseUrl", ["value"] = IndexerUrl }),
            })));
            api.MapGet("downloadclient", () => Json(new JsonArray()));
            api.MapGet("parse", (string title) => Json(new JsonObject
            {
                ["parsedAlbumInfo"] = new JsonObject
                {
                    ["albumTitle"] = title.Contains("Found") ? "Found Album" : "Incomplete Album",
                    ["quality"] = new JsonObject { ["quality"] = new JsonObject { ["name"] = "FLAC" } },
                },
                ["albums"] = new JsonArray(Album(title.Contains("Found") ? 1 : 2, "")),
            }));
            api.MapGet("wanted/missing", () =>
            {
                wantedReads.Add(new JsonObject());
                return Json(Wanted ? Page(Album(1, "Found Album")) : Page());
            });
            api.MapGet("wanted/cutoff", () => Json(Page()));
            api.MapGet("queue", () => Json(refused == null ? Page() : Page(refused.DeepClone())));
            api.MapGet("manualimport", (string folder) =>
            {
                examined.Add(new JsonObject());
                return Json(new JsonArray([.. Directory.GetFiles(folder, "*.flac", SearchOption.AllDirectories).Select(path => new JsonObject
                {
                    ["path"] = path, ["quality"] = new JsonObject(),
                    ["audioTags"] = new JsonObject { ["title"] = "", ["trackNumbers"] = new JsonArray(0), ["duration"] = "00:03:00.5" },
                    ["rejections"] = new JsonArray(new JsonObject { ["reason"] = refusal }),
                })]));
            });
            api.MapGet("track", () => Json(new JsonArray([.. new[] { (11, "One"), (12, "Two") }.Select((track, index) => new JsonObject
            {
                ["id"] = track.Item1, ["title"] = track.Item2, ["absoluteTrackNumber"] = index + 1, ["trackNumber"] = $"A{index + 1}",
                ["mediumNumber"] = 1, ["duration"] = 180_000,
            })])));
            api.MapPost("release/push", async (HttpRequest request) =>
            {
                pushes.Add((await JsonNode.ParseAsync(request.Body))!);
                return Json(new JsonObject { ["approved"] = true, ["rejections"] = new JsonArray() });
            });
            api.MapPost("command", async (HttpRequest request) =>
            {
                imports.Add((await JsonNode.ParseAsync(request.Body))!);
                return Json(new JsonObject { ["id"] = 1 });
            });
        }

        public ValueTask DisposeAsync() => app.DisposeAsync();

        private sealed class BlockingQueue
        {
            private readonly System.Threading.Channels.Channel<JsonNode> items = System.Threading.Channels.Channel.CreateUnbounded<JsonNode>();
            public ConcurrentQueue<JsonNode> Seen { get; } = new();
            public void Add(JsonNode item) { Seen.Enqueue(item); items.Writer.TryWrite(item); }
            public Task<JsonNode> TakeAsync() => items.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(20));
        }
    }
}
