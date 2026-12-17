using System.Text.Json.Serialization;

namespace Sockseek.Api;

[JsonConverter(typeof(JsonStringEnumConverter<UserPresenceState>))]
public enum UserPresenceState
{
    Online,
    Away,
    Offline,
    Checking,
    Unavailable,
    Disconnected,
    Unknown,
}

[JsonConverter(typeof(JsonStringEnumConverter<ResourceSectionState>))]
public enum ResourceSectionState
{
    Available,
    Unavailable,
    TimedOut,
    /// <summary>Still being requested; only in a partial profile.</summary>
    Pending,
}

public sealed record UserProfileSectionDto(
    ResourceSectionState State,
    string? Reason);

/// <summary>Live server status. Offline is confirmed by Soulseek; disconnected
/// and unavailable must never be presented as a peer being offline.</summary>
public sealed record UserPresenceDto(string Username, UserPresenceState State);

public sealed record UserPictureRefDto(
    string Url,
    string MediaType,
    int ByteLength,
    string ETag);

public sealed record UserProfileDto(
    string Username,
    bool UploadAccessBlocked,
    bool PrivateMessagesBlocked,
    UserProfileSectionDto Info,
    UserProfileSectionDto Statistics,
    UserProfileSectionDto PictureSection,
    string? Description,
    long? SharedFileCount,
    long? SharedDirectoryCount,
    long? AverageUploadSpeed,
    int? UploadCount,
    int? UploadSlots,
    int? QueueLength,
    bool? HasFreeUploadSlot,
    UserPictureRefDto? Picture,
    DateTimeOffset ObservedAtUtc);

/// <summary>A user opened by name, as the user search suggests them again.</summary>
public sealed record UserHistoryEntryDto(string Username, DateTimeOffset OpenedAtUtc);
