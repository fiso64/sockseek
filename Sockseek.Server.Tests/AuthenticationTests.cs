using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Sockseek.Api;
using Sockseek.Core.Chat;
using Sockseek.Core.Settings;
using Sockseek.Server.Authentication;
using Sockseek.Server.Persistence;
using Sockseek.Persistence.Authentication;
using Tests;
using Tests.Server;
using AuthenticationOptions = Sockseek.Server.Authentication.AuthenticationOptions;

namespace Sockseek.Server.Tests;

[TestClass]
public sealed class AuthenticationTests
{
    private const string Password = "test-only-password";
    private static readonly string PasswordHash = AuthenticationOptions.HashPassword(Password);

    [TestMethod]
    [DataRow(true, false)]
    [DataRow(false, false)]
    [DataRow(true, true)]
    public async Task BundledManual_IsAnonymousWhenEnabledAndNeverFallsBackToWebUi(bool enabled, bool customUi)
    {
        string root = Directory.CreateTempSubdirectory("sockseek-manual-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "manual"));
            string stock = Directory.CreateDirectory(Path.Combine(root, "wwwroot")).FullName;
            string ui = customUi ? Directory.CreateDirectory(Path.Combine(root, "custom")).FullName : stock;
            await File.WriteAllTextAsync(Path.Combine(stock, "stock.js"), "stock");
            await File.WriteAllTextAsync(Path.Combine(root, "manual", "index.html"), "manual");
            await File.WriteAllTextAsync(Path.Combine(ui, "index.html"), """<html ><head><base href="/"></head></html>""");
            Directory.CreateDirectory(Path.Combine(ui, "api"));
            await File.WriteAllTextAsync(Path.Combine(ui, "api", "route.json"), "asset");
            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = root });
            builder.Logging.ClearProviders();
            var options = new ServerOptions { ServeDocumentation = enabled, WebUiDirectory = customUi ? ui : null };
            builder.Services.AddSingleton<IOptions<ServerOptions>>(Options.Create(options));
            await using var app = builder.Build();
            app.Urls.Add("http://127.0.0.1:0");
            var showShell = WebUiHosting.Map(app);
            app.UseRouting();
            app.UseShellFallback(showShell!);
            app.MapGet("/api/route.json", () => "api");
            await app.StartAsync();
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            using var page = await client.GetAsync("/docs/");
            Assert.AreEqual(enabled ? HttpStatusCode.OK : HttpStatusCode.NotFound, page.StatusCode);
            Assert.AreEqual("noindex", page.Headers.GetValues("X-Robots-Tag").Single());
            if (enabled) Assert.AreEqual("manual", await page.Content.ReadAsStringAsync());
            Assert.AreEqual(HttpStatusCode.NotFound, (await client.GetAsync("/docs/missing")).StatusCode);
            string shell = await client.GetStringAsync("/");
            Assert.AreEqual(enabled, shell.Contains("data-docs"));
            StringAssert.Contains(shell, """<base href="./">""");
            StringAssert.Contains(await client.GetStringAsync("/jobs/selected"), """<base href="../">""");
            Assert.AreEqual("api", await client.GetStringAsync("/api/route.json"));
            Assert.AreEqual(customUi ? HttpStatusCode.NotFound : HttpStatusCode.OK, (await client.GetAsync("/stock.js")).StatusCode);

            // A config reload changes the option on the running host.
            options.ServeDocumentation = !enabled;
            Assert.AreEqual(enabled ? HttpStatusCode.NotFound : HttpStatusCode.OK, (await client.GetAsync("/docs/")).StatusCode);
            Assert.AreEqual(!enabled, (await client.GetStringAsync("/")).Contains("data-docs"));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    public async Task BrowserAndApiKeys_ProtectHttpAndLiveConnections_AndRevokeActualCredentials()
    {
        string directory = Directory.CreateTempSubdirectory("sockseek-auth-").FullName;
        await using var app = CreateHost(directory);
        try
        {
            await app.StartAsync();
            string url = app.Services.GetRequiredService<IServer>().Features
                .Get<IServerAddressesFeature>()!.Addresses.Single();
            using var handler = new HttpClientHandler { AllowAutoRedirect = false };
            using var browser = new HttpClient(handler) { BaseAddress = new Uri(url) };
            foreach (string route in new[] { "/api/server/info", "/api/daemon/snapshot", "/api/chat", "/api/openapi.json" })
                Assert.AreEqual(HttpStatusCode.Unauthorized, (await browser.GetAsync(route)).StatusCode, route);
            Assert.AreEqual(HttpStatusCode.Unauthorized,
                (await browser.PostAsync("/api/persistence/checkpoint", null)).StatusCode);
            Assert.AreEqual(HttpStatusCode.Unauthorized,
                (await browser.PostAsync("/api/events/negotiate?negotiateVersion=1", null)).StatusCode);

            var authorization = app.Services.GetRequiredService<IOptions<AuthorizationOptions>>().Value;
            Assert.IsNotNull(authorization.FallbackPolicy);
            var anonymousRoutes = ((IEndpointRouteBuilder)app).DataSources.SelectMany(x => x.Endpoints)
                .OfType<RouteEndpoint>().Where(x => x.Metadata.GetMetadata<IAllowAnonymous>() is not null
                    && x.RoutePattern.RawText!.StartsWith("/api/"))
                .Select(x => x.RoutePattern.RawText).ToArray();
            CollectionAssert.AreEquivalent(new[] { "/api/auth/login", "/api/auth/session" }, anonymousRoutes);

            var session = await browser.GetFromJsonAsync<SessionDto>("/api/auth/session");
            Assert.IsFalse(session!.Authenticated);
            Assert.AreEqual(HttpStatusCode.BadRequest, (await browser.PostAsJsonAsync("/api/auth/login",
                new LoginRequestDto("admin", Password))).StatusCode, "Login requires antiforgery too.");
            browser.DefaultRequestHeaders.Add("X-CSRF-Token", session.AntiforgeryToken);
            Assert.AreEqual(HttpStatusCode.Unauthorized, (await browser.PostAsJsonAsync("/api/auth/login",
                new LoginRequestDto("admin", "wrong"))).StatusCode);
            Assert.AreEqual(HttpStatusCode.NoContent, (await browser.PostAsJsonAsync("/api/auth/login",
                new LoginRequestDto("admin", Password))).StatusCode);
            session = await browser.GetFromJsonAsync<SessionDto>("/api/auth/session");
            Assert.IsTrue(session!.Authenticated);
            Assert.IsNotNull(session.ExpiresAtUtc);
            browser.DefaultRequestHeaders.Remove("X-CSRF-Token");
            browser.DefaultRequestHeaders.Add("X-CSRF-Token", session.AntiforgeryToken);
            Assert.AreEqual(HttpStatusCode.OK, (await browser.GetAsync("/api/server/info")).StatusCode);
            var originalExpiry = session.ExpiresAtUtc;
            await browser.PostAsJsonAsync("/api/auth/login", new LoginRequestDto("admin", Password));
            Assert.AreEqual(originalExpiry, (await browser.GetFromJsonAsync<SessionDto>("/api/auth/session"))!.ExpiresAtUtc,
                "Logging in again must not extend an active fixed session.");

            browser.DefaultRequestHeaders.Add("Origin", "https://untrusted.example");
            Assert.AreEqual(HttpStatusCode.Forbidden, (await browser.GetAsync("/api/server/info")).StatusCode);
            browser.DefaultRequestHeaders.Remove("Origin");
            browser.DefaultRequestHeaders.Add("X-API-Key", "invalid");
            Assert.AreEqual(HttpStatusCode.Unauthorized, (await browser.GetAsync("/api/server/info")).StatusCode,
                "An explicit invalid key must not fall back to a valid cookie.");
            browser.DefaultRequestHeaders.Remove("X-API-Key");

            var response = await browser.PostAsJsonAsync("/api/auth/keys", new CreateApiKeyRequestDto("Laptop"));
            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
            Assert.IsTrue(response.Headers.CacheControl!.NoStore);
            var created = (await response.Content.ReadFromJsonAsync<CreatedApiKeyDto>())!;
            Assert.AreEqual(70, created.Secret.Length);
            using var remote = SockseekApiClient.CreateHttpClient(url, created.Secret);
            Assert.AreEqual(HttpStatusCode.OK, (await remote.GetAsync("/api/server/info")).StatusCode);
            foreach (string malformed in new[] { created.Secret[..^1], "ssk_!" + created.Secret[5..] })
            {
                remote.DefaultRequestHeaders.Remove("X-API-Key");
                remote.DefaultRequestHeaders.Add("X-API-Key", malformed);
                Assert.AreEqual(HttpStatusCode.Unauthorized, (await remote.GetAsync("/api/server/info")).StatusCode);
            }
            remote.DefaultRequestHeaders.Remove("X-API-Key");
            remote.DefaultRequestHeaders.Add("X-API-Key", created.Secret);
            string listing = await browser.GetStringAsync("/api/auth/keys");
            Assert.DoesNotContain(created.Secret, listing);
            await using var live = new SockseekLiveClient(remote);
            var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            live.ConnectionFailed += _ => disconnected.TrySetResult();
            await live.StartDaemonAsync();
            Assert.AreEqual(HttpStatusCode.NoContent,
                (await browser.DeleteAsync($"/api/auth/keys/{created.Key.Id}")).StatusCode);
            await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(HttpStatusCode.Unauthorized, (await remote.GetAsync("/api/server/info")).StatusCode);

            var retained = await new SockseekApiClient(browser).CreateApiKeyAsync("Restart survivor");
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => ApiKeyStore.OfflineAsync(
                SockseekDataPaths.ResolveDatabasePath(directory), (store, ct) => store.ReadAllAsync(ct)));
            await using var browserLive = new HubConnectionBuilder().WithUrl(url + $"/api/events?liveProtocol={LiveProtocol.Version}",
                o => o.Cookies = handler.CookieContainer).Build();
            var signedOut = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            browserLive.Closed += _ => { signedOut.TrySetResult(); return Task.CompletedTask; };
            await browserLive.StartAsync();
            string copiedCookie = handler.CookieContainer.GetCookieHeader(new Uri(url));
            Assert.AreEqual(HttpStatusCode.NoContent, (await browser.PostAsync("/api/auth/logout", null)).StatusCode);
            await signedOut.Task.WaitAsync(TimeSpan.FromSeconds(5));
            using var stolen = new HttpClient { BaseAddress = new Uri(url) };
            stolen.DefaultRequestHeaders.Add("Cookie", copiedCookie);
            Assert.AreEqual(HttpStatusCode.Unauthorized, (await stolen.GetAsync("/api/server/info")).StatusCode,
                "Logout invalidates copied session cookies server-side.");
            session = (await browser.GetFromJsonAsync<SessionDto>("/api/auth/session"))!;
            browser.DefaultRequestHeaders.Remove("X-CSRF-Token");
            browser.DefaultRequestHeaders.Add("X-CSRF-Token", session.AntiforgeryToken);
            (await browser.PostAsJsonAsync("/api/auth/login", new LoginRequestDto("admin", Password))).EnsureSuccessStatusCode();
            string activeBeforeRestart = handler.CookieContainer.GetCookieHeader(new Uri(url));
            await app.StopAsync();
            await using var restarted = CreateHost(directory);
            await restarted.StartAsync();
            try
            {
                using var survivingClient = SockseekApiClient.CreateHttpClient(restarted.Urls.Single(), retained.Secret);
                using var revokedClient = SockseekApiClient.CreateHttpClient(restarted.Urls.Single(), created.Secret);
                Assert.AreEqual(HttpStatusCode.OK, (await survivingClient.GetAsync("/api/server/info")).StatusCode);
                Assert.AreEqual(HttpStatusCode.Unauthorized, (await revokedClient.GetAsync("/api/server/info")).StatusCode);
                using var oldSession = new HttpClient { BaseAddress = new Uri(restarted.Urls.Single()) };
                oldSession.DefaultRequestHeaders.Add("Cookie", activeBeforeRestart);
                Assert.AreEqual(HttpStatusCode.Unauthorized, (await oldSession.GetAsync("/api/server/info")).StatusCode);
                var keys = await restarted.Services.GetRequiredService<PersistenceCoordinator>().ApiKeys!.ReadAllAsync();
                Assert.HasCount(1, keys);
                Assert.HasCount(32, keys[0].Hash);
                Assert.IsTrue(ApiKeyStore.Verify(retained.Secret, keys[0]));
            }
            finally { await restarted.StopAsync(); }
        }
        finally { await app.StopAsync(); Directory.Delete(directory, true); }
    }

    [TestMethod]
    public async Task ManualKey_SearchesAndDownloadsFromItsResults_AndLearnsNothingElse()
    {
        string directory = Directory.CreateTempSubdirectory("sockseek-manual-key-").FullName;
        await using var app = CreateLibraryHost(directory);
        try
        {
            await app.StartAsync();
            using var operatorHttp = await TestServerHost.CreateHttpClientAsync(app);
            var full = new SockseekApiClient(operatorHttp);
            var created = await full.CreateApiKeyAsync("Script", [ApiKeyScope.Manual]);
            using var http = SockseekApiClient.CreateHttpClient(app.Urls.Single(), created.Secret);
            var limited = new SockseekApiClient(http);

            foreach (string path in new[] { "/api/jobs", "/api/transfers", "/api/transfers?jobId=", "/api/server/status", "/api/settings", "/api/auth/keys", "/api/daemon/snapshot" })
                Assert.AreEqual(HttpStatusCode.Forbidden, (await http.GetAsync(path)).StatusCode, path);
            Assert.AreEqual(HttpStatusCode.Forbidden, (await http.PostAsync("/api/events/negotiate?negotiateVersion=1", null)).StatusCode);

            async Task Refused(Func<Task> request)
                => Assert.AreEqual(HttpStatusCode.Forbidden, (await Assert.ThrowsExactlyAsync<SockseekApiRequestException>(request)).StatusCode);
            var query = new AlbumQueryDto("Artist", "Album");
            var command = new DownloadSettingsPatchDto(Output: new(OnComplete: new(Append: ["true"])));
            var search = new AlbumSearchJobDraftDto(query);
            await Refused(() => limited.SubmitJobAsync(new AlbumJobDraftDto(query)));
            await Refused(() => limited.SubmitJobAsync(new ExtractJobDraftDto("/etc/passwd")));
            await Refused(() => limited.SubmitJobAsync(search with { DownloadSettings = command }));
            await Refused(() => limited.SubmitJobAsync(search, new(DownloadSettings: command)));
            await Refused(() => limited.SubmitJobAsync(search, new(OutputParentDir: directory)));
            await Refused(() => limited.SubmitJobAsync(search, new(ProfileNames: ["any"])));
            await Refused(() => limited.SubmitJobAsync(new JobListJobDraftDto(null, [search, new AlbumJobDraftDto(query)])));

            var searched = await limited.SubmitJobAsync(search, new(DownloadSettings: new(Search: new(NecessaryCond: new(Formats: new(Replace: ["mp3"]))))));
            await EndedAsync(http, searched.JobId);
            await Refused(() => limited.CreateSearchViewAsync(searched.JobId, new(ProfileNames: ["any"])));
            var view = await limited.CreateSearchViewAsync(searched.JobId, new(SearchViewProjectionKind.AlbumDirectories));
            while (!view.IsComplete)
                view = (await http.GetFromJsonAsync<SearchViewUpdateDto>(
                    $"/api/search-views/{view.ViewId}/updates?afterRevision={view.Revision}&waitForChange=true", SockseekApiJson.CreateSerializerOptions()))!.Summary;
            var folder = (await limited.GetSearchViewDirectoriesAsync(view.ViewId, view.Revision))!.Items.Single();
            Assert.IsNotNull(folder.InitialFiles);
            Assert.DoesNotContain("initialFiles", await http.GetStringAsync($"/api/search-views/{view.ViewId}/directories?includeFiles=false"));
            var pick = new JobResultSelectionDto(Folder: new(folder.Username, folder.FolderPath));
            await Refused(() => limited.StartDownloadsAsync(searched.JobId, pick with { Options = new(DownloadSettings: command) }));

            // The operator already has another file of that name, and has the album once it is picked again.
            string output = Directory.CreateDirectory(Path.Combine(directory, "output")).FullName;
            await File.WriteAllTextAsync(Path.Combine(output, "01 Artist - Track.mp3"), "another");
            var file = new JobResultSelectionDto(Files: [new(folder.Username, folder.BestChild.Filename)]);
            foreach (var selection in new[] { file, pick, pick })
            {
                var download = (await limited.StartDownloadsAsync(searched.JobId, selection))!.Single();
                string answer = await EndedAsync(http, download.JobId) + await http.GetStringAsync($"/api/transfers?jobId={download.JobId}");
                StringAssert.Contains(answer, "01 Artist - Track.mp3");
                StringAssert.Contains(answer, "\"terminalOutcome\":\"Succeeded\"");
                StringAssert.Contains(answer, "\"displayId\":0,", "The number would tell how many jobs others started.");
                foreach (string hint in new[] { directory, "(2)", "Skipped", "AlreadyExists" })
                    Assert.DoesNotContain(hint, answer);
                StringAssert.Contains(await EndedAsync(operatorHttp, download.JobId), selection == file ? "01 Artist - Track (2).mp3" : output);
            }
        }
        finally { await app.StopAsync(); Directory.Delete(directory, true); }
    }

    [TestMethod]
    public async Task DownloadsKey_RunsAutomaticDownloads_ButNoCommandsOrFilesElsewhere()
    {
        string directory = Directory.CreateTempSubdirectory("sockseek-downloads-key-").FullName;
        await using var app = CreateLibraryHost(directory);
        try
        {
            await app.StartAsync();
            using var operatorHttp = await TestServerHost.CreateHttpClientAsync(app);
            var created = await new SockseekApiClient(operatorHttp).CreateApiKeyAsync("Laptop CLI", [ApiKeyScope.Downloads]);
            using var http = SockseekApiClient.CreateHttpClient(app.Urls.Single(), created.Secret);
            var api = new SockseekApiClient(http);
            var album = new AlbumJobDraftDto(new AlbumQueryDto("Artist", "Album"));

            var refused = new List<Func<Task>>
            {
                () => api.SubmitJobAsync(album, new(OutputParentDir: directory)),
                () => api.SubmitJobAsync(album, new(OutputParentDir: "")),
                () => api.SubmitJobAsync(new ExtractJobDraftDto("/etc/passwd")),
                () => api.SubmitJobAsync(new ExtractJobDraftDto("music.csv")),
                () => api.SubmitJobAsync(new ExtractJobDraftDto("music", ServerInputType.List)),
                () => api.SubmitJobAsync(new ExtractJobDraftDto(ArtifactId: "any", Input: "list.txt")),
                () => api.CreateWishlistAsync(new WishlistSettingsDto("Exported", ExportPath: Path.Combine(directory, "export.txt"))),
            };
            foreach (string list in new[] { "Artist - Album\r\na:\"/srv/music.csv\"  format=mp3", "\"unclosed\nmusic.csv", "\uFEFF~/list", "\"/srv/a\fb.csv\"" })
                refused.Add(() => api.SubmitJobAsync(new ExtractJobDraftDto("list.txt", ServerInputType.List, InputText: list)));
            foreach (string path in new[] { directory, "../elsewhere", "inside/../../elsewhere", "~/music", "{configdir}/music" })
                foreach (var output in new OutputSettingsPatchDto[] { new(ParentDir: path), new(M3uFilePath: path), new(IndexFilePath: path), new(IncompleteAlbumAction: new(Path: path)) })
                    refused.Add(() => api.SubmitJobAsync(album, new(DownloadSettings: new(Output: output))));
            foreach (var settings in new DownloadSettingsPatchDto[]
            {
                new(Output: new(OnComplete: new(Append: ["true"]))), new(YtDlp: new(YtdlpArgument: "--exec true")),
                new(Bandcamp: new(HtmlFromFile: "page.html")), new(Extraction: new(Input: "music.csv")),
                new(Extraction: new(RemoveTracksFromSource: true)),
            })
            {
                refused.Add(() => api.SubmitJobAsync(album, new(DownloadSettings: settings)));
                refused.Add(() => api.SubmitJobAsync(new JobListJobDraftDto(null, [album with { DownloadSettings = settings }])));
                refused.Add(() => api.CreateWishlistAsync(new WishlistSettingsDto("Commands", DownloadSettings: settings)));
            }
            foreach (var request in refused)
                Assert.AreEqual(HttpStatusCode.Forbidden, (await Assert.ThrowsExactlyAsync<SockseekApiRequestException>(request)).StatusCode);
            var run = await api.SubmitJobAsync(new ExtractJobDraftDto("list.txt", ServerInputType.List, InputText: "Artist - Album"),
                new(DownloadSettings: new(Output: new(ParentDir: "inside"))));
            await EndedAsync(http, run.JobId);
            var download = (await api.GetJobDetailAsync(run.JobId))!.Summary.Relationships.ResultJobId!.Value;
            StringAssert.Contains(await EndedAsync(http, download), "\"terminalOutcome\":\"Succeeded\"");
            Assert.HasCount(1, Directory.GetFiles(Path.Combine(directory, "output", "inside"), "*.mp3", SearchOption.AllDirectories));

            // What it may not set it is not shown either, like credentials, and a wishlist or item it saves keeps that.
            var full = new SockseekApiClient(operatorHttp);
            var restricted = new DownloadSettingsPatchDto(
                Output: new(ParentDir: Path.Combine(directory, "elsewhere"), NameFormat: "{title}", OnComplete: new(Append: ["-- true"])), YtDlp: new(YtdlpArgument: "--verbose"), YouTube: new(ApiKey: "a key"));
            string export = Path.Combine(directory, "export.txt");
            var wishlist = await full.CreateWishlistAsync(new("Mine", Automatic: false, SearchOnAdd: false, DownloadSettings: restricted, ExportPath: export));
            var item = await full.AddWishlistItemAsync(wishlist.WishlistId, new(album with { DownloadSettings = restricted }));
            await api.RunWishlistItemAsync(item.ItemId);
            Guid itemRun = (await full.GetWishlistItemAsync(item.ItemId)).Job!.JobId;
            var ordinary = await full.SubmitJobAsync(album with { DownloadAgain = true }, new(DownloadSettings: restricted));
            await EndedAsync(http, itemRun);
            await EndedAsync(http, ordinary.JobId);
            foreach (string path in new[] { "wishlists", $"wishlists/{wishlist.WishlistId}", $"wishlists/{wishlist.WishlistId}/items", $"wishlists/items/{item.ItemId}",
                $"jobs/{itemRun}/rerun-draft", $"jobs/{ordinary.JobId}/rerun-draft" })
            {
                Regex hidden = new("onComplete|parentDir|ytdlpArgument|exportPath|apiKey");
                StringAssert.Matches(await operatorHttp.GetStringAsync("/api/" + path), hidden, path);
                StringAssert.DoesNotMatch(await http.GetStringAsync("/api/" + path), hidden, path);
            }

            static DownloadSettingsPatchDto Renaming(DownloadSettingsPatchDto? settings) => settings! with { Output = settings.Output! with { NameFormat = "{artist}" } };
            void AssertKept(DownloadSettingsPatchDto? stored, string nameFormat) => Assert.AreEqual(
                (nameFormat, restricted.Output!.ParentDir, "-- true", "--verbose", "a key"),
                (stored!.Output!.NameFormat, stored.Output.ParentDir, stored.Output.OnComplete!.Append!.Single(), stored.YtDlp!.YtdlpArgument, stored.YouTube!.ApiKey));
            var shown = (await api.GetWishlistAsync(wishlist.WishlistId)).Settings;
            await api.UpdateWishlistAsync(wishlist.WishlistId, shown with { Name = "Renamed", DownloadSettings = Renaming(shown.DownloadSettings) });
            var saved = (await full.GetWishlistAsync(wishlist.WishlistId)).Settings;
            Assert.AreEqual(("Renamed", export), (saved.Name, saved.ExportPath));
            AssertKept(saved.DownloadSettings, "{artist}");

            var wanted = (await api.GetWishlistItemAsync(item.ItemId)).Request;
            await api.UpdateWishlistItemAsync(item.ItemId, wanted with { Job = wanted.Job with { DownloadSettings = Renaming(wanted.Job.DownloadSettings) } });
            AssertKept((await full.GetWishlistItemAsync(item.ItemId)).Request.Job.DownloadSettings, "{artist}");
            var draft = await api.GetJobRerunDraftAsync(itemRun);
            var again = await api.RunJobAgainAsync(itemRun, draft with { DownloadSettings = draft.DownloadSettings! with { Output = new(NameFormat: "{album}") } });
            await EndedAsync(http, again.JobId);
            AssertKept((await full.GetWishlistItemAsync(item.ItemId)).Request.Job.DownloadSettings, "{album}");

            // With full access, what is left out is gone.
            await full.UpdateWishlistAsync(wishlist.WishlistId, saved with { DownloadSettings = null, ExportPath = null });
            saved = (await full.GetWishlistAsync(wishlist.WishlistId)).Settings;
            Assert.IsNull(saved.DownloadSettings);
            Assert.IsNull(saved.ExportPath);
            Assert.AreEqual(HttpStatusCode.BadRequest, (await Assert.ThrowsExactlyAsync<SockseekApiRequestException>(() =>
                full.UpdateWishlistAsync(wishlist.WishlistId, saved with { DownloadSettings = new(Csv: new(TimeUnit: "minutes")) }))).StatusCode);
        }
        finally { await app.StopAsync(); Directory.Delete(directory, true); }
    }

    [TestMethod]
    public async Task KeyScopes_OpenTheirOwnEndpointsAndLiveUpdates()
    {
        string directory = Directory.CreateTempSubdirectory("sockseek-key-scopes-").FullName;
        await using var app = CreateLibraryHost(directory);
        try
        {
            await app.StartAsync();
            using var operatorHttp = await TestServerHost.CreateHttpClientAsync(app);
            var full = new SockseekApiClient(operatorHttp);
            var secrets = new Dictionary<ApiKeyScope, string>();
            foreach (var scope in new[] { ApiKeyScope.Downloads, ApiKeyScope.Chat, ApiKeyScope.Lidarr })
                secrets[scope] = (await full.CreateApiKeyAsync(scope.ToString(), [scope])).Secret;
            Assert.AreEqual(HttpStatusCode.BadRequest, (await Assert.ThrowsExactlyAsync<SockseekApiRequestException>(() => full.CreateApiKeyAsync("None", []))).StatusCode);
            CollectionAssert.AreEqual(new[] { ApiKeyScope.Downloads, ApiKeyScope.Chat },
                (await full.CreateApiKeyAsync("Two", [ApiKeyScope.Chat, ApiKeyScope.Downloads, ApiKeyScope.Chat])).Key.Scopes.ToArray());

            using (var http = SockseekApiClient.CreateHttpClient(app.Urls.Single(), secrets[ApiKeyScope.Chat]))
            {
                Assert.AreEqual(HttpStatusCode.NotFound, (await http.GetAsync("/api/unknown")).StatusCode);
                Assert.AreEqual(HttpStatusCode.MethodNotAllowed, (await http.DeleteAsync("/api/settings")).StatusCode);
            }
            foreach (var (path, scope) in new[] { ("/api/jobs", ApiKeyScope.Downloads), ("/api/chat", ApiKeyScope.Chat), ("/api/lidarr/api?t=caps", ApiKeyScope.Lidarr), ("/api/settings", ApiKeyScope.Full) })
                foreach (var (held, secret) in secrets)
                {
                    using var http = SockseekApiClient.CreateHttpClient(app.Urls.Single(), secret);
                    Assert.AreEqual(held != scope, (await http.GetAsync(path)).StatusCode == HttpStatusCode.Forbidden, $"{held} {path}");
                }

            HubConnection Live(string secret) => new HubConnectionBuilder().WithUrl(
                $"{app.Urls.Single()}/api/events?liveProtocol={LiveProtocol.Version}", options => options.Headers["X-API-Key"] = secret).Build();
            var room = StateStreamScopeDto.ChatRoom(Guid.NewGuid());
            await using var downloads = Live(secrets[ApiKeyScope.Downloads]);
            await using var everything = Live(await TestServerHost.GetApiKeyAsync(app));
            // The daemon's stream tells a key without Chat about downloads, not about messages.
            var store = app.Services.GetRequiredService<EngineSupervisor>().StateStore;
            var message = new ChatMessageRecord(Guid.NewGuid(), 1, "local", ChatTargetKind.Direct, Guid.NewGuid(), "peer", "peer", "peer", "peer",
                ChatMessageDirection.Incoming, "a private message", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, ChatMessageState.Received, null, null, null);
            var received = new List<Task<string>>();
            foreach (var connection in new[] { downloads, everything })
            {
                // Everything up to the change made below; the daemon's start may still send updates of its own.
                var updates = new StringBuilder();
                var changed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                connection.On<JsonElement>(LiveProtocol.StateUpdateBatchMethod, update =>
                {
                    updates.AppendLine(update.GetRawText());
                    if (update.GetProperty("state").GetProperty("daemon") is { ValueKind: JsonValueKind.Object } daemon
                        && daemon.GetProperty("notifications").GetProperty("revision").GetInt64() == 77) changed.TrySetResult(updates.ToString());
                });
                await connection.StartAsync();
                await connection.InvokeAsync(LiveProtocol.SubscribeAllMethod, DaemonStateDetail.Full);
                received.Add(changed.Task);
            }
            store.PublishNotification(new(Guid.NewGuid(), 1, "local", UserNotificationKind.PrivateMessage, message.MessageId, DateTimeOffset.UtcNow, null, message));
            store.UpdateChatRuntime(store.GetDaemonSnapshot().Daemon!.Chat with { UnreadPrivateMessageCount = 3 }, new(3, 77));
            string[] batches = await Task.WhenAll(received).WaitAsync(TimeSpan.FromSeconds(10));
            StringAssert.Contains(batches[1], "a private message");
            StringAssert.Contains(batches[1], "\"unreadCount\":3");
            Assert.DoesNotContain("\"unreadCount\":3", batches[0]);
            Assert.DoesNotContain("a private message", batches[0]);
            Assert.DoesNotContain("\"unreadPrivateMessageCount\":3", batches[0]);
            using var downloadsHttp = SockseekApiClient.CreateHttpClient(app.Urls.Single(), secrets[ApiKeyScope.Downloads]);
            Assert.AreEqual(3, (await full.GetDaemonSnapshotAsync()).Daemon!.Notifications.UnreadCount);
            Assert.AreEqual(0, (await new SockseekApiClient(downloadsHttp).GetDaemonSnapshotAsync()).Daemon!.Notifications.UnreadCount);
            await Assert.ThrowsExactlyAsync<HubException>(() => downloads.InvokeAsync(LiveProtocol.SubscribeChatMethod, room));
            await using var chat = Live(secrets[ApiKeyScope.Chat]);
            await chat.StartAsync();
            await chat.InvokeAsync(LiveProtocol.SubscribeChatMethod, room);
            await Assert.ThrowsExactlyAsync<HubException>(() => chat.InvokeAsync(LiveProtocol.SubscribeAllMethod, DaemonStateDetail.Full));
            await Assert.ThrowsExactlyAsync<HubException>(async () => { await foreach (var _ in chat.StreamAsync<JsonElement>("ObserveUserPresence", "peer")) { } });
            await using var lidarr = Live(secrets[ApiKeyScope.Lidarr]);
            await Assert.ThrowsExactlyAsync<HttpRequestException>(() => lidarr.StartAsync());
        }
        finally { await app.StopAsync(); Directory.Delete(directory, true); }
    }

    [TestMethod]
    public async Task KeyScopes_NewEndpointsFieldsAndSettingsNeedADecision()
    {
        await using var app = CreateHost(null, enabled: false);
        var endpoints = ((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints).OfType<RouteEndpoint>()
            .Where(endpoint => endpoint.RoutePattern.RawText!.StartsWith("/api/") && endpoint.Metadata.GetMetadata<IAllowAnonymous>() is null)
            .ToLookup(endpoint => string.Join(',', ApiKeyScopes.Needed(endpoint.Metadata).Scopes));
        IEnumerable<string?> Names(string scopes) => endpoints[scopes].Select(endpoint => endpoint.Metadata.GetMetadata<IEndpointNameMetadata>()?.EndpointName ?? endpoint.RoutePattern.RawText);
        AssertDecided(Names("Manual"), "Opening an endpoint to these keys is a decision about what they may learn.",
            "submitJob", "getJob", "cancelJob", "downloadJobResults", "listTransfers",
            "openSearchView", "getSearchView", "getSearchViewUpdates", "releaseSearchView", "listSearchViewFiles",
            "listSearchViewDirectories", "listSearchViewDirectoryFiles", "retrieveSearchViewDirectory",
            "listSearchViewTrackGroups", "listSearchViewTrackGroupOptions", "listSearchViewAlbumGroups", "listSearchViewAlbumGroupOptions");
        AssertDecided(Names("Manual,Downloads,Chat,Lidarr,Full"), "This opens it to every key.", "getServerInfo", "/api/openapi.json");
        AssertDecided(Names("Full"), "Should another scope open it?",
            "logOut", "listApiKeys", "createApiKey", "deleteApiKey", "getSettings", "changeSettings", "restartServer", "getServerDiagnostics",
            "logInToSoulseek", "logOutOfSoulseek", "checkPersistenceIntegrity", "backUpPersistence", "checkpointPersistence",
            "runPersistenceRetention", "uploadInputArtifact");

        var limited = endpoints.Where(group => group.Key != "Full").SelectMany(group => group).ToArray();
        var parameters = limited.SelectMany(endpoint => endpoint.Metadata.GetMetadata<MethodInfo>()?.GetParameters() ?? []).ToArray();
        AssertDecided(parameters.Where(parameter => IsText(parameter.ParameterType)).Select(parameter => "?" + parameter.Name)
                .Concat(parameters.SelectMany(parameter => PartsOf(parameter.ParameterType)).Where(type => !type.Name.EndsWith("PatchDto"))
                    .SelectMany(type => type.GetProperties().Where(property => IsText(property.PropertyType)).Select(property => $"{type.Name}.{property.Name}")))
                .Where(name => !Regex.IsMatch(name, "([.?](username|artist|album|title|query|queryText|filterText|searchHint|cursor|profileNames|text|notes)|refs?)$", RegexOptions.IgnoreCase)),
            "Can the new text name a file, folder or command? Then ApiKeyScopes has to check it.",
            "ExtractJobDraftDto.Input", "ExtractJobDraftDto.InputText", "ExtractJobDraftDto.ArtifactId", "SubmissionOptionsDto.OutputParentDir", "WishlistSettingsDto.ExportPath",
            // Names of what peers share and of lists. Where they are saved is kept inside the download folder.
            "AlbumFolderRefDto.FolderPath", "DirectoryTransferEntryDto.RelativeDirectoryComponents", "DirectoryTransferPlanDto.DisplayRoot",
            "FileCandidateRefDto.Filename", "JobListJobDraftDto.Name", "PeerDirectoryRefDto.FolderPath", "PeerFileTargetDto.Extension", "PeerFileTargetDto.Filename",
            "RemoteDirectoryJobDraftDto.FolderPath", "SearchViewDirectoryPathRuleDto.RelativePath",
            // These name none.
            "?archive", "?documentName", "?firstWithFile", "?nextTo", "?offer", "?previousTo", "?q", "?range",
            "AlbumQueryDto.Uri", "JoinRoomRequestDto.RoomName", "SongQueryDto.Uri", "WishlistSettingsDto.Name");
        AssertDecided(Settings(typeof(DownloadSettingsPatchDto)), "Can the new setting run a command, or reach files outside the download folder? Then ApiKeyScopes has to refuse it.",
            "Bandcamp.HtmlFromFile", "Extraction.Input", "Extraction.RemoveTracksFromSource", "Output.IncompleteAlbumAction.Path", "Output.IndexFilePath",
            "Output.M3uFilePath", "Output.OnComplete", "Output.ParentDir", "YtDlp.YtdlpArgument",
            // These do not.
            "Csv.AlbumCol", "Csv.ArtistCol", "Csv.DescCol", "Csv.LengthCol", "Csv.TimeUnit", "Csv.TitleCol", "Csv.TrackCountCol", "Csv.YtIdCol", "Csv.YtParse",
            "Extraction.Appearances", "Extraction.ClearRequestedMode", "Extraction.InputType", "Extraction.MaxTracks", "Extraction.Offset", "Extraction.ReleaseTypes",
            "Extraction.RequestedMode", "Extraction.Reverse", "Extraction.SetAlbumMaxTrackCount", "Extraction.SetAlbumMinTrackCount", "Extraction.UpgradeToAlbum",
            "Output.ClearWriteIndex", "Output.IncompleteAlbumAction.ClearKind", "Output.IncompleteAlbumAction.ClearPath", "Output.IncompleteAlbumAction.Kind",
            "Output.InvalidReplaceStr", "Output.NameFormat", "Output.WriteIndex", "Output.WritePlaylist",
            "Preprocess.ExtractArtist", "Preprocess.ParseTitleTemplate", "Preprocess.Regex", "Preprocess.RemoveBrackets", "Preprocess.RemoveFt",
            "RunMode", "Skip.SkipCheck", "Skip.SkipExisting", "Skip.SkipNotFound", "SoundCloud.AuthToken", "Spotify.ClientId", "Spotify.ClientSecret", "Spotify.Refresh",
            "Transfer.AlbumTrackCountMaxRetries", "Transfer.MaxDownloadRetries", "Transfer.NoIncompleteExt", "Transfer.UnknownErrorRetries",
            "YouTube.ApiKey", "YouTube.DeletedOnly", "YouTube.GetDeleted", "YtDlp.UseYtdlp");
        AssertDecided(Enum.GetNames<ServerInputType>(), "Does the new input read a file on the server? Then ApiKeyScopes has to refuse it.",
            "CSV", "List", "Bandcamp", "MusicBrainz", "None", "SoulseekLink", "SoundCloud", "Spotify", "String", "YouTube");
        AssertDecided(limited.SelectMany(endpoint => endpoint.Metadata.OfType<IProducesResponseTypeMetadata>()).Select(answer => answer.Type).OfType<Type>()
                .Where(type => PartsOf(type).Contains(typeof(DownloadSettingsPatchDto))).Select(type => type.IsGenericType ? type.GetGenericArguments()[0].Name + "[]" : type.Name),
            "ApiKeyScopes has to leave commands, paths and credentials out of the new answer.",
            "WishlistDto", "WishlistDto[]", "WishlistItemDto", "WishlistItemDto[]", "JobRerunDraftDto",
            // These never hold them.
            "ResolveEffectiveSettingsResponseDto", "ResolveSearchViewSelectionSettingsResponseDto");

        static void AssertDecided(IEnumerable<string?> found, string decision, params string[] known)
            => CollectionAssert.AreEquivalent(known, found.Distinct().ToArray(), decision);
        static bool IsText(Type type) => type == typeof(string) || typeof(IEnumerable<string>).IsAssignableFrom(type);
        static IEnumerable<string> Settings(Type section, string prefix = "") => section.GetProperties().SelectMany(property =>
            !property.PropertyType.Name.EndsWith("PatchDto") ? [prefix + property.Name]
            : property.Name == "Search" ? [] : Settings(property.PropertyType, $"{prefix}{property.Name}."));
    }

    /// <summary>The API's own types that a request or an answer is made of.</summary>
    private static IEnumerable<Type> PartsOf(Type type, HashSet<Type>? seen = null)
    {
        seen ??= [];
        if (type.IsArray) return PartsOf(type.GetElementType()!, seen);
        if (type.IsGenericType) return type.GetGenericArguments().SelectMany(item => PartsOf(item, seen));
        if (type.Assembly != typeof(ApiErrorDto).Assembly || type.IsEnum || !seen.Add(type)) return [];
        return type.GetProperties().Select(property => property.PropertyType)
            .Concat(type.GetCustomAttributes<JsonDerivedTypeAttribute>().Select(derived => derived.DerivedType))
            .SelectMany(item => PartsOf(item, seen)).Prepend(type);
    }

    private static WebApplication CreateLibraryHost(string directory)
    {
        string album = Directory.CreateDirectory(Path.Combine(directory, "mock-files", "Artist", "Album")).FullName;
        File.WriteAllText(Path.Combine(album, "01 Artist - Track.mp3"), "audio");
        return TestServerHost.Build([], new ServerOptions
        {
            ConfigDir = directory,
            Engine = new EngineSettings { MockFilesDir = Path.Combine(directory, "mock-files"), MockFilesReadTags = false, LogLevel = LogLevel.None },
            DefaultDownload = new DownloadSettings { Output = { ParentDir = Path.Combine(directory, "output") } },
            Persistence = new() { Enabled = true, DataDirectory = Path.Combine(directory, "data"), RetentionEnabled = false },
        }, "http://127.0.0.1:0");
    }

    private static async Task<string> EndedAsync(HttpClient http, Guid jobId)
    {
        string job = await http.GetStringAsync($"/api/jobs/{jobId}?waitForCompletion=true").WaitAsync(TimeSpan.FromSeconds(20));
        StringAssert.Contains(job, nameof(JobLifecycleState.Terminal));
        return job;
    }

    [TestMethod]
    public async Task NoAuth_IsExplicit_AndStillRejectsCrossOriginRequests()
    {
        await using var app = CreateHost(null, enabled: false);
        await app.StartAsync();
        try
        {
            string url = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var http = new HttpClient { BaseAddress = new Uri(url) };
            Assert.AreEqual(HttpStatusCode.OK, (await http.GetAsync("/api/server/info")).StatusCode);
            var session = (await http.GetFromJsonAsync<SessionDto>("/api/auth/session"))!;
            Assert.IsFalse(session.AuthenticationEnabled);
            Assert.IsTrue(session.Authenticated);
            Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await http.GetAsync("/api/auth/keys")).StatusCode);
            http.DefaultRequestHeaders.Add("Origin", new Uri(url).GetLeftPart(UriPartial.Authority));
            Assert.AreEqual(HttpStatusCode.BadRequest, (await http.PostAsync("/api/auth/logout", null)).StatusCode);
            http.DefaultRequestHeaders.Add("X-CSRF-Token", session.AntiforgeryToken);
            Assert.AreEqual(HttpStatusCode.NoContent, (await http.PostAsync("/api/auth/logout", null)).StatusCode);
            http.DefaultRequestHeaders.Remove("Origin");
            http.DefaultRequestHeaders.Add("Origin", "https://untrusted.example");
            Assert.AreEqual(HttpStatusCode.Forbidden, (await http.GetAsync("/api/server/info")).StatusCode);
        }
        finally { await app.StopAsync(); }
    }

    [TestMethod]
    [DataRow("loopback")]
    [DataRow("other")]
    [DataRow("none")]
    public async Task HttpsAndOrigins_AcceptForwardingOnlyFromConfiguredProxies(string proxy)
    {
        bool trusted = proxy == "loopback";
        await using var app = CreateHost(null, authentication: new()
        {
            PasswordHash = PasswordHash,
            TrustedProxies = trusted ? ["127.0.0.1", "::1"] : proxy == "other" ? ["192.0.2.1"] : [],
        });
        await app.StartAsync();
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            using (var direct = new HttpClient { BaseAddress = http.BaseAddress })
            using (var plain = await direct.GetAsync("/api/auth/session"))
            {
                Assert.AreEqual(HttpStatusCode.OK, plain.StatusCode);
                Assert.IsFalse(plain.Headers.GetValues("Set-Cookie").Any(value => value.Contains("secure", StringComparison.OrdinalIgnoreCase)));
            }
            http.DefaultRequestHeaders.Add("X-Forwarded-Proto", "https");
            http.DefaultRequestHeaders.Host = "sockseek.example:443";
            http.DefaultRequestHeaders.Add("Origin", "https://sockseek.example");
            using var response = await http.GetAsync("/api/auth/session");
            Assert.AreEqual(trusted ? HttpStatusCode.OK : HttpStatusCode.Forbidden, response.StatusCode);
            if (trusted)
            {
                Assert.IsTrue(response.Headers.GetValues("Set-Cookie").All(value => value.Contains("secure", StringComparison.OrdinalIgnoreCase)));
                http.DefaultRequestHeaders.Remove("Origin");
                http.DefaultRequestHeaders.Add("Origin", "https://untrusted.example");
                Assert.AreEqual(HttpStatusCode.Forbidden, (await http.GetAsync("/api/auth/session")).StatusCode);
            }
        }
        finally { await app.StopAsync(); }
    }

    [TestMethod]
    [DataRow(false, "website.example", HttpStatusCode.Forbidden)]
    [DataRow(false, "localhost.website.example", HttpStatusCode.Forbidden)]
    [DataRow(false, "Sockseek.example", HttpStatusCode.OK)]
    [DataRow(false, "localhost", HttpStatusCode.OK)]
    [DataRow(false, "nas.lan", HttpStatusCode.OK)]
    [DataRow(false, "192.168.1.2", HttpStatusCode.OK)]
    [DataRow(false, "[::1]", HttpStatusCode.OK)]
    [DataRow(true, "website.example", HttpStatusCode.OK)]
    public async Task WithoutSignIn_OnlyKnownHostNamesAreAnswered(bool enabled, string host, HttpStatusCode expected)
    {
        await using var app = CreateHost(null, authentication: new()
        {
            Enabled = enabled, PasswordHash = PasswordHash, AllowedHosts = ["sockseek.example"],
        });
        await app.StartAsync();
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            // What a page sees after its own domain was pointed at the daemon: both headers name it.
            http.DefaultRequestHeaders.Host = $"{host}:5030";
            http.DefaultRequestHeaders.Add("Origin", $"http://{host}:5030");
            Assert.AreEqual(expected, (await http.GetAsync("/api/auth/session")).StatusCode);
        }
        finally { await app.StopAsync(); }
    }

    [TestMethod]
    public async Task LoginAttempts_AreRateLimitedWithoutWaitingOrDisclosingCredentials()
    {
        await using var app = CreateHost(null);
        await app.StartAsync();
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            var session = (await http.GetFromJsonAsync<SessionDto>("/api/auth/session"))!;
            http.DefaultRequestHeaders.Add("X-CSRF-Token", session.AntiforgeryToken);
            // Invalid lengths keep this test about admission, without eleven expensive password hashes.
            var request = new LoginRequestDto(new string('x', 201), "do-not-echo-this-password");
            for (int attempt = 0; attempt < 10; attempt++)
                Assert.AreEqual(HttpStatusCode.Unauthorized, (await http.PostAsJsonAsync("/api/auth/login", request)).StatusCode);
            using var limited = await http.PostAsJsonAsync("/api/auth/login", request);
            Assert.AreEqual(HttpStatusCode.TooManyRequests, limited.StatusCode);
            Assert.DoesNotContain(request.Password, await limited.Content.ReadAsStringAsync());
        }
        finally { await app.StopAsync(); }
    }

    [TestMethod]
    public async Task RemoteClient_RejectsCrossOriginHttpAndSignalRNegotiationRedirects()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        await using var app = builder.Build();
        app.Urls.Add("http://127.0.0.1:0");
        app.MapGet("/api/server/info", () => new ServerInfoDto("Fixture", "test", DateTimeOffset.UtcNow, LiveProtocol.Version));
        bool receivedKey = false;
        app.MapPost("/api/events/negotiate", (HttpContext context) =>
        {
            receivedKey = context.Request.Headers["X-API-Key"] == "fixture-key";
            return Results.Json(new { url = "http://another-origin.invalid/api/events" });
        });
        await app.StartAsync();
        try
        {
            using var http = SockseekApiClient.CreateHttpClient(app.Urls.Single(), "fixture-key");
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => http.GetAsync("http://another-origin.invalid/api/server/info"));
            await using var live = new SockseekLiveClient(http);
            var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => live.StartDaemonAsync());
            StringAssert.Contains(error.Message, "another origin");
            Assert.IsTrue(receivedKey);
        }
        finally { await app.StopAsync(); }
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    public async Task RemoteClient_RefusesADaemonOfAnotherProtocolVersion(int versionOffset)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        await using var app = builder.Build();
        app.Urls.Add("http://127.0.0.1:0");
        int infoRequests = 0, settingsRequests = 0;
        app.MapGet("/api/server/info", (HttpContext context) =>
        {
            infoRequests++;
            Assert.AreEqual("fixture-key", context.Request.Headers["X-API-Key"].ToString());
            return new ServerInfoDto("Fixture", "9.9.9", DateTimeOffset.UtcNow, LiveProtocol.Version + versionOffset);
        });
        app.MapGet("/api/settings/raw", () => { settingsRequests++; return "{}"; });
        await app.StartAsync();
        try
        {
            using var http = SockseekApiClient.CreateHttpClient(app.Urls.Single(), "fixture-key");
            if (versionOffset == 0)
            {
                await http.GetStringAsync("api/settings/raw");
                await http.GetStringAsync("api/settings/raw");
                Assert.AreEqual(1, infoRequests, "One check serves every later request.");
                Assert.AreEqual(2, settingsRequests);
                return;
            }
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => http.GetStringAsync("api/settings/raw"));
            Assert.AreEqual(0, settingsRequests, "A request for another protocol is never sent.");
        }
        finally { await app.StopAsync(); }
    }

    [TestMethod]
    public async Task MissingCredentialsFailStartup_AndMalformedHashesDoNotLeakIntoErrors()
    {
        var peer = SoulseekClientProxy.Create();
        await using var app = Sockseek.Server.ServerHost.Build([], new ServerOptions
        {
            ClientFactory = _ => peer.Client,
            Engine = new EngineSettings { LogLevel = LogLevel.None },
        }, "http://127.0.0.1:0", logToConsole: false);
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => app.StartAsync());
        const string secret = "not-a-valid-hash-do-not-echo";
        var error = Assert.ThrowsExactly<ArgumentException>(() => new AuthenticationOptions { PasswordHash = secret }.PreparePassword());
        Assert.DoesNotContain(secret, error.Message);
        Assert.ThrowsExactly<ArgumentException>(() => new AuthenticationOptions
        {
            PasswordFile = "unread-file", PasswordHash = secret,
        }.PreparePassword());
    }

    [TestMethod]
    public async Task SessionOwner_ExpiresIdleTicketsAndTheirStreamsWithoutAnHttpRequest()
    {
        await using var app = CreateHost(null);
        var clock = new SessionClock();
        using var owner = new OperatorAuthentication(Options.Create(new ServerOptions
        {
            Authentication = new() { PasswordHash = PasswordHash },
        }), app.Services.GetRequiredService<PersistenceCoordinator>(), clock, NullLogger<OperatorAuthentication>.Instance);
        await owner.StartAsync(CancellationToken.None);
        try
        {
            var ticket = new AuthenticationTicket(OperatorAuthentication.Principal("admin", "Browser"),
                new AuthenticationProperties { ExpiresUtc = clock.GetUtcNow().AddDays(7) }, "Browser");
            string key = await owner.StoreAsync(ticket);
            var expired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var observation = owner.ObserveRevocation(ticket.Principal, () => expired.TrySetResult());
            Assert.IsNotNull(await owner.RetrieveAsync(key));
            await clock.TimerStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            clock.Advance(TimeSpan.FromDays(7));
            await expired.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsNull(await owner.RetrieveAsync(key));
            bool rejectedConnection = false;
            Assert.ThrowsExactly<UnauthorizedAccessException>(() => owner.ObserveRevocation(ticket.Principal, () => rejectedConnection = true));
            Assert.IsTrue(rejectedConnection);
        }
        finally { await owner.StopAsync(CancellationToken.None); }
    }

    private sealed class SessionClock : TimeProvider
    {
        private DateTimeOffset now = DateTimeOffset.UtcNow;
        private TickTimer? timer;
        public TaskCompletionSource TimerStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan duration) { now += duration; timer?.Fire(); }
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            timer = new TickTimer(callback, state);
            TimerStarted.TrySetResult();
            return timer;
        }
        private sealed class TickTimer(TimerCallback callback, object? state) : ITimer
        {
            private bool disposed;
            public void Fire() { if (!disposed) callback(state); }
            public bool Change(TimeSpan dueTime, TimeSpan period) => !disposed;
            public void Dispose() => disposed = true;
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    private static WebApplication CreateHost(string? directory, bool enabled = true, AuthenticationOptions? authentication = null)
    {
        var peer = SoulseekClientProxy.Create();
        return TestServerHost.Build([], new ServerOptions
        {
            Authentication = authentication ?? new() { Enabled = enabled, PasswordHash = PasswordHash },
            Engine = new EngineSettings { Username = "local", Password = "test", Listen = false, LogLevel = LogLevel.None },
            Persistence = new() { Enabled = directory is not null, DataDirectory = directory, RetentionEnabled = false },
            ClientFactory = _ => peer.Client,
        }, "http://127.0.0.1:0");
    }
}
