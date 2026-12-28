using System.Reflection;

namespace Sockseek.Api;

/// <summary>
/// Every <see cref="ApiErrorDto.Code"/> the daemon sends. Programs act on the
/// code; the message is for people and may change. New codes may be added.
/// </summary>
public static class ApiErrorCodes
{
    // Any endpoint, by status, when nothing more specific applies.
    /// <summary>400: the request is malformed or a value in it is invalid.</summary>
    public const string InvalidRequest = "invalid-request";
    /// <summary>401: no valid API key or session.</summary>
    public const string AuthenticationRequired = "authentication-required";
    /// <summary>403: the credentials do not allow this.</summary>
    public const string Forbidden = "forbidden";
    /// <summary>404: no such resource or endpoint.</summary>
    public const string NotFound = "not-found";
    /// <summary>405: the endpoint does not accept this method.</summary>
    public const string MethodNotAllowed = "method-not-allowed";
    /// <summary>409: the request conflicts with the resource's current state.</summary>
    public const string Conflict = "conflict";
    /// <summary>413: the request body is too large.</summary>
    public const string RequestTooLarge = "request-too-large";
    /// <summary>415: the request body has an unsupported content type.</summary>
    public const string UnsupportedMediaType = "unsupported-media-type";
    /// <summary>429: too many requests; retry later.</summary>
    public const string RateLimited = "rate-limited";
    /// <summary>500: the daemon failed unexpectedly.</summary>
    public const string InternalError = "internal-error";
    /// <summary>503: the feature is not available right now.</summary>
    public const string Unavailable = "unavailable";
    /// <summary>Another status, with no more specific code.</summary>
    public const string RequestFailed = "request-failed";

    // Shared.
    /// <summary>An idempotency key was already used for a different request.</summary>
    public const string IdempotencyConflict = "idempotency-conflict";
    /// <summary>The feature is switched off on this daemon.</summary>
    public const string FeatureUnavailable = "feature-unavailable";
    /// <summary>Daemon persistence, which this needs, is not available.</summary>
    public const string HistoryUnavailable = "history-unavailable";
    /// <summary>The Soulseek session is not available.</summary>
    public const string SoulseekUnavailable = "soulseek-unavailable";
    /// <summary>A username is missing or invalid.</summary>
    public const string InvalidUsername = "invalid-username";
    /// <summary>A paging cursor is invalid or belongs to other data.</summary>
    public const string InvalidCursor = "invalid-cursor";
    /// <summary>A name format uses an unknown variable.</summary>
    public const string InvalidNameFormatVariable = "invalid-name-format-variable";

    // Authentication.
    /// <summary>The username or password is wrong.</summary>
    public const string InvalidCredentials = "invalid-credentials";
    /// <summary>Too many login attempts.</summary>
    public const string LoginRateLimited = "login-rate-limited";
    /// <summary>The request's origin does not match this server.</summary>
    public const string OriginRejected = "origin-rejected";
    /// <summary>Sign-in is off, and the daemon does not answer to the host name of the request.</summary>
    public const string HostRejected = "host-rejected";
    /// <summary>A browser request lacks a valid anti-forgery token.</summary>
    public const string AntiforgeryRejected = "antiforgery-rejected";
    /// <summary>An API key name is invalid.</summary>
    public const string InvalidKeyName = "invalid-key-name";
    /// <summary>API keys cannot be managed without daemon persistence.</summary>
    public const string KeyStoreUnavailable = "key-store-unavailable";

    // Server and settings.
    /// <summary>This daemon has no editable settings.</summary>
    public const string SettingsUnavailable = "settings-unavailable";
    /// <summary>The daemon's settings policy does not allow remote settings.</summary>
    public const string SettingsDisabled = "settings-disabled";
    /// <summary>A settings change is invalid.</summary>
    public const string InvalidSettings = "invalid-settings";
    /// <summary>Settings were stored but could not be applied.</summary>
    public const string SettingsNotApplied = "settings-not-applied";
    /// <summary>The daemon cannot restart in place.</summary>
    public const string RestartUnavailable = "restart-unavailable";
    /// <summary>Logging in to Soulseek failed.</summary>
    public const string SoulseekLoginFailed = "soulseek-login-failed";

    // Jobs, previews and inputs.
    /// <summary>The job cannot be cancelled now.</summary>
    public const string JobNotCancellable = "job-not-cancellable";
    /// <summary>The job is not a finished automatic download.</summary>
    public const string NotAFinishedDownload = "not-a-finished-download";
    /// <summary>The job cannot run again now: its wishlist is still checking it, or has nothing to search for.</summary>
    public const string JobNotRerun = "job-not-rerun";
    /// <summary>The folder download has nothing to retry.</summary>
    public const string DirectoryNotRetryable = "directory-not-retryable";
    /// <summary>The job is not downloading a candidate it could leave for the next one.</summary>
    public const string NoCandidateToLeave = "no-candidate-to-leave";
    /// <summary>The submission has jobs that have not finished.</summary>
    public const string SubmissionNotFinished = "submission-not-finished";
    /// <summary>The job does not accept this selection.</summary>
    public const string SelectionNotAccepted = "selection-not-accepted";
    /// <summary>A preview request is invalid.</summary>
    public const string InvalidPreviewRequest = "invalid-preview-request";
    /// <summary>The preview does not exist or has expired.</summary>
    public const string PreviewNotFound = "preview-not-found";
    /// <summary>The preview changed or was already committed.</summary>
    public const string PreviewConflict = "preview-conflict";
    /// <summary>The preview failed.</summary>
    public const string PreviewUnavailable = "preview-unavailable";
    /// <summary>An uploaded input id is invalid.</summary>
    public const string InvalidArtifactId = "invalid-artifact-id";
    /// <summary>An uploaded input is missing, expired or could not be stored.</summary>
    public const string ArtifactUnavailable = "artifact-unavailable";

    // Search views.
    /// <summary>A search view request is invalid.</summary>
    public const string InvalidSearchViewRequest = "invalid-search-view-request";
    /// <summary>The search view does not exist or has expired.</summary>
    public const string SearchViewNotFound = "search-view-not-found";
    /// <summary>The search view's revision no longer matches the request.</summary>
    public const string SearchViewConflict = "search-view-conflict";

    // User browsing and profiles.
    /// <summary>The browse has not finished.</summary>
    public const string BrowseNotReady = "browse-not-ready";
    /// <summary>The browse has expired; start a new one.</summary>
    public const string BrowseExpired = "browse-expired";
    /// <summary>The browse failed.</summary>
    public const string BrowseFailed = "browse-failed";
    /// <summary>The Soulseek connection was lost during the browse.</summary>
    public const string ConnectionLost = "connection-lost";
    /// <summary>The peer could not be reached.</summary>
    public const string PeerUnreachable = "peer-unreachable";
    /// <summary>The peer did not answer in time.</summary>
    public const string PeerTimeout = "peer-timeout";
    /// <summary>The peer's answer could not be received or stored.</summary>
    public const string PeerIoFailed = "peer-io-failed";
    /// <summary>The peer's answer was invalid.</summary>
    public const string PeerResponseInvalid = "peer-response-invalid";
    /// <summary>A share selection is invalid.</summary>
    public const string InvalidSelection = "invalid-selection";
    /// <summary>A download option for files from peer shares is invalid.</summary>
    public const string InvalidRemoteTransferOption = "invalid-remote-transfer-option";
    /// <summary>The share folder does not exist.</summary>
    public const string DirectoryNotFound = "directory-not-found";
    /// <summary>The user has no profile picture available.</summary>
    public const string PictureUnavailable = "picture-unavailable";
    /// <summary>The user is not in the history.</summary>
    public const string UserHistoryEntryNotFound = "user-history-entry-not-found";

    // Transfers.
    /// <summary>The transfer does not exist.</summary>
    public const string TransferNotFound = "transfer-not-found";
    /// <summary>The transfer can no longer be cancelled.</summary>
    public const string TransferNotCancellable = "transfer-not-cancellable";
    /// <summary>The transfer has not ended.</summary>
    public const string TransferNotFinished = "transfer-not-finished";
    /// <summary>The transfer cannot be retried.</summary>
    public const string TransferNotRetryable = "transfer-not-retryable";
    /// <summary>Transfers are not available right now.</summary>
    public const string TransfersUnavailable = "transfers-unavailable";

    // Sharing.
    /// <summary>Sharing is not available right now.</summary>
    public const string SharingUnavailable = "sharing-unavailable";
    /// <summary>No share folders are configured.</summary>
    public const string SharingNotConfigured = "sharing-not-configured";
    /// <summary>The shares changed since this catalog was read.</summary>
    public const string ShareCatalogChanged = "share-catalog-changed";
    /// <summary>The scan does not exist.</summary>
    public const string ScanNotFound = "scan-not-found";
    /// <summary>The scan can no longer be cancelled.</summary>
    public const string ScanNotCancellable = "scan-not-cancellable";
    /// <summary>A scan could not be started.</summary>
    public const string ScanUnavailable = "scan-unavailable";

    // Search suggestions.
    /// <summary>Search suggestions are switched off.</summary>
    public const string CompletionsDisabled = "completions-disabled";
    /// <summary>An artist picture request names no artist.</summary>
    public const string InvalidArtist = "invalid-artist";
    /// <summary>The cover or picture is not available.</summary>
    public const string CoverUnavailable = "cover-unavailable";
    /// <summary>The published suggestion index is not available.</summary>
    public const string IndexUnavailable = "index-unavailable";

    /// <summary>All codes, in declaration order.</summary>
    public static IReadOnlyList<string> All { get; } = typeof(ApiErrorCodes)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Where(field => field.IsLiteral)
        .Select(field => (string)field.GetRawConstantValue()!)
        .ToArray();
}
