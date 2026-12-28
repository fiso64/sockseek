using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Runtime.ExceptionServices;

namespace Sockseek.Core.Settings;

[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field)]
public sealed class SettingIgnoreAttribute : Attribute;

/// The daemon's runtime owner supports applying this setting without restart.
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field)]
public sealed class SettingReloadableAttribute : Attribute;

public enum OptionListSyntax { None, SingleItem, CommaSeparated, PlainCommaSeparated }

public enum OptionValueKind { Auto, None, Boolean, Required }

/// CLI aliases precede the canonical configuration name. Declare them on the setting or compound option method.
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field | AttributeTargets.Method, AllowMultiple = true)]
public sealed class SettingOptionAttribute(params string[] names) : Attribute
{
    public string[] Names { get; } = names;
    public string? Member { get; init; }
    public string? Parser { get; init; }
    /// Writes the setting back in this option's syntax: a static method taking the setting's value.
    public string? Formatter { get; init; }
    public string? FixedValue { get; init; }
    public bool Clear { get; init; }
    public bool Negate { get; init; }
    public bool AllowMultiple { get; init; } = true;
    public bool DefaultProfileOnly { get; init; }
    public bool CredentialFile { get; init; }
    /// Only the configuration file and command line may set this; stored settings may not.
    public bool OperatorOnly { get; init; }
    /// Describes one invocation or input (its mode, how its titles are written, console
    /// output), not a standing default: a profile may set it, stored settings may not.
    public bool PerInvocation { get; init; }
    /// Only a shorter way to write settings that are also listed one by one:
    /// the configuration file accepts it, settings pages leave it out.
    public bool Shorthand { get; init; }
    /// The value is accepted but never reported back.
    public bool Secret { get; init; }
    public OptionValueKind ValueKind { get; init; }
    public OptionListSyntax ListSyntax { get; init; }
}

[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field)]
public sealed class SettingValidationAttribute(Type validatorType, string method) : Attribute
{
    public Type ValidatorType { get; } = validatorType;
    public string Method { get; } = method;
}

/// One option's value in configuration syntax: text, or the items of a list.
public sealed record OptionValue(string? Text = null, IReadOnlyList<string>? Items = null, bool Append = false);

public sealed class SettingOption
{
    private readonly SettingOptionAttribute declaration;
    private readonly SettingMember? member;
    private readonly MethodInfo? method;
    private readonly string prefix;
    private readonly Type valueType;
    private readonly MethodInfo? parser;
    private readonly MethodInfo? formatter;
    private readonly bool negate;
    private readonly string[] names;

    internal SettingOption(Type rootType, string prefix, SettingOptionAttribute declaration,
        SettingMember? member, MethodInfo? method, Type declaringType)
    {
        RootType = rootType;
        this.prefix = prefix;
        this.declaration = declaration;
        negate = declaration.Negate;
        names = declaration.Names;
        this.member = member;
        this.method = method;
        formatter = declaration.Formatter == null ? null : declaringType.GetMethod(declaration.Formatter,
            BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"Missing option formatter {declaringType.Name}.{declaration.Formatter}");
        valueType = member?.ValueType ?? method!.GetParameters()[1].ParameterType;
        parser = declaration.Parser == null ? null : declaringType.GetMethod(declaration.Parser,
            BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"Missing option parser {declaringType.Name}.{declaration.Parser}");
        ValueKind = declaration.FixedValue != null || declaration.Clear ? OptionValueKind.None
            : declaration.ValueKind != OptionValueKind.Auto ? declaration.ValueKind
            : (Nullable.GetUnderlyingType(valueType) ?? valueType) == typeof(bool) ? OptionValueKind.Boolean : OptionValueKind.Required;
    }

    // The no- spelling of an on/off option: the same setting, the other way round.
    private SettingOption(SettingOption positive)
    {
        RootType = positive.RootType;
        prefix = positive.prefix;
        declaration = positive.declaration;
        member = positive.member;
        method = positive.method;
        formatter = positive.formatter;
        valueType = positive.valueType;
        parser = positive.parser;
        ValueKind = positive.ValueKind;
        negate = !positive.negate;
        names = ["--no-" + positive.Name];
        Positive = positive;
    }

    /// An on/off option: every one is also accepted as no-<name>.
    public bool IsSwitch => !IsList && !IsPresenceOnly && !declaration.CredentialFile && Positive == null
        && ValueKind == OptionValueKind.Boolean;

    /// The no-<name> spelling of this on/off option.
    public SettingOption Negation() => IsSwitch ? new(this) : throw new InvalidOperationException($"--{Name} is not an on/off option.");

    /// For a no-<name> spelling, the option it turns the other way.
    public SettingOption? Positive { get; }

    /// What a value given to this option says, in the option settings pages and stored settings use:
    /// no-docs = true is docs = false.
    public (SettingOption Option, OptionValue Value) Canonical(string text)
    {
        if (Positive == null) return (this, IsList ? SplitList(text) : new(text));
        return (Positive, new(bool.TryParse(text, out bool on) ? (!on ? "true" : "false") : text));
    }

    public bool IsPresenceOnly => declaration.Clear || declaration.FixedValue != null;
    public Type ConfigValueType => parser != null || declaration.CredentialFile ? typeof(string)
        : Nullable.GetUnderlyingType(valueType) ?? valueType;
    public bool IsList => declaration.ListSyntax != OptionListSyntax.None;
    public bool DefaultProfileOnly => declaration.DefaultProfileOnly;
    public bool Reloadable => member?.Reloadable == true;
    /// Job settings apply to the next job; the daemon's own settings only where they reload.
    public bool RestartRequired => RootType != typeof(DownloadSettings) && !Reloadable;
    public bool OperatorOnly => declaration.OperatorOnly || declaration.CredentialFile;
    public bool Secret => declaration.Secret || declaration.CredentialFile;
    public bool PerInvocation => declaration.PerInvocation;
    public bool Shorthand => declaration.Shorthand;
    public bool CredentialFile => declaration.CredentialFile;
    public string? MemberPath => member?.Path;
    /// A yes/no setting whose unset value means "decide automatically".
    public bool IsAutomaticBool => member != null && !IsPresenceOnly && valueType == typeof(bool?);

    /// Whether giving this option <paramref name="value"/> would leave the settings as they are.
    /// Compares what the value means, not how it is written: "INDEX" and "index", "200" and "0200".
    public bool Changes(object root, OptionValue value)
    {
        var changes = new SettingsPatchBuilder();
        try
        {
            if (value.Items is { } items) BindList(changes, items, "--" + Name, value.Append);
            else Bind(changes, value.Text ?? "", "--" + Name);
            var copy = SettingsSchema.CopyValue(root)!;
            changes.Build().ApplyTo(copy);
            return !SettingsSchema.ValuesEqual(copy, root);
        }
        catch (Exception) { return true; } // An invalid value is reported where it is stored.
    }

    /// Whether this option, given as on, would leave the settings as they are: for flags
    /// (including ones that set an enum or clear a value) and on/off options that set
    /// several fields. Null for any other option.
    public bool? SwitchState(object root)
    {
        if (IsList || !(IsPresenceOnly && member != null || member == null && ConfigValueType == typeof(bool))) return null;
        var changes = new SettingsPatchBuilder();
        Bind(changes, "true", "--" + Name);
        var copy = SettingsSchema.CopyValue(root)!;
        changes.Build().ApplyTo(copy);
        return SettingsSchema.ValuesEqual(copy, root);
    }
    /// The configuration name: the last long name, without its dashes.
    public string Name => names[^1].TrimStart('-');

    /// The values a choice setting accepts, when its declaration states them.
    public IReadOnlyList<string>? Choices
    {
        get
        {
            if (IsList || IsPresenceOnly) return null;
            if (parser != null)
            {
                // A custom parser for a choice offers the values of its type that it accepts.
                Type type = Nullable.GetUnderlyingType(valueType) ?? valueType;
                if (!type.IsEnum) return null;
                return Enum.GetNames(type).Select(SettingParser.EnumName).Where(name =>
                {
                    try { Invoke(parser, [name, Name]); return true; }
                    catch (Exception) { return false; }
                }).ToArray();
            }
            if (ConfigValueType.IsEnum) return Enum.GetNames(ConfigValueType).Select(SettingParser.EnumName).ToArray();
            string? pattern = member?.Attribute<System.ComponentModel.DataAnnotations.RegularExpressionAttribute>()?.Pattern;
            return pattern is ['^', '(', .., ')', '$'] && pattern.IndexOfAny(['(', ')'], 2, pattern.Length - 4) < 0
                ? pattern[2..^2].Split('|') : null;
        }
    }

    /// The setting's current value as this option would spell it, or null when
    /// the option cannot express it (custom parsers, compound and presence-only options).
    public OptionValue? Format(object root)
    {
        if (formatter != null)
            return member != null && Invoke(formatter, [member.Get(root)]) is string text ? new(text) : null;
        if (member == null || IsPresenceOnly || declaration.CredentialFile) return null;
        object? value = member.Get(root);
        if (IsList)
            return value is IEnumerable<string> items ? new OptionValue(Items: items.ToArray()) : null;
        if (parser != null)
        {
            // A custom parser has no formatter: offer the usual spellings and keep the one it reads back.
            static string Number(double number) => number.ToString(CultureInfo.InvariantCulture);
            static string WithUnit(TimeSpan time)
                => time.TotalDays % 1 == 0 ? $"{Number(time.TotalDays)}d"
                    : time.TotalHours % 1 == 0 ? $"{Number(time.TotalHours)}h" : $"{Number(time.TotalMinutes)}m";
            string[] spellings = value switch
            {
                null => ["off", "forever", "none", "auto"],
                TimeSpan time => [WithUnit(time), time.ToString("c"), Number(time.TotalDays), Number(time.TotalHours), Number(time.TotalMinutes), Number(time.TotalSeconds)],
                Enum choice => [SettingParser.EnumName(choice), choice.ToString()],
                _ => [Convert.ToString(value, CultureInfo.InvariantCulture) ?? ""],
            };
            foreach (string spelling in spellings)
            {
                try { if (SettingsSchema.ValuesEqual(Invoke(parser, [spelling, Name]), value)) return new(spelling); }
                catch (Exception) { /* Not a spelling this option accepts. */ }
            }
            return null;
        }
        return value switch
        {
            null => null,
            bool boolean => new((boolean != negate) ? "true" : "false"),
            int integer => new((negate ? -integer : integer).ToString(CultureInfo.InvariantCulture)),
            double number => new(number.ToString(CultureInfo.InvariantCulture)),
            Enum choice => new(SettingParser.EnumName(choice)),
            string text => new(text),
            _ => null,
        };
    }
    public Type RootType { get; }
    public IReadOnlyList<string> Names => names;
    public OptionValueKind ValueKind { get; }

    public void Bind(SettingsPatchBuilder changes, string text, string flag, Func<string?>? configDirectory = null)
    {
        if (Positive != null)
        {
            Positive.Bind(changes, Canonical(text).Value.Text!, flag, configDirectory);
            return;
        }

        if (declaration.CredentialFile)
        {
            // An unused profile does not need its credentials. Read once when applied
            // or sent by the remote CLI, into the same field as an inline credential.
            changes.Set(member!.Path, FileCredential(text, configDirectory));
            return;
        }

        if (IsList)
        {
            var list = SplitList(text);
            BindList(changes, list.Items!, flag, list.Append);
            return;
        }

        text = declaration.FixedValue ?? text;
        var value = declaration.Clear ? null : parser == null ? SettingParser.Parse(text, valueType, flag)
            : Invoke(parser, [text, flag]);
        if (negate)
            value = value is bool boolean ? !boolean : -(int)value!;

        if (member != null) BindMember(changes, value, flag, SettingOperation.Set);
        else Invoke(method!, [new SettingWriter(changes, prefix, flag), value]);
    }

    /// A list written on one line, as its items.
    public OptionValue SplitList(string text)
    {
        string trimmed = text.TrimStart();
        bool append = trimmed.StartsWith("+ ", StringComparison.Ordinal);
        IEnumerable<string> items = append ? [trimmed[2..]] : declaration.ListSyntax switch
        {
            OptionListSyntax.CommaSeparated => SettingParser.CommaSeparatedItems(text),
            OptionListSyntax.PlainCommaSeparated => text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries),
            _ => [text],
        };
        return new(Items: items.ToArray(), Append: append);
    }

    private static Lazy<string> FileCredential(string path, Func<string?>? configDirectory)
        => new(() => Utils.ReadSecretFile(Utils.ExpandVariables(path, new(ConfigDir: configDirectory?.Invoke()))),
            LazyThreadSafetyMode.PublicationOnly);

    /// Bind literal items as one edit, including when the profile is applied repeatedly.
    public void BindList(SettingsPatchBuilder changes, IEnumerable<string> items, string flag, bool append)
    {
        if (!IsList) throw new ArgumentException($"Input error: Option '{flag}' does not accept a list.");

        // Array-backed settings are string arrays; typed lists have an item parser.
        object? ParseItem(string text)
        {
            if (parser != null) return Invoke(parser, [text, flag]);
            string item = text.Trim();
            if (item.Length == 0)
                throw new ArgumentException($"Input error: Option '{flag}' requires a non-empty value.");
            return item;
        }

        IList values;
        if (valueType == typeof(string[]))
            values = items.Select(item => (string)ParseItem(item)!).ToArray();
        else
        {
            values = (IList)Activator.CreateInstance(valueType)!;
            foreach (string item in items) values.Add(ParseItem(item));
        }
        BindMember(changes, values, flag, append ? SettingOperation.Append : SettingOperation.Set);
    }

    private void BindMember(SettingsPatchBuilder changes, object? value, string flag, SettingOperation operation)
    {
        member!.Validate(value, flag);
        if (!declaration.AllowMultiple && changes.Contains(member.Path))
            throw new Exception($"Input error: Option '{flag}' can only be supplied once");
        changes.Add(new(member.Path, value, operation));
    }

    internal static object? Invoke(MethodInfo method, object?[] arguments)
    {
        try { return method.Invoke(null, arguments); }
        catch (TargetInvocationException ex) when (ex.InnerException != null)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }
}

/// Compound option parsers record ordinary changes using names relative to their settings group.
public sealed class SettingWriter(SettingsPatchBuilder changes, string prefix, string flag)
{
    public string Flag { get; } = flag;
    public void Set(string member, object? value) => changes.Set(prefix + member, value);
    public void Append(string member, object value, bool distinct = false)
        => changes.Add(new(prefix + member, value, distinct ? SettingOperation.AppendDistinct : SettingOperation.Append));

    public void Merge(string member, object supplied)
    {
        foreach (var field in SettingsSchema.DataMembers(supplied.GetType()))
        {
            var value = SettingsSchema.Get(field, supplied);
            if (value != null)
                Set(member + "." + field.Name, value);
        }
    }
}

public static class SettingParser
{
    public static object? Parse(string text, Type type, string flag)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        if (type == typeof(string)) return text;
        if (type == typeof(bool) && bool.TryParse(text, out var boolean)) return boolean;
        if (type == typeof(int) && int.TryParse(text.Replace("_", ""), out var integer)) return integer;
        if (type == typeof(double) && double.TryParse(text, NumberStyles.Any, CultureInfo.InvariantCulture, out var number)) return number;
        // prefer-ui is PreferUi; numbers are not names.
        if (type.IsEnum && !text.Any(char.IsDigit) && Enum.TryParse(type, text.Replace("-", ""), ignoreCase: true, out var value)) return value;
        string expected = type == typeof(bool) ? "boolean" : type == typeof(int) ? "integer" : type == typeof(double) ? "numeric" : type.Name;
        throw new Exception($"Input error: Option '{flag}' requires a {expected} parameter, got '{text}'");
    }

    // A single comma separates entries. A pair within an entry spells one literal comma.
    internal static List<string> CommaSeparatedItems(string text)
    {
        var items = new List<string>();
        int start = 0;
        for (int i = 0; i <= text.Length; i++)
        {
            if (i < text.Length && text[i] != ',') continue;
            if (i + 1 < text.Length && text[i + 1] == ',')
            {
                i++;
                continue;
            }

            string item = text[start..i].Trim();
            if (item.Length > 0) items.Add(item.Replace(",,", ","));
            start = i + 1;
        }
        return items;
    }

    public static int Integer(string text, string flag) => (int)Parse(text, typeof(int), flag)!;

    /// How an enum value is written in configuration: PreferUi as prefer-ui.
    public static string EnumName(Enum value) => EnumName(value.ToString());
    internal static string EnumName(string name) => string.Concat(name.Select((c, i) =>
        char.IsUpper(c) && i > 0 ? "-" + char.ToLowerInvariant(c) : char.ToLowerInvariant(c).ToString()));
}
