using Microsoft.Extensions.Options;
using Sockseek.Api;

namespace Sockseek.Server.SearchCompletions;

internal static class SearchCompletionEndpoints
{
    public static void Map(WebApplication app)
    {
        app.MapGet("/api/search-completions", CompleteAsync)
            .WithTags("Search")
            .WithSummary("Suggests albums, tracks or artists for search text from the local index, when web-search-completions is on.")
            .Produces<SearchCompletionPageDto>()
            .Produces<ApiErrorDto>(StatusCodes.Status400BadRequest)
            .Produces<ApiErrorDto>(StatusCodes.Status404NotFound);

        app.MapGet("/api/search-completions/covers/{album:guid}", GetCoverAsync)
            .WithTags("Search")
            .WithSummary("Gets an album suggestion's cover through the daemon, when web-search-completion-covers is on.")
            .Produces<byte[]>(StatusCodes.Status200OK, contentType: "image/jpeg")
            .Produces<ApiErrorDto>(StatusCodes.Status404NotFound);

        app.MapGet("/api/search-completions/artist-pictures", GetArtistPictureAsync)
            .WithTags("Search")
            .WithSummary("Gets an artist suggestion's picture through the daemon, by its Deezer artist or MBID, when web-search-completion-covers is on.")
            .Produces<byte[]>(StatusCodes.Status200OK, contentType: "image/jpeg")
            .Produces<ApiErrorDto>(StatusCodes.Status400BadRequest)
            .Produces<ApiErrorDto>(StatusCodes.Status404NotFound);

        app.MapGet("/api/search-completions/index", GetIndexSizesAsync)
            .WithTags("Search")
            .WithSummary("Gets what the standard and full suggestion indexes cost to download and keep, from the latest published index.")
            .Produces<SearchIndexSizesDto>()
            .Produces<ApiErrorDto>(StatusCodes.Status404NotFound)
            .Produces<ApiErrorDto>(StatusCodes.Status503ServiceUnavailable);

        app.MapPost("/api/search-completions/index/retry", RetryIndex)
            .WithTags("Search")
            .WithSummary("Checks the suggestion index again, retrying a failed download.")
            .Produces(StatusCodes.Status202Accepted)
            .Produces<ApiErrorDto>(StatusCodes.Status404NotFound);
    }

    private static async Task<IResult> GetIndexSizesAsync(
        IOptions<ServerOptions> options, SearchCompletionIndex index, CancellationToken cancellationToken)
    {
        if (!options.Value.WebUi.SearchCompletions)
            return Disabled();
        try
        {
            return Results.Ok(await index.GetSizesAsync(cancellationToken).ConfigureAwait(false));
        }
        catch (Exception exception) when (SearchCompletionWarning.IsUnreachable(exception, cancellationToken))
        {
            return Results.Json(new ApiErrorDto($"The published index is unavailable: {exception.Message}", "index-unavailable"),
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static IResult RetryIndex(IOptions<ServerOptions> options, SearchCompletionIndex index)
    {
        if (!options.Value.WebUi.SearchCompletions && !options.Value.IndexRelations)
            return Disabled();
        index.Wake();
        return Results.Accepted();
    }

    private static async Task<IResult> CompleteAsync(
        string kind,
        IOptions<ServerOptions> options,
        SearchCompletionService service,
        CancellationToken cancellationToken,
        string q = "",
        string? artist = null,
        int offset = 0)
    {
        if (!Suggests(options.Value, artist: kind == "artist"))
            return Disabled();
        SearchCompletionKind? parsed = kind switch
        {
            "album" => SearchCompletionKind.Album,
            "track" => SearchCompletionKind.Track,
            "artist" => SearchCompletionKind.Artist,
            _ => null,
        };
        if (parsed is null)
            return Results.BadRequest(new ApiErrorDto("Kind must be album, track or artist.", "invalid-kind"));
        return Results.Ok(await service.CompleteAsync(parsed.Value, q, artist, options.Value.WebUi.SearchCompletionCovers, offset, cancellationToken).ConfigureAwait(false));
    }

    private static async Task<IResult> GetCoverAsync(
        Guid album,
        HttpResponse response,
        IOptions<ServerOptions> options,
        SearchCompletionCovers covers,
        CancellationToken cancellationToken,
        string artist = "",
        string title = "",
        long? deezer = null,
        string? archive = null)
    {
        if (!Suggests(options.Value, artist: false) || !options.Value.WebUi.SearchCompletionCovers)
            return Disabled();
        // The archive's image is addressed as release/image; nothing else reaches its address.
        if (archive is not null && (archive.Split('/') is not [var release, var image]
            || !Guid.TryParse(release, out _) || !long.TryParse(image, out _)))
            archive = null;
        SearchCompletionCover? cover = await covers.GetAsync(album, new(deezer, archive, artist, title), cancellationToken)
            .ConfigureAwait(false);
        if (cover is null)
            return Results.NotFound(new ApiErrorDto("The cover is unavailable.", "cover-unavailable"));
        response.Headers.CacheControl = "private, max-age=604800, immutable";
        return Results.Bytes(cover.Bytes, cover.ContentType);
    }

    private static async Task<IResult> GetArtistPictureAsync(
        HttpResponse response,
        IOptions<ServerOptions> options,
        SearchCompletionCovers covers,
        CancellationToken cancellationToken,
        long? deezer = null,
        Guid? artist = null)
    {
        if (!Suggests(options.Value, artist: true) || !options.Value.WebUi.SearchCompletionCovers)
            return Disabled();
        if (deezer is null && artist is null)
            return Results.BadRequest(new ApiErrorDto("Give the artist's Deezer id or MBID.", "invalid-artist"));
        SearchCompletionCover? picture = await covers.GetArtistAsync(deezer, artist, cancellationToken).ConfigureAwait(false);
        if (picture is null)
            return Results.NotFound(new ApiErrorDto("The picture is unavailable.", "cover-unavailable"));
        response.Headers.CacheControl = "private, max-age=604800, immutable";
        return Results.Bytes(picture.Bytes, picture.ContentType);
    }

    // Artists are also what a download of an artist is chosen from, with suggestions off.
    private static bool Suggests(ServerOptions options, bool artist)
        => options.WebUi.SearchCompletions || options.IndexRelations && artist;

    private static IResult Disabled()
        => Results.NotFound(new ApiErrorDto("Search completions are off.", "completions-disabled"));
}
