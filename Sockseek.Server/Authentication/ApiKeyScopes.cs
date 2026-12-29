using System.Collections;
using System.Reflection;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.SignalR;
using Sockseek.Api;
using Sockseek.Core;
using Sockseek.Core.Extractors;
using Sockseek.Core.Settings;

namespace Sockseek.Server.Authentication;

/// <summary>The scopes of which an API key needs one. Where this is missing, it needs full access.</summary>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class NeedsScopeAttribute(params ApiKeyScope[] scopes) : Attribute
{
    public IReadOnlyList<ApiKeyScope> Scopes => scopes;
}

/// <summary>What the scopes of an API key open, what may be asked with them and what the answers leave out.</summary>
/// <remarks>
/// <see cref="ApiKeyScope.Manual"/> needs no list of what a key started: nothing it can read names a job, view
/// or transfer of anyone else, and their IDs cannot be guessed.
/// </remarks>
internal static class ApiKeyScopes
{
    private const string ScopesClaim = "sockseek:scopes";
    private static readonly NeedsScopeAttribute FullOnly = new(ApiKeyScope.Full);

    public static ClaimsPrincipal Mark(ClaimsPrincipal key, IReadOnlyList<ApiKeyScope> scopes)
    {
        ((ClaimsIdentity)key.Identity!).AddClaim(new Claim(ScopesClaim, string.Join(',', scopes)));
        return key;
    }

    /// <summary>Whoever does not use a key, such as a signed-in browser, may do everything.</summary>
    public static bool Has(ClaimsPrincipal user, ApiKeyScope scope)
    {
        if (user.Identity?.AuthenticationType != AuthSetup.ApiKeyScheme) return true;
        var scopes = (user.FindFirstValue(ScopesClaim) ?? "").Split(',');
        return scopes.Contains(nameof(ApiKeyScope.Full)) || scopes.Contains(scope.ToString())
            || scope == ApiKeyScope.Manual && scopes.Contains(nameof(ApiKeyScope.Downloads));
    }

    /// <summary>
    /// Opens endpoints to keys with one of the scopes. The one set on an endpoint itself replaces that of its group.
    /// What <see cref="ApiKeyScope.Manual"/> opens may only tell about what the caller names by ID.
    /// </summary>
    public static T ForKeys<T>(this T endpoints, params ApiKeyScope[] scopes) where T : IEndpointConventionBuilder
        => endpoints.WithMetadata(new NeedsScopeAttribute(scopes));

    public static T ForAnyKey<T>(this T endpoints) where T : IEndpointConventionBuilder
        => endpoints.ForKeys(Enum.GetValues<ApiKeyScope>());

    public static NeedsScopeAttribute Needed(IEnumerable<object>? metadata)
        => metadata?.OfType<NeedsScopeAttribute>().LastOrDefault() ?? FullOnly;

    /// <summary>The policy of every endpoint.</summary>
    public static bool Admits(AuthorizationHandlerContext context) => context.Resource switch
    {
        // Nothing of ours is there: routing answers with 404 or 405.
        HttpContext http when http.GetEndpoint() is not RouteEndpoint => true,
        HttpContext http => Admits(context.User, http.GetEndpoint()!.Metadata),
        // SignalR asks only about some methods of the hub. Its filter checks all of them.
        HubInvocationContext => true,
        _ => Has(context.User, ApiKeyScope.Full),
    };

    public static bool Admits(ClaimsPrincipal user, IEnumerable<object> metadata)
        => Needed(metadata).Scopes.Any(scope => Has(user, scope));

    public static string DescribeRefusal(IEnumerable<object>? metadata) => Needed(metadata).Scopes switch
    {
        [ApiKeyScope.Full] => "Access denied. An API key needs full access.",
        [.., ApiKeyScope.Full] => "Access denied.",
        var scopes => $"Access denied. An API key needs the scope {string.Join(" or ", scopes)}.",
    };

    public static IResult Refuse(string reason)
        => Results.Json(new ApiErrorDto(reason, ApiErrorCodes.Forbidden), statusCode: StatusCodes.Status403Forbidden);

    /// <summary>Checks what a key sends to an endpoint that is open to it, and trims the answer.</summary>
    public static async ValueTask<object?> FilterAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var user = context.HttpContext.User;
        if (Has(user, ApiKeyScope.Full)) return await next(context);
        bool downloads = Has(user, ApiKeyScope.Downloads);
        foreach (object part in context.Arguments.SelectMany(Parts))
            if (((downloads ? null : ManualRefusal(part)) ?? Refusal(part)) is { } reason) return Refuse(reason);
        object? result = WithoutHidden(await next(context));
        if (!downloads) result = WithoutPrivate(result);
        return Has(user, ApiKeyScope.Chat) ? result : WithoutChat(result);
    }

    /// <summary>A request and everything in it, so that settings are found wherever a request holds them.</summary>
    private static IEnumerable<object> Parts(object? value) => value switch
    {
        null or string => [],
        IDictionary map => Parts(map.Values),
        IEnumerable items => items.Cast<object?>().SelectMany(Parts),
        _ when value.GetType() is { IsEnum: false } type && type.Assembly == typeof(ApiErrorDto).Assembly
            => type.GetProperties(BindingFlags.Instance | BindingFlags.Public).SelectMany(property => Parts(property.GetValue(value))).Prepend(value),
        _ => [],
    };

    // Compared with empty ones, so that settings added later are refused too.
    private static string? ManualRefusal(object part) => part switch
    {
        JobDraftDto and not (SearchJobDraftDto or TrackSearchJobDraftDto or AlbumSearchJobDraftDto)
            => "This API key can only submit Search, TrackSearch and AlbumSearch jobs.",
        SubmissionOptionsDto options when options with { DownloadSettings = null } != new SubmissionOptionsDto() => OnlySearchSettings,
        DownloadSettingsPatchDto settings when settings with { Search = null } != new DownloadSettingsPatchDto() => OnlySearchSettings,
        CreateSearchViewRequestDto { ProfileNames: not null } => OnlySearchSettings,
        _ => null,
    };

    private const string OnlySearchSettings = "This API key can only set search settings.";

    /// <summary>What reaches past the download folder: commands, files anywhere on the daemon's machine, and the sources themselves.</summary>
    private static string? Refusal(object part) => part switch
    {
        DownloadSettingsPatchDto settings => DownloadSettingsPatchDtoMapper.ToCore(settings).Operations
            .Select(Refusal).FirstOrDefault(reason => reason is not null),
        WishlistSettingsDto { ExportPath: not null } => "This API key can't set an export file. That needs full access.",
        SubmissionOptionsDto { OutputParentDir: { } path } when LeavesFolder(path, orIsBlank: true) => OnlyInFolder("output-dir"),
        ExtractJobDraftDto { ArtifactId: not null } => "This API key can only send a file as inputText.",
        ExtractJobDraftDto { InputText: { } text, InputType: not ServerInputType.CSV } when ListExtractor.InputsOf(text).Any(NamesFile) => NoFiles,
        ExtractJobDraftDto { InputText: null, Input: { Length: > 0 } input } source
            when source.InputType is ServerInputType.CSV or ServerInputType.List || NamesFile(input) => NoFiles,
        _ => null,
    };

    private static string? Refusal(SettingChange change) => (change.Path, change.Value?.ToString()) switch
    {
        ("Output.OnComplete", _) => NeedsFull("on-complete"),
        ("YtDlp.YtdlpArgument", _) => NeedsFull("yt-dlp-argument"),
        ("Bandcamp.HtmlFromFile", _) => NeedsFull("from-html"),
        ("Extraction.Input", _) => NeedsFull("an input in the settings"),
        // It edits list files and Spotify playlists, also those of a profile or wishlist that the key only uses.
        ("Extraction.RemoveTracksFromSource", "True") => NeedsFull("remove-from-source"),
        ("Output.ParentDir", { } path) when LeavesFolder(path, orIsBlank: true) => OnlyInFolder("output-dir"),
        ("Output.M3uFilePath", { } path) when LeavesFolder(path) => OnlyInFolder("playlist-path"),
        ("Output.IndexFilePath", { } path) when LeavesFolder(path) => OnlyInFolder("index-path"),
        ("Output.IncompleteAlbumAction.Path", { } path) when LeavesFolder(path) => OnlyInFolder("incomplete-album-action"),
        _ => null,
    };

    private static readonly HashSet<string> Credentials = [.. SettingsSchema.For(typeof(DownloadSettings)).Options
        .Where(option => option.Secret).Select(option => option.MemberPath).OfType<string>()];

    /// <summary>What answers leave out of stored settings, and saving a wishlist keeps.</summary>
    private static bool IsHidden(SettingChange change) => Refusal(change) is not null || Credentials.Contains(change.Path);

    private static DownloadSettingsPatchDto? Shown(DownloadSettingsPatchDto? settings)
        => DownloadSettingsPatchDtoMapper.Where(settings, change => !IsHidden(change));

    /// <summary>What is saved over stored settings. A key was not shown some of those, so they stay unless it sets them anew.</summary>
    public static DownloadSettingsPatchDto? KeepHidden(ClaimsPrincipal user, DownloadSettingsPatchDto? sent, DownloadSettingsPatchDto? stored)
        => Has(user, ApiKeyScope.Full) ? sent
            : DownloadSettingsPatchDtoMapper.Combine(DownloadSettingsPatchDtoMapper.Where(stored, IsHidden), sent);

    /// <inheritdoc cref="KeepHidden(ClaimsPrincipal, DownloadSettingsPatchDto?, DownloadSettingsPatchDto?)"/>
    public static WishlistSettingsDto KeepHidden(ClaimsPrincipal user, WishlistSettingsDto sent, WishlistSettingsDto stored) => sent with
    {
        DownloadSettings = KeepHidden(user, sent.DownloadSettings, stored.DownloadSettings),
        ExportPath = Has(user, ApiKeyScope.Full) ? sent.ExportPath : stored.ExportPath,
    };

    private static object? WithoutHidden(object? result) => (result as IValueHttpResult)?.Value switch
    {
        WishlistDto wishlist => Replace(result, WithoutHidden(wishlist)),
        IReadOnlyList<WishlistDto> wishlists => Replace<IReadOnlyList<WishlistDto>>(result, [.. wishlists.Select(WithoutHidden)]),
        WishlistItemDto item => Replace(result, WithoutHidden(item)),
        IReadOnlyList<WishlistItemDto> items => Replace<IReadOnlyList<WishlistItemDto>>(result, [.. items.Select(WithoutHidden)]),
        JobRerunDraftDto draft => Replace(result, draft with { DownloadSettings = Shown(draft.DownloadSettings) }),
        _ => result,
    };

    private static IResult Replace<T>(object? result, T value) => result switch
    {
        Created<T> created => TypedResults.Created(created.Location, value),
        Accepted<T> accepted => TypedResults.Accepted(accepted.Location, value),
        _ => Results.Json(value, statusCode: (result as IStatusCodeHttpResult)?.StatusCode),
    };

    // The error names the file.
    private static WishlistDto WithoutHidden(WishlistDto wishlist) => wishlist with
    {
        Settings = wishlist.Settings with { DownloadSettings = Shown(wishlist.Settings.DownloadSettings), ExportPath = null },
        ExportError = null,
    };

    private static WishlistItemDto WithoutHidden(WishlistItemDto item) => item with
    {
        Request = item.Request with { Job = item.Request.Job with { DownloadSettings = Shown(item.Request.Job.DownloadSettings) } },
        SourceSettings = Shown(item.SourceSettings),
    };

    private static string NeedsFull(string option) => $"This API key can't set {option}. That needs full access, or a profile on the daemon that sets it.";
    private static string OnlyInFolder(string option) => $"This API key can only set {option} to a relative path inside the download folder.";
    private const string NoFiles = "This API key can't read files on the daemon's machine.";

    // A blank folder is the one the daemon was started in; a blank file is none.
    private static bool LeavesFolder(string path, bool orIsBlank = false)
        => string.IsNullOrWhiteSpace(path) ? orIsBlank
            : !Utils.IsRelativePath(path) || path.Split('/', '\\').Any(name => name.Trim() == "..");

    private static bool NamesFile(string input)
        => !input.IsInternetUrl() && (CsvExtractor.InputMatches(input) || !Utils.IsRelativePath(input));

    private static object? WithoutPrivate(object? result) => (result as IValueHttpResult)?.Value switch
    {
        JobSummaryDto job => Replace(result, WithoutPrivate(job)),
        IReadOnlyList<JobSummaryDto> jobs => Replace<IReadOnlyList<JobSummaryDto>>(result, [.. jobs.Select(WithoutPrivate)]),
        // Local paths, which the payload has too, also tell of files that were there before: a pick beside one gets a numbered name.
        JobDetailDto job => Replace(result, new JobDetailDto(WithoutPrivate(job.Summary), Payload: null, job.ChildCount, job.SourceJobAvailable)),
        TransferTimelinePageDto page => Replace(result, page with { Items = [.. page.Items.Select(WithoutPrivate)], ReadPosition = null }),
        _ => result,
    };

    // Failure messages can hold local paths; the reason stays. The number counts the jobs of everyone.
    private static JobSummaryDto WithoutPrivate(JobSummaryDto job) => job with
    {
        Display = job.Display with { DisplayId = 0, AppliedProfiles = [] },
        Lifecycle = job.Lifecycle with { FailureMessage = null, HasFailureDetail = false },
    };

    private static TransferStateDto WithoutPrivate(TransferStateDto transfer)
        => transfer with { Status = transfer.Status with { LocalPath = null, FailureMessage = null } };

    private static object? WithoutChat(object? result)
        => (result as IValueHttpResult)?.Value is StateSnapshotDto { Daemon: { } daemon } snapshot
            ? Results.Json(snapshot with { Daemon = WithoutChat(daemon) }) : result;

    public static DaemonStateDto WithoutChat(DaemonStateDto daemon) => daemon with
    {
        Chat = daemon.Chat with { DesiredRoomCount = 0, JoinedRoomCount = 0, UnreadPrivateMessageCount = 0, UnreadRoomMessageCount = 0 },
        Notifications = daemon.Notifications with { UnreadCount = 0 },
    };
}
