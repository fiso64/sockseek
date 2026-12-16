using Sockseek.Api;

using static Sockseek.Cli.CommandArguments;

namespace Sockseek.Cli;

/// <summary>Scriptable remote wishlist commands. A wishlist is named by its name or ID.</summary>
internal static class WishlistCommands
{
    private static readonly string[] ValueOptions = ["--artist", "--title", "--album", "--name"];
    private static readonly string[] SettingOptions =
        ["--search-only", "--download", "--manual", "--automatic", "--no-search-on-add", "--search-on-add"];
    private static readonly Dictionary<string, string[]> Options = new(StringComparer.Ordinal)
    {
        ["list"] = [],
        ["create"] = SettingOptions,
        ["set"] = [.. SettingOptions, "--name"],
        ["show"] = [],
        ["add"] = ["--artist", "--title", "--album", "--new-only"],
        ["move"] = [],
        ["remove"] = [],
        ["exclude"] = [],
        ["include"] = [],
        ["run"] = [],
        ["delete"] = [],
    };

    public static async Task<Program.CliExitCode> RunAsync(
        SockseekApiClient api, ConfiguredCommandInvocation invocation, CancellationToken ct)
    {
        var args = invocation.CommandArguments;
        string action = Positional(args, 1)?.ToLowerInvariant() ?? "list";
        if (!Options.TryGetValue(action, out var allowed))
            return ConfiguredCommandDispatcher.Usage($"Expected 'wishlist {string.Join('|', Options.Keys)}'.");
        if (args.FirstOrDefault(arg => arg.StartsWith('-') && arg != "--json"
                && !allowed.Contains(OptionName(arg), StringComparer.OrdinalIgnoreCase)) is { } unknown)
            throw new ArgumentException($"Unknown option '{unknown}' for 'wishlist {action}'.");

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
            var created = await api.CreateWishlistAsync(
                Apply(new WishlistSettingsDto(Required(args, 2, "name"), WishlistFoundAction.Download, true), args), ct);
            if (Json(args)) WriteJson(created);
            else Console.WriteLine($"Created wishlist {created.Settings.Name} ({created.WishlistId}).");
            return Program.CliExitCode.Success;
        }

        var all = await api.GetWishlistsAsync(ct);
        WishlistDto target = Find(all, Required(args, 2, "wishlist"));
        switch (action)
        {
            case "set":
            {
                var saved = await api.UpdateWishlistAsync(target.WishlistId, Apply(target.Settings, args), ct);
                if (Json(args)) WriteJson(saved);
                else Console.WriteLine($"{saved.Settings.Name}: {Mode(saved.Settings)}.");
                return Program.CliExitCode.Success;
            }
            case "show":
            {
                var items = Positional(args, 3) == null ? await api.GetWishlistItemsAsync(target.WishlistId, ct)
                    : await api.GetWishlistItemMembersAsync(await ItemAsync(api, target, args, ct), ct);
                if (Json(args)) WriteJson(items);
                else foreach (var item in items)
                    Console.WriteLine($"{item.ItemId}\t{(item.Excluded ? "Excluded" : item.Checking ? "Searching" : item.State.ToString())}\t{Describe(item)}"
                        + (item.MemberCount > 0 ? $"\t{item.MemberCount} items\t{item.WaitingMemberCount} remaining" : ""));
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
                var added = await api.AddWishlistItemAsync(target.WishlistId, new WishlistItemRequestDto(job, NewOnly: Flag(args, "--new-only") ? true : null), ct);
                if (Json(args)) WriteJson(added);
                else Console.WriteLine($"Added {Describe(added)} to {target.Settings.Name} ({added.ItemId}).");
                return Program.CliExitCode.Success;
            }
            case "move":
            {
                Guid itemId = await ItemAsync(api, target, args, ct);
                var destination = Find(all, Required(args, 4, "destination wishlist"));
                var moved = await api.MoveWishlistItemAsync(itemId, destination.WishlistId, ct);
                if (Json(args)) WriteJson(moved);
                else Console.WriteLine($"Moved {Describe(moved)} to {destination.Settings.Name}.");
                return Program.CliExitCode.Success;
            }
            case "remove":
                await api.DeleteWishlistItemAsync(await ItemAsync(api, target, args, ct), ct);
                return Program.CliExitCode.Success;
            case "exclude" or "include":
            {
                var changed = await api.SetWishlistItemExcludedAsync(await ItemAsync(api, target, args, ct), action == "exclude", ct);
                if (Json(args)) WriteJson(changed);
                else Console.WriteLine($"{(changed.Excluded ? "Excluded" : "Included")} {Describe(changed)}.");
                return Program.CliExitCode.Success;
            }
            case "run":
            {
                if (Positional(args, 3) != null)
                {
                    await api.RunWishlistItemAsync(await ItemAsync(api, target, args, ct), ct);
                    if (!Json(args)) Console.WriteLine($"Searching for 1 item of {target.Settings.Name}.");
                    return Program.CliExitCode.Success;
                }
                var run = await api.RunWishlistAsync(target.WishlistId, ct);
                if (Json(args)) WriteJson(run);
                else Console.WriteLine($"Searching for {run.Started} {(run.Started == 1 ? "item" : "items")} of {target.Settings.Name}.");
                return Program.CliExitCode.Success;
            }
            default:
                await api.DeleteWishlistAsync(target.WishlistId, ct);
                return Program.CliExitCode.Success;
        }
    }

    private static WishlistDto Find(IReadOnlyList<WishlistDto> all, string name)
        => all.FirstOrDefault(wishlist => Guid.TryParse(name, out Guid id) && wishlist.WishlistId == id)
            ?? all.FirstOrDefault(wishlist => string.Equals(wishlist.Settings.Name, name, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"No wishlist is named '{name}'.");

    /// <summary>The item ID given after the wishlist, which must hold it, itself or as one of a source's.</summary>
    private static async Task<Guid> ItemAsync(SockseekApiClient api, WishlistDto wishlist, IReadOnlyList<string> args, CancellationToken ct)
    {
        if (!Guid.TryParse(Required(args, 3, "item ID"), out Guid itemId))
            throw new ArgumentException("The item ID is not a UUID; 'wishlist show' lists them.");
        var items = await api.GetWishlistItemsAsync(wishlist.WishlistId, ct);
        if (items.Any(item => item.ItemId == itemId)) return itemId;
        foreach (var source in items.Where(item => item.MemberCount + item.ExcludedMemberCount > 0))
            if ((await api.GetWishlistItemMembersAsync(source.ItemId, ct)).Any(item => item.ItemId == itemId)) return itemId;
        throw new ArgumentException($"{wishlist.Settings.Name} has no item {itemId}.");
    }

    private static WishlistSettingsDto Apply(WishlistSettingsDto settings, IReadOnlyList<string> args) => settings with
    {
        Name = Option(args, "--name") ?? settings.Name,
        OnFound = Flag(args, "--search-only") ? WishlistFoundAction.SearchOnly
            : Flag(args, "--download") ? WishlistFoundAction.Download : settings.OnFound,
        Automatic = Flag(args, "--manual") ? false : Flag(args, "--automatic") ? true : settings.Automatic,
        SearchOnAdd = Flag(args, "--no-search-on-add") ? false : Flag(args, "--search-on-add") ? true : settings.SearchOnAdd,
    };

    private static string Mode(WishlistSettingsDto settings)
        => $"{(settings.OnFound == WishlistFoundAction.SearchOnly ? "search only" : "downloads")}, {(settings.Automatic ? "automatic" : "manual")}";

    private static string Describe(WishlistItemDto item) => item.Request.Job switch
    {
        SongJobDraftDto song => string.Join(" - ", new[] { song.SongQuery.Artist, song.SongQuery.Title }.Where(part => !string.IsNullOrEmpty(part))),
        AlbumJobDraftDto album => string.Join(" - ", new[] { album.AlbumQuery.Artist, album.AlbumQuery.Album }.Where(part => !string.IsNullOrEmpty(part))),
        ExtractJobDraftDto when item.Title is { Length: > 0 } title => title,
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
