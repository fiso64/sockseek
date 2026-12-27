using System.Text.Json.Serialization;

namespace Sockseek.Api;

/// <summary>What to suggest while a search is typed.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SearchCompletionKind>))]
public enum SearchCompletionKind { Album, Track, Artist }

/// <param name="NextOffset">Where the next page starts, when there are more.</param>
public sealed record SearchCompletionPageDto(IReadOnlyList<SearchCompletionDto> Items, int? NextOffset);

/// <summary>An album, track or artist suggested while typing a search. An artist suggestion has no title.</summary>
/// <param name="Year">The year an album or track first came out, when known.</param>
/// <param name="Album">The album a track first came out on, when known.</param>
/// <param name="Type">An album's MusicBrainz primary type, such as Album, Single or EP, when known.</param>
/// <param name="SecondaryTypes">An album's MusicBrainz secondary types, such as Live or Compilation.</param>
/// <param name="Bootleg">Whether every release of an album is a bootleg.</param>
/// <param name="MinTrackCount">The fewest tracks among the common editions of an album, or of a track's album, when known.</param>
/// <param name="MaxTrackCount">The most tracks among the common editions of an album, or of a track's album, when known.</param>
/// <param name="Length">A track's usual length in seconds, when known.</param>
/// <param name="MinLength">A track's shortest length in seconds among its common recordings, when known.</param>
/// <param name="MaxLength">A track's longest length in seconds among its common recordings, when known.</param>
/// <param name="Disambiguation">What tells an artist apart from others of the same name, when known.</param>
/// <param name="Id">An artist's MusicBrainz ID, when known: always with the index relations.</param>
/// <param name="AlbumArtist">The artist of a track's album, when known. The track's own may differ, such as by its guests.</param>
public sealed record SearchCompletionDto(string Title, string Artist, string? CoverUrl, int? Year = null, string? Album = null,
    string? Type = null, IReadOnlyList<string>? SecondaryTypes = null, bool Bootleg = false,
    int? MinTrackCount = null, int? MaxTrackCount = null, int? Length = null, int? MinLength = null, int? MaxLength = null,
    string? Disambiguation = null, Guid? Id = null, string? AlbumArtist = null);

/// <summary>Search suggestions while they are on: the index they read and its download.</summary>
/// <param name="Covers">Whether album suggestions show covers.</param>
/// <param name="Index">The index chosen, standard or full; null until someone chooses.</param>
/// <param name="Ready">Whether an index is on disk, so suggestions work.</param>
/// <param name="Download">The download under way, or the one that failed last.</param>
public sealed record SearchCompletionsStateDto(bool Covers, string? Index, bool Ready, SearchIndexDownloadDto? Download = null);

/// <param name="ReceivedBytes">Compressed bytes received so far.</param>
/// <param name="TotalBytes">Compressed bytes to receive in all.</param>
/// <param name="Error">Why the download failed; null while it runs.</param>
/// <param name="Unpacking">Whether a downloaded file is being unpacked and checked.</param>
public sealed record SearchIndexDownloadDto(long ReceivedBytes, long TotalBytes, string? Error = null, bool Unpacking = false);

/// <summary>Which albums and tracks belong to which artist, while the daemon keeps that: MusicBrainz artists need it.</summary>
/// <param name="Ready">Whether the relations and the index they refer to are on disk.</param>
/// <param name="Download">The download under way, or the one that failed last.</param>
public sealed record IndexRelationsStateDto(bool Ready, SearchIndexDownloadDto? Download = null);

/// <summary>The index installed in the data directory.</summary>
/// <param name="Index">What is installed: standard, full, or relations for the full index with its relations.</param>
/// <param name="Release">The release the index was built in, named after its MusicBrainz dump's date; null until the daemon has checked the installed files against a release.</param>
/// <param name="RecentRelease">The release of the additions since the index was built; null while there are none.</param>
/// <param name="DiskBytes">Bytes the installed files take on disk.</param>
public sealed record SearchIndexStatusDto(string Index, string? Release, string? RecentRelease, long DiskBytes);

/// <summary>What each index costs, from the latest published index.</summary>
public sealed record SearchIndexSizesDto(SearchIndexSizeDto Standard, SearchIndexSizeDto Full);

/// <param name="DownloadBytes">Bytes to download.</param>
/// <param name="DiskBytes">Bytes on disk once installed.</param>
public sealed record SearchIndexSizeDto(long DownloadBytes, long DiskBytes);
