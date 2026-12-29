using Sockseek.Api;
using Sockseek.Core.UserProfiles;
using Sockseek.Persistence.Users;
using Sockseek.Server.Persistence;

namespace Sockseek.Server.UserProfiles;

internal static class UserProfileEndpoints
{
    public static void Map(IEndpointRouteBuilder app)
    {
        app.MapGet("/api/users/{username}/profile", GetProfileAsync)
            .WithName("getUserProfile")
            .MapErrors(Failure)
            .WithTags("User Browsing")
            .WithSummary("Gets a composite remote Soulseek user profile.")
            .WithDescription("With `partial`, the server's statistics are returned as soon as they arrive, and the sections still requested from the peer are `Pending`.")
            .Produces<UserProfileDto>()
            .Produces<ApiErrorDto>(StatusCodes.Status400BadRequest)
            .Produces<ApiErrorDto>(StatusCodes.Status503ServiceUnavailable);

        app.MapGet("/api/users/{username}/presence", GetPresenceAsync)
            .WithName("getUserPresence")
            .MapErrors(Failure)
            .WithTags("User Browsing")
            .WithSummary("Observes a peer's presence without fetching profile details.")
            .Produces<UserPresenceDto>()
            .Produces<ApiErrorDto>(StatusCodes.Status400BadRequest)
            .Produces<ApiErrorDto>(StatusCodes.Status503ServiceUnavailable);

        app.MapGet("/api/users/history", async (PersistenceCoordinator persistence, CancellationToken ct) =>
                (await History(persistence).ReadAsync(ct)).Select(entry => new UserHistoryEntryDto(entry.Username, entry.OpenedAt)).ToArray())
            .WithName("listUserHistory")
            .WithTags("User Browsing")
            .WithSummary("Lists the users opened by name, newest first.")
            .WithDescription($"The history keeps the last {UserHistoryStore.Capacity} users.")
            .Produces<UserHistoryEntryDto[]>();

        app.MapPut("/api/users/history/{username}", async (string username, PersistenceCoordinator persistence, TimeProvider time, CancellationToken ct) =>
            {
                if (string.IsNullOrWhiteSpace(username) || username.Length > MaxUsernameLength)
                    return Results.BadRequest(new ApiErrorDto("Enter a username.", ApiErrorCodes.InvalidUsername));
                await History(persistence).RecordAsync(username, time.GetUtcNow(), ct);
                return Results.NoContent();
            })
            .WithName("addUserToHistory")
            .WithTags("User Browsing")
            .WithSummary("Records a user opened by name, or moves them to the top of the history.")
            .Produces(StatusCodes.Status204NoContent)
            .Produces<ApiErrorDto>(StatusCodes.Status400BadRequest);

        app.MapDelete("/api/users/history/{username}", async (string username, PersistenceCoordinator persistence, CancellationToken ct) =>
                await History(persistence).RemoveAsync(username, ct) ? Results.NoContent()
                    : Results.NotFound(new ApiErrorDto("That user is not in the history.", ApiErrorCodes.UserHistoryEntryNotFound)))
            .WithName("removeUserFromHistory")
            .WithTags("User Browsing")
            .WithSummary("Removes a user from the history.")
            .Produces(StatusCodes.Status204NoContent)
            .Produces<ApiErrorDto>(StatusCodes.Status404NotFound);

        app.MapGet("/api/server/profile/picture", GetLocalPicture)
            .WithName("getOwnProfilePicture")
            .WithTags("User Browsing")
            .WithSummary("Gets the profile picture this daemon shows to Soulseek peers.")
            .Produces<byte[]>(
                StatusCodes.Status200OK,
                contentType: "image/jpeg",
                additionalContentTypes: ["image/png", "image/gif", "image/webp"])
            .Produces(StatusCodes.Status304NotModified)
            .Produces<ApiErrorDto>(StatusCodes.Status404NotFound);

        app.MapGet("/api/users/{username}/picture", GetPictureAsync)
            .WithName("getUserPicture")
            .MapErrors(Failure)
            .WithTags("User Browsing")
            .WithSummary("Gets a validated remote Soulseek user profile picture.")
            .Produces<byte[]>(
                StatusCodes.Status200OK,
                contentType: "image/jpeg",
                additionalContentTypes: ["image/png", "image/gif", "image/webp"])
            .Produces(StatusCodes.Status304NotModified)
            .Produces<ApiErrorDto>(StatusCodes.Status400BadRequest)
            .Produces<ApiErrorDto>(StatusCodes.Status404NotFound)
            .Produces<ApiErrorDto>(StatusCodes.Status503ServiceUnavailable);
    }

    private static async Task<IResult> GetProfileAsync(
        string username,
        DaemonRuntime runtime,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken,
        bool refresh = false,
        bool partial = false)
    {
        UserProfileService? service = runtime.UserProfiles;
        if (service is null)
        {
            ServerLogMessages.FeatureRequestUnavailable(
                loggerFactory.CreateLogger("Sockseek.Server.UserProfiles.UserProfileEndpoints"),
                "user profiles");
            return Unavailable();
        }
        UserProfileDto profile = await service.GetAsync(
            username,
            refresh,
            cancellationToken,
            partial).ConfigureAwait(false);
        var restrictions = runtime.SoulseekRuntime!.Restrictions;
        return Results.Ok(profile with
        {
            UploadAccessBlocked = restrictions.IsUploadUsernameBlocked(profile.Username),
            PrivateMessagesBlocked = restrictions.IsPrivateMessageBlocked(profile.Username),
        });
    }

    private static async Task<IResult> GetPictureAsync(
        string username,
        HttpRequest request,
        HttpResponse response,
        DaemonRuntime runtime,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        UserProfileService? service = runtime.UserProfiles;
        if (service is null)
        {
            ServerLogMessages.FeatureRequestUnavailable(
                loggerFactory.CreateLogger("Sockseek.Server.UserProfiles.UserProfileEndpoints"),
                "user profiles");
            return Unavailable();
        }
        UserPicture? picture = await service.GetPictureAsync(
            username,
            cancellationToken).ConfigureAwait(false);
        return PictureResult(picture, request, response);
    }

    private static async Task<IResult> GetPresenceAsync(
        string username,
        DaemonRuntime runtime,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        UserPresenceService? service = runtime.UserPresence;
        if (service is null)
        {
            ServerLogMessages.FeatureRequestUnavailable(
                loggerFactory.CreateLogger("Sockseek.Server.UserProfiles.UserProfileEndpoints"),
                "user presence");
            return Unavailable();
        }
        return Results.Ok(await service.GetAsync(
            username, cancellationToken).ConfigureAwait(false));
    }

    private static IResult GetLocalPicture(HttpRequest request, HttpResponse response, DaemonRuntime runtime)
        => PictureResult(runtime.SoulseekRuntime?.LocalProfile.Picture, request, response);

    private static IResult PictureResult(UserPicture? picture, HttpRequest request, HttpResponse response)
    {
        if (picture is null)
        {
            return Results.NotFound(new ApiErrorDto(
                "The user has no available profile picture.",
                ApiErrorCodes.PictureUnavailable));
        }

        response.Headers.ETag = picture.ETag;
        response.Headers.CacheControl = "private, max-age=30, must-revalidate";
        response.Headers.XContentTypeOptions = "nosniff";
        if (MatchesEtag(request.Headers.IfNoneMatch, picture.ETag))
            return Results.StatusCode(StatusCodes.Status304NotModified);

        response.ContentLength = picture.Bytes.Length;
        return Results.Bytes(picture.Bytes, picture.MediaType);
    }

    private static bool MatchesEtag(
        Microsoft.Extensions.Primitives.StringValues values,
        string etag)
        => values
            .SelectMany(value => (value ?? "").Split(','))
            .Select(value => value.Trim())
            .Any(value => value == "*" || string.Equals(value, etag, StringComparison.Ordinal));

    private static IResult Failure(Exception exception)
        => exception switch
        {
            ArgumentException => Results.BadRequest(
                new ApiErrorDto(ApiErrors.Text(exception), ApiErrorCodes.InvalidUsername)),
            _ => Unavailable(),
        };

    // Longer than any Soulseek username, short enough to keep a mistaken paste out of the history.
    private const int MaxUsernameLength = 256;

    private static UserHistoryStore History(PersistenceCoordinator persistence) => persistence.UserHistory
        ?? throw new NotSupportedException("The user history is unavailable because persistence is disabled or not started.");

    private static IResult Unavailable()
        => Results.Json(
            new ApiErrorDto("Soulseek profiles are unavailable.", ApiErrorCodes.SoulseekUnavailable),
            statusCode: StatusCodes.Status503ServiceUnavailable);

}
