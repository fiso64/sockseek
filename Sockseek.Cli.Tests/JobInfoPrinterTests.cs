using Sockseek.Api;
using Sockseek.Cli;

namespace Tests.Cli;

[TestClass]
public sealed class JobInfoPrinterTests
{
    [TestMethod]
    public void SourceDetailFromSharedProjectionPrintsInJobInfo()
    {
        using var writer = new StringWriter();
        using (Printing.RedirectOutput(writer))
        {
            var song = TestJobSummary.Create(ServerJobKind.Song);
            JobInfoPrinter.Print(new JobDetailDto(
                song with { Display = song.Display with { SourceDetail = "List item 2" } },
                new SongJobPayloadDto(
                    new SongQueryDto(),
                    null,
                    new FileDownloadStateDto(null, 0, null, null),
                    Resolved: new(
                        new PeerFileTargetDto("peer", "song.mp3", null, null, BitRate: -1, SampleRate: -1,
                            Length: int.MinValue),
                        new PeerInfoDto("peer"))), 0), []);
        }

        StringAssert.Contains(writer.ToString(), "  Source            List item 2");
        Assert.IsFalse(writer.ToString().Contains("Attributes", StringComparison.Ordinal));
    }

}
