using Sockseek.Api;
using System.Collections.Concurrent;
using Sockseek.Core.Jobs;
using Sockseek.Core.Models;
using Sockseek.Core.Services;
using Sockseek.Core.Settings;
using Soulseek;

namespace Tests.Unit;

[TestClass]
public class SettingsResolutionTests
{
    [TestMethod]
    public void GroupProjection_UsesBackendDefaultsWithoutOverwritingTheRequestedThreshold()
    {
        var settings = new DownloadSettings();
        var job = new SearchJob(new AlbumQuery { Artist = "Artist", Album = "Album" }) { Config = settings };
        job.Session.AddResponse(Response("one-source", "Artist", "mp3"));
        Assert.IsEmpty(job.GetAlbumGroups(settings.Search).Items);
        settings.DefaultMinGroupShares = 1;
        Assert.HasCount(1, job.GetAlbumGroups(settings.Search).Items);
        Assert.IsNull(settings.Search.MinGroupShares);
    }

    [TestMethod]
    public void AutomaticIndexWriting_UsesInputDefaultsAndExplicitChoices()
    {
        var settings = new DownloadSettings();
        var queue = new JobList();
        Assert.IsFalse(JobPreparer.WillWriteIndex(settings, queue.EnablesIndexByDefault || queue.Jobs.Any(job => job.EnablesIndexByDefault)));
        queue.Add(new SongJob(new SongQuery()) { EnablesIndexByDefault = true });
        Assert.IsTrue(JobPreparer.WillWriteIndex(settings, queue.EnablesIndexByDefault || queue.Jobs.Any(job => job.EnablesIndexByDefault)));
        queue.Clear();
        settings.Output.IndexFilePath = "index.csv";
        Assert.IsTrue(JobPreparer.WillWriteIndex(settings, queue.EnablesIndexByDefault || queue.Jobs.Any(job => job.EnablesIndexByDefault)));
        settings.Output.WriteIndex = false;
        Assert.IsFalse(JobPreparer.WillWriteIndex(settings, queue.EnablesIndexByDefault || queue.Jobs.Any(job => job.EnablesIndexByDefault)));
        settings.Output.IndexFilePath = null;
        settings.Output.WriteIndex = true;
        Assert.IsTrue(JobPreparer.WillWriteIndex(settings, queue.EnablesIndexByDefault || queue.Jobs.Any(job => job.EnablesIndexByDefault)));
        settings.Output.WriteIndex = null;
        Assert.IsFalse(JobPreparer.WillWriteIndex(settings, queue.EnablesIndexByDefault || queue.Jobs.Any(job => job.EnablesIndexByDefault)));
    }

    [TestMethod]
    public void ResolvingDependentValues_DoesNotOverwriteRequestedValues()
    {
        var settings = new DownloadSettings();
        settings.Search.IgnoreOn = 1;
        settings.Search.DownrankOn = 5;
        settings.YouTube.DeletedOnly = true;
        SettingsNormalizer.NormalizeDownloadPaths(settings);
        Assert.AreEqual(1, settings.Search.IgnoreOn);
        Assert.AreEqual(5, settings.Search.EffectiveIgnoreOn);
        settings.Search.DownrankOn = 0;
        Assert.AreEqual(1, settings.Search.EffectiveIgnoreOn);
        Assert.IsFalse(settings.YouTube.GetDeleted);
        Assert.IsTrue(settings.YouTube.DeletedOnly);
    }

    private static SearchResponse Response(string user, string artist, string format)
        => new(user, 1, true, 100, 0,
        [
            TestHelpers.CreateSlFile($@"Music\{artist}\Album\Track.{format}", bitrate: 128, length: 180),
        ]);
}
