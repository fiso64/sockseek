using System.Text.Json.Serialization;

namespace Sockseek.Api;

[JsonConverter(typeof(JsonStringEnumConverter<UserBrowseState>))]
public enum UserBrowseState
{
    Queued,
    Running,
    Complete,
    Failed,
    Cancelled,
}

[JsonConverter(typeof(JsonStringEnumConverter<UserBrowsePhase>))]
public enum UserBrowsePhase
{
    WaitingForPeer,
    Receiving,
    Indexing,
    Ready,
}

/// <summary>Whether files can be downloaded or the peer has locked them.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ShareVisibility>))]
public enum ShareVisibility
{
    Public,
    Locked,
    Mixed,
}

public sealed record StartUserBrowseRequestDto(bool Refresh = false);

public sealed record UserBrowseDto(
    Guid BrowseId,
    string Username,
    UserBrowseState State,
    UserBrowsePhase Phase,
    long CompressedBytesReceived,
    long? CompressedBytesExpected,
    long DirectoryCount,
    long FileCount,
    long TotalFileBytes,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc,
    DateTimeOffset? ExpiresAtUtc,
    ApiErrorDto? Failure,
    long Revision,
    long UnreadableFileCount = 0);

public sealed record BrowseDirectoryEntryDto(
    long DirectoryId,
    long? ParentId,
    string Name,
    string DisplayPath,
    ShareVisibility Visibility,
    bool IsSynthetic,
    long DirectDirectoryCount,
    long DirectFileCount,
    long RecursiveFileCount,
    long RecursiveFileBytes,
    long LockedDescendantCount,
    bool HasChildren,
    long? TotalRecursiveFileCount = null,
    long? TotalRecursiveFileBytes = null);

/// <param name="InvalidName">
/// The peer listed a name that cannot be told apart from a path elsewhere, such
/// as one holding a backslash. The file is shown but cannot be downloaded.
/// </param>
public sealed record BrowseFileEntryDto(
    long FileId,
    long DirectoryId,
    ShareVisibility Visibility,
    FileMetadataDto File,
    bool InvalidName = false);

[JsonConverter(typeof(JsonStringEnumConverter<BrowseSearchEntryKind>))]
public enum BrowseSearchEntryKind
{
    Directory,
    File,
}

/// <summary>
/// One flat mixed-search row. <see cref="EntryId"/> is a directory ref for a
/// directory row and a file ref for a file row. <see cref="DisplayPath"/>
/// supplies bounded ancestor context without recursively embedding a tree.
/// </summary>
public sealed record BrowseSearchEntryDto(
    BrowseSearchEntryKind Kind,
    long EntryId,
    long DirectoryId,
    long? ParentDirectoryId,
    string Name,
    string DisplayPath,
    ShareVisibility Visibility,
    long PublicMatchingFileCount,
    long PublicMatchingBytes,
    long LockedMatchingFileCount,
    long LockedMatchingBytes,
    long? Size,
    string? Extension,
    int? Bitrate,
    int? BitDepth,
    int? SampleRate,
    int? Length,
    long? PublicSubtreeFileCount = null,
    long? PublicSubtreeBytes = null,
    long? TotalSubtreeFileCount = null,
    long? TotalSubtreeBytes = null,
    bool InvalidName = false);

/// <summary>
/// A cursor page over one immutable browse revision. Totals describe the whole
/// filtered artifact and are therefore independent of the current page.
/// </summary>
public sealed record BrowseSearchPageDto(
    Guid BrowseId,
    long BrowseRevision,
    string Query,
    IReadOnlyList<BrowseSearchEntryDto> Items,
    long PublicMatchingFileCount,
    long PublicMatchingBytes,
    long LockedMatchingFileCount,
    long LockedMatchingBytes,
    string? NextCursor)
{
    public long MatchingFileCount
        => checked(PublicMatchingFileCount + LockedMatchingFileCount);

    public long MatchingBytes
        => PublicMatchingBytes > long.MaxValue - LockedMatchingBytes
            ? long.MaxValue
            : PublicMatchingBytes + LockedMatchingBytes;
}

[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(UserShareDirectorySelectionDto), "Directory")]
[JsonDerivedType(typeof(UserShareFileSelectionDto), "File")]
public abstract record UserShareSelectionDto;

public sealed record UserShareDirectorySelectionDto(long DirectoryId)
    : UserShareSelectionDto;

public sealed record UserShareFileSelectionDto(long FileId)
    : UserShareSelectionDto;

public sealed record StartUserShareDownloadsRequestDto(
    Guid IdempotencyKey,
    IReadOnlyList<UserShareSelectionDto> Selections,
    SubmissionOptionsDto? Options = null,
    IReadOnlyList<long>? ExcludedFileIds = null,
    IReadOnlyList<long>? ExcludedDirectoryIds = null);

public sealed record UserShareResolutionSummaryDto(
    int CanonicalDirectoryRoots,
    int StandaloneFiles,
    long TotalPublicFiles,
    long TotalPublicBytes,
    int RedundantSelectionsRemoved,
    long LockedBranchesSkipped,
    string OutputParent);

public sealed record StartUserShareDownloadsResponseDto(
    JobSummaryDto Workflow,
    UserShareResolutionSummaryDto Resolution);
