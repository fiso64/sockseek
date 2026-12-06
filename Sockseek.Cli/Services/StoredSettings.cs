using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using Sockseek.Api;
using Sockseek.Core.Settings;
using Sockseek.Server;

namespace Sockseek.Cli;

/// The daemon's configuration as resolved from the file, stored settings and command line.
public sealed record DaemonConfiguration(
    ConfigFile File, ConfigFile Stored, ConfigFile Merged, SettingsPolicy Policy,
    EngineSettings Engine, DownloadSettings Download, DaemonSettings Daemon);

/// <summary>
/// Settings changed at runtime (web UI, `sockseek settings`). They live in the
/// data directory as a second configuration file with only a default profile,
/// and are layered with the operator's file before anything is bound: after it
/// under the prefer-ui policy, before it under prefer-config. Nothing downstream knows
/// which policy applied.
/// </summary>
public static partial class StoredSettings
{
    public const string FileName = "settings.conf";
    public const string DisabledMessage = "This daemon's settings can only be changed in its configuration file (web-settings-policy = disabled).";
    private static readonly Type[] Roots = [typeof(EngineSettings), typeof(DownloadSettings), typeof(DaemonSettings)];

    public static string PathFor(string? dataDirectory)
        => Path.Combine(SockseekDataPaths.ResolveDataDirectory(dataDirectory), FileName);

    public static string Read(string path) => File.Exists(path) ? File.ReadAllText(path) : "";

    public static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + ".tmp";
        File.WriteAllText(temporary, text);
        // Stored settings can hold the Soulseek password.
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.Move(temporary, path, overwrite: true);
    }

    /// The daemon's standing settings: one option per setting, without the
    /// options that describe a single invocation or duplicate another.
    public static IReadOnlyList<SettingOption> Options { get; } = ListOptions();

    private static List<SettingOption> ListOptions()
    {
        var candidates = ConfigManager.ConfigurationOptions.Where(option =>
            option.Names[^1].StartsWith("--", StringComparison.Ordinal) && Roots.Contains(option.RootType)
            && !option.PerInvocation && !option.Shorthand && !option.CredentialFile).ToList();
        // --skip-existing and --no-skip-existing are one switch: keep the documented spelling.
        bool Documented(SettingOption option) => OptionDocumentation.For(option).Order != int.MaxValue;
        return candidates.Where(option => !candidates.Any(other => other != option
            && other.RootType == option.RootType && other.MemberPath != null && other.MemberPath == option.MemberPath
            && other.ConfigValueType == typeof(bool) && option.ConfigValueType == typeof(bool)
            && Rank(other).CompareTo(Rank(option)) > 0)).ToList();

        (bool, bool, bool, bool) Rank(SettingOption option) => (Documented(option), !option.IsPresenceOnly, !option.Negated,
            !option.Name.StartsWith("no-", StringComparison.Ordinal));
    }

    public static DaemonConfiguration Resolve(ConfigFile file, ParsedInvocation invocation, string storedText)
    {
        // The policy is the operator's: read it before stored settings exist.
        var policy = ConfigManager.BindAll(file, invocation).Daemon.SettingsPolicy;
        // Disabled leaves the stored file alone and unread: enabling it again restores its settings.
        var stored = policy == SettingsPolicy.Disabled ? new ConfigFile(FileName, []) : Parse(storedText);
        var merged = (policy == SettingsPolicy.PreferConfig ? stored.LayeredUnder(file) : file.LayeredUnder(stored)) with { Path = file.Path };
        var (engine, download, _, daemon, _) = ConfigManager.BindAll(merged, invocation);
        return new(file, stored, merged, policy, engine, download, daemon);
    }

    private static ConfigFile Parse(string text)
    {
        try
        {
            var stored = ConfigManager.ParseConfigText(FileName, text);
            if (stored.Profiles.Keys.FirstOrDefault(name => name != "default") is { } profile)
                throw new ArgumentException($"Input error: Stored settings cannot define profile '{profile}'.");
            foreach (string name in Values(stored).Keys)
                if (ConfigManager.FindOption(name) is not { OperatorOnly: false } option || !Options.Any(listed => Spellings(listed).Contains(option)))
                    throw new ArgumentException($"Input error: '{name}' can only be set in the configuration file or on the command line.");
            return stored;
        }
        catch (Exception exception)
        {
            // A line number here would be read as a line of the operator's file.
            exception.Data.Remove("ConfigLine");
            throw;
        }
    }

    /// Every option that writes the same setting, the given one included.
    private static IEnumerable<SettingOption> Spellings(SettingOption option) => option.MemberPath == null ? [option]
        : ConfigManager.ConfigurationOptions.Where(other => other.RootType == option.RootType && other.MemberPath == option.MemberPath
            && other.Names[^1].StartsWith("--", StringComparison.Ordinal) && !other.CredentialFile);

    /// The option's value at <paramref name="root"/>, as this option would spell it.
    private static OptionValue? Spell(SettingOption option, object root)
        => option.Format(root)
            ?? (option.SwitchState(root) is bool on ? new(on ? "true" : "false")
            : option.IsAutomaticBool ? new("auto") : null);

    private static object Root(Type type, EngineSettings engine, DownloadSettings download, DaemonSettings daemon)
        => type == typeof(EngineSettings) ? engine : type == typeof(DownloadSettings) ? download : daemon;

    public static IReadOnlyDictionary<string, OptionValue> Values(ConfigFile stored)
        => stored.Profiles.TryGetValue("default", out var entry) ? entry.Raw : new Dictionary<string, OptionValue>();

    /// Applies the changes to the stored values and returns the new file text.
    /// Removing a stored value is always allowed; storing one that cannot take effect is not.
    public static string Edit(DaemonConfiguration current, ParsedInvocation invocation, IEnumerable<SettingChangeDto> changes)
    {
        if (current.Policy == SettingsPolicy.Disabled) throw new ArgumentException(DisabledMessage);
        var values = new SortedDictionary<string, OptionValue>(
            Values(current.Stored).ToDictionary(pair => pair.Key, pair => pair.Value), StringComparer.Ordinal);
        var sources = Sources(current, invocation);
        foreach (var change in changes)
        {
            if (ConfigManager.FindOption(change.Name) is not { } option || !Options.Contains(option))
                throw new ArgumentException($"Unknown setting '{change.Name}'.");
            // One setting has one stored spelling: --browse-folder and --no-browse-folder would contradict each other.
            foreach (var spelling in Spellings(option)) values.Remove(spelling.Name);
            if (change.Unset) continue;
            if (Locked(option, sources, current.Policy) is { } reason)
                throw new ArgumentException(reason switch
                {
                    "operator" => $"'{option.Name}' can only be set in the configuration file or on the command line.",
                    "command-line" => $"'{option.Name}' is set on the daemon's command line.",
                    _ => $"'{option.Name}' is set in the configuration file, and the settings policy is prefer-config.",
                });
            if (option.IsPresenceOnly)
            {
                // A flag is shown as a switch. Store whichever option spells the wanted state,
                // and nothing where the configuration already gives it.
                bool wanted = bool.TryParse(change.Text, out bool on) && on;
                var (engine, download, _, daemon, _) = ConfigManager.BindAll(current.File, invocation);
                if (option.SwitchState(Root(option.RootType, engine, download, daemon)) == wanted) continue;
                if (wanted)
                {
                    values[option.Name] = new("true");
                    continue;
                }
                // Off needs an option that says off: the opposite flag, or the setting's own yes/no option.
                var spelling = option.FixedBool is { } fixedState
                    ? Spellings(option).FirstOrDefault(other => other.FixedBool == !fixedState)
                        ?? Spellings(option).FirstOrDefault(other => !other.IsPresenceOnly && other.ConfigValueType == typeof(bool))
                    : null;
                if (spelling == null)
                    throw new ArgumentException($"'{option.Name}' is turned on in the configuration file and can only be turned off there.");
                values[spelling.Name] = new(spelling.IsPresenceOnly || !option.FixedBool!.Value != spelling.Negated ? "true" : "false");
                continue;
            }
            if (change.Items is { } items)
            {
                if (!option.IsList) throw new ArgumentException($"'{option.Name}' does not accept a list.");
                if (items.Any(item => item.Trim().Length == 0 || item.Contains('\n')))
                    throw new ArgumentException($"'{option.Name}' requires non-empty, single-line items.");
                // An item pasted as "a, b" is read as the configuration file would read it.
                values[option.Name] = new(Items: items.SelectMany(item => option.SplitList(item.Trim()).Items!).ToArray());
            }
            else values[option.Name] = new((change.Text ?? "").ReplaceLineEndings("\n"));

            // A stored value says "different from the configuration". One that means what the
            // setting would be anyway only pins it against later changes to the file, unseen.
            var stored = values[option.Name];
            var (fileEngine, fileDownload, _, fileDaemon, _) = ConfigManager.BindAll(current.File, invocation);
            object fileRoot = Root(option.RootType, fileEngine, fileDownload, fileDaemon);
            if (option.IsAutomaticBool && stored.Text == "auto")
            {
                if (Spell(option, fileRoot)?.Text != "auto")
                    throw new ArgumentException($"'{option.Name}' is set in the configuration file: it can be turned on or off here, but not back to automatic.");
                values.Remove(option.Name);
            }
            // Also what is shown already: "2" where unset shows as the default 2.
            else if (!option.Secret && (!option.Changes(fileRoot, stored)
                || stored.Items == null && Spell(option, fileRoot) is { Items: null } shown && shown.Text == stored.Text))
                values.Remove(option.Name);
        }
        return Render(values);
    }

    private static string Render(IReadOnlyDictionary<string, OptionValue> values)
    {
        var text = new StringBuilder("# Settings changed in the web UI or with 'sockseek settings'.\n");
        foreach (var (name, value) in values)
        {
            if (value.Items is { } items)
            {
                text.Append(name).Append(value.Append ? " = +\n" : " =\n");
                foreach (string item in items) text.Append("  - ").Append(item).Append('\n');
            }
            else if (value.Text!.Contains('\n'))
            {
                text.Append(name).Append(" = |2-\n");
                foreach (string line in value.Text.Split('\n')) text.Append("  ").Append(line).Append('\n');
            }
            else text.Append(name).Append(" = \"").Append(value.Text).Append("\"\n");
        }
        return text.ToString();
    }

    // ── What the API and CLI show ─────────────────────────────────────────────

    private sealed record Source(string Name, ProfileEntry Entry);

    /// The source that last set each setting, in the order sources are applied.
    private static Dictionary<(Type Root, string Key), Source> Sources(DaemonConfiguration current, ParsedInvocation invocation)
    {
        var layers = new List<Source>();
        void Add(string name, ConfigFile file, string profile)
        {
            if (file.Profiles.TryGetValue(profile, out var entry)) layers.Add(new(name, entry));
        }
        bool strict = current.Policy == SettingsPolicy.PreferConfig;
        if (strict) Add("stored", current.Stored, "default");
        Add("file", current.File, "default");
        if (!strict) Add("stored", current.Stored, "default");
        foreach (string profile in (invocation.ProfileName ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            Add("profile", current.Merged, profile);
        layers.Add(new("command-line", invocation.Profile));

        var sources = new Dictionary<(Type, string), Source>();
        foreach (var layer in layers)
        {
            foreach (Type root in Roots)
            foreach (var change in layer.Entry.PatchFor(root).Operations)
                sources[(root, change.Path)] = layer;
            // Compound options have no single setting; they are found by name.
            foreach (string name in layer.Entry.Raw.Keys)
                if (ConfigManager.FindOption(name) is { MemberPath: null } option)
                    sources[(option.RootType, "option:" + name)] = layer;
        }
        return sources;
    }

    private static Source? SourceOf(SettingOption option, Dictionary<(Type Root, string Key), Source> sources)
    {
        if (option.MemberPath is not { } path) return sources.GetValueOrDefault((option.RootType, "option:" + option.Name));
        // A source may have set the whole group this setting belongs to.
        for (; ; path = path[..path.LastIndexOf('.')])
        {
            if (sources.TryGetValue((option.RootType, path), out var source)) return source;
            if (!path.Contains('.')) return null;
        }
    }

    private static string? Locked(SettingOption option, Dictionary<(Type Root, string Key), Source> sources, SettingsPolicy policy)
        => option.OperatorOnly ? "operator" : SourceOf(option, sources)?.Name switch
        {
            "command-line" => "command-line",
            "profile" => "configured",
            "file" when policy == SettingsPolicy.PreferConfig => "configured",
            _ => null,
        };

    public static DaemonSettingsDto Describe(DaemonConfiguration current, ParsedInvocation invocation, int revision)
    {
        var sources = Sources(current, invocation);
        var stored = Values(current.Stored);
        var configured = current.File.Profiles.TryGetValue("default", out var entry) ? entry.Raw : new Dictionary<string, OptionValue>();
        var settings = new List<(int Order, SettingDto Setting)>();
        foreach (var option in Options)
        {
            var (description, group, order) = OptionDocumentation.For(option);
            var source = SourceOf(option, sources);
            object root = Root(option.RootType, current.Engine, current.Download, current.Daemon);
            SettingValueDto? Visible(OptionValue? shown) => shown == null || option.Secret ? null : new(shown.Text, shown.Items, shown.Append);
            string shownDescription = CommandLineNote().Replace(description, "");
            bool restartRequired = option.RootType != typeof(DownloadSettings) && !option.Reloadable;
            if (option.IsPresenceOnly)
            {
                // A flag is shown as the switch it is: on when the setting is in the state the flag gives it.
                settings.Add((order, new(option.Name, option.Category ?? group, group, shownDescription, "bool", null, restartRequired,
                    false, source?.Name ?? "default", Locked(option, sources, current.Policy),
                    Visible(Spell(option, root)), Visible(Spell(option, Defaults(option.RootType))), null,
                    Spellings(option).Any(spelling => stored.ContainsKey(spelling.Name)) ? Visible(Spell(option, root)) : null)));
                continue;
            }
            // Prefer what the winning source wrote; otherwise spell the bound value.
            OptionValue? value = source?.Entry.Raw.GetValueOrDefault(option.Name) ?? Spell(option, root);
            var (type, choices) = option.IsAutomaticBool ? ("string", (IReadOnlyList<string>?)["auto", "true", "false"])
                : (ConfigManager.OptionType(option), option.Choices);
            settings.Add((order, new(option.Name, option.Category ?? group, group, shownDescription, type, choices,
                restartRequired, option.Secret, source?.Name ?? "default", Locked(option, sources, current.Policy),
                Visible(value), Visible(Spell(option, Defaults(option.RootType))),
                Visible(configured.GetValueOrDefault(option.Name)), Visible(stored.GetValueOrDefault(option.Name)))));
        }
        return new(SettingParser.EnumName(current.Policy), revision,
            settings.OrderBy(setting => setting.Order).Select(setting => setting.Setting).ToList());
    }

    // How to write a list in the configuration file, and where the CLI's help is, are not properties of the setting.
    [GeneratedRegex(@"\s*Prefix with '\+ ' to append[^.]*\.|\s*Separate names with commas\.|\s*Comma-separated, unordered\.|,?\s*comma-separated|,?\s*[Ss]ee `--help [\w-]+`\.?")]
    private static partial Regex CommandLineNote();

    private static object Defaults(Type root) => root == typeof(EngineSettings) ? DefaultEngine
        : root == typeof(DownloadSettings) ? DefaultDownload : DefaultDaemon;
    private static readonly EngineSettings DefaultEngine = new();
    private static readonly DownloadSettings DefaultDownload = new();
    private static readonly DaemonSettings DefaultDaemon = new();
}

/// Option descriptions and groups, read from the reference pages that document them.
public static partial class OptionDocumentation
{
    private static readonly Lazy<Dictionary<string, (string Description, string Group, int Order)>> Entries = new(Load);

    public static (string Description, string Group, int Order) For(SettingOption option)
        => option.Names.Reverse().Select(name => Entries.Value.TryGetValue(name, out var entry) ? entry : default)
            .FirstOrDefault(entry => entry.Description != null) is { Description: not null } found
            ? found : ($"Sockseek's --{option.Name} setting.", "Other", int.MaxValue);

    private static Dictionary<string, (string, string, int)> Load()
    {
        var entries = new Dictionary<string, (string, string, int)>(StringComparer.Ordinal);
        Assembly assembly = typeof(OptionDocumentation).Assembly;
        foreach (string page in new[] { "daemon-options", "options" })
        {
            using var stream = assembly.GetManifestResourceStream($"docs/reference/{page}.md");
            if (stream == null) continue;
            string[] lines = new StreamReader(stream).ReadToEnd().ReplaceLineEndings("\n").Split('\n');
            string group = "Other";
            for (int i = 0; i < lines.Length; i++)
            {
                if (Heading().Match(lines[i]) is { Success: true } heading)
                {
                    group = heading.Groups[1].Value.Replace(" Options", "");
                    continue;
                }
                // Match the two-column option tables.
                var columns = Columns().Match(lines[i]);
                if (!columns.Success) continue;
                string description = columns.Groups["doc"].Value;
                while (i + 1 < lines.Length && lines[i + 1].StartsWith("        ", StringComparison.Ordinal))
                    description += " " + lines[++i].Trim();
                if (string.IsNullOrWhiteSpace(description)) continue;
                foreach (Match flag in Flag().Matches(columns.Groups["flags"].Value))
                    entries.TryAdd(flag.Value, (description.Trim(), group, entries.Count));
            }
        }
        return entries;
    }

    [GeneratedRegex(@"^#{2,4} (.+)$")]
    private static partial Regex Heading();
    [GeneratedRegex(@"^(?<flags>-[^\s,]+(?:,\s*-[^\s,]+)*(?:\s+<[^>]+>)?)(?:\s+(?<doc>\S.*))?$")]
    private static partial Regex Columns();
    [GeneratedRegex(@"(?<!\w)--?[\w-]+")]
    private static partial Regex Flag();
}
