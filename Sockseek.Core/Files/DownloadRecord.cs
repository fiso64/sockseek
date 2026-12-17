using Sockseek.Core.Jobs;

namespace Sockseek.Core.Services;

/// <summary>
/// What makes a song or an album the same one wherever it is asked for: a song is its
/// artist and title, an album its artist and name, compared without case. One without a
/// name has no identity.
/// </summary>
public static class DownloadIdentity
{
    public static string? Song(string? artist, string? title) => Key("song", artist, title);

    public static string? Album(string? artist, string? album) => Key("album", artist, album);

    public static string? Of(Job job) => job switch
    {
        SongJob song => Song(song.Query.Artist, song.Query.Title),
        AlbumJob album => Album(album.Query.Artist, album.Query.Album),
        _ => null,
    };

    public static string Part(string? text) => (text ?? "").Trim().ToLowerInvariant();

    private static string? Key(string kind, string? artist, string? name)
        => Part(name).Length == 0 ? null : $"{kind}\n{Part(artist)}\n{Part(name)}";
}

/// <summary>A song or album a server downloaded, as its record keeps it.</summary>
/// <param name="Key">Its <see cref="DownloadIdentity"/>.</param>
/// <param name="Artist">The artist as the download asked for it.</param>
/// <param name="Name">The song's title or the album's name, as the download asked for it.</param>
/// <param name="Uri">The source link or ID the request carried, when it had one.</param>
/// <param name="Path">The file of a song or the folder of an album, when it was downloaded.</param>
/// <param name="Username">The peer it came from, when it came from one.</param>
public sealed record RecordedDownload(string Key, string Artist, string Name, string? Uri, string Path,
    string? Username, Guid JobId, DateTimeOffset DownloadedAt);

/// <summary>
/// A server's record of the songs and albums it has downloaded, whatever asked for them.
/// Skip checks ask it before a list's own index. Neither call throws: a record that cannot
/// be read holds nothing, and one that cannot be written loses that download.
/// </summary>
public interface IDownloadRecord
{
    /// <summary>The recorded downloads among these identities, by identity.</summary>
    ValueTask<IReadOnlyDictionary<string, RecordedDownload>> FindAsync(IReadOnlyCollection<string> keys, CancellationToken cancellationToken);

    /// <summary>Records a finished download, in place of an earlier one of the same identity.</summary>
    void Add(RecordedDownload download);
}
