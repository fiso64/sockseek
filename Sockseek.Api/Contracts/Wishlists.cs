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
    /// <summary>Nothing found yet, or a source not read yet or with items still looked for.</summary>
    Waiting,
    /// <summary>Results were found and wait to be chosen from.</summary>
    Found,
    /// <summary>Downloaded. A source is so while everything it lists is downloaded or excluded, and is read again all the same.</summary>
    Fulfilled,
}

/// <summary>
/// A wishlist's own settings. Options are what each item starts from; an item's
/// own settings apply over them.
/// </summary>
/// <param name="Automatic">Check items on the Soulseek server's wishlist interval. Off checks only on request.</param>
/// <param name="SearchOnAdd">Search for an item as soon as it is added or changed. Off leaves it for the next check.</param>
/// <param name="ExportPath">
/// A file on the daemon's machine kept up to date with the notes and everything still wanted, as a
/// list file. An existing file that is not such an export is refused, never overwritten.
/// </param>
public sealed record WishlistSettingsDto(
    string Name,
    WishlistFoundAction OnFound = WishlistFoundAction.Download,
    bool Automatic = true,
    bool SearchOnAdd = true,
    IReadOnlyList<string>? ProfileNames = null,
    DownloadSettingsPatchDto? DownloadSettings = null,
    string? ExportPath = null);

/// <param name="ItemCount">The items added to the wishlist: songs, albums and sources, not what a source lists.</param>
/// <param name="WaitingCount">Songs and albums still wanted and not found or downloaded yet. A source counts as those it lists that are not excluded, and as one until it is read.</param>
/// <param name="Notes">Free text kept with the wishlist. Nothing in it is searched for.</param>
/// <param name="ExportError">Why the export could not be written the last time. Null while it is up to date.</param>
public sealed record WishlistDto(
    Guid WishlistId,
    WishlistSettingsDto Settings,
    DateTimeOffset CreatedAtUtc,
    int ItemCount,
    int WaitingCount,
    int NewCount,
    string Notes = "",
    string? ExportError = null);

public sealed record WishlistNotesRequestDto([property: JsonRequired] string Notes);

/// <summary>
/// What an item asks for: a job draft and its own profiles. The draft is a song, an album, or a
/// source such as a playlist link, a list file or an artist. A source is read for its songs and
/// albums, which are items of their own under it, and read again once a day.
/// </summary>
public sealed record WishlistItemRequestDto(
    JobDraftDto Job,
    IReadOnlyList<string>? ProfileNames = null);

/// <summary>An item to add, or what an item is changed to.</summary>
/// <param name="Review">
/// For a source: a preview of it and what was chosen there. The item excludes exactly what the
/// choice leaves out, and that stays so when the source is read again.
/// </param>
/// <param name="NewOnly">
/// For a source: only what is new from now on is wanted. What it lists so far is excluded, and so is what later
/// reads find that came out before today, as far as the source gives release dates. False ends that, and left out
/// it stays as it is. A review says itself what of its rows is excluded.
/// </param>
public sealed record SaveWishlistItemRequestDto(
    WishlistItemRequestDto Item,
    WishlistReviewDto? Review = null,
    bool? NewOnly = null);

/// <summary>A job preview and the selection made in it, as a preview is committed with.</summary>
public sealed record WishlistReviewDto(
    [property: JsonRequired] Guid PreviewId,
    [property: JsonRequired] long Revision,
    RefSelectionExpressionDto Selection,
    IReadOnlyList<JobPreviewSelectionOverrideDto>? SubtreeOverrides = null);

/// <param name="Job">
/// The run the item shows: its latest download, or the search entry holding its
/// results; for a source, a read that failed. Null when nothing was found and there is nothing to open.
/// </param>
/// <param name="Title">For a source, the name its last read gave it: a playlist's or an artist's.</param>
/// <param name="ParentItemId">The source this song or album belongs to, when it is one a source lists.</param>
/// <param name="Excluded">Listed by its source but not wanted: it is neither searched for nor counted.</param>
/// <param name="MemberCount">For a source, the songs and albums it lists that are wanted. Zero until it is read.</param>
/// <param name="WaitingMemberCount">How many of those are not downloaded yet.</param>
/// <param name="ExcludedMemberCount">How many it lists that are excluded.</param>
/// <param name="RunningMemberCount">How many it lists that are being checked now, those waiting for their turn among them.</param>
/// <param name="NewSince">For a source wanted for what is new only, the day that was chosen. What it lists later but came out before is excluded.</param>
/// <param name="Checking">A check is running now.</param>
/// <param name="SourceSettings">For a song or album of a source, the settings the source gives it alone, such as the conditions of its line in a list file. Its request holds only what was changed over those.</param>
/// <param name="Edited">For a song or album of a source, whether it was changed: it no longer asks for all that the source says of it.</param>
/// <param name="HasNews">Found or downloaded since it was last opened. A source has news while anything it lists does.</param>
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
    Guid? ParentItemId = null,
    bool Excluded = false,
    int MemberCount = 0,
    int WaitingMemberCount = 0,
    int ExcludedMemberCount = 0,
    string? Title = null,
    DateOnly? NewSince = null,
    int RunningMemberCount = 0,
    DownloadSettingsPatchDto? SourceSettings = null,
    bool Edited = false);

public sealed record MoveWishlistItemRequestDto([property: JsonRequired] Guid WishlistId);

/// <summary>How many checks a run request started.</summary>
public sealed record RunWishlistResponseDto(int Started);

/// <summary>Replicated with daemon state; a changed revision means wishlists or their items changed.</summary>
public sealed record WishlistsStateDto(long Revision, int NewCount);

/// <param name="DeleteFiles">Also delete the files the job downloaded.</param>
/// <param name="SearchAgain">Off gives the download up. A wishlist's song or album is then excluded, or removed when it was added by itself.</param>
/// <param name="Edited">What to search for instead: the job's rerun draft, changed. A song or an album.</param>
/// <param name="ExcludePeer">Off lets it come from the same peer again, for a download that is not wrong but no longer there.</param>
public sealed record WrongDownloadRequestDto(bool DeleteFiles = false, bool SearchAgain = true, JobRerunDraftDto? Edited = null,
    bool ExcludePeer = true);

/// <summary>What was deleted, and the new search if there is one.</summary>
/// <param name="Job">The job now searching again. Null when no new search was asked for.</param>
/// <param name="BannedUsername">The peer the download came from, excluded for the new search.</param>
/// <param name="WishlistItemId">The wishlist item the job was run for. It follows the new search, or was given up.</param>
public sealed record WrongDownloadResponseDto(
    JobSummaryDto? Job,
    string? BannedUsername,
    int DeletedFileCount,
    Guid? WishlistId = null,
    Guid? WishlistItemId = null);
