using Sockseek.Core.Settings;
using Microsoft.Extensions.Options;
using Sockseek.Api;
using Sockseek.Cli;
using Sockseek.Core.Sharing;
using Sockseek.Persistence.Sharing;
using Sockseek.Server;
using Tests.ClientTests;
using UserInfo = Soulseek.UserInfo;
using System.Net;
using SkiaSharp;

namespace Tests;

[TestClass]
public sealed class DaemonConfigWatcherTests
{
    [TestMethod]
    public async Task WebUiPreferencesReloadWithValidationAndCliPrecedence()
    {
        await using var fixture = new Fixture("web-color-scheme = light\nweb-default-search-mode = track",
            ["--web-default-search-mode", "song-groups"]);
        await fixture.StartRuntimeAsync();
        Assert.AreEqual("light", fixture.ServerOptions.WebUi.ColorScheme);
        Assert.AreEqual("song-groups", fixture.ServerOptions.WebUi.DefaultSearchMode);
        fixture.Write("web-color-scheme = auto\nweb-default-search-mode = album-groups\nno-docs = true\nno-update-check = true\nweb-session-lifetime = 1.00:00:00");
        Assert.IsTrue(await fixture.Watcher.ReloadAsync());
        Assert.AreEqual("auto", fixture.ServerOptions.WebUi.ColorScheme);
        Assert.AreEqual("song-groups", fixture.ServerOptions.WebUi.DefaultSearchMode);
        Assert.IsFalse(fixture.ServerOptions.ServeDocumentation);
        Assert.IsFalse(fixture.ServerOptions.CheckForUpdates);
        Assert.AreEqual(TimeSpan.FromDays(1), fixture.ServerOptions.Authentication.SessionLifetime);
        Assert.IsFalse(fixture.Supervisor.GetStatus().Configuration!.RestartRequired);
        foreach (string theme in new[] { "soft", "2009" })
        {
            fixture.Write($"web-theme = {theme}");
            Assert.IsTrue(await fixture.Watcher.ReloadAsync());
            Assert.AreEqual(theme, fixture.ServerOptions.WebUi.Theme);
            Assert.IsFalse(fixture.Supervisor.GetStatus().Configuration!.RestartRequired);
        }
        fixture.Write("web-theme = invalid");
        Assert.IsFalse(await fixture.Watcher.ReloadAsync());
        Assert.AreEqual(1, fixture.Supervisor.GetStatus().Configuration!.ErrorLine);
        Assert.IsFalse(string.IsNullOrWhiteSpace(fixture.Supervisor.GetStatus().Configuration!.Error));
        Assert.AreEqual("2009", fixture.ServerOptions.WebUi.Theme);
        fixture.Write("web-default-search-mode = invalid");
        Assert.IsFalse(await fixture.Watcher.ReloadAsync());
        fixture.Write("");
        Assert.IsTrue(await fixture.Watcher.ReloadAsync());
        Assert.AreEqual("flat", fixture.ServerOptions.WebUi.Theme);
        Assert.AreEqual("dark", fixture.ServerOptions.WebUi.ColorScheme);
        Assert.IsNull(fixture.Supervisor.GetStatus().Configuration!.Error);
        Assert.IsNull(fixture.Supervisor.GetStatus().Configuration!.ErrorLine);
    }

    [TestMethod]
    public async Task StoredSettingsLayerWithTheFileByPolicyAndSurviveRejectedEdits()
    {
        // prefer-ui: a stored value replaces the configured one, except on the command line.
        await using (var fixture = new Fixture("web-color-scheme = light\nupload-slots = 2", ["--web-default-sort", "queue-depth"]))
        {
            await fixture.StartRuntimeAsync();
            Assert.AreEqual(SettingSource.File, fixture.Setting("web-color-scheme").Source);
            await fixture.Store("web-color-scheme", "auto");
            await fixture.Store("user-description", "line one\n  line two\n");
            // Items are kept as given: a name may contain a comma.
            await fixture.Store("upload-blocked-user", items: ["alice", "#bob, jr"]);
            Assert.AreEqual("auto", fixture.ServerOptions.WebUi.ColorScheme);
            var scheme = fixture.Setting("web-color-scheme");
            Assert.AreEqual((SettingSource.Stored, "auto", "light", (SettingLock?)null), (scheme.Source, scheme.Value!.Text, scheme.Configured!.Text, scheme.Locked));
            Assert.AreEqual("line one\n  line two\n", fixture.Setting("user-description").Value!.Text);
            CollectionAssert.AreEqual(new[] { "alice", "#bob, jr" }, fixture.Setting("upload-blocked-user").Value!.Items!.ToArray());
            Assert.IsFalse(fixture.Supervisor.GetStatus().Configuration!.RestartRequired);

            // Storing what the setting would be anyway stores nothing: the configured value, or the default.
            await fixture.Store("upload-slots", "5");
            await fixture.Store("upload-slots", "2");
            // no-docs is docs the other way round, and stored as docs.
            await fixture.Store("no-docs", "true");
            Assert.AreEqual("false", fixture.Setting("docs").Stored!.Text);
            await fixture.Store("docs", "true");
            await fixture.Store("skip-check", "OFF");
            Assert.AreEqual("off", fixture.Setting("skip-check").Value!.Text);
            Assert.IsNull(fixture.Setting("skip-check").Stored);
            // Values a parser builds are shown in option syntax, and stored only when they differ.
            Assert.AreEqual(("3", "auto"), (fixture.Setting("fallback-level").Value!.Text, fixture.Setting("incomplete-album-action").Value!.Text));
            await fixture.Store("incomplete-album-action", "move:/tmp/failed");
            Assert.AreEqual("move:/tmp/failed", fixture.Setting("incomplete-album-action").Value!.Text);
            await fixture.Store("incomplete-album-action", "auto");
            Assert.AreEqual(("2", "forever", "1d"), (fixture.Setting("min-group-shares").Value!.Text,
                fixture.Setting("successful-job-retention-days").Value!.Text, fixture.Setting("share-rescan-interval").Value!.Text));
            await fixture.Store("min-group-shares", "2");
            await fixture.Store("successful-job-retention-days", "forever");
            Assert.IsNull(fixture.Setting("min-group-shares").Stored);
            Assert.IsNull(fixture.Setting("successful-job-retention-days").Stored);
            Assert.AreEqual(("-1", YtDlpSettings.DefaultArgument), (fixture.Setting("length-tol").Value!.Text, fixture.Setting("yt-dlp-argument").Value!.Text));
            await fixture.Store("fallback-level", "3");
            Assert.IsNull(fixture.Setting("incomplete-album-action").Stored);
            Assert.IsNull(fixture.Setting("fallback-level").Stored);
            Assert.IsNull(fixture.Setting("upload-slots").Stored);
            Assert.IsNull(fixture.Setting("docs").Stored);

            // Two flags for one on/off setting are one switch that shows the setting's state.
            Assert.AreEqual("true", fixture.Setting("browse-folder").Value!.Text);
            await fixture.Store("browse-folder", "false");
            Assert.AreEqual(("false", SettingSource.Stored), (fixture.Setting("browse-folder").Value!.Text, fixture.Setting("browse-folder").Source));
            Assert.IsTrue(fixture.Settings().Search!.NoBrowseFolder);
            await fixture.Store("browse-folder", "true");
            Assert.IsNull(fixture.Setting("browse-folder").Stored);
            Assert.IsFalse(fixture.Watcher.Read().Settings.Any(setting => setting.Name.StartsWith("no-", StringComparison.Ordinal)));
            // Every switch shows its state, whatever kind of option sets it.
            Assert.IsFalse(fixture.Watcher.Read().Settings.Any(setting => setting.Type == SettingType.Bool && setting.Value == null));
            await fixture.Store("trace", "true");
            Assert.AreEqual("true", fixture.Setting("trace").Value!.Text);
            await fixture.Store("trace", "false");
            await fixture.Store("strict-conditions", "true");
            Assert.AreEqual("true", fixture.Setting("strict-conditions").Value!.Text);
            await fixture.Store("strict-conditions", "false");
            Assert.AreEqual("auto", fixture.Setting("write-index").Value!.Text);
            await fixture.Store("write-index", "false");
            await fixture.Store("write-index", "auto");
            foreach (string name in new[] { "trace", "strict-conditions", "write-index" })
                Assert.IsNull(fixture.Setting(name).Stored, name);

            // An invalid or locked edit stores nothing, also when sent with a valid one.
            string before = File.ReadAllText(fixture.StoredPath);
            await Assert.ThrowsExactlyAsync<ArgumentException>(() => fixture.Watcher.UpdateAsync(
                new([new("web-theme", "soft"), new("upload-slots", "many")]), CancellationToken.None));
            await Assert.ThrowsExactlyAsync<ArgumentException>(() => fixture.Store("web-default-sort", "relevance"));
            await Assert.ThrowsExactlyAsync<ArgumentException>(() => fixture.Store("data-dir", "/elsewhere"));
            // The address the WebUI is reached at is not changed through it.
            await Assert.ThrowsExactlyAsync<ArgumentException>(() => fixture.Store("daemon-ip", "localhost"));
            Assert.AreEqual(before, File.ReadAllText(fixture.StoredPath));
            Assert.AreEqual("flat", fixture.ServerOptions.WebUi.Theme);
            Assert.AreEqual(SettingLock.CommandLine, fixture.Setting("web-default-sort").Locked);
            Assert.AreEqual(SettingLock.Operator, fixture.Setting("data-dir").Locked);
            // Options that describe one invocation, or repeat another, are not daemon settings.
            await Assert.ThrowsExactlyAsync<ArgumentException>(() => fixture.Store("input-type", "csv"));
            var names = fixture.Watcher.Read().Settings.Select(setting => setting.Name).ToHashSet();
            Assert.IsFalse(names.Overlaps(["input", "print-json", "album", "playlist-path", "password-file", "cond", "pref", "album-track-count", "desperate", "verbose"]));
            Assert.IsTrue(names.IsSupersetOf(["skip-existing", "password", "trace", "listen"]));

            // A new installation is told what it still has to set, wherever it gets set.
            CollectionAssert.Contains(fixture.Supervisor.GetStatus().Configuration!.SetupNeeded!.ToArray(), "password");
            // Secrets are stored but never reported; startup-only settings ask for a restart.
            await fixture.Store("pass", "hunter2");
            CollectionAssert.DoesNotContain(fixture.Supervisor.GetStatus().Configuration!.SetupNeeded!.ToArray(), "password");
            var password = fixture.Setting("password");
            Assert.AreEqual((SettingSource.Stored, (SettingValueDto?)null, (SettingValueDto?)null), (password.Source, password.Value, password.Stored));
            Assert.IsTrue(fixture.Supervisor.GetStatus().Configuration!.RestartRequired);

            // Changing the policy shadows the stored value without removing it.
            fixture.Write("web-settings-policy = prefer-config\nweb-color-scheme = light\nupload-slots = 2");
            Assert.IsTrue(await fixture.Watcher.ReloadAsync());
            Assert.AreEqual("light", fixture.ServerOptions.WebUi.ColorScheme);
            scheme = fixture.Setting("web-color-scheme");
            Assert.AreEqual((SettingSource.File, (SettingLock?)SettingLock.Configured, "auto"), (scheme.Source, scheme.Locked, scheme.Stored!.Text));
            await Assert.ThrowsExactlyAsync<ArgumentException>(() => fixture.Store("web-color-scheme", "dark"));
            await fixture.Store("web-theme", "soft");
            Assert.AreEqual("soft", fixture.ServerOptions.WebUi.Theme);
            await fixture.Store("web-color-scheme", unset: true);
            Assert.IsNull(fixture.Setting("web-color-scheme").Stored);

            // Disabled ignores what is stored and refuses changes; enabling it again brings the stored settings back.
            fixture.Write("web-settings-policy = disabled");
            Assert.IsTrue(await fixture.Watcher.ReloadAsync());
            Assert.IsFalse(fixture.Watcher.Enabled);
            Assert.AreEqual("flat", fixture.ServerOptions.WebUi.Theme);
            await Assert.ThrowsExactlyAsync<ArgumentException>(() => fixture.Store("web-theme", "2009"));
            fixture.Write("");
            Assert.IsTrue(await fixture.Watcher.ReloadAsync());
            Assert.AreEqual("soft", fixture.ServerOptions.WebUi.Theme);
        }

        // Stored settings apply from startup, and to the defaults of new jobs. One that can no
        // longer be stored, such as a renamed option or a value now invalid, is skipped alone.
        await using (var fixture = new Fixture("chat-room = a\nchat-room = +\n  - b\n", [],
            stored: "web-theme = \"2009\"\nyt-dlp = true\nuser-description = |2-\n  one\n\n  two\nupload-slots = many\nextract-artist = true\npref-format = flac\n"))
        {
            Assert.AreEqual("one\n\ntwo", fixture.Setting("user-description").Value!.Text);
            // The status says what was skipped until a change, even an empty one, removes it.
            Assert.IsTrue(await fixture.Watcher.ReloadAsync(force: true));
            var ignored = fixture.Supervisor.GetStatus().Configuration!.IgnoredSettings!;
            Assert.AreEqual(3, ignored.Count);
            StringAssert.Contains(ignored[0], RemovedOptions.Explain("--yt-dlp")!);
            Assert.AreEqual(StoredSettings.NotStorable("extract-artist"), ignored[2]);
            await fixture.Watcher.UpdateAsync(new([]), CancellationToken.None);
            Assert.IsNull(fixture.Supervisor.GetStatus().Configuration!.IgnoredSettings);
            await fixture.Store("web-theme", "soft");
            string stored = File.ReadAllText(fixture.StoredPath);
            Assert.IsFalse(stored.Contains("yt-dlp") || stored.Contains("upload-slots"), stored);
            await fixture.Store("web-theme", "2009");
            // A list the file adds to is shown, and so edited, whole.
            CollectionAssert.AreEqual(new[] { "a", "b" }, fixture.Setting("chat-room").Value!.Items!.ToArray());
            Assert.AreEqual("2009", fixture.ServerOptions.WebUi.Theme);
            CollectionAssert.AreEqual(new[] { "flac" }, fixture.Settings().Search!.PreferredCond!.Formats!.Replace!.ToArray());
            await fixture.StartRuntimeAsync();
            await fixture.Store("pref-format", unset: true);
            Assert.AreNotEqual("flac", string.Join(",", fixture.Settings().Search!.PreferredCond!.Formats!.Replace!));
        }
    }

    [TestMethod]
    public async Task RuntimeReloadUpdatesProfileAndUploadLimitsAndUsesNewRootsOnRescan()
    {
        await using var fixture = new Fixture("", []);
        await fixture.StartRuntimeAsync();
        string root = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(fixture.Path)!, "library");
        Directory.CreateDirectory(root);
        File.WriteAllText(System.IO.Path.Combine(root, "shared.txt"), "testing");
        string picture = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(fixture.Path)!, "profile.png");
        using (var bitmap = new SKBitmap(2, 2))
        using (var image = SKImage.FromBitmap(bitmap))
        using (var png = image.Encode(SKEncodedImageFormat.Png, 100))
            await File.WriteAllBytesAsync(picture, png.ToArray());
        string runtimeConfig = $"upload-slots = 3\nupload-speed-limit-kib = 64\nshare =\n    - {root}\nuser-picture = {picture}\n";
        SharingRuntime sharing = fixture.Supervisor.Runtime.Sharing!;
        // Changed shares are scanned again without being asked.
        Task Rescanned(int files)
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            sharing.StateChanged += (state, _) =>
            {
                if (state.Catalog.FileCount == files && state.ActiveScan is null && state.LastScan is not null)
                    done.TrySetResult();
            };
            return done.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
        Task scanned = Rescanned(1);
        fixture.Write(runtimeConfig + "user-description = updated");
        Assert.IsTrue(await fixture.Watcher.ReloadAsync());
        Assert.IsFalse(fixture.Supervisor.GetStatus().Configuration!.RestartRequired);
        Assert.AreEqual(3, sharing.Uploads.GetQueueSnapshot().TotalSlots);
        Assert.AreEqual(64, fixture.Client.LastOptionsPatch!.MaximumUploadSpeed);
        UserInfo info = await sharing.Adapter.ResolveUserInfoAsync("peer", new IPEndPoint(IPAddress.Loopback, 1234));
        Assert.AreEqual("updated", info.Description);
        Assert.IsTrue(info.HasPicture);
        await scanned;
        Assert.AreEqual(1, sharing.Catalogs.CurrentMetadata!.FileCount);

        // Description-only changes retain the loaded image even if its source
        // file is no longer readable, and do not republish unrelated state.
        File.Delete(picture);
        var appliedLimits = fixture.Client.LastOptionsPatch;
        int runtimeUpdates = 0;
        sharing.StateChanged += (_, _) => runtimeUpdates++;
        fixture.Write(runtimeConfig + "user-description = changed");
        Assert.IsTrue(await fixture.Watcher.ReloadAsync());
        UserInfo changed = await sharing.Adapter.ResolveUserInfoAsync("peer", new IPEndPoint(IPAddress.Loopback, 1234));
        Assert.AreEqual("changed", changed.Description);
        CollectionAssert.AreEqual(info.Picture, changed.Picture);
        Assert.AreSame(appliedLimits, fixture.Client.LastOptionsPatch);
        Assert.AreEqual(0, runtimeUpdates);

        scanned = Rescanned(0);
        fixture.Write(""); // Remove roots and restore the default unlimited speed.
        Assert.IsTrue(await fixture.Watcher.ReloadAsync());
        Assert.AreEqual(int.MaxValue, fixture.Client.LastOptionsPatch!.MaximumUploadSpeed);
        info = await sharing.Adapter.ResolveUserInfoAsync("peer", new IPEndPoint(IPAddress.Loopback, 1234));
        Assert.IsFalse(info.HasPicture);
        await scanned;
        Assert.AreEqual(0, sharing.Catalogs.CurrentMetadata!.FileCount);
        Assert.AreEqual(DaemonFeatureState.Disabled, sharing.GetSharingState().State);

        fixture.Write("share-rescan-interval = 1h");
        Assert.IsTrue(await fixture.Watcher.ReloadAsync());
        Assert.IsTrue(fixture.Supervisor.GetStatus().Configuration!.RestartRequired);
        fixture.Write("username = different\nverbose = true");
        Assert.IsTrue(await fixture.Watcher.ReloadAsync());
        Assert.IsTrue(fixture.Supervisor.GetStatus().Configuration!.RestartRequired);
    }

    [TestMethod]
    public async Task UsernameBlocksReloadWithoutRestartingTheRuntime()
    {
        await using var fixture = new Fixture("upload-blocked-user = First\nprivate-message-blocked-user = First", []);
        await fixture.StartRuntimeAsync();
        var policy = fixture.Restrictions;
        Assert.IsTrue(policy.IsUploadUsernameBlocked("First"));
        Assert.IsTrue(policy.IsPrivateMessageBlocked("First"));
        var publishedCounts = new List<int>();
        fixture.Supervisor.Runtime.Sharing!.StateChanged += (state, _) => publishedCounts.Add(state.UploadBlockedUsernameCount);
        fixture.Write("upload-blocked-user = Upload\nupload-blocked-user = + Other\nprivate-message-blocked-user = Message");
        Assert.IsTrue(await fixture.Watcher.ReloadAsync());
        Assert.AreSame(policy, fixture.Restrictions);
        Assert.AreEqual(2, publishedCounts[^1]);
        Assert.IsFalse(fixture.Supervisor.GetStatus().Configuration!.RestartRequired);
        Assert.IsFalse(policy.IsUploadUsernameBlocked("First"));
        Assert.IsFalse(policy.IsPrivateMessageBlocked("First"));
        Assert.IsTrue(policy.IsUploadUsernameBlocked("Upload"));
        Assert.IsFalse(policy.IsPrivateMessageBlocked("Upload"));
        Assert.IsTrue(policy.IsPrivateMessageBlocked("Message"));
        Assert.IsFalse(policy.IsPrivateMessageBlocked("message"));
        fixture.Write("");
        Assert.IsTrue(await fixture.Watcher.ReloadAsync());
        Assert.IsFalse(policy.IsUploadUsernameBlocked("Upload"));
        Assert.IsFalse(policy.IsPrivateMessageBlocked("Message"));
        Assert.AreEqual(0, publishedCounts[^1]);
        Assert.IsFalse(fixture.Supervisor.GetStatus().Configuration!.RestartRequired);
    }

    [TestMethod]
    public async Task ReloadRejectsInvalidEditsAndReportsRestart()
    {
        const string initial = "pref-format = mp3\nserver-port = 5030\nupload-blocked-user = blocked";
        await using var fixture = new Fixture(initial, ["--pref-min-bitrate", "192"]);
        await fixture.StartRuntimeAsync();
        Assert.IsTrue(await fixture.Watcher.ReloadAsync());
        fixture.Write("pref-format = flac\npref-min-bitrate = 320\nserver-port = 5031\n" +
            "[lossless]\npref-format = wav\n[interactive]\nprofile-cond = interactive\npref-format = flac");
        Assert.IsTrue(await fixture.Watcher.ReloadAsync());
        var settings = fixture.Settings();
        CollectionAssert.AreEqual(new[] { "flac" }, settings.Search!.PreferredCond!.Formats!.Replace!.ToArray());
        Assert.AreEqual(192, settings.Search.PreferredCond.MinBitrate);
        Assert.IsTrue(fixture.Supervisor.GetStatus().Configuration!.RestartRequired);
        Assert.AreEqual(2, fixture.Supervisor.Submissions.GetProfiles().Count);
        Assert.IsFalse(fixture.Restrictions.IsUploadUsernameBlocked("blocked"));

        foreach (string bad in new[] { "pref-format = ogg\nserver-port = 70000", "[broken]\nprofile-cond = (album &&", "upload-blocked-ip = nonsense" })
        {
            fixture.Write(bad);
            Assert.IsFalse(await fixture.Watcher.ReloadAsync());
            Assert.IsTrue(fixture.Supervisor.GetStatus().Configuration!.ReloadFailed);
            Assert.IsFalse(string.IsNullOrWhiteSpace(fixture.Supervisor.GetStatus().Configuration!.Error));
            CollectionAssert.AreEqual(new[] { "flac" }, fixture.Settings().Search!.PreferredCond!.Formats!.Replace!.ToArray());
        }
        const string invalidValue = "blah";
        fixture.Write($"pref-format = ogg\nserver-port = {invalidValue}");
        Assert.IsFalse(await fixture.Watcher.ReloadAsync());
        var failure = fixture.Supervisor.GetStatus().Configuration!;
        Assert.AreEqual(2, failure.ErrorLine);
        Assert.IsFalse(string.IsNullOrWhiteSpace(failure.Error));
        Assert.IsTrue(failure.Error!.Contains(invalidValue, StringComparison.Ordinal));
        File.Delete(fixture.Path);
        Assert.AreEqual(System.IO.Path.GetDirectoryName(fixture.Path), ConfigManager.Load(fixture.Path).ConfigDir);
        Assert.IsFalse(await fixture.Watcher.ReloadAsync());
        Assert.IsNull(fixture.Supervisor.GetStatus().Configuration!.ErrorLine);
        fixture.Write(initial);
        Assert.IsTrue(await fixture.Watcher.ReloadAsync());
        Assert.IsFalse(fixture.Supervisor.GetStatus().Configuration!.RestartRequired);
        Assert.IsFalse(fixture.Supervisor.GetStatus().Configuration!.ReloadFailed);
        CollectionAssert.AreEqual(new[] { "mp3" }, fixture.Settings().Search!.PreferredCond!.Formats!.Replace!.ToArray());
        fixture.Write("pref-format = bad\nbroken");
        Assert.IsFalse(await fixture.Watcher.ReloadAsync());
        fixture.Write(initial); // Reverting to the last applied text clears failure too.
        Assert.IsTrue(await fixture.Watcher.ReloadAsync());
        Assert.IsFalse(fixture.Supervisor.GetStatus().Configuration!.ReloadFailed);
    }

    [TestMethod]
    public async Task WatchesAtomicReplacementAndCanBeDisabledAtStartup()
    {
        await using (var fixture = new Fixture("pref-format = mp3", []))
        {
            var first = fixture.Log.NextReload();
            await fixture.Watcher.StartAsync(CancellationToken.None);
            // Seen by the watch, or by the check made once watching begins.
            fixture.Write("pref-format = ogg");
            await first.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsTrue(fixture.Supervisor.GetStatus().Configuration!.Watching);
            var next = fixture.Log.NextReload();
            File.WriteAllText(fixture.Path + ".new", "pref-format = flac");
            File.Move(fixture.Path + ".new", fixture.Path, overwrite: true);
            await next.WaitAsync(TimeSpan.FromSeconds(5));
            CollectionAssert.AreEqual(new[] { "flac" }, fixture.Settings().Search!.PreferredCond!.Formats!.Replace!.ToArray());
        }
        foreach (string[] args in new[] { new[] { "--no-config-watch" }, Array.Empty<string>() })
        {
            await using var fixture = new Fixture((args.Length == 0 ? "no-config-watch = true\n" : "") + "pref-format = mp3", args);
            await fixture.Watcher.StartAsync(CancellationToken.None);
            fixture.Write("pref-format = flac");
            Assert.IsFalse(fixture.Supervisor.GetStatus().Configuration!.Watching);
            CollectionAssert.AreEqual(new[] { "mp3" }, fixture.Settings().Search!.PreferredCond!.Formats!.Replace!.ToArray());
            if (!OperatingSystem.IsWindows())
            {
                var reloaded = fixture.Log.NextReload();
                fixture.Watcher.RequestReload();
                await reloaded.WaitAsync(TimeSpan.FromSeconds(5));
                CollectionAssert.AreEqual(new[] { "flac" }, fixture.Settings().Search!.PreferredCond!.Formats!.Replace!.ToArray());
            }
        }
    }

    [TestMethod]
    public async Task SharesRemovedWhileStoppedAreNoLongerListedAfterAStart()
    {
        await using var fixture = new Fixture("", []);
        string data = System.IO.Path.GetDirectoryName(fixture.Path)!;
        string root = Directory.CreateDirectory(System.IO.Path.Combine(data, "library")).FullName;
        File.WriteAllText(System.IO.Path.Combine(root, "shared.txt"), "testing");
        await using (var earlier = new ShareCatalogManager(System.IO.Path.Combine(data, "sharing")))
        {
            await earlier.InitializeAsync();
            var settings = new SharingSettings
            {
                Roots = [new ShareRootSettings { LocalPath = root, Alias = "library", EffectiveAlias = "library" }],
            };
            Assert.AreEqual(1, (await new ShareScanCoordinator(earlier).ScanAsync(settings, settings.CatalogFingerprint())).FilesIndexed);
        }

        await fixture.StartRuntimeAsync();
        SharingRuntime sharing = fixture.Supervisor.Runtime.Sharing!;
        var emptied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Observe(SharingStateDto state)
        {
            if (state.Catalog.GenerationId is not null && state.Catalog.FileCount == 0) emptied.TrySetResult();
        }
        sharing.StateChanged += (state, _) => Observe(state);
        Observe(sharing.GetSharingState());
        await emptied.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"sockseek-reload-{Guid.NewGuid():N}", "sockseek.conf");
        public EngineSupervisor Supervisor { get; }
        public PeerRestrictionPolicy Restrictions => Supervisor.Runtime.SoulseekRuntime!.Restrictions;
        public DaemonConfigWatcher Watcher { get; }
        public ServerOptions ServerOptions { get; }
        public ReloadLog Log { get; } = new();
        public MockSoulseekClient Client { get; } = new([]);
        private readonly CancellationTokenSource lifetime = new();
        private Task? runtime;

        public string StoredPath => System.IO.Path.Combine(System.IO.Path.GetDirectoryName(Path)!, StoredSettings.FileName);
        public SettingDto Setting(string name) => Watcher.Read().Settings.Single(setting => setting.Name == name);
        public Task<DaemonSettingsDto> Store(string name, string? text = null, string[]? items = null, bool unset = false)
            => Watcher.UpdateAsync(new([new(name, text, items, unset)]), CancellationToken.None);

        public Fixture(string text, string[] args, string? stored = null)
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
            if (stored != null) File.WriteAllText(StoredPath, stored);
            Write(text);
            var file = ConfigManager.Load(Path);
            var invocation = ConfigManager.ParseInvocation(args);
            var configuration = StoredSettings.Resolve(file, invocation, StoredSettings.Read(StoredPath));
            var configured = configuration.Daemon.CreateServerOptions(configuration.Engine, configuration.Merged, invocation);
            configured.ClientFactory = _ => Client;
            configured.Persistence.Enabled = false;
            configured.Persistence.DataDirectory = System.IO.Path.GetDirectoryName(Path)!;
            var options = Options.Create(configured);
            ServerOptions = options.Value;
            Supervisor = new EngineSupervisor(options, null, null, retireTerminalWorkflows: true);
            Watcher = new(configuration, StoredPath, invocation, Supervisor, Log);
        }
        public void Write(string text) => File.WriteAllText(Path, text);
        public async Task StartRuntimeAsync()
        {
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            runtime = Supervisor.RunAsync(lifetime.Token, () => ready.TrySetResult());
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        public DownloadSettingsPatchDto Settings() => Supervisor.Submissions.ResolveEffectiveSettings(
            new(new SearchJobDraftDto("fixture"),
                new SubmissionOptionsDto(ProfileContext: new Dictionary<string, bool> { ["interactive"] = false }))).Settings.Values;
        public async ValueTask DisposeAsync()
        {
            await Watcher.StopAsync(CancellationToken.None);
            Watcher.Dispose();
            lifetime.Cancel();
            if (runtime is not null)
            {
                try { await runtime; }
                catch (OperationCanceledException) { }
            }
            lifetime.Dispose();
            Supervisor.Dispose();
            Directory.Delete(System.IO.Path.GetDirectoryName(Path)!, recursive: true);
        }
    }

    // Await the actual reload notification, never poll or sleep in watcher tests.
    private sealed class ReloadLog : ILogger<DaemonConfigWatcher>
    {
        private TaskCompletionSource? next;
        public Task NextReload()
        {
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Interlocked.Exchange(ref next, completion);
            return completion.Task;
        }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (eventId.Id == 5010) Interlocked.Exchange(ref next, null)?.TrySetResult();
        }
    }
}
