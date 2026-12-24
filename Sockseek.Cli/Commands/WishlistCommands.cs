using Sockseek.Api;
using Sockseek.Core;
using Sockseek.Core.Settings;
using Sockseek.Server;

using static Sockseek.Cli.CommandArguments;

namespace Sockseek.Cli;

/// <summary>Scriptable remote wishlist commands. A wishlist is named by its name or ID.</summary>
internal static class WishlistCommands
{
    private static readonly string[] ValueOptions = ["--artist", "--title", "--album", "--name", "--add", "--set", "--export"];
    private static readonly string[] SettingOptions =
        ["--search-only", "--download", "--manual", "--automatic", "--no-search-on-add", "--search-on-add",
            "--export", "--no-export"];
    private static readonly string[] None = [];
    /// <summary>Each action's own options, and whether download options may follow them.</summary>
    private static readonly Dictionary<string, (string[] Own, bool DownloadOptions)> Actions = new(StringComparer.Ordinal)
    {
        ["list"] = (None, false),
        ["create"] = (SettingOptions, true),
        ["set"] = ([.. SettingOptions, "--name"], true),
        ["show"] = (None, false),
        ["notes"] = (["--add", "--set"], false),
        ["add"] = (["--artist", "--title", "--album", "--new-only"], true),
        ["move"] = (None, false),
        ["remove"] = (None, false),
        ["exclude"] = (None, false),
        ["include"] = (None, false),
        ["run"] = (None, false),
        ["delete"] = (None, false),
    };

    /// <param name="Options">The action's own options, each value option followed by its value.</param>
    /// <param name="Words">The positional arguments, from <c>wishlist</c> on.</param>
    internal sealed record Arguments(
        string Action, IReadOnlyList<string> Options, IReadOnlyList<string> Words, DownloadSettingsPatchDto? DownloadSettings);

    public static async Task<Program.CliExitCode> RunAsync(
        SockseekApiClient api, ConfiguredCommandInvocation invocation, CancellationToken ct)
    {
        var (action, args, words, downloadSettings) = Parse(invocation.CommandArguments);
        string[]? profiles = invocation.ProfileName?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (profiles is { Length: 0 }) profiles = null;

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
            var created = await api.CreateWishlistAsync(Apply(
                new WishlistSettingsDto(Required(words, 2, "name"), WishlistFoundAction.Download, true), args, profiles, downloadSettings), ct);
            if (Json(args)) WriteJson(created);
            else Console.WriteLine($"Created wishlist {created.Settings.Name} ({created.WishlistId}).");
            return Program.CliExitCode.Success;
        }

        var all = await api.GetWishlistsAsync(ct);
        WishlistDto target = Find(all, Required(words, 2, "wishlist"));
        switch (action)
        {
            case "set":
            {
                var saved = await api.UpdateWishlistAsync(target.WishlistId, Apply(target.Settings, args, profiles, downloadSettings), ct);
                if (Json(args)) WriteJson(saved);
                else Console.WriteLine($"{saved.Settings.Name}: {Mode(saved.Settings)}.");
                return Program.CliExitCode.Success;
            }
            case "show":
            {
                var items = words.Count <= 3 ? await api.GetWishlistItemsAsync(target.WishlistId, ct)
                    : await api.GetWishlistItemMembersAsync(await ItemAsync(api, target, words, ct), ct);
                // Beside the list, so that piped output stays one item per line.
                if (!Json(args) && words.Count <= 3 && target.Notes.Length > 0) Console.Error.WriteLine($"{target.Notes}\n");
                if (Json(args)) WriteJson(items);
                else foreach (var item in items)
                    Console.WriteLine($"{item.ItemId}\t{(item.Excluded ? "Excluded" : item.Checking ? "Searching" : item.RunningMemberCount > 0 ? "Running" : item.State.ToString())}\t{Describe(item)}"
                        + (item.MemberCount > 0 ? $"\t{item.MemberCount} items\t{item.WaitingMemberCount} remaining" : "")
                        + (item.RunningMemberCount > 0 ? $"\t{item.RunningMemberCount} running" : "")
                        + (item.Edited ? "\tedited" : "")
                        + (item.Job is { } shown ? $"\tjob {shown.Display.DisplayId} ({shown.JobId})" : ""));
                // Shown is seen, as opening the wishlist in the WebUI.
                if (words.Count <= 3 && target.NewCount > 0) await api.MarkWishlistSeenAsync(target.WishlistId, ct);
                return Program.CliExitCode.Success;
            }
            case "notes":
            {
                string? line = Option(args, "--add"), text = Option(args, "--set");
                if (line != null && text != null) throw new ArgumentException("Give --add or --set, not both.");
                if (line != null) text = $"{target.Notes}\n{line}";
                var noted = text == null ? target : await api.UpdateWishlistNotesAsync(target.WishlistId, text, ct);
                if (Json(args)) WriteJson(noted);
                else if (noted.Notes.Length > 0) Console.WriteLine(noted.Notes);
                return Program.CliExitCode.Success;
            }
            case "add":
            {
                string? artist = Option(args, "--artist"), title = Option(args, "--title"), album = Option(args, "--album");
                string? input = words.ElementAtOrDefault(3);
                JobDraftDto job = input != null && title == null && album == null && artist == null
                        ? await RemoteCliBackend.PrepareSubmissionInputAsync(new ExtractJobDraftDto(input, InputTypeOf(downloadSettings)), ct)
                    : input != null ? throw new ArgumentException("Give an input, or --title or --album, not both.")
                    : title != null ? new SongJobDraftDto(new SongQueryDto(artist, title, album))
                    : album != null ? new AlbumJobDraftDto(new AlbumQueryDto(artist, album))
                    : throw new ArgumentException("Expected an input, --title <title> or --album <album>.");
                var added = await api.AddWishlistItemAsync(target.WishlistId, new WishlistItemRequestDto(
                    job with { DownloadSettings = downloadSettings }, profiles), ct, newOnly: Flag(args, "--new-only"));
                if (Json(args)) WriteJson(added);
                else Console.WriteLine($"Added {Describe(added)} to {target.Settings.Name} ({added.ItemId}).");
                return Program.CliExitCode.Success;
            }
            case "move":
            {
                Guid itemId = await ItemAsync(api, target, words, ct);
                var destination = Find(all, Required(words, 4, "destination wishlist"));
                var moved = await api.MoveWishlistItemAsync(itemId, destination.WishlistId, ct);
                if (Json(args)) WriteJson(moved);
                else Console.WriteLine($"Moved {Describe(moved)} to {destination.Settings.Name}.");
                return Program.CliExitCode.Success;
            }
            case "remove":
                await api.DeleteWishlistItemAsync(await ItemAsync(api, target, words, ct), ct);
                return Program.CliExitCode.Success;
            case "exclude" or "include":
            {
                var changed = await api.SetWishlistItemExcludedAsync(await ItemAsync(api, target, words, ct), action == "exclude", ct);
                if (Json(args)) WriteJson(changed);
                else Console.WriteLine($"{(changed.Excluded ? "Excluded" : "Included")} {Describe(changed)}.");
                return Program.CliExitCode.Success;
            }
            case "run":
            {
                if (words.Count > 3)
                {
                    var one = await api.RunWishlistItemAsync(await ItemAsync(api, target, words, ct), ct);
                    if (Json(args)) WriteJson(one);
                    else Console.WriteLine(one.Started > 0 ? $"Searching for 1 item of {target.Settings.Name}."
                        : "Nothing started: the item is excluded or already being checked, or its source could not be read or no longer lists it.");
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

    /// <summary>
    /// Splits a command line into the action's own options, its words and the download options left
    /// over. Own options go first so that their values are never read as options or words.
    /// </summary>
    internal static Arguments Parse(IReadOnlyList<string> args)
    {
        string action = Split(args, [.. SettingOptions, .. ValueOptions, "--new-only"]).Others
            .Where(arg => !arg.StartsWith('-')).ElementAtOrDefault(1)?.ToLowerInvariant() ?? "list";
        if (!Actions.TryGetValue(action, out var grammar))
            throw new ArgumentException($"Expected 'wishlist {string.Join('|', Actions.Keys)}'.");
        var (own, rest) = Split(args, grammar.Own);
        if (!grammar.DownloadOptions)
        {
            return rest.FirstOrDefault(arg => arg.StartsWith('-')) is { } unknown
                ? throw new ArgumentException($"Unknown option '{unknown}' for 'wishlist {action}'.")
                : new Arguments(action, own, rest, null);
        }
        var words = new List<string>();
        var parsed = ConfigManager.ParseCommandOptions(rest, words);
        var profile = parsed.Profile;
        if (profile.Profile.Engine.HasOperations || profile.Cli.HasOperations || profile.Daemon.HasOperations || profile.Remote.HasOperations)
            throw new ArgumentException($"'wishlist {action}' takes download options only.");
        return new Arguments(action, own, words, DownloadSettingsPatchDtoMapper.FromCore(parsed.DownloadSettings));
    }

    private static (List<string> Own, List<string> Others) Split(IReadOnlyList<string> args, string[] ownOptions)
    {
        List<string> own = [], rest = [];
        for (int i = 0; i < args.Count; i++)
        {
            string name = OptionName(args[i]);
            if (!args[i].StartsWith('-') || name != "--json" && !ownOptions.Contains(name))
            {
                rest.Add(args[i]);
                continue;
            }
            own.Add(args[i]);
            if (!ValueOptions.Contains(name) || args[i].Contains('=')) continue;
            if (++i >= args.Count) throw new ArgumentException($"Option '{name}' requires a value.");
            own.Add(args[i]);
        }
        return (own, rest);
    }

    /// <summary>The wishlist with this ID, or else the only one with this name.</summary>
    internal static WishlistDto Find(IReadOnlyList<WishlistDto> all, string name)
    {
        if (Guid.TryParse(name, out Guid id) && all.FirstOrDefault(wishlist => wishlist.WishlistId == id) is { } byId)
            return byId;
        var named = all.Where(wishlist => string.Equals(wishlist.Settings.Name, name, StringComparison.OrdinalIgnoreCase)).ToList();
        return named.Count switch
        {
            1 => named[0],
            0 => throw NotFound($"No wishlist is named '{name}'."),
            _ => throw new ArgumentException(
                $"{named.Count} wishlists are named '{name}'. Give the ID of one: {string.Join(", ", named.Select(wishlist => wishlist.WishlistId))}."),
        };
    }

    // Reported as a refused request is, so that it exits as failed work: the command line was well formed.
    private static SockseekApiRequestException NotFound(string message) => new(message);

    /// <summary>The item ID given after the wishlist, which must hold it, itself or as one of a source's.</summary>
    private static async Task<Guid> ItemAsync(SockseekApiClient api, WishlistDto wishlist, IReadOnlyList<string> words, CancellationToken ct)
    {
        if (!Guid.TryParse(Required(words, 3, "item ID"), out Guid itemId))
            throw new ArgumentException("The item ID is not a UUID; 'wishlist show' lists them.");
        try
        {
            if ((await api.GetWishlistItemAsync(itemId, ct)).WishlistId == wishlist.WishlistId) return itemId;
        }
        catch (SockseekApiRequestException exception) when (exception.StatusCode == System.Net.HttpStatusCode.NotFound) { }
        throw NotFound($"{wishlist.Settings.Name} has no item {itemId}.");
    }

    private static WishlistSettingsDto Apply(
        WishlistSettingsDto settings, IReadOnlyList<string> args, string[]? profiles, DownloadSettingsPatchDto? downloadSettings) => settings with
    {
        Name = Option(args, "--name") ?? settings.Name,
        OnFound = Flag(args, "--search-only") ? WishlistFoundAction.SearchOnly
            : Flag(args, "--download") ? WishlistFoundAction.Download : settings.OnFound,
        Automatic = Flag(args, "--manual") ? false : Flag(args, "--automatic") ? true : settings.Automatic,
        SearchOnAdd = Flag(args, "--no-search-on-add") ? false : Flag(args, "--search-on-add") ? true : settings.SearchOnAdd,
        ExportPath = Flag(args, "--no-export") ? null : Option(args, "--export") ?? settings.ExportPath,
        ProfileNames = profiles ?? settings.ProfileNames,
        DownloadSettings = DownloadSettingsPatchDtoMapper.Combine(settings.DownloadSettings, downloadSettings),
    };

    /// <summary>The input type the download options name, which decides whether a local list file is sent as text.</summary>
    private static ServerInputType InputTypeOf(DownloadSettingsPatchDto? downloadSettings)
    {
        var settings = new DownloadSettings();
        DownloadSettingsPatchDtoMapper.ApplyTo(settings, downloadSettings);
        return settings.Extraction.InputType.ToServer();
    }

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

    private static string Required(IReadOnlyList<string> words, int index, string name)
        => words.ElementAtOrDefault(index) ?? throw new ArgumentException($"Missing {name}.");
}
