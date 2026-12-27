using Sockseek.Api;
using Sockseek.Core.Settings;

namespace Sockseek.Core.Extractors;

/// <summary>
/// What is known of an artist's releases without asking anyone: a daemon's installed
/// artist index. MusicBrainz artist links are read from it.
/// </summary>
public interface IArtistCatalogue
{
    /// <returns>Null when the catalogue does not know the artist.</returns>
    /// <exception cref="InvalidOperationException">The catalogue is not installed or not ready; the message says what to do.</exception>
    Task<ArtistReleases?> ReadAsync(Guid artistId, ArtistReleasesRequest request, CancellationToken cancellationToken = default);
}

/// <param name="Tracks">The artist's songs, each once, in place of their albums.</param>
/// <param name="Appearances">
/// Also the releases of others that hold a song of the artist's found on none of their own.
/// Songs include these always: a song is the artist's wherever it came out.
/// </param>
public sealed record ArtistReleasesRequest(bool Tracks = false, bool Appearances = false)
{
    /// <summary>The types of releases to list. Someone else's compilation is always one of them: that is what most appearances are.</summary>
    public IReadOnlyCollection<ArtistReleaseType> Types { get; init; } = new ExtractionSettings().ReleaseTypes;
}

/// <summary>Best known first, then what came out since the index was built, newest first. Albums are set for an album request, tracks for a track request.</summary>
public sealed record ArtistReleases(string Name, IReadOnlyList<CatalogueAlbum> Albums, IReadOnlyList<CatalogueTrack> Tracks);

/// <param name="Artist">As credited, or null for a release of various artists, which is searched for by title.</param>
/// <param name="Date">When it first came out, as YYYYMMDD with 00 for an unknown month or day; null where even the year is unknown.</param>
/// <param name="MinTracks">The fewest and most tracks its usual editions have.</param>
public sealed record CatalogueAlbum(string? Artist, string Title, int? Date, int? MinTracks, int? MaxTracks);

/// <param name="Date">When it first came out, as YYYYMMDD with 00 for an unknown month or day; null where even the year is unknown.</param>
public sealed record CatalogueTrack(string Artist, string Title, string? Album, int? Date, int? LengthSeconds);
