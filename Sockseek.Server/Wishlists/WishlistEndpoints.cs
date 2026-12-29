using System.Security.Claims;
using Sockseek.Api;
using Sockseek.Server.Authentication;

namespace Sockseek.Server.Wishlists;

internal static class WishlistEndpoints
{
    public static void Map(IEndpointRouteBuilder app)
    {
        var wishlists = app.MapGroup("/api/wishlists").WithTags("Wishlists");

        wishlists.MapGet("", async (WishlistService service, CancellationToken ct) => Results.Ok(await service.ListAsync(ct)))
            .WithName("listWishlists")
            .WithSummary("Lists wishlists with their item counts.")
            .Produces<IReadOnlyList<WishlistDto>>();

        wishlists.MapPost("", async (WishlistSettingsDto settings, WishlistService service, CancellationToken ct) =>
        {
            var created = await service.CreateAsync(settings, ct);
            return Results.Created($"/api/wishlists/{created.WishlistId}", created);
        })
            .WithName("createWishlist")
            .WithSummary("Creates a wishlist.")
            .Produces<WishlistDto>(StatusCodes.Status201Created)
            .Produces<ApiErrorDto>(StatusCodes.Status400BadRequest);

        wishlists.MapGet("{wishlistId:guid}", async (Guid wishlistId, WishlistService service, CancellationToken ct) =>
            OkOrNotFound(await service.GetAsync(wishlistId, ct)))
            .WithName("getWishlist")
            .WithSummary("Reads one wishlist with its item counts.")
            .Produces<WishlistDto>()
            .Produces(StatusCodes.Status404NotFound);

        wishlists.MapPut("{wishlistId:guid}", async (Guid wishlistId, WishlistSettingsDto settings, WishlistService service,
            ClaimsPrincipal user, CancellationToken ct) =>
            await service.GetAsync(wishlistId, ct) is { } stored
                ? OkOrNotFound(await service.UpdateAsync(wishlistId, ApiKeyScopes.KeepHidden(user, settings, stored.Settings), ct))
                : Results.NotFound())
            .WithName("updateWishlist")
            .WithSummary("Replaces a wishlist's settings.")
            .WithDescription("Items keep their own settings, which apply over the wishlist's.")
            .Produces<WishlistDto>()
            .Produces<ApiErrorDto>(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status404NotFound);

        wishlists.MapPut("{wishlistId:guid}/notes", async (Guid wishlistId, WishlistNotesRequestDto request, WishlistService service,
            CancellationToken ct) => OkOrNotFound(await service.UpdateNotesAsync(wishlistId, request.Notes, ct)))
            .WithName("updateWishlistNotes")
            .WithSummary("Replaces a wishlist's notes.")
            .Produces<WishlistDto>()
            .Produces<ApiErrorDto>(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status404NotFound);

        wishlists.MapDelete("{wishlistId:guid}", async (Guid wishlistId, WishlistService service, CancellationToken ct) =>
            await service.DeleteAsync(wishlistId, ct) ? Results.NoContent() : Results.NotFound())
            .WithName("deleteWishlist")
            .WithSummary("Deletes a wishlist and its items.")
            .WithDescription("Downloaded files and the jobs its items ran are kept.")
            .Produces(StatusCodes.Status204NoContent)
            .Produces(StatusCodes.Status404NotFound);

        wishlists.MapPost("{wishlistId:guid}/run", async (Guid wishlistId, WishlistService service, CancellationToken ct) =>
            OkOrNotFound(await service.RunAsync(wishlistId, ct)))
            .WithName("runWishlist")
            .WithSummary("Checks every item of a wishlist that is still wanted now, and reads its sources again.")
            .Produces<RunWishlistResponseDto>()
            .Produces(StatusCodes.Status404NotFound);

        wishlists.MapPost("{wishlistId:guid}/seen", async (Guid wishlistId, WishlistService service, CancellationToken ct) =>
            await service.MarkSeenAsync(wishlistId, ct) ? Results.NoContent() : Results.NotFound())
            .WithName("markWishlistSeen")
            .WithSummary("Clears a wishlist's count of news. Its items stay marked until each is opened.")
            .Produces(StatusCodes.Status204NoContent)
            .Produces(StatusCodes.Status404NotFound);

        wishlists.MapGet("{wishlistId:guid}/items", async (Guid wishlistId, WishlistService service, CancellationToken ct) =>
            OkOrNotFound(await service.ListItemsAsync(wishlistId, ct)))
            .WithName("listWishlistItems")
            .WithSummary("Lists a wishlist's items, newest first, each with the run it shows. A source's songs and albums are listed through it.")
            .Produces<IReadOnlyList<WishlistItemDto>>()
            .Produces(StatusCodes.Status404NotFound);

        wishlists.MapPost("{wishlistId:guid}/items", async (Guid wishlistId, SaveWishlistItemRequestDto request, Guid? itemId,
            bool? search, WishlistService service, CancellationToken ct)
            => OkOrNotFound(await service.AddItemAsync(wishlistId, request, ct, itemId, search ?? true)))
            .WithName("addWishlistItem")
            .WithSummary("Adds an item to a wishlist and searches for it at once, unless the wishlist leaves that for later.")
            .WithDescription("A client may choose the item's ID with itemId, to show the item before this answers. search=false leaves the item for the next check even when the wishlist searches on add, for an item that was just searched for. The item is a song, an album, or a source: a playlist or artist link, or a list or CSV file. A source is read at once for its songs and albums; with a review, what was not chosen there is excluded. A search-only wishlist takes songs and albums only.")
            .Produces<WishlistItemDto>()
            .Produces<ApiErrorDto>(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status404NotFound);

        wishlists.MapGet("items/{itemId:guid}", async (Guid itemId, WishlistService service, CancellationToken ct) =>
            OkOrNotFound(await service.GetItemAsync(itemId, ct)))
            .WithName("getWishlistItem")
            .WithSummary("Reads one item, or one of a source's songs or albums, with the run it shows.")
            .Produces<WishlistItemDto>()
            .Produces(StatusCodes.Status404NotFound);

        wishlists.MapPut("items/{itemId:guid}", async (Guid itemId, SaveWishlistItemRequestDto request,
            WishlistService service, ClaimsPrincipal user, CancellationToken ct) =>
        {
            if (await service.GetItemAsync(itemId, ct) is not { } stored) return Results.NotFound();
            var job = request.Item.Job;
            job = job with { DownloadSettings = ApiKeyScopes.KeepHidden(user, job.DownloadSettings, stored.Request.Job.DownloadSettings) };
            return OkOrNotFound(await service.UpdateItemAsync(itemId, request with { Item = request.Item with { Job = job } }, ct));
        })
            .WithName("updateWishlistItem")
            .WithSummary("Replaces an item's query and settings.")
            .WithDescription("An item not yet fulfilled is checked again at once if the wishlist searches on add. With a review of a source, the item excludes exactly what was not chosen there. A source's song or album keeps what was changed when the source is read again.")
            .Produces<WishlistItemDto>()
            .Produces<ApiErrorDto>(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status404NotFound);

        wishlists.MapDelete("items/{itemId:guid}", async (Guid itemId, WishlistService service, CancellationToken ct) =>
            await service.DeleteItemAsync(itemId, ct) ? Results.NoContent() : Results.NotFound())
            .WithName("deleteWishlistItem")
            .WithSummary("Removes an item from its wishlist.")
            .Produces(StatusCodes.Status204NoContent)
            .Produces(StatusCodes.Status404NotFound);

        wishlists.MapPost("items/{itemId:guid}/move", async (Guid itemId, MoveWishlistItemRequestDto request,
            WishlistService service, CancellationToken ct) => OkOrNotFound(await service.MoveItemAsync(itemId, request.WishlistId, ct)))
            .WithName("moveWishlistItem")
            .WithSummary("Moves an item to another wishlist.")
            .Produces<WishlistItemDto>()
            .Produces<ApiErrorDto>(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status404NotFound);

        wishlists.MapGet("items/{itemId:guid}/members", async (Guid itemId, WishlistService service, CancellationToken ct) =>
            OkOrNotFound(await service.ListMembersAsync(itemId, ct)))
            .WithName("listWishlistItemMembers")
            .WithSummary("Lists the songs and albums of a source, in its order, each with the run it shows.")
            .WithDescription("They are items like any other: each is checked on the schedule, can be checked now, and opened. They cannot be changed, moved or removed, only excluded.")
            .Produces<IReadOnlyList<WishlistItemDto>>()
            .Produces(StatusCodes.Status404NotFound);

        wishlists.MapGet("previews/{previewId:guid}/excluded", async (Guid previewId, long revision, Guid? itemId, bool? newOnly, WishlistService service, CancellationToken ct) =>
            OkOrNotFound(await service.ListExcludedPreviewRowsAsync(itemId, previewId, revision, newOnly, ct)))
            .WithName("listWishlistItemExcludedRows")
            .WithSummary("Lists the rows of a job preview that a source item excludes.")
            .WithDescription("A review of an item starts from these: its preview's rows for songs and albums the item excludes now. Those it does not list yet count as its next read would have them, or as saving it with newOnly would.")
            .Produces<IReadOnlyList<string>>()
            .Produces(StatusCodes.Status404NotFound);

        wishlists.MapPost("items/{itemId:guid}/exclude", async (Guid itemId, WishlistService service, CancellationToken ct) =>
            OkOrNotFound(await service.SetExcludedAsync(itemId, true, ct)))
            .WithName("excludeWishlistItem")
            .WithSummary("Excludes one of a source's songs or albums.")
            .WithDescription("It is not searched for and stays excluded when the source is read again.")
            .Produces<WishlistItemDto>()
            .Produces<ApiErrorDto>(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status404NotFound);

        wishlists.MapPost("items/{itemId:guid}/include", async (Guid itemId, WishlistService service, CancellationToken ct) =>
            OkOrNotFound(await service.SetExcludedAsync(itemId, false, ct)))
            .WithName("includeWishlistItem")
            .WithSummary("Wants an excluded song or album of a source again.")
            .Produces<WishlistItemDto>()
            .Produces<ApiErrorDto>(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status404NotFound);

        wishlists.MapPost("items/{itemId:guid}/seen", async (Guid itemId, WishlistService service, CancellationToken ct) =>
            await service.MarkItemSeenAsync(itemId, ct) ? Results.NoContent() : Results.NotFound())
            .WithName("markWishlistItemSeen")
            .WithSummary("Marks an item's news as seen, as opening it does.")
            .Produces(StatusCodes.Status204NoContent)
            .Produces(StatusCodes.Status404NotFound);

        wishlists.MapPost("items/{itemId:guid}/run", async (Guid itemId, WishlistService service, CancellationToken ct) =>
            OkOrNotFound(await service.RunItemAsync(itemId, ct)))
            .WithName("runWishlistItem")
            .WithSummary("Checks one item now, with an ordinary search.")
            .WithDescription("Nothing starts for an item that is excluded or already being checked.")
            .Produces<RunWishlistResponseDto>()
            .Produces(StatusCodes.Status404NotFound);
    }

    private static IResult OkOrNotFound<T>(T? value) where T : class
        => value is null ? Results.NotFound() : Results.Ok(value);
}
