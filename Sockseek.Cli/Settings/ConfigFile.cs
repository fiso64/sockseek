using Sockseek.Core.Settings;

namespace Sockseek.Cli;

public record ConfigFile(string Path, Dictionary<string, ProfileEntry> Profiles, bool HasAutoProfiles = false)
{
    /// The text this was parsed from, so that a later read can tell whether it changed.
    public string Text { get; init; } = "";

    public string? ConfigDir => DirectoryOf(Path);

    /// Applies <paramref name="upper"/> after this file, profile by profile.
    /// Nothing is dropped, so the order alone decides which source wins.
    public ConfigFile LayeredUnder(ConfigFile upper)
    {
        var profiles = new Dictionary<string, ProfileEntry>(Profiles);
        foreach (var (name, entry) in upper.Profiles)
            profiles[name] = profiles.TryGetValue(name, out var lower) ? lower.LayeredUnder(entry) : entry;
        return new(Path, profiles, HasAutoProfiles || upper.HasAutoProfiles);
    }

    internal static string? DirectoryOf(string? path) => string.IsNullOrWhiteSpace(path) || path == "none"
        ? null : System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path));
}

public record ProfileEntry(SettingsProfile Profile, SettingsPatch Cli, SettingsPatch Daemon, SettingsPatch Remote)
{
    public string? Condition => Profile.Condition;

    /// What the source wrote for each option, by configuration name.
    public IReadOnlyDictionary<string, OptionValue> Raw { get; init; } = new Dictionary<string, OptionValue>();

    public SettingsPatch PatchFor(Type root)
        => root == typeof(EngineSettings) ? Profile.Engine
        : root == typeof(DownloadSettings) ? Profile.Download
        : root == typeof(DaemonSettings) ? Daemon
        : root == typeof(CliSettings) ? Cli : Remote;

    internal ProfileEntry LayeredUnder(ProfileEntry upper) => new(
        Profile with
        {
            Condition = upper.Condition ?? Condition,
            Engine = Join(Profile.Engine, upper.Profile.Engine),
            Download = Join(Profile.Download, upper.Profile.Download),
        },
        Join(Cli, upper.Cli), Join(Daemon, upper.Daemon), Join(Remote, upper.Remote))
    {
        Raw = new Dictionary<string, OptionValue>(Raw.Concat(upper.Raw).GroupBy(pair => pair.Key)
            .Select(group => group.Last())),
    };

    private static SettingsPatch Join(SettingsPatch lower, SettingsPatch upper)
        => !upper.HasOperations ? lower : !lower.HasOperations ? upper
        : new([.. lower.Operations, .. upper.Operations]);

    public ProfileEntry(List<string> tokens, string? condition) : this(ConfigManager.ParseProfileTokens(tokens))
    {
        Profile = Profile with { Condition = condition };
    }
}

public sealed record ParsedInvocation(ProfileEntry Profile, string? ConfigPath, string? ProfileName)
{
    public SettingsPatch? DownloadSettings => Profile.Profile.Download.HasOperations ? Profile.Profile.Download : null;
}

internal sealed class ProfileBuilder(string name)
{
    public string Name => name;
    public string? Condition { get; set; }
    private readonly SettingsPatchBuilder engine = new();
    private readonly SettingsPatchBuilder download = new();
    private readonly SettingsPatchBuilder cli = new();
    private readonly SettingsPatchBuilder daemon = new();
    private readonly SettingsPatchBuilder remote = new();
    public Dictionary<string, OptionValue> Raw { get; } = new(StringComparer.Ordinal);

    public SettingsPatchBuilder For(Type type)
        => type == typeof(EngineSettings) ? engine
        : type == typeof(DownloadSettings) ? download
        : type == typeof(CliSettings) ? cli
        : type == typeof(DaemonSettings) ? daemon
        : type == typeof(RemoteSettings) ? remote
        : throw new ArgumentException($"Unknown settings root {type.Name}");

    public ProfileEntry Build() => new(new SettingsProfile
    {
        Name = name,
        Condition = Condition,
        Engine = engine.Build(),
        Download = download.Build(),
    }, cli.Build(), daemon.Build(), remote.Build()) { Raw = Raw };
}
