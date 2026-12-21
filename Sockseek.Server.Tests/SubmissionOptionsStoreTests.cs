using Sockseek.Api;
using Sockseek.Core.Jobs;
using Sockseek.Core.Settings;

namespace Sockseek.Server.Tests;

[TestClass]
public sealed class SubmissionOptionsStoreTests
{
    private static SearchJob Job(string query, Guid workflowId, Guid? submissionId)
    {
        var job = new SearchJob(query) { WorkflowId = workflowId };
        if (submissionId is { } id) job.AssignSubmission(workflowId, id);
        return job;
    }

    private static SubmissionOptionsDto Options(string? folder = null, int? stale = null) => new(OutputParentDir: folder,
        DownloadSettings: stale is null ? null : new(Search: new SearchSettingsPatchDto(MaxStaleTime: stale)));

    [TestMethod]
    public void SubmissionKeepsItsProfilesAcrossReloadWhileNewWorkUsesNewProfiles()
    {
        static ProfileJobSettingsResolver Profiles(int value) => new(null, new ProfileCatalog
        {
            DefaultProfile = new SettingsProfile { Download = new SettingsPatch([new("Search.MaxStaleTime", value)]) },
        }, [], null);
        Guid workflowId = Guid.NewGuid();
        var old = new SubmissionOptionsJobSettingsResolver(Profiles(17));
        var existing = Job("existing", workflowId, Guid.NewGuid());
        old.SetSubmissionOptions(existing.SubmissionId!.Value, null);
        var updated = new SubmissionOptionsJobSettingsResolver(Profiles(23), old.Options);
        var added = Job("new", workflowId, Guid.NewGuid());
        updated.SetSubmissionOptions(added.SubmissionId!.Value, null);
        var followUp = Job("follow-up", workflowId, null);
        updated.SetJobOptions(followUp.Id, null);
        var inherited = new DownloadSettings();

        // The running engine can retain its original resolver; what is stored
        // carries the profiles chosen at admission.
        foreach (var resolver in new[] { old, updated })
        {
            Assert.AreEqual(17, resolver.Resolve(inherited, existing).Search.MaxStaleTime);
            Assert.AreEqual(23, resolver.Resolve(inherited, added).Search.MaxStaleTime);
            Assert.AreEqual(23, resolver.Resolve(inherited, followUp).Search.MaxStaleTime);
        }
        Assert.AreEqual(23, updated.ResolveDetailed(new SearchJob("draft"), null).Settings.Search.MaxStaleTime);
        old.Retire([existing.SubmissionId!.Value], [existing.Id]);
        Assert.AreEqual(23, updated.Resolve(inherited, existing).Search.MaxStaleTime);
    }

    [TestMethod]
    public void JobOptionsComposeOverThoseOfTheSubmission()
    {
        var store = new SubmissionOptionsStore();
        var job = Job("query", Guid.NewGuid(), Guid.NewGuid());
        store.SetSubmissionOptions(job.SubmissionId!.Value, new SubmissionOptionsDto(
            OutputParentDir: "submission-output",
            ProfileNames: ["music"],
            ProfileContext: new Dictionary<string, bool> { ["interactive"] = true },
            DownloadSettings: new DownloadSettingsPatchDto(
                Search: new SearchSettingsPatchDto(NoBrowseFolder: true))));
        store.SetJobOptions(job.Id, new SubmissionOptionsDto(
            ProfileContext: new Dictionary<string, bool> { ["interactive"] = false },
            DownloadSettings: new DownloadSettingsPatchDto(
                Search: new SearchSettingsPatchDto(MaxStaleTime: 17))));

        SubmissionOptionsDto? effective = store.GetOptions(job);

        Assert.IsNotNull(effective);
        CollectionAssert.AreEqual(new[] { "music" }, effective.ProfileNames?.ToArray());
        Assert.AreEqual("submission-output", effective.OutputParentDir);
        Assert.AreEqual(false, effective.ProfileContext?["interactive"]);
        Assert.AreEqual(true, effective.DownloadSettings?.Search?.NoBrowseFolder);
        Assert.AreEqual(17, effective.DownloadSettings?.Search?.MaxStaleTime);
    }

    [TestMethod]
    public void SubmissionsOfOneWorkflowShareNeitherOptionsNorTheirLifetime()
    {
        var resolver = new SubmissionOptionsJobSettingsResolver(new ProfileJobSettingsResolver(
            null, ProfileCatalog.Empty, [], null));
        Guid workflowId = Guid.NewGuid();
        var first = Job("first", workflowId, Guid.NewGuid());
        var second = Job("second", workflowId, Guid.NewGuid());
        var plain = Job("plain", workflowId, Guid.NewGuid());
        var followUp = Job("follow-up", workflowId, null);
        resolver.SetSubmissionOptions(first.SubmissionId!.Value, Options("first-output", 17));
        resolver.SetSubmissionOptions(second.SubmissionId!.Value, Options("second-output", 23));
        resolver.SetSubmissionOptions(plain.SubmissionId!.Value, null);
        resolver.SetJobOptions(first.Id, Options("item-output"));
        resolver.SetJobOptions(followUp.Id, Options("picked-output"));
        var inherited = new DownloadSettings();
        int unchanged = inherited.Search.MaxStaleTime;

        void AssertSettings(SearchJob job, string? folder, int stale)
        {
            DownloadSettings settings = resolver.Resolve(inherited, job);
            Assert.AreEqual((folder, stale), (settings.Output.ParentDir, settings.Search.MaxStaleTime), job.QueryText);
            // Whoever reads settings may change them without changing the next ones.
            settings.Output.ParentDir = "edited-copy";
            settings.Search.MaxStaleTime = 99;
        }
        for (int read = 0; read < 2; read++)
        {
            AssertSettings(first, "item-output", 17);
            AssertSettings(second, "second-output", 23);
            AssertSettings(plain, inherited.Output.ParentDir, unchanged);
            AssertSettings(followUp, "picked-output", unchanged);
        }

        resolver.Retire([first.SubmissionId!.Value], [first.Id]);
        AssertSettings(first, inherited.Output.ParentDir, unchanged);
        AssertSettings(second, "second-output", 23);
        resolver.Retire([second.SubmissionId!.Value, plain.SubmissionId!.Value], [second.Id, followUp.Id]);
        Assert.AreEqual((0, 0), resolver.Options.RetainedStateCounts);
    }
}
