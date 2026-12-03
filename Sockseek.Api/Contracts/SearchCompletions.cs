namespace Sockseek.Api;

/// <summary>An album or track suggested while typing a search. Its cover is served by the daemon.</summary>
/// <param name="TrackCount">An album's number of tracks, when known.</param>
/// <param name="LengthSeconds">A track's length, when known.</param>
/// <param name="NextOffset">Where the next page starts, when Deezer has more.</param>
public sealed record SearchCompletionPageDto(IReadOnlyList<SearchCompletionDto> Items, int? NextOffset);

public sealed record SearchCompletionDto(string Title, string Artist, string? CoverUrl, int? TrackCount = null, int? LengthSeconds = null);
