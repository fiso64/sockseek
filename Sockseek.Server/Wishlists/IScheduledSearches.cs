namespace Sockseek.Server.Wishlists;

/// <summary>
/// Another feature with searches to repeat. Soulseek allows one per wishlist interval, so it takes turns
/// with the wishlists instead of keeping a schedule of its own.
/// </summary>
public interface IScheduledSearches
{
    /// <summary>Starts the search that is due next; null when there is none.</summary>
    Task<Action?> NextAsync(CancellationToken ct);
}
