using System.Text.Json.Serialization;

namespace Sockseek.Api;

/// <summary>What a wishlist does with an item once peers share it.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<WishlistFoundAction>))]
public enum WishlistFoundAction
{
    /// <summary>Download it, as an automatic download does.</summary>
    Download,
    /// <summary>Only search: keep the results as one search entry per item, to choose from.</summary>
    SearchOnly,
}

[JsonConverter(typeof(JsonStringEnumConverter<WishlistItemState>))]
public enum WishlistItemState
{
    /// <summary>Nothing found yet, or a source with items still missing.</summary>
    Waiting,
    /// <summary>Results were found and wait to be chosen from.</summary>
    Found,
    /// <summary>Downloaded. A source is read again all the same, since it can gain items.</summary>
    Fulfilled,
}

/// <summary>
/// A wishlist's own settings. Options are what each item starts from; an item's
/// own settings apply over them.
/// </summary>
/// <param name="Automatic">Check items on the Soulseek server's wishlist interval. Off checks only on request.</param>
/// <param name="SearchOnAdd">Search for an item as soon as it is added. Off leaves it for the next check.</param>
public sealed record WishlistSettingsDto(
    string Name,
    WishlistFoundAction OnFound = WishlistFoundAction.Download,
    bool Automatic = true,
    bool SearchOnAdd = true,
    IReadOnlyList<string>? ProfileNames = null,
    DownloadSettingsPatchDto? DownloadSettings = null);

/// <param name="ItemCount">Songs and albums wanted. A source counts as those its last read listed, and as one until then.</param>
/// <param name="WaitingCount">How many of them are not found or downloaded yet.</param>
public sealed record WishlistDto(
    Guid WishlistId,
    WishlistSettingsDto Settings,
    DateTimeOffset CreatedAtUtc,
    int ItemCount,
    int WaitingCount,
    int NewCount);

/// <summary>
/// An item is a job draft: a song, an album, or a source such as a playlist
/// link or a list file. Sources are read again once a day.
/// </summary>
public sealed record WishlistItemRequestDto(
    JobDraftDto Job,
    IReadOnlyList<string>? ProfileNames = null);

/// <param name="Job">
/// The run the item shows: its latest download, or the search entry holding its
/// results. Null when nothing was found and there is nothing to open.
/// </param>
/// <param name="Result">For a source, the job list its latest read produced.</param>
/// <param name="Checking">A check is running now.</param>
/// <param name="HasNews">Something was found or downloaded since the wishlist was last looked at.</param>
public sealed record WishlistItemDto(
    Guid ItemId,
    Guid WishlistId,
    WishlistItemRequestDto Request,
    WishlistItemState State,
    bool HasNews,
    bool Checking,
    DateTimeOffset AddedAtUtc,
    DateTimeOffset? LastCheckedAtUtc,
    DateTimeOffset? FoundAtUtc,
    JobSummaryDto? Job = null,
    JobSummaryDto? Result = null);

public sealed record MoveWishlistItemRequestDto([property: JsonRequired] Guid WishlistId);

/// <summary>How many checks a run request started.</summary>
public sealed record RunWishlistResponseDto(int Started);

/// <summary>Replicated with daemon state; a changed revision means wishlists or their items changed.</summary>
public sealed record WishlistsStateDto(long Revision, int NewCount);

/// <param name="DeleteFiles">Also delete the files the job downloaded.</param>
/// <param name="SearchAgain">Off only deletes the files, for a download that is then run again with other options.</param>
public sealed record WrongDownloadRequestDto(bool DeleteFiles = false, bool SearchAgain = true);

/// <param name="Job">The job now searching again. Null when no new search was asked for.</param>
/// <param name="BannedUsername">The peer the download came from, now excluded for this job.</param>
/// <param name="WishlistItemId">The wishlist item this job belongs to, which keeps the exclusion.</param>
public sealed record WrongDownloadResponseDto(
    JobSummaryDto? Job,
    string? BannedUsername,
    int DeletedFileCount,
    Guid? WishlistId = null,
    Guid? WishlistItemId = null);
