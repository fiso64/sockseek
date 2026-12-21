using System.Text.Json.Serialization;

namespace Sockseek.Api;

public static class ChatProtocol
{
    public const int LiveMessageTailSize = 100;
}

public sealed record ChatMessageDto(
    Guid MessageId,
    long Sequence,
    ChatTargetKind TargetKind,
    Guid TargetId,
    string Sender,
    ChatMessageDirection Direction,
    string Text,
    DateTimeOffset OccurredAtUtc,
    DateTimeOffset RecordedAtUtc,
    ChatMessageState State,
    string? FailureReason);

public sealed record ConversationSummaryDto(
    Guid ConversationId,
    string Username,
    bool PrivateMessagesBlocked,
    int UnreadCount,
    long LastReadSequence,
    long Revision,
    ChatMessageDto? LastMessage);

public sealed record AvailableRoomDto(
    string Name,
    int UserCount,
    ChatRoomKind Kind,
    bool Owned,
    bool Moderated);

public sealed record AvailableRoomPageDto(
    IReadOnlyList<AvailableRoomDto> Items,
    string? NextCursor,
    DateTimeOffset ObservedAtUtc,
    bool Truncated);

public sealed record ChatRoomSummaryDto(
    Guid RoomId,
    string Name,
    bool Configured,
    bool Remembered,
    bool Desired,
    ChatRoomKind Kind,
    bool Owned,
    bool Moderated,
    ChatRoomJoinPhase Phase,
    string? FailureReason,
    int MemberCount,
    long MemberRevision,
    bool RosterComplete,
    int UnreadCount,
    long LastReadSequence,
    long Revision,
    ChatMessageDto? LastMessage);

/// <summary>Which rooms to list.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ChatRoomFilter>))]
public enum ChatRoomFilter
{
    /// <summary>Rooms kept or joined now, or whose join or leave failed. A left room stays known for its history.</summary>
    Current,
    /// <summary>Rooms the daemon joins by itself.</summary>
    Desired,
    Joined,
    Failed,
    Disconnected,
}

public sealed record RoomMemberDto(
    string Username,
    UserPresenceState Presence,
    bool IsOwner,
    bool IsOperator,
    int UploadSpeed,
    int FileCount,
    int DirectoryCount);

public sealed record RoomMemberPageDto(
    IReadOnlyList<RoomMemberDto> Items,
    string? NextCursor,
    long Revision,
    bool Complete);

public sealed record ChatRoomDetailDto(
    ChatRoomSummaryDto Summary,
    string? Owner,
    IReadOnlyList<string> Operators);

public sealed record UserNotificationDto(
    Guid NotificationId,
    long Sequence,
    UserNotificationKind Kind,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? ReadAtUtc,
    string Actor,
    ChatTargetKind TargetKind,
    Guid TargetId,
    string TargetName,
    Guid SourceMessageId,
    string Preview,
    string ResourcePath);

public sealed record SendPrivateMessageRequestDto(
    Guid MessageId,
    string Username,
    string Text);

public sealed record SendChatMessageRequestDto(
    Guid MessageId,
    string Text);

public sealed record MarkChatReadRequestDto(Guid ThroughMessageId);

public sealed record JoinRoomRequestDto(string RoomName, bool Remember = true);

public sealed record AddRoomMemberRequestDto(string Username);

public sealed record MarkNotificationsReadRequestDto(
    long? ThroughSequence,
    IReadOnlyList<Guid>? Ids);

public sealed record ChatRuntimeStateDto(
    DaemonFeatureState State,
    string? Reason,
    int DesiredRoomCount,
    int JoinedRoomCount,
    int UnreadPrivateMessageCount,
    int UnreadRoomMessageCount,
    long Revision);

public sealed record NotificationSummaryDto(
    int UnreadCount,
    long Revision);

public sealed record ChatTargetDeltaDto(
    ChatTargetKind Kind,
    Guid TargetId,
    ConversationSummaryDto? Conversation = null,
    ChatRoomSummaryDto? Room = null,
    IReadOnlyList<ChatMessageDto>? Messages = null,
    bool ReplaceMessages = false,
    bool? HasEarlierMessages = null,
    bool Removed = false);

public sealed record ChatTargetSnapshotDto(
    ChatTargetKind Kind,
    Guid TargetId,
    ConversationSummaryDto? Conversation,
    ChatRoomSummaryDto? Room,
    IReadOnlyList<ChatMessageDto> Messages,
    bool HasEarlierMessages);

[JsonConverter(typeof(JsonStringEnumConverter<ChatTargetKind>))]
public enum ChatTargetKind
{
    Direct,
    Room,
}

[JsonConverter(typeof(JsonStringEnumConverter<ChatMessageDirection>))]
public enum ChatMessageDirection
{
    Incoming,
    Outgoing,
}

[JsonConverter(typeof(JsonStringEnumConverter<ChatMessageState>))]
public enum ChatMessageState
{
    Received,
    Pending,
    Sent,
    Failed,
    Unknown,
}

[JsonConverter(typeof(JsonStringEnumConverter<ChatRoomKind>))]
public enum ChatRoomKind
{
    Unknown,
    Public,
    Private,
}

[JsonConverter(typeof(JsonStringEnumConverter<ChatRoomJoinPhase>))]
public enum ChatRoomJoinPhase
{
    Disconnected,
    Joining,
    Joined,
    Leaving,
    Failed,
}

[JsonConverter(typeof(JsonStringEnumConverter<UserNotificationKind>))]
public enum UserNotificationKind
{
    PrivateMessage,
    RoomMention,
}
