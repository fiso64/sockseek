using Microsoft.Extensions.Options;
using Sockseek.Api;

namespace Sockseek.Server.SearchCompletions;

internal static class SearchCompletionEndpoints
{
    public static void Map(WebApplication app)
    {
        app.MapGet("/api/search-completions", CompleteAsync)
            .WithTags("Search")
            .WithSummary("Suggests albums or tracks from Deezer for search text, when web-search-completions is on.")
            .Produces<SearchCompletionPageDto>()
            .Produces<ApiErrorDto>(StatusCodes.Status400BadRequest)
            .Produces<ApiErrorDto>(StatusCodes.Status404NotFound);

        app.MapGet("/api/search-completions/covers/{id}", GetCoverAsync)
            .WithTags("Search")
            .WithSummary("Gets a suggestion's cover thumbnail through the daemon.")
            .Produces<byte[]>(StatusCodes.Status200OK, contentType: "image/jpeg")
            .Produces<ApiErrorDto>(StatusCodes.Status404NotFound);
    }

    private static async Task<IResult> CompleteAsync(
        string kind,
        IOptions<ServerOptions> options,
        SearchCompletionService service,
        CancellationToken cancellationToken,
        string q = "",
        int offset = 0)
    {
        if (!options.Value.WebUi.SearchCompletions)
            return Disabled();
        if (kind is not ("album" or "track"))
            return Results.BadRequest(new ApiErrorDto("Kind must be album or track.", "invalid-kind"));
        return Results.Ok(await service.CompleteAsync(kind == "track", q, offset, cancellationToken).ConfigureAwait(false));
    }

    private static async Task<IResult> GetCoverAsync(
        string id,
        HttpResponse response,
        IOptions<ServerOptions> options,
        SearchCompletionService service,
        CancellationToken cancellationToken)
    {
        if (!options.Value.WebUi.SearchCompletions)
            return Disabled();
        byte[]? cover = await service.GetCoverAsync(id, cancellationToken).ConfigureAwait(false);
        if (cover is null)
            return Results.NotFound(new ApiErrorDto("The cover is unavailable.", "cover-unavailable"));
        response.Headers.CacheControl = "private, max-age=604800, immutable";
        return Results.Bytes(cover, "image/jpeg");
    }

    private static IResult Disabled()
        => Results.NotFound(new ApiErrorDto("Search completions are off.", "completions-disabled"));
}
