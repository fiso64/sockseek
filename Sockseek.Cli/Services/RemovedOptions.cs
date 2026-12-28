namespace Sockseek.Cli;

/// <summary>
/// Options that earlier versions had. They no longer work, but whoever still uses one is told
/// what replaced it, or why it is gone and what to do.
/// </summary>
public static class RemovedOptions
{
    /// <summary>What happened to each option, to follow its name, and the version that dropped it.</summary>
    public static IReadOnlyDictionary<string, (string Version, string Explanation)> All { get; } = Create();

    /// <summary>What happened to the option; null for one that never existed.</summary>
    public static string? Explain(string flag) => All.TryGetValue(flag, out var removed) ? removed.Explanation : null;

    private static Dictionary<string, (string Version, string Explanation)> Create()
    {
        var all = new Dictionary<string, (string Version, string Explanation)>(StringComparer.Ordinal);

        Removed("4.1", "Scanning a large music folder could block a server's downloads, so Sockseek now only skips what it has a record of downloading.",
            "--skip-music-dir", "--smd", "--skip-match");

        Removed("4.1", "Use '--appearances false'.", "--no-appearances");

        Removed("4.0", "Sockseek now only skips what it has a record of downloading.",
            "--skip-mode-music-dir", "--smmd", "--skip-mode-output-dir", "--smod");
        Removed("4.0", "Use '--concurrent-searches' to pace a large download.", "--concurrent-jobs", "--cj");
        Removed("4.0", "A server now shares the folders set with '--share' and reports their real counts.",
            "--shared-files", "--shared-folders", "--no-modify-share-count", "--nmsc");
        Removed("4.0", "Albums are downloaded with the images in their folder.",
            "--album-art", "--aa", "--album-art-only", "--aa-only", "--aao");
        Removed("4.0", "Log in once with 'sockseek spotify-login' and set '--spotify-refresh' to the token it prints.",
            "--spotify-token", "--stk");
        Renamed("4.0", "--skip-check required", "--skip-check-cond", "--scc");
        Renamed("4.0", "--skip-check preferred", "--skip-check-pref-cond", "--scpc");
        Renamed("4.0", "--extract-min-tracks", "--extract-min-track-count", "--emtc");
        Renamed("4.0", "--extract-max-tracks", "--extract-max-track-count", "--eMtc");
        Renamed("4.0", "--yt-dlp-fallback", "--yt-dlp");
        Renamed("4.0", "--no-mock-files-read-tags", "--mock-files-no-read-tags");
        Renamed("4.0", "--no-progress", "--np");
        Renamed("4.0", "--no-write-playlist", "--nwp");
        Renamed("4.0", "--no-write-index", "--nwi");
        Renamed("4.0", "--no-skip-existing", "--nse");
        Renamed("4.0", "--no-incomplete-ext", "--nie");
        Renamed("4.0", "--browse-folder", "--bf");
        Renamed("4.0", "--no-browse-folder", "--nbf");
        Renamed("4.0", "--remove-special-chars", "--rsc");
        Renamed("4.0", "--no-remove-special-chars", "--nrsc");
        return all;

        void Removed(string version, string text, params string[] flags) => Add(version, $"was removed in {version}. {text}", flags);
        void Renamed(string version, string replacement, params string[] flags) => Add(version, $"is now '{replacement}'.", flags);
        void Add(string version, string explanation, string[] flags)
        {
            foreach (string flag in flags) all.Add(flag, (version, explanation));
        }
    }
}
