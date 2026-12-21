using System.Text.Json.Serialization;

namespace Sockseek.Api;

/// <summary>One exact file at a peer.</summary>
/// <param name="Username">The peer that shares the file.</param>
/// <param name="Filename">The file's full path as the peer shares it, with backslashes.</param>
/// <param name="Size">In bytes.</param>
/// <param name="Extension">As the peer reports it, so it may be missing or start with a dot.</param>
/// <param name="Bitrate">In kbit/s.</param>
/// <param name="BitDepth">In bits.</param>
/// <param name="SampleRate">In Hz.</param>
/// <param name="Length">In seconds.</param>
public sealed record PeerFileTargetDto(
    string Username,
    string Filename,
    long? Size,
    string? Extension,
    int? Bitrate = null,
    int? BitDepth = null,
    int? SampleRate = null,
    int? Length = null);

/// <summary>A file at a peer, with what was known about the peer when it was seen.</summary>
public sealed record PeerFileDto(PeerFileTargetDto Target, PeerInfoDto Peer);

/// <summary>One page of a list. NextCursor is opaque and null on the last page.</summary>
public sealed record PageDto<T>(
    IReadOnlyList<T> Items,
    string? NextCursor);

/// <summary>Defaults shared by the server and its clients.</summary>
public static class ServerProtocol
{
    /// <summary>Default collection size for flat items; callers may request more.</summary>
    public const int DefaultPageSize = 500;

    /// <summary>Default collection size for items with nested presentation data.</summary>
    public const int DefaultNestedPageSize = 80;

    /// <summary>Default collection size for job and search history rows.</summary>
    public const int DefaultJobPageSize = 160;
}

/// <summary>
/// Error response body for rejected API requests.
/// </summary>
/// <param name="Error">What went wrong, for people. The wording may change.</param>
/// <param name="Code">What went wrong, for programs: one of <see cref="ApiErrorCodes"/>.</param>
public sealed record ApiErrorDto(
    string Error,
    string Code);

/// <summary>
/// Peer state attached to a search response or folder result.
/// </summary>
/// <param name="UploadSpeed">The upload speed the peer advertises, in bytes per second.</param>
/// <param name="QueueLength">How many files wait in the peer's upload queue.</param>
/// <param name="ObservedAtUtc">When this was seen.</param>
public sealed record PeerInfoDto(
    bool? HasFreeUploadSlot = null,
    int? UploadSpeed = null,
    int? QueueLength = null,
    DateTimeOffset? ObservedAtUtc = null);

/// <summary>
/// Presentation-safe facts about a file leaf. This is not a remote identity;
/// resource-specific DTOs retain their own references.
/// </summary>
/// <param name="Name">The file's name without its folders.</param>
/// <param name="Size">In bytes.</param>
/// <param name="Extension">As the peer reports it, so it may be missing or start with a dot.</param>
/// <param name="Bitrate">In kbit/s.</param>
/// <param name="BitDepth">In bits.</param>
/// <param name="SampleRate">In Hz.</param>
/// <param name="Length">In seconds.</param>
public sealed record FileMetadataDto(
    string Name,
    long Size,
    string? Extension,
    int? Bitrate,
    int? BitDepth,
    int? SampleRate,
    int? Length);

/// <summary>Only selects the refs listed; AllExcept selects everything else.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<RefSelectionMode>))]
public enum RefSelectionMode
{
    Only,
    AllExcept,
}

/// <summary>
/// Client-owned selection over stable refs from one immutable resource revision.
/// Refs are included for Only and excluded for AllExcept.
/// </summary>
public sealed record RefSelectionExpressionDto(
    RefSelectionMode Mode,
    IReadOnlyList<string> Refs);

/// <summary>A counted reason, with an optional explanation for this group of entries.</summary>
public sealed record ReasonCountDto(string Reason, long Count, string? Message = null);
