using Sockseek.Api;

using static Sockseek.Cli.CommandArguments;

namespace Sockseek.Cli;

/// <summary>Scriptable remote wishlist commands. A wishlist is named by its name or ID.</summary>
internal static class WishlistCommands
{
    private static readonly string[] ValueOptions = ["--artist", "--title", "--album"];

    public static async Task<Program.CliExitCode> RunAsync(
        SockseekApiClient api, ConfiguredCommandInvocation invocation, CancellationToken ct)
    {
        var args = invocation.CommandArguments;
        string action = Positional(args, 1)?.ToLowerInvariant() ?? "list";
        if (action == "list")
        {
            var wishlists = await api.GetWishlistsAsync(ct);
            if (Json(args)) WriteJson(wishlists);
            else foreach (var wishlist in wishlists)
                Console.WriteLine($"{wishlist.Settings.Name}\t{wishlist.ItemCount} items\t{wishlist.WaitingCount} remaining\t{wishlist.NewCount} new\t{Mode(wishlist.Settings)}");
            return Program.CliExitCode.Success;
        }
        if (action == "create")
        {
            var created = await api.CreateWishlistAsync(new WishlistSettingsDto(Required(args, 2, "name"),
                Flag(args, "--search-only") ? WishlistFoundAction.SearchOnly : WishlistFoundAction.Download, !Flag(args, "--manual"), !Flag(args, "--no-search-on-add")), ct);
            if (Json(args)) WriteJson(created);
            else Console.WriteLine($"Created wishlist {created.Settings.Name} ({created.WishlistId}).");
            return Program.CliExitCode.Success;
        }

        string name = Required(args, 2, "wishlist");
        var all = await api.GetWishlistsAsync(ct);
        WishlistDto target = all.FirstOrDefault(wishlist => Guid.TryParse(name, out Guid id) && wishlist.WishlistId == id)
            ?? all.FirstOrDefault(wishlist => string.Equals(wishlist.Settings.Name, name, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"No wishlist is named '{name}'.");
        switch (action)
        {
            case "show":
            {
                var items = await api.GetWishlistItemsAsync(target.WishlistId, ct);
                if (Json(args)) WriteJson(items);
                else foreach (var item in items)
                    Console.WriteLine($"{item.ItemId}\t{(item.Checking ? "Searching" : item.State.ToString())}\t{Describe(item)}");
                return Program.CliExitCode.Success;
            }
            case "add":
            {
                string? artist = Option(args, "--artist"), title = Option(args, "--title"), album = Option(args, "--album");
                string? input = Positional(args, 3);
                JobDraftDto job = input != null && title == null && album == null && artist == null ? new ExtractJobDraftDto(input)
                    : input != null ? throw new ArgumentException("Give an input, or --title or --album, not both.")
                    : title != null ? new SongJobDraftDto(new SongQueryDto(artist, title, album))
                    : album != null ? new AlbumJobDraftDto(new AlbumQueryDto(artist, album))
                    : throw new ArgumentException("Expected an input, --title <title> or --album <album>.");
                var added = await api.AddWishlistItemAsync(target.WishlistId, new WishlistItemRequestDto(job), ct);
                if (Json(args)) WriteJson(added);
                else Console.WriteLine($"Added {Describe(added)} to {target.Settings.Name} ({added.ItemId}).");
                return Program.CliExitCode.Success;
            }
            case "remove":
                if (!Guid.TryParse(Required(args, 3, "item ID"), out Guid itemId))
                    throw new ArgumentException("The item ID is not a UUID; 'wishlist show' lists them.");
                await api.DeleteWishlistItemAsync(itemId, ct);
                return Program.CliExitCode.Success;
            case "run":
            {
                var run = await api.RunWishlistAsync(target.WishlistId, ct);
                if (Json(args)) WriteJson(run);
                else Console.WriteLine($"Searching for {run.Started} {(run.Started == 1 ? "item" : "items")} of {target.Settings.Name}.");
                return Program.CliExitCode.Success;
            }
            case "delete":
                await api.DeleteWishlistAsync(target.WishlistId, ct);
                return Program.CliExitCode.Success;
            default:
                return ConfiguredCommandDispatcher.Usage("Expected 'wishlist list|create|show|add|remove|run|delete'.");
        }
    }

    private static string Mode(WishlistSettingsDto settings)
        => $"{(settings.OnFound == WishlistFoundAction.SearchOnly ? "search only" : "downloads")}, {(settings.Automatic ? "automatic" : "manual")}";

    private static string Describe(WishlistItemDto item) => item.Request.Job switch
    {
        SongJobDraftDto song => string.Join(" - ", new[] { song.SongQuery.Artist, song.SongQuery.Title }.Where(part => !string.IsNullOrEmpty(part))),
        AlbumJobDraftDto album => string.Join(" - ", new[] { album.AlbumQuery.Artist, album.AlbumQuery.Album }.Where(part => !string.IsNullOrEmpty(part))),
        ExtractJobDraftDto { Input.Length: > 0 } source => source.Input,
        _ => item.Job?.Display.ItemName ?? "uploaded file",
    };

    private static string? Positional(IReadOnlyList<string> args, int index)
    {
        for (int i = 0; i < args.Count; i++)
        {
            if (args[i].StartsWith('-'))
            {
                if (ValueOptions.Contains(args[i], StringComparer.OrdinalIgnoreCase)) i++;
                continue;
            }
            if (index-- == 0) return args[i];
        }
        return null;
    }

    private static string Required(IReadOnlyList<string> args, int index, string name)
        => Positional(args, index) ?? throw new ArgumentException($"Missing {name}.");
}
