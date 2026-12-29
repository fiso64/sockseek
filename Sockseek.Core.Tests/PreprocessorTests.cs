using Sockseek.Core.Models;
using Sockseek.Core.Services;
using Sockseek.Core.Settings;

namespace Tests.Core;

[TestClass]
public class PreprocessorTests
{
    [TestMethod]
    public void PreprocessJob_TopLevelSong_AppliesSongPreprocessing()
    {
        var song = new SongJob(new SongQuery
        {
            Artist = "Artist feat. Guest",
            Title = "Song [Live]",
            Album = "Album",
        });

        Preprocessor.PreprocessJob(song, new PreprocessSettings
        {
            RemoveFt = true,
            RemoveBrackets = true,
        });

        Assert.AreEqual("Artist", song.Query.Artist);
        Assert.AreEqual("Song", song.Query.Title);
        Assert.AreEqual("Album", song.Query.Album);
    }

    [TestMethod]
    public void PreprocessJob_GivesUpOnAPatternThatTakesForever()
    {
        var song = new SongJob(new SongQuery { Artist = "Artist", Title = new string('a', 60) + "!" });
        Assert.ThrowsExactly<System.Text.RegularExpressions.RegexMatchTimeoutException>(() => Preprocessor.PreprocessJob(song, new PreprocessSettings
        {
            Regex = [(new RegexFields { Title = "^(a+)+$" }, new RegexFields())],
        }));
    }
}
