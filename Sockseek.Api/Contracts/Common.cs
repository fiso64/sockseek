using System.Text.Json.Serialization;

namespace Sockseek.Api;

public sealed record PeerFileTargetDto(
    string Username,
    string Filename,
    long? Size,
    string? Extension,
    int? BitRate = null,
    int? BitDepth = null,
    int? SampleRate = null,
    int? Length = null,
    IReadOnlyList<FileAttributeDto>? Attributes = null);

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
public sealed record ApiErrorDto(
    string Error,
    string? Code = null);

/// <summary>
/// Peer state attached to a search response or folder result.
/// </summary>
public sealed record PeerInfoDto(
    string Username,
    bool? HasFreeUploadSlot = null,
    int? UploadSpeed = null,
    int? QueueLength = null,
    DateTimeOffset? ObservedAtUtc = null);

/// <summary>
/// Presentation-safe facts about a file leaf. This is not a remote identity;
/// resource-specific DTOs retain their own references.
/// </summary>
public sealed record FileMetadataDto(
    string Name,
    long Size,
    string? Extension,
    int? BitRate,
    int? BitDepth,
    int? SampleRate,
    int? Length,
    IReadOnlyList<FileAttributeDto>? Attributes = null);

/// <summary>
/// Soulseek file attribute pair.
/// </summary>
public sealed record FileAttributeDto(
    string Type,
    int Value);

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
