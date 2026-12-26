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
    EngineSettings Engine, DownloadSettings Download, DaemonSettings Daemon)
{
    /// Stored settings that were skipped because they can no longer be stored, such as
    /// an option a newer version renamed. The next change to stored settings drops them.
    public IReadOnlyList<string> Ignored { get; init; } = [];
}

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
        // The daemon and 'sockseek settings' may write at once: each uses its own temporary file.
        string temporary = $"{path}.{Path.GetRandomFileName()}.tmp";
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        // Stored settings can hold the Soulseek password: never readable by others, not even briefly.
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        try
        {
            using (var stream = new FileStream(temporary, options))
            using (var writer = new StreamWriter(stream))
                writer.Write(text);
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    private const string InputError = "Input error: ";

    /// Runs a stored-settings change, reporting any invalid value as an <see cref="ArgumentException"/>
    /// without the "Input error:" prefix, so that every frontend shows the same message.
    public static T Check<T>(Func<T> change)
    {
        try { return change(); }
        catch (Exception exception) when (exception is not ArgumentException || exception.Message.StartsWith(InputError, StringComparison.Ordinal))
        {
            // Binding reports invalid values in several exception types.
            throw new ArgumentException(exception.Message.StartsWith(InputError, StringComparison.Ordinal)
                ? exception.Message[InputError.Length..] : exception.Message, exception);
        }
    }

    /// The daemon's standing settings, without the options that describe a single
    /// invocation or only abbreviate others.
    public static IReadOnlyList<SettingOption> Options { get; } = ConfigManager.ConfigurationOptions.Where(option =>
        option.Names[^1].StartsWith("--", StringComparison.Ordinal) && Roots.Contains(option.RootType)
        && !option.PerInvocation && !option.Shorthand && !option.CredentialFile).ToList();

    /// Why a setting cannot be stored, whatever its value; null for one that can.
    public static string? NotStorable(string name)
        => ConfigManager.FindOption(name) is not { } found ? $"Unknown setting '{name}'."
            : (found.Positive ?? found) is { OperatorOnly: false } option && Options.Contains(option) ? null
            : $"'{name}' can only be set in the configuration file or on the command line.";

    public static DaemonConfiguration Resolve(ConfigFile file, ParsedInvocation invocation, string storedText)
    {
        // The policy is the operator's: read it before stored settings exist.
        var policy = ConfigManager.BindAll(file, invocation).Daemon.SettingsPolicy;
        // Disabled leaves the stored file alone and unread: enabling it again restores its settings.
        var (stored, ignored) = policy == SettingsPolicy.Disabled ? (new ConfigFile(FileName, []), []) : Parse(storedText);
        var merged = (policy == SettingsPolicy.PreferConfig ? stored.LayeredUnder(file) : file.LayeredUnder(stored)) with { Path = file.Path };
        var (engine, download, _, daemon, _) = ConfigManager.BindAll(merged, invocation);
        return new(file, stored with { Text = storedText }, merged, policy, engine, download, daemon) { Ignored = ignored };
    }

    // Sockseek writes this file. An entry it can no longer use, after an upgrade or a hand
    // edit, is skipped on its own, so it cannot keep the daemon or settings changes from working.
    private static (ConfigFile Stored, IReadOnlyList<string> Ignored) Parse(string text, bool strict = false)
    {
        var kept = new StringBuilder();
        var ignored = new List<string>();
        bool profile = false;
        foreach (string entry in Entries(text))
        {
            try
            {
                // Stored settings have only a default profile: what a named one holds is skipped.
                profile |= entry.StartsWith('[');
                if (profile) throw new ArgumentException("Stored settings cannot define profiles.");
                var parsed = ConfigManager.ParseConfigText(FileName, entry);
                foreach (string name in Values(parsed).Keys)
                    if (NotStorable(name) is { } reason) throw new ArgumentException(reason);
                kept.Append(entry).Append('\n');
            }
            catch (Exception exception) when (exception is ArgumentException or FormatException
                || exception.Message.StartsWith(InputError, StringComparison.Ordinal))
            {
                // A line number here would be read as a line of the operator's file.
                exception.Data.Remove("ConfigLine");
                if (strict) throw;
                string setting = entry.TrimStart().Split('\n')[0].Split('=')[0].Trim();
                ignored.Add(RemovedOptions.Explain($"--{setting}") is { } explanation ? $"'{setting}' {explanation}"
                    : NotStorable(setting) ?? $"The value of '{setting}' is not valid.");
            }
        }
        return (ConfigManager.ParseConfigText(FileName, kept.ToString()), ignored);
    }

    // A setting's line with the indented lines below it: list items and multi-line values.
    private static IEnumerable<string> Entries(string text)
    {
        var entry = new StringBuilder();
        foreach (string line in text.ReplaceLineEndings("\n").Split('\n'))
        {
            string trimmed = line.Trim();
            // Blank lines can belong to a multi-line value.
            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
            {
                if (entry.Length > 0) entry.Append(line).Append('\n');
                continue;
            }
            if (!char.IsWhiteSpace(line[0]) && entry.Length > 0)
            {
                yield return entry.ToString();
                entry.Clear();
            }
            entry.Append(line).Append('\n');
        }
        if (entry.Length > 0) yield return entry.ToString();
    }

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
        // What the setting would be without a stored value: the file and the command line.
        var (fileEngine, fileDownload, _, fileDaemon, _) = ConfigManager.BindAll(current.File, invocation);
        foreach (var given in changes)
        {
            var change = given;
            if (ConfigManager.FindOption(change.Name) is not { } option)
                throw new ArgumentException($"Unknown setting '{change.Name}'.");
            // no-docs = true is stored as docs = false.
            if (option.Positive is { } positive)
            {
                if (!change.Unset) change = change with { Text = option.Canonical(change.Text ?? "true").Value.Text };
                option = positive;
            }
            if (!Options.Contains(option))
                throw new ArgumentException(NotStorable(change.Name));
            values.Remove(option.Name);
            if (change.Unset) continue;
            if (Locked(option, sources, current.Policy) is { } reason)
                throw new ArgumentException(reason switch
                {
                    SettingLock.Operator => $"'{option.Name}' can only be set in the configuration file or on the command line.",
                    SettingLock.CommandLine => $"'{option.Name}' is set on the daemon's command line.",
                    _ => $"'{option.Name}' is set in the configuration file, and the settings policy is prefer-config.",
                });
            if (option.IsPresenceOnly)
            {
                // A flag such as --trace is shown as a switch. It can only turn its setting on:
                // store it where the configuration leaves it off.
                bool wanted = bool.TryParse(change.Text, out bool on) && on;
                bool configured = option.SwitchState(Root(option.RootType, fileEngine, fileDownload, fileDaemon)) == true;
                if (configured && !wanted)
                    throw new ArgumentException($"'{option.Name}' is turned on in the configuration file and can only be turned off there.");
                if (wanted && !configured) values[option.Name] = new("true");
                continue;
            }
            if (change.Items is { } items)
            {
                if (!option.IsList) throw new ArgumentException($"'{option.Name}' does not accept a list.");
                if (items.Any(item => item.Trim().Length == 0 || item.Contains('\n')))
                    throw new ArgumentException($"'{option.Name}' requires non-empty, single-line items.");
                // Items are taken as they are: a name may contain a comma.
                values[option.Name] = new(Items: items.Select(item => item.Trim()).ToArray());
            }
            else values[option.Name] = new((change.Text ?? "").ReplaceLineEndings("\n"));

            // A stored value says "different from the configuration". One that means what the
            // setting would be anyway only pins it against later changes to the file, unseen.
            var stored = values[option.Name];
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
        string edited = Render(values);
        // What is skipped on reading is refused on writing.
        Parse(edited, strict: true);
        return edited;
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

    private sealed record Source(SettingSource Kind, ProfileEntry Entry);

    /// The source that last set each setting, in the order sources are applied.
    private static Dictionary<(Type Root, string Key), Source> Sources(DaemonConfiguration current, ParsedInvocation invocation)
    {
        var layers = new List<Source>();
        void Add(SettingSource source, ConfigFile file, string profile)
        {
            if (file.Profiles.TryGetValue(profile, out var entry)) layers.Add(new(source, entry));
        }
        bool strict = current.Policy == SettingsPolicy.PreferConfig;
        if (strict) Add(SettingSource.Stored, current.Stored, "default");
        Add(SettingSource.File, current.File, "default");
        if (!strict) Add(SettingSource.Stored, current.Stored, "default");
        foreach (string profile in ConfigManager.NamedProfiles(invocation.ProfileName))
            Add(SettingSource.Profile, current.Merged, profile);
        layers.Add(new(SettingSource.CommandLine, invocation.Profile));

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

    /// The settings a new installation must set before it can work, that no source sets yet.
    public static IReadOnlyList<string> SetupNeeded(DaemonConfiguration current, ParsedInvocation invocation)
    {
        var sources = Sources(current, invocation);
        // A random login needs no account.
        string[] required = current.Engine.UseRandomLogin ? ["output-dir"] : ["username", "password", "output-dir"];
        return required.Where(name => SourceOf(ConfigManager.FindOption(name)!, sources) == null).ToArray();
    }

    private static SettingLock? Locked(SettingOption option, Dictionary<(Type Root, string Key), Source> sources, SettingsPolicy policy)
        => option.OperatorOnly ? SettingLock.Operator : SourceOf(option, sources)?.Kind switch
        {
            SettingSource.CommandLine => SettingLock.CommandLine,
            SettingSource.Profile => SettingLock.Configured,
            SettingSource.File when policy == SettingsPolicy.PreferConfig => SettingLock.Configured,
            // A flag such as --trace cannot be turned off where the file turns it on.
            SettingSource.File when option.IsPresenceOnly => SettingLock.Configured,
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
            var (description, group, section, order) = OptionDocumentation.For(option);
            group = MergedGroups.GetValueOrDefault(group, group);
            var source = SourceOf(option, sources);
            object root = Root(option.RootType, current.Engine, current.Download, current.Daemon);
            SettingValueDto? Visible(OptionValue? shown) => shown == null || option.Secret ? null : new(shown.Text, shown.Items, shown.Append);
            string shownDescription = CommandLineNote().Replace(description, "");
            bool restartRequired = option.RestartRequired;
            if (option.IsPresenceOnly)
            {
                // A flag is shown as the switch it is: on when the setting is in the state the flag gives it.
                settings.Add((order, new(option.Name, group, section, shownDescription, SettingType.Bool, null, restartRequired,
                    false, source?.Kind ?? SettingSource.Default, Locked(option, sources, current.Policy),
                    Visible(Spell(option, root)), Visible(Spell(option, Defaults(option.RootType))), null,
                    stored.ContainsKey(option.Name) ? Visible(Spell(option, root)) : null)));
                continue;
            }
            var (type, choices) = option.IsAutomaticBool ? ("string", (IReadOnlyList<string>?)["auto", "true", "false"])
                : (ConfigManager.OptionType(option), option.Choices);
            // Prefer what the winning source wrote ("30m" rather than "00:30:00"); otherwise spell the bound value.
            // An on/off value is always spelled true or false, and a list added to ("+") is shown whole.
            OptionValue? written = source?.Entry.Raw.GetValueOrDefault(option.Name);
            OptionValue? value = written is { Append: false } && type != "bool" ? written : Spell(option, root) ?? written;
            settings.Add((order, new(option.Name, group, section, shownDescription, Enum.Parse<SettingType>(type, ignoreCase: true), choices,
                restartRequired, option.Secret, source?.Kind ?? SettingSource.Default, Locked(option, sources, current.Policy),
                Visible(value), Visible(Spell(option, Defaults(option.RootType))),
                Visible(configured.GetValueOrDefault(option.Name)), Visible(stored.GetValueOrDefault(option.Name)))));
        }
        // Groups in the order a person looks for them; within one, settings only the
        // configuration file can change come after those that can be changed here.
        int Rank(SettingDto setting) => Array.IndexOf(GroupOrder, setting.Group) is var rank and >= 0 ? rank : GroupOrder.Length;
        return new(current.Policy, revision, settings
            .OrderBy(entry => Rank(entry.Setting)).ThenBy(entry => entry.Setting.Locked == SettingLock.Operator).ThenBy(entry => entry.Order)
            .Select(entry => entry.Setting).ToList());
    }

    // The reference pages order sections for reading one page; settings span both.
    private static readonly string[] GroupOrder =
    [
        "Soulseek Account and Session", "Interface", "Sharing and Uploads", "Chat", "Downloads", "Search",
        "Filtering & Ranking", "Skipping Existing Files", "Automatic Downloads",
        "Extractors", "Integrations", "History & Logging", "Daemon",
    ];

    // Reference groups shown as sections of another group.
    private static readonly Dictionary<string, string> MergedGroups = new()
    {
        ["Album Downloads"] = "Downloads",
        ["Group Downloads"] = "Downloads",
        ["History Retention"] = "History & Logging",
        ["Logging"] = "History & Logging",
    };

    // How to write a list in the configuration file, and where the CLI's help is, are not properties of the setting.
    [GeneratedRegex(@"\s*Prefix with '\+ ' to append[^.]*\.|\s*Separate names with commas\.|\s*Comma-separated, unordered\.|,?\s*comma-separated|,?\s*[Ss]ee `--help [\w-]+`\.?")]
    private static partial Regex CommandLineNote();

    private static object Defaults(Type root) => root == typeof(EngineSettings) ? DefaultEngine
        : root == typeof(DownloadSettings) ? DefaultDownload : DefaultDaemon;
    private static readonly EngineSettings DefaultEngine = new();
    private static readonly DownloadSettings DefaultDownload = new();
    private static readonly DaemonSettings DefaultDaemon = new();
}

/// Option descriptions, read from the reference pages that document them. A
/// level-two heading is the option's group, the nearest heading its section.
public static partial class OptionDocumentation
{
    public sealed record Entry(string Description, string Group, string Section, int Order);

    private static readonly Lazy<Dictionary<string, Entry>> Entries = new(Load);

    public static Entry For(SettingOption option)
        => option.Names.Reverse().Select(name => Entries.Value.GetValueOrDefault(name)).FirstOrDefault(entry => entry != null)
            ?? new($"Sockseek's --{option.Name} setting.", "Other", "Other", int.MaxValue);

    private static Dictionary<string, Entry> Load()
    {
        var entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
        Assembly assembly = typeof(OptionDocumentation).Assembly;
        foreach (string page in new[] { "daemon-options", "options" })
        {
            using var stream = assembly.GetManifestResourceStream($"docs/reference/{page}.md");
            if (stream == null) continue;
            string[] lines = new StreamReader(stream).ReadToEnd().ReplaceLineEndings("\n").Split('\n');
            string group = "Other", section = "Other";
            for (int i = 0; i < lines.Length; i++)
            {
                if (Heading().Match(lines[i]) is { Success: true } heading)
                {
                    section = heading.Groups[2].Value.Replace(" Options", "");
                    if (heading.Groups[1].Length == 2) group = section;
                    continue;
                }
                // Match the two-column option tables.
                var columns = Columns().Match(lines[i]);
                if (!columns.Success) continue;
                string description = columns.Groups["doc"].Value;
                while (i + 1 < lines.Length && lines[i + 1].StartsWith("        ", StringComparison.Ordinal))
                    description += " " + lines[++i].Trim();
                if (string.IsNullOrWhiteSpace(description)) continue;
                // --[no-]docs documents --docs.
                foreach (Match flag in Flag().Matches(columns.Groups["flags"].Value.Replace("[no-]", "")))
                    entries.TryAdd(flag.Value, new(description.Trim(), group, section, entries.Count));
            }
        }
        return entries;
    }

    [GeneratedRegex(@"^(#{2,4}) (.+)$")]
    private static partial Regex Heading();
    [GeneratedRegex(@"^(?<flags>-[^\s,]+(?:,\s*-[^\s,]+)*(?:\s+<[^>]+>)?)(?:\s+(?<doc>\S.*))?$")]
    private static partial Regex Columns();
    [GeneratedRegex(@"(?<!\w)--?[\w-]+")]
    private static partial Regex Flag();
}
